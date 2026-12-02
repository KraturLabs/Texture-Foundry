from __future__ import annotations

import hashlib
import io
import json
import struct
import shutil
from contextlib import redirect_stdout
from pathlib import Path

import pytest
from PIL import Image

from ffxi_texture_lab.app_worker import analyze_job, process_job

GIB = 1024**3


def make_dxt1_texture_block(texture_name: bytes, fill: int) -> bytes:
    raw = bytearray(96)
    raw[:4] = b"tex\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0xA1
    raw[start + 1 : start + 1 + len(texture_name)] = texture_name
    struct.pack_into("<ii", raw, start + 21, 4, 4)
    struct.pack_into("<HH", raw, start + 29, 1, 4)
    raw[start + 57 : start + 61] = b"1TXD"
    struct.pack_into("<II", raw, start + 61, 8, 16)
    raw[-8:] = bytes([fill]) * 8
    return bytes(raw)


class OutOfMemoryError(RuntimeError):
    """Stands in for torch.cuda.OutOfMemoryError, which the worker recognises by class name."""


def _grow(image: Image.Image) -> Image.Image:
    return image.convert("RGBA").resize((image.width * 4, image.height * 4), Image.Resampling.NEAREST)


class GrowCleaner:
    def upscale_images(self, sources: list[Image.Image], wrap_padding: int = 0) -> list[Image.Image]:
        return [_grow(source) for source in sources]


class DoomedCleaner:
    """Runs out of GPU memory whenever a call includes one particular texture."""

    def __init__(self, doomed: bytes) -> None:
        self.doomed = doomed
        self.calls: list[int] = []
        self.releases = 0

    def upscale_images(self, sources: list[Image.Image], wrap_padding: int = 0) -> list[Image.Image]:
        self.calls.append(len(sources))
        if any(source.convert("RGBA").tobytes() == self.doomed for source in sources):
            raise OutOfMemoryError("CUDA out of memory.")
        return [_grow(source) for source in sources]

    def release_transient_memory(self) -> None:
        self.releases += 1


def _job(tmp_path: Path) -> tuple[Path, Path]:
    # wall, floor and roof decode to different pixels (checked: some fill bytes collide);
    # "copy" duplicates wall's pixels and so shares its cache entry.
    blocks = [
        make_dxt1_texture_block(name, fill)
        for name, fill in ((b"wall\0", 0x00), (b"floor\0", 0x55), (b"roof\0", 0xFF))
    ]
    duplicate = bytearray(blocks[0])
    duplicate[17:22] = b"copy\0"
    original = b"".join([*blocks, bytes(duplicate)])
    source = tmp_path / "game" / "ROM" / "1" / "35.DAT"
    source.parent.mkdir(parents=True)
    source.write_bytes(original)
    workspace = tmp_path / "job"
    workspace.mkdir()
    job_path = workspace / "job.json"
    job_path.write_text(
        json.dumps(
            {
                "name": "Synthetic memory fallback",
                "sourceDatPath": str(source),
                "sourceRelativePath": "ROM/1/35.DAT",
                "sourceSha256": hashlib.sha256(original).hexdigest(),
                "workspacePath": str(workspace),
                "gameRootPath": str(tmp_path / "game"),
            }
        ),
        encoding="utf-8",
    )
    model = tmp_path / "model.safetensors"
    model.write_bytes(b"fake deterministic model")
    with redirect_stdout(io.StringIO()):
        analyze_job(job_path)
    return job_path, model


def _process(tmp_path: Path, job_path: Path, model: Path, cleaner: object, cache: str = "cache") -> tuple[dict, str]:
    output = io.StringIO()
    with redirect_stdout(output):
        report = process_job(
            job_path,
            model_path=model,
            cleaner_factory=lambda _path: cleaner,
            cache_root=tmp_path / cache,
            selected_variant="palette",
        )
    return report, output.getvalue()


def _source_pixels(tmp_path: Path, job_path: Path, model: Path) -> dict[str, bytes]:
    """Each texture's exact source pixels, from a normal run that is then discarded."""
    report, _events = _process(tmp_path, job_path, model, GrowCleaner(), cache="probe-cache")
    pixels = {}
    for row in report["textures"]:
        with Image.open(row["source_png"]) as image:
            pixels[str(row["texture_name"]).rstrip("\0")] = image.convert("RGBA").tobytes()
    shutil.rmtree(job_path.parent / "artifacts" / "process")
    return pixels


def _names(rows: list[dict]) -> list[str]:
    return sorted(str(row["texture_name"]).rstrip("\0") for row in rows)


