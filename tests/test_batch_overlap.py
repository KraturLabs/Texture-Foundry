"""process_jobs overlaps a DAT's CPU-only finishing with the next DAT's GPU passes."""
from __future__ import annotations

import hashlib
import io
import json
import struct
import threading
from contextlib import redirect_stdout
from pathlib import Path

import pytest
from PIL import Image

from ffxi_texture_lab import color_pop
from ffxi_texture_lab.app_worker import analyze_job, process_jobs
from ffxi_texture_lab.gpu_workload import GAMING_GPU_MODE

VARIANT = "palette-4x-single"
FILLS = (0x00, 0x55, 0xFF)  # decode to different pixels, so every DAT has its own GPU work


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


def _jobs(root: Path) -> list[Path]:
    jobs = []
    for index, fill in enumerate(FILLS):
        original = make_dxt1_texture_block(b"wall\0", fill)
        relative = f"ROM/1/{35 + index}.DAT"
        source = root / "game" / relative
        source.parent.mkdir(parents=True, exist_ok=True)
        source.write_bytes(original)
        workspace = root / f"job-{index}"
        workspace.mkdir()
        job_path = workspace / "job.json"
        job_path.write_text(
            json.dumps(
                {
                    "name": f"Overlap {index}",
                    "sourceDatPath": str(source),
                    "sourceRelativePath": relative,
                    "sourceSha256": hashlib.sha256(original).hexdigest(),
                    "workspacePath": str(workspace),
                    "gameRootPath": str(root / "game"),
                }
            ),
            encoding="utf-8",
        )
        with redirect_stdout(io.StringIO()):
            analyze_job(job_path)
        jobs.append(job_path)
    return jobs


class GrowCleaner:
    def __init__(self, on_call=None) -> None:
        self.calls = 0
        self.on_call = on_call

    def upscale_images(self, sources: list[Image.Image], wrap_padding: int = 0) -> list[Image.Image]:
        self.calls += 1
        if self.on_call is not None:
            self.on_call(self.calls)
        return [s.convert("RGBA").resize((s.width * 4, s.height * 4), Image.Resampling.NEAREST) for s in sources]

    def set_gpu_workload_mode(self, mode: str) -> None:
        pass


def _run(root: Path, cleaner: GrowCleaner, **options) -> tuple[list[dict], list[dict]]:
    root.mkdir(parents=True, exist_ok=True)
    (root / "model.safetensors").write_bytes(b"fake deterministic model")
    output = io.StringIO()
    with redirect_stdout(output):
        results = process_jobs(
            _jobs(root),
            model_path=root / "model.safetensors",
            cleaner_factory=lambda _path: cleaner,
            cache_root=root / "cache",
            selected_variant=VARIANT,
            direct_build=True,
            **options,
        )
    events = [json.loads(line) for line in output.getvalue().splitlines()]  # every line whole
    return results, events


@pytest.fixture
def finishing_threads(monkeypatch: pytest.MonkeyPatch) -> list[str]:
    """Record which thread ran each DAT's selected-output finishing step."""
    threads: list[str] = []
    original = color_pop.prepare_selected_outputs

    def recording(*args, **kwargs):
        threads.append(threading.current_thread().name)
        return original(*args, **kwargs)

    monkeypatch.setattr(color_pop, "prepare_selected_outputs", recording)
    return threads


