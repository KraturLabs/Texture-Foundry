from __future__ import annotations

import argparse
import hashlib
import json
from datetime import datetime, timezone
from pathlib import Path

from PIL import Image

from .dat_writer import DatFile, DatFormatError
from .eligibility import cleaner_eligibility
from .extract_dat import TextureBlockInfo, extract, parse_texture, scan_texture_blocks
from .texture_encode import (
    MAX_DAT_BLOCK_SIZE,
    build_dxt_replacement,
    encode_png_to_dds,
    validate_dxt_pitch,
)

def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _resize_rgba_preserving_hidden_rgb(
    image: Image.Image, size: tuple[int, int]
) -> Image.Image:
    """Resize color without premultiplying it by FFXI's low-valued alpha channel."""
    rgba = image.convert("RGBA")
    rgb = rgba.convert("RGB").resize(size, Image.Resampling.LANCZOS)
    alpha = rgba.getchannel("A").resize(size, Image.Resampling.LANCZOS)
    red, green, blue = rgb.split()
    return Image.merge("RGBA", (red, green, blue, alpha))


def refine_4x_master(
    source_1x: Image.Image,
    cleaned_4x: Image.Image,
    cleaner: object,
    *,
    wrap_padding: int = 16,
) -> Image.Image:
    """Build the isolated two-pass 4x challenger without cascading source alpha.

    The RGB path is cleaned 4x -> Lanczos 2x -> PBRify 8x -> Lanczos 4x.
    Final alpha is resized directly from the original source, so the extra RGB
    reconstruction pass cannot compound alpha filtering or erase hidden RGB.
    """
    return refine_4x_masters([(source_1x, cleaned_4x)], cleaner, wrap_padding=wrap_padding)[0]


def refine_4x_masters(
    inputs: list[tuple[Image.Image, Image.Image]],
    cleaner: object,
    *,
    wrap_padding: int = 16,
) -> list[Image.Image]:
    """Refine several textures, grouping equal-sized second-cleaner calls.

    The second cleaner pass is the dominant cost of the refined-4x recipe and runs at 2x the
    source dimensions, so batching it saves proportionally more than batching the first pass.
    The per-texture Lanczos work runs before and after the shared GPU call and is unchanged;
    only the order in which the model accumulates its arithmetic changes.
    """
    if wrap_padding < 0:
        raise ValueError("Wrap padding cannot be negative")

    # Prepare every input up to the shared cleaner call.
    sources: list[Image.Image] = []
    staged: list[Image.Image] = []
    expected_4x: list[tuple[int, int]] = []
    expected_8x: list[tuple[int, int]] = []
    for source_1x, cleaned_4x in inputs:
        source = source_1x.convert("RGBA")
        e4 = (source.width * 4, source.height * 4)
        if cleaned_4x.size != e4:
            raise ValueError(
                f"Cleaned master is {cleaned_4x.size}; expected {e4} for refined 4x"
            )
        sources.append(source)
        staged.append(
            _resize_rgba_preserving_hidden_rgb(
                cleaned_4x, (source.width * 2, source.height * 2)
            )
        )
        expected_4x.append(e4)
        expected_8x.append((source.width * 8, source.height * 8))

    if hasattr(cleaner, "upscale_images"):
        second_passes = cleaner.upscale_images(  # type: ignore[attr-defined]
            staged, wrap_padding=wrap_padding
        )
    else:
        second_passes = [
            cleaner.upscale_image(  # type: ignore[attr-defined]
                item, wrap_padding=wrap_padding
            )
            for item in staged
        ]

    results: list[Image.Image] = []
    for source, second_pass, e4, e8 in zip(sources, second_passes, expected_4x, expected_8x):
        if second_pass.size != e8:
            raise RuntimeError(
                f"Second cleaner pass returned {second_pass.size}; expected {e8}"
            )
        refined_rgb = second_pass.convert("RGB").resize(e4, Image.Resampling.LANCZOS)
        source_alpha = source.getchannel("A").resize(e4, Image.Resampling.LANCZOS)
        red, green, blue = refined_rgb.split()
        results.append(Image.merge("RGBA", (red, green, blue, source_alpha)))
    return results