def test_texture_that_exhausts_gpu_memory_is_kept_original_and_the_rest_enhanced(
    tmp_path: Path,
) -> None:
    job_path, model = _job(tmp_path)
    cleaner = DoomedCleaner(_source_pixels(tmp_path, job_path, model)["floor"])

    report, events = _process(tmp_path, job_path, model, cleaner)

    assert _names(report["textures"]) == ["copy", "roof", "wall"]
    kept = report["kept_original_for_gpu_memory"]
    assert [(name, row["reason"]) for name, row in zip(_names(kept), kept)] == [
        ("floor", "out-of-memory")
    ]
    assert report["eligible_texture_count"] == report["completed_texture_count"] == 3
    assert report["analysis_eligible_texture_count"] == 4
    assert "Kept 1 original" in report["status_summary"]
    assert "Kept 1 texture original because they are too large" in events
    assert "out of memory" not in events.lower()
    # The group, then one texture at a time; only the oversized one is retried.
    assert cleaner.calls == [3, 1, 1, 1, 1]
    assert cleaner.releases >= 2


def test_duplicates_of_a_kept_texture_are_kept_original_too(tmp_path: Path) -> None:
    job_path, model = _job(tmp_path)

    doomed = DoomedCleaner(_source_pixels(tmp_path, job_path, model)["wall"])
    report, _events = _process(tmp_path, job_path, model, doomed)

    assert _names(report["textures"]) == ["floor", "roof"]
    reasons = {
        str(row["texture_name"]).rstrip("\0"): row["reason"]
        for row in report["kept_original_for_gpu_memory"]
    }
    assert reasons == {"wall": "out-of-memory", "copy": "duplicate-of-kept-original"}


def test_a_file_whose_every_texture_is_too_large_fails_with_a_plain_explanation(
    tmp_path: Path,
) -> None:
    job_path, model = _job(tmp_path)

    class TooSmallCard:
        def texture_memory_fit(self, width: int, height: int, wrap_padding: int):
            return False, 9 * GIB, 6 * GIB

        def upscale_images(self, sources, wrap_padding=0):
            raise AssertionError("a texture that cannot fit must not be attempted")

    with pytest.raises(RuntimeError) as failure:
        _process(tmp_path, job_path, model, TooSmallCard())

    message = str(failure.value)
    assert message.startswith("Every texture in this file is too large for this graphics card's memory")
    assert "the largest (4x4) needs about 9.0 GB and 6.0 GB is available" in message
    # The desktop app shows this text as-is; "out of memory" would map it to "close other apps".
    assert "out of memory" not in message.lower()


def test_other_cleaner_failures_still_fail_the_file(tmp_path: Path) -> None:
    job_path, model = _job(tmp_path)

    class BrokenCleaner:
        def upscale_images(self, sources, wrap_padding=0):
            raise ValueError("model file is corrupt")

    with pytest.raises(ValueError, match="model file is corrupt"):
        _process(tmp_path, job_path, model, BrokenCleaner())


def test_a_dat_with_a_texture_kept_for_memory_still_builds_with_it_original(tmp_path: Path) -> None:
    from ffxi_texture_lab.app_worker import build_job
    from ffxi_texture_lab.extract_dat import scan_texture_blocks

    job_path, model = _job(tmp_path)
    cleaner = DoomedCleaner(_source_pixels(tmp_path, job_path, model)["floor"])
    with redirect_stdout(io.StringIO()):
        report = process_job(job_path, model_path=model, cleaner_factory=lambda _path: cleaner,
                             cache_root=tmp_path / "cache", selected_variant="palette", direct_build=True)
    assert _names(report["kept_original_for_gpu_memory"]) == ["floor"]
    texconv = Path(__file__).resolve().parents[1] / "tools" / "texconv.exe"
    if not texconv.is_file():
        pytest.skip("texconv.exe is not downloaded")

    with redirect_stdout(io.StringIO()):
        built = build_job(job_path, variant="palette", texconv_path=texconv, direct_build=True)
    assert built["validation_passed"]
    source = (tmp_path / "game" / "ROM" / "1" / "35.DAT").read_bytes()
    output = Path(str(built["output_dat"])).read_bytes()
    original = {row.texture_name.rstrip("\0"): row for row in scan_texture_blocks(source)}
    rebuilt = {row.texture_name.rstrip("\0"): row for row in scan_texture_blocks(output)}
    floor, kept = original["floor"], rebuilt["floor"]
    # The kept texture is byte-for-byte the original, and the others were enhanced.
    assert (source[floor.block_offset:floor.block_offset + floor.block_size]
            == output[kept.block_offset:kept.block_offset + kept.block_size])
    assert rebuilt["wall"].width == 2 * original["wall"].width