def test_a_dat_finishes_while_the_gpu_works_on_the_next(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    second_dat_on_gpu = threading.Event()
    overlapped: list[bool] = []
    original = color_pop.prepare_selected_outputs

    def first_finish_waits_for_the_gpu(*args, **kwargs):
        if not overlapped:
            # Only true overlap lets DAT 2 reach the GPU while DAT 1 is still finishing.
            overlapped.append(second_dat_on_gpu.wait(timeout=10))
        return original(*args, **kwargs)

    monkeypatch.setattr(color_pop, "prepare_selected_outputs", first_finish_waits_for_the_gpu)
    cleaner = GrowCleaner(on_call=lambda call: second_dat_on_gpu.set() if call == 2 else None)

    results, events = _run(tmp_path, cleaner)

    assert overlapped == [True]
    assert [row["status"] for row in results] == ["completed"] * 3
    assert [Path(row["job_path"]).parent.name for row in results] == ["job-0", "job-1", "job-2"]
    outcomes = [e for e in events if e.get("phase") in {"dat-complete", "dat-failed"}]
    assert [e["current"] for e in outcomes] == [1, 2, 3]


def test_only_dats_with_a_successor_finish_in_the_background(
    tmp_path: Path, finishing_threads: list[str]
) -> None:
    results, _events = _run(tmp_path, GrowCleaner())

    assert [row["status"] for row in results] == ["completed"] * 3
    assert finishing_threads[:2] == ["dat-finish_0", "dat-finish_0"]
    assert finishing_threads[2] == "MainThread"  # nothing left to overlap with


def test_keep_games_responsive_finishes_every_dat_inline(
    tmp_path: Path, finishing_threads: list[str]
) -> None:
    results, _events = _run(tmp_path, GrowCleaner(), gpu_workload_mode=GAMING_GPU_MODE)

    assert [row["status"] for row in results] == ["completed"] * 3
    assert finishing_threads == ["MainThread"] * 3


def test_overlapped_outputs_match_inline_outputs(tmp_path: Path) -> None:
    overlapped, _ = _run(tmp_path / "overlap", GrowCleaner())
    inline, _ = _run(tmp_path / "inline", GrowCleaner(), gpu_workload_mode=GAMING_GPU_MODE)

    def hashes(results: list[dict]) -> list[list[str]]:
        rows = []
        for row in results:
            report = json.loads(Path(row["report_path"]).read_text(encoding="utf-8"))
            rows.append(
                [t[key] for t in report["textures"]
                 for key in ("cleaned_4x_sha256", "four_x_master_sha256", "selected_output_sha256")]
            )
        return rows

    assert hashes(overlapped) == hashes(inline)


def test_a_failed_background_finish_is_reported_in_job_order(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    original = color_pop.prepare_selected_outputs
    calls: list[int] = []

    def failing_first(*args, **kwargs):
        calls.append(1)
        if len(calls) == 1:
            raise RuntimeError("selected output could not be written")
        return original(*args, **kwargs)

    monkeypatch.setattr(color_pop, "prepare_selected_outputs", failing_first)

    results, events = _run(tmp_path, GrowCleaner())

    assert [row["status"] for row in results] == ["failed", "completed", "completed"]
    assert results[0]["error"] == "selected output could not be written"
    outcomes = [(e["phase"], e["current"]) for e in events if e.get("phase") in {"dat-complete", "dat-failed"}]
    assert outcomes == [("dat-failed", 1), ("dat-complete", 2), ("dat-complete", 3)]


def test_stop_after_the_current_dat_still_finishes_the_dat_already_started(tmp_path: Path) -> None:
    control = tmp_path / "stop-after-current-dat"
    cleaner = GrowCleaner(on_call=lambda call: control.write_text("stop") if call == 1 else None)

    results, events = _run(tmp_path, cleaner, stop_after_current_dat_control_path=control)

    assert [row["status"] for row in results] == ["completed", "deferred", "deferred"]
    assert Path(results[0]["report_path"]).is_file()
    assert any(e.get("phase") == "stop-after-dat" for e in events)


def test_the_developer_switch_finishes_every_dat_inline(
    tmp_path: Path, finishing_threads: list[str], monkeypatch: pytest.MonkeyPatch
) -> None:
    from ffxi_texture_lab import app_worker

    monkeypatch.setenv(app_worker.OVERLAP_FINISHING_ENV, "0")
    results, _events = _run(tmp_path, GrowCleaner())

    assert [row["status"] for row in results] == ["completed"] * 3
    assert finishing_threads == ["MainThread"] * 3


def test_the_gpu_keeps_going_while_one_slow_dat_finishes(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    third_dat_on_gpu = threading.Event()
    waited: list[bool] = []
    original = color_pop.prepare_selected_outputs

    def slow_first_finish(*args, **kwargs):
        if not waited:
            # A large DAT finishing slowly must not hold the GPU back from the next two DATs.
            waited.append(third_dat_on_gpu.wait(timeout=10))
        return original(*args, **kwargs)

    monkeypatch.setattr(color_pop, "prepare_selected_outputs", slow_first_finish)
    cleaner = GrowCleaner(on_call=lambda call: third_dat_on_gpu.set() if call == 3 else None)

    results, _events = _run(tmp_path, cleaner)

    assert waited == [True]
    assert [row["status"] for row in results] == ["completed"] * 3


def _gpu_lost(_call: int) -> None:
    raise RuntimeError("CUDA error: the device is lost")


def test_three_gpu_failures_in_a_row_end_the_batch(tmp_path: Path) -> None:
    with pytest.raises(RuntimeError, match="failed on 3 files in a row: CUDA error"):
        _run(tmp_path, GrowCleaner(on_call=_gpu_lost))


def test_gpu_failures_count_across_batches_until_a_dat_succeeds(tmp_path: Path) -> None:
    from ffxi_texture_lab.app_worker import _PersistentProcessingState

    state = _PersistentProcessingState()
    failing = {1, 2, 4, 5, 6}   # the third DAT of the first batch works, and finishes inline
    calls: list[int] = []

    def fail_some(_call: int) -> None:
        calls.append(1)
        if len(calls) in failing:
            _gpu_lost(0)

    cleaner = GrowCleaner(on_call=fail_some)
    first, _events = _run(tmp_path, cleaner, persistent_state=state)
    assert [row["status"] for row in first] == ["failed", "failed", "completed"]
    assert state.gpu_failures_in_a_row == 0

    # Two more failures, then the next batch's first one is the third in a row.
    (tmp_path / "second").mkdir()
    jobs = _jobs(tmp_path / "second")
    options = dict(model_path=tmp_path / "model.safetensors", cleaner_factory=lambda _path: cleaner,
                   cache_root=tmp_path / "second-cache", selected_variant=VARIANT, direct_build=True,
                   persistent_state=state)
    with redirect_stdout(io.StringIO()):
        assert [row["status"] for row in process_jobs(jobs[:2], **options)] == ["failed", "failed"]
        with pytest.raises(RuntimeError, match="3 files in a row"):
            process_jobs(jobs[2:], **options)


def test_a_dat_finishing_in_the_background_resets_the_gpu_failures(tmp_path: Path) -> None:
    from ffxi_texture_lab.app_worker import _PersistentProcessingState

    state = _PersistentProcessingState(gpu_failures_in_a_row=2)
    results, _events = _run(tmp_path, GrowCleaner(on_call=lambda call: _gpu_lost(call) if call > 1 else None),
                            persistent_state=state)
    assert [row["status"] for row in results] == ["completed", "failed", "failed"]


def test_out_of_memory_and_damaged_files_do_not_end_the_batch(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    def broken(*_args, **_kwargs):
        raise RuntimeError("selected output could not be written")

    monkeypatch.setattr(color_pop, "prepare_selected_outputs", broken)
    results, _events = _run(tmp_path, GrowCleaner())
    assert [row["status"] for row in results] == ["failed"] * 3

    class OutOfMemoryError(RuntimeError):
        pass

    def full(_call: int) -> None:
        raise OutOfMemoryError("CUDA out of memory")

    results, _events = _run(tmp_path / "memory", GrowCleaner(on_call=full))
    assert [row["status"] for row in results] == ["failed"] * 3


@pytest.mark.parametrize("where", ["gpu", "finish"])
def test_a_full_disk_stops_the_batch_at_once(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, where: str) -> None:
    from ffxi_texture_lab import app_worker

    calls: list[int] = []

    def full(*_args, **_kwargs):
        calls.append(1)
        raise OSError(28, "Nicht genug Speicherplatz")

    if where == "gpu":
        monkeypatch.setattr(app_worker, "_save_png_atomic", full)
    else:
        monkeypatch.setattr(color_pop, "prepare_selected_outputs", full)
    with pytest.raises(RuntimeError, match="No space left on device"):
        _run(tmp_path, GrowCleaner())
    if where == "gpu":
        assert len(calls) == 1


def test_a_full_disk_stops_analysis_and_builds(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    from ffxi_texture_lab import app_worker

    jobs = _jobs(tmp_path)
    (tmp_path / "texconv.exe").write_bytes(b"not run")

    def full(*_args, **_kwargs):
        raise OSError(28, "full")

    monkeypatch.setattr(app_worker, "analyze_job", full)
    monkeypatch.setattr(app_worker, "build_job", full)
    with redirect_stdout(io.StringIO()):
        with pytest.raises(RuntimeError, match="No space left on device"):
            app_worker.analyze_jobs(jobs)
        with pytest.raises(RuntimeError, match="No space left on device"):
            app_worker.build_jobs(jobs, variant=VARIANT, texconv_path=tmp_path / "texconv.exe")


def test_a_model_is_hashed_again_only_when_its_file_changes(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    from ffxi_texture_lab import upscale

    model = tmp_path / "model.onnx"
    model.write_bytes(b"first")
    hashed: list[Path] = []
    original = upscale._sha256
    monkeypatch.setattr(upscale, "_sha256", lambda path: (hashed.append(path), original(path))[1])
    first = upscale.model_sha256(model)
    assert first == hashlib.sha256(b"first").hexdigest() == upscale.model_sha256(model) and len(hashed) == 1
    model.write_bytes(b"other model")
    assert upscale.model_sha256(model) == hashlib.sha256(b"other model").hexdigest() and len(hashed) == 2