def _validate_rebuilt(
    original: DatFile,
    rebuilt_bytes: bytes,
    replacement_indices: set[int],
    *,
    rebuilt: DatFile | None = None,
) -> dict[str, object]:
    rebuilt = rebuilt or DatFile.from_bytes(rebuilt_bytes)
    if not rebuilt.is_block_container:
        raise RuntimeError(f"Rebuilt DAT is not a clean block container: {rebuilt.sniff_failure}")
    if len(rebuilt.blocks) != len(original.blocks):
        raise RuntimeError("Rebuilt DAT block count changed")
    changed: list[int] = []
    for before, after in zip(original.blocks, rebuilt.blocks, strict=True):
        if before.raw_bytes != after.raw_bytes:
            changed.append(before.index)
        if before.index not in replacement_indices and before.raw_bytes != after.raw_bytes:
            raise RuntimeError(f"Untouched block {before.index} changed")
    if set(changed) != replacement_indices:
        raise RuntimeError(
            f"Changed blocks {changed} do not equal requested replacements {sorted(replacement_indices)}"
        )
    writer_offsets = tuple(
        block.offset for block in rebuilt.blocks if block.block_type == 0x20
    )
    scanned = scan_texture_blocks(rebuilt_bytes)
    extractor_offsets = tuple(texture.block_offset for texture in scanned)
    if writer_offsets != extractor_offsets:
        raise RuntimeError("Rebuilt DAT fails independent texture offset cross-check")
    for texture in scanned:
        if (texture.block_index in replacement_indices and texture.flag == 0xA1
                and texture.texture_format in {"DXT1", "DXT3"}):
            validate_dxt_pitch(rebuilt.blocks[texture.block_index].raw_bytes)
    return {
        "block_count": len(rebuilt.blocks),
        "extractor_texture_count": len(extractor_offsets),
        "changed_block_indices": changed,
        "untouched_blocks_byte_exact": True,
        "trailing_byte_count": len(rebuilt.trailing_bytes),
        "gate_0b_still_passes": True,
        "replacement_dxt_pitches_valid": True,
        "sha256": _sha256(rebuilt_bytes),
    }


def _validate_alpha(
    rebuilt_bytes: bytes,
    replacement_rows: list[dict[str, object]],
    prepared: dict[int, dict[int, Path]],
    *,
    rebuilt: DatFile | None = None,
) -> dict[str, object]:
    rebuilt = rebuilt or DatFile.from_bytes(rebuilt_bytes)
    checked_pixels = 0
    for row in replacement_rows:
        block_index = int(row["block_index"])
        actual_scale = int(row["actual_scale"])
        block = rebuilt.blocks[block_index]
        start = block.offset + 16
        parsed = parse_texture(rebuilt_bytes, start, block.offset + block.size)
        if parsed is None:
            raise RuntimeError(f"Cannot decode rebuilt alpha for block {block_index}")
        actual_alpha = parsed[4].convert("RGBA").getchannel("A")
        with Image.open(prepared[actual_scale][block_index]) as source:
            expected_alpha = source.convert("RGBA").getchannel("A")
        if row["format"] == "DXT3":
            expected_alpha = expected_alpha.point(
                lambda value: min(255, ((value + 8) // 17) * 17)
            )
        elif row["format"] == "DXT1":
            expected_alpha = expected_alpha.point(lambda value: 255 if value >= 128 else 0)
        if actual_alpha.tobytes() != expected_alpha.tobytes():
            raise RuntimeError(
                f"Encoded alpha differs from the deterministic prepared image at block "
                f"{block_index}"
            )
        checked_pixels += actual_alpha.width * actual_alpha.height
    return {
        "policy": (
            "source alpha resized deterministically, then quantized to the encoded "
            "DXT1/DXT3 or source-palette alpha precision"
        ),
        "textures_checked": len(replacement_rows),
        "pixels_checked": checked_pixels,
        "exact_match": True,
    }


def _eligible(texture: TextureBlockInfo) -> tuple[bool, str]:
    category, reason = cleaner_eligibility(texture)
    return category == "eligible", reason


def build_m2_pack(
    source_dat: Path,
    game_root: Path,
    work_root: Path,
    model_path: Path,
    texconv: Path,
    wrap_padding: int,
) -> dict[str, object]:
    source_bytes = source_dat.read_bytes()
    document = DatFile.from_bytes(source_bytes)
    if not document.is_block_container:
        raise RuntimeError(f"M2 source is not a block container: {document.sniff_failure}")

    extracted_root = work_root / "extracted"
    extracted = extract(source_dat, extracted_root)
    scanned = scan_texture_blocks(source_bytes)
    scanned_by_index = {texture.block_index: texture for texture in scanned}
    extracted_by_index = {texture.block_index: texture for texture in extracted}
    if set(scanned_by_index) != set(extracted_by_index):
        raise RuntimeError("Extraction records do not match the independent metadata scan")

    eligible: list[TextureBlockInfo] = []
    skipped: list[dict[str, object]] = []
    for texture in scanned:
        allowed, reason = _eligible(texture)
        if allowed:
            eligible.append(texture)
        else:
            skipped.append(
                {
                    "block_index": texture.block_index,
                    "texture_name": texture.texture_name,
                    "format": texture.texture_format,
                    "reason": reason,
                }
            )

    cleaned_root = work_root / "cleaned-4x"
    cleaned_root.mkdir(parents=True, exist_ok=True)
    cleaner: object | None = None
    clean_rows: list[dict[str, object]] = []
    for index, texture in enumerate(eligible, start=1):
        record = extracted_by_index[texture.block_index]
        source_png = extracted_root / record.output_file
        cleaned_png = cleaned_root / Path(record.output_file).name
        expected_size = (texture.width * 4, texture.height * 4)
        reused = False
        if cleaned_png.is_file():
            with Image.open(cleaned_png) as existing:
                reused = existing.size == expected_size
        if not reused:
            if cleaner is None:
                from .upscale import PbrifyCleaner

                cleaner = PbrifyCleaner(model_path)
            with Image.open(source_png) as source_image:
                output = cleaner.upscale_image(source_image, wrap_padding=wrap_padding)
            if output.size != expected_size:
                raise RuntimeError(
                    f"Cleaner returned {output.size} for block {texture.block_index}; "
                    f"expected {expected_size}"
                )
            output.save(cleaned_png)
        print(
            f"Cleaned {index}/{len(eligible)} block {texture.block_index} "
            f"{texture.texture_name.strip()} ({'reused' if reused else 'new'})",
            flush=True,
        )
        clean_rows.append(
            {
                "block_index": texture.block_index,
                "source_png": str(source_png.resolve()),
                "cleaned_png": str(cleaned_png.resolve()),
                "reused": reused,
                "wrap_padding_source_pixels": wrap_padding,
            }
        )

    prepared: dict[int, dict[int, Path]] = {2: {}, 4: {}}
    for texture in eligible:
        record = extracted_by_index[texture.block_index]
        cleaned_png = cleaned_root / Path(record.output_file).name
        prepared[4][texture.block_index] = cleaned_png
        target = work_root / "prepared-2x" / Path(record.output_file).name
        target.parent.mkdir(parents=True, exist_ok=True)
        with Image.open(cleaned_png) as image:
            _resize_rgba_preserving_hidden_rgb(
                image, (texture.width * 2, texture.height * 2)
            ).save(target)
        prepared[2][texture.block_index] = target

    encoded: dict[int, dict[int, tuple[bytes, dict[str, object]]]] = {1: {}, 2: {}, 4: {}}
    for scale in (2, 4):
        for texture in eligible:
            png = prepared[scale][texture.block_index]
            dds_path, dds = encode_png_to_dds(
                texconv,
                png,
                work_root / "encoded" / f"{scale}x",
                texture.texture_format,
                mipmaps=1,
            )
            encode_error = None
            try:
                replacement = build_dxt_replacement(
                    document.blocks[texture.block_index], texture, dds
                )
            except DatFormatError as error:
                replacement = b""
                encode_error = str(error)
            encoded[scale][texture.block_index] = (
                replacement,
                {
                    "block_index": texture.block_index,
                    "texture_name": texture.texture_name,
                    "requested_scale": scale,
                    "actual_scale": scale,
                    "width": dds.width,
                    "height": dds.height,
                    "format": dds.texture_format,
                    "mipmap_count": dds.mipmap_count,
                    "dds_payload_bytes": len(dds.payload),
                    "dat_block_bytes": len(replacement),
                    "block_ceiling_bytes": MAX_DAT_BLOCK_SIZE,
                    "dds_path": str(dds_path.resolve()),
                    "encode_error": encode_error,
                },
            )

    first = eligible[0]
    first_record = extracted_by_index[first.block_index]
    one_x_png = extracted_root / first_record.output_file
    one_x_dds_path, one_x_dds = encode_png_to_dds(
        texconv,
        one_x_png,
        work_root / "gate-0c" / "encoded-1x",
        first.texture_format,
        mipmaps=1,
    )
    one_x_replacement = build_dxt_replacement(
        document.blocks[first.block_index], first, one_x_dds
    )
    one_x_bytes = document.rebuild({first.block_index: one_x_replacement})
    same_size_validation = _validate_rebuilt(document, one_x_bytes, {first.block_index})
    two_x_replacement = encoded[2][first.block_index][0]
    two_x_bytes = document.rebuild({first.block_index: two_x_replacement})
    larger_validation = _validate_rebuilt(document, two_x_bytes, {first.block_index})

    relative_dat = source_dat.relative_to(game_root)
    packs: dict[str, object] = {}
    for requested_scale in (2, 4):
        replacements: dict[int, bytes] = {}
        rows: list[dict[str, object]] = []
        for texture in eligible:
            replacement, row = encoded[requested_scale][texture.block_index]
            if not replacement:
                if requested_scale == 4:
                    replacement, row = encoded[2][texture.block_index]
                    if replacement:
                        row = {
                            **row,
                            "requested_scale": 4,
                            "fallback_reason": "4x block ceiling",
                        }
                    else:
                        continue
                else:
                    continue
            replacements[texture.block_index] = replacement
            rows.append(row)
        rebuilt_bytes = document.rebuild(replacements)
        validation = _validate_rebuilt(document, rebuilt_bytes, set(replacements))
        validation["alpha_integrity"] = _validate_alpha(rebuilt_bytes, rows, prepared)
        pack_name = f"FFXI-Upscaler-Cleaner-{requested_scale}x"
        output_dat = work_root / "xipivot" / pack_name / relative_dat
        output_dat.parent.mkdir(parents=True, exist_ok=True)
        output_dat.write_bytes(rebuilt_bytes)
        packs[f"{requested_scale}x"] = {
            "pack_name": pack_name,
            "output_dat": str(output_dat.resolve()),
            "output_bytes": len(rebuilt_bytes),
            "replaced_texture_count": len(replacements),
            "textures": rows,
            "validation": validation,
        }

    report = {
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "milestone": "M2 cleaner-only one-zone pack",
        "source_dat": str(source_dat.resolve()),
        "source_relative_path": str(relative_dat),
        "source_bytes": len(source_bytes),
        "source_sha256": _sha256(source_bytes),
        "model_sha256": _sha256(model_path.read_bytes()),
        "texconv_sha256": _sha256(texconv.read_bytes()),
        "texture_count": len(scanned),
        "eligible_texture_count": len(eligible),
        "skipped_texture_count": len(skipped),
        "eligibility_policy": (
            "A1 DXT model textures only; effects, sky/weather, water, and indexed/direct "
            "textures remain byte-exact originals"
        ),
        "skipped": skipped,
        "cleaning": clean_rows,
        "gate_0c": {
            "block_index": first.block_index,
            "one_x_dds": str(one_x_dds_path.resolve()),
            "same_dimensions_real_decode_reencode": same_size_validation,
            "genuinely_larger_2x_replacement": larger_validation,
        },
        "packs": packs,
        "installation_performed": False,
        "in_game_validation": "pending user activation and play test",
    }
    report_path = work_root / "m2-report.json"
    report_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
    return report


def main() -> None:
    project_root = Path(__file__).resolve().parents[2]
    parser = argparse.ArgumentParser(description="Build the M2 cleaner-only XIPivot zone pack")
    parser.add_argument("source_dat", type=Path)
    parser.add_argument("game_root", type=Path)
    parser.add_argument("--work-root", type=Path, default=project_root / "work" / "m2-cleaner-only")
    parser.add_argument(
        "--model",
        type=Path,
        default=project_root / "models" / "pbrify" / "4x-PBRify_UpscalerV4.safetensors",
    )
    parser.add_argument("--texconv", type=Path, default=project_root / "tools" / "texconv.exe")
    parser.add_argument("--wrap-padding", type=int, default=16)
    args = parser.parse_args()
    report = build_m2_pack(
        args.source_dat,
        args.game_root,
        args.work_root,
        args.model,
        args.texconv,
        args.wrap_padding,
    )
    print(
        json.dumps(
            {
                "report": str((args.work_root / "m2-report.json").resolve()),
                "eligible_texture_count": report["eligible_texture_count"],
                "packs": {
                    scale: pack["output_dat"] for scale, pack in report["packs"].items()
                },
            },
            indent=2,
        )
    )


if __name__ == "__main__":
    main()
