from __future__ import annotations

import argparse
import hashlib
import json
import struct
import time
from datetime import datetime, timezone
from pathlib import Path
from collections.abc import Iterable
from typing import Callable

import numpy as np
from PIL import Image, ImageStat

from .dat_writer import DatFile, DatFormatError
from .dxt3_alpha import ALPHA_RECIPE, STEP, enlarge_dxt3_alpha, with_enlarged_alpha
from .eligibility import cleaner_eligibility
from .extract_dat import (
    BLOCK_HEADER_SIZE,
    BLOCK_PADDING,
    TextureBlockInfo,
    parse_texture,
    scan_texture_blocks,
)
from .indexed_quantization import quantize_rgba_to_source_palette
from .m2_pack import _resize_rgba_preserving_hidden_rgb, _validate_rebuilt
from .texture_encode import (
    DdsImage,
    b1_index8_replacement_fits,
    build_b1_index8_palette_preserving_replacement,
    build_dxt_replacement,
    build_index8_dxt3_palette_preserving_replacement,
    dxt_replacement_fits,
    encode_png_to_dds,
    encode_pngs_to_dds,
    index8_dxt3_replacement_fits,
    parse_b1_index8,
    parse_index8_dxt3,
)


Encoder = Callable[..., tuple[Path, DdsImage]]

KNOWN_SCALES = {2, 3, 4}
ENCODER_PROFILE = {
    "tool": "DirectXTex",
    "filter": "FANT",
    "block_compression": "uniform",
    "block_compression_flag": "-bc u",
    "mipmaps": 1,
}
COMPACT_VARIANT_ROOTS = {
    "palette": "s2",
    "color-pop": "e2",
    "palette-3x": "s3",
    "color-pop-3x": "e3",
    "palette-4x": "s4",
    "color-pop-4x": "e4",
    "palette-4x-single": "s4s",
    "color-pop-4x-single": "e4s",
}
VARIANTS = {
    "palette": {
        "pack_name": "FFXI-Upscaler-Palette-2x",
        "report_field": "palette_locked",
        "source_folder": "palette-locked",
        "scale": 2,
    },
    "color-pop": {
        "pack_name": "FFXI-Upscaler-ColorPop-2x",
        "report_field": "color_pop",
        "source_folder": "protected-color-pop",
        "scale": 2,
    },
    "palette-3x": {
        "pack_name": "FFXI-Upscaler-Palette-3x",
        "report_field": "palette_locked_3x",
        "source_folder": "palette-locked-3x",
        "scale": 3,
    },
    "color-pop-3x": {
        "pack_name": "FFXI-Upscaler-ColorPop-3x",
        "report_field": "color_pop_3x",
        "source_folder": "protected-color-pop-3x",
        "scale": 3,
    },
    "palette-4x": {
        "pack_name": "FFXI-Upscaler-Palette-4x",
        "report_field": "palette_locked_4x",
        "source_folder": "palette-locked-4x",
        "scale": 4,
    },
    "color-pop-4x": {
        "pack_name": "FFXI-Upscaler-ColorPop-4x",
        "report_field": "color_pop_4x",
        "source_folder": "protected-color-pop-4x",
        "scale": 4,
    },
    "palette-4x-single": {
        "pack_name": "FFXI-Upscaler-Palette-4x-SinglePass",
        "report_field": "palette_locked_4x_single",
        "source_folder": "palette-locked-4x-single",
        "scale": 4,
    },
    "color-pop-4x-single": {
        "pack_name": "FFXI-Upscaler-ColorPop-4x-SinglePass",
        "report_field": "color_pop_4x_single",
        "source_folder": "protected-color-pop-4x-single",
        "scale": 4,
    },
}


def requested_scale(variant: str) -> int:
    if variant not in VARIANTS:
        raise ValueError(f"Unknown build variant: {variant}")
    scale = int(VARIANTS[variant]["scale"])
    if scale not in KNOWN_SCALES:
        raise ValueError(f"Unsupported build scale {scale} for variant {variant}")
    return scale


def compact_variant_root(variant: str) -> str:
    try:
        return COMPACT_VARIANT_ROOTS[variant]
    except KeyError as error:
        raise ValueError(f"Unknown build variant: {variant}") from error


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _eligible(texture: TextureBlockInfo) -> bool:
    return cleaner_eligibility(texture)[0] == "eligible"


def _replacement_fits(texture: TextureBlockInfo, scale: int) -> bool:
    width = texture.width * scale
    height = texture.height * scale
    if texture.flag == 0xA1 and texture.texture_format in {"DXT1", "DXT3"}:
        return dxt_replacement_fits(width, height, texture.texture_format)
    if texture.flag == 0xB1 and texture.texture_format == "INDEX8":
        return b1_index8_replacement_fits(width, height)
    if texture.flag == 0x81 and texture.texture_format == "INDEX8_DXT3":
        return index8_dxt3_replacement_fits(width, height)
    return False


def _variant_definition_for_scale(variant_name: str, scale: int) -> dict[str, object]:
    if variant_name.endswith("-4x-single"):
        if scale == 4:
            return VARIANTS[variant_name]
        base = variant_name.removesuffix("-4x-single")
    else:
        base = variant_name.removesuffix("-3x").removesuffix("-4x")
    candidate = base if scale <= 2 else f"{base}-{scale}x"
    return VARIANTS[candidate]


def _original_alpha(source_bytes: bytes, texture: TextureBlockInfo) -> Image.Image | None:
    """The original texture's alpha, or None when it is one value throughout (nothing to enlarge)."""
    start = texture.block_offset + BLOCK_HEADER_SIZE + BLOCK_PADDING
    parsed = parse_texture(source_bytes, start, texture.block_offset + texture.block_size)
    if parsed is None:
        raise RuntimeError(f"Cannot decode the original alpha of block {texture.block_index}")
    alpha = parsed[4].convert("RGBA").getchannel("A")
    low, high = alpha.getextrema()
    return None if low == high else alpha


def _with_original_dxt3_alpha(prepared: Path, original_alpha: Image.Image, destination: Path) -> Path:
    """Write the prepared image with its alpha enlarged from the original (GitHub #13)."""
    with Image.open(prepared) as image:
        fixed = with_enlarged_alpha(image, original_alpha)
    destination.parent.mkdir(parents=True, exist_ok=True)
    fixed.save(destination, compress_level=1)
    return destination


def _dxt3_alpha_bytes(alpha: np.ndarray) -> np.ndarray:
    """The 8 alpha bytes of every 4x4 DXT3 block, in block order, for alpha already on DXT3 levels."""
    height, width = alpha.shape
    levels = (alpha // STEP).reshape(height // 4, 4, width // 4, 4).swapaxes(1, 2).reshape(-1, 16)
    return (levels[:, 0::2] | (levels[:, 1::2] << 4)).astype(np.uint8)


def repair_saved_alpha(source_bytes: bytes, saved_bytes: bytes) -> tuple[bytes, dict[str, object]]:
    """Give a DAT saved before the transparency fix (GitHub #13) the alpha Build writes now, without its images.

    DXT3 keeps alpha and colour in separate halves of each block, and the new alpha comes from the original
    texture alone, so only the alpha halves are rewritten. The result is what a full rebuild would write.
    Anything unexpected raises, and the caller enhances the DAT the ordinary way."""
    original = DatFile.from_bytes(source_bytes)
    saved = DatFile.from_bytes(saved_bytes)
    if not original.is_block_container or not saved.is_block_container:
        raise DatFormatError("The original or saved DAT is not a clean block container")
    if len(original.blocks) != len(saved.blocks):
        raise DatFormatError("The saved DAT has a different number of blocks from the original")
    before = {texture.block_index: texture for texture in scan_texture_blocks(source_bytes)}
    after = {texture.block_index: texture for texture in scan_texture_blocks(saved_bytes)}
    replaced = {
        old.index
        for old, new in zip(original.blocks, saved.blocks, strict=True)
        if old.raw_bytes != new.raw_bytes
    }
    if not replaced or not replaced <= set(before) or set(before) != set(after):
        raise DatFormatError("The saved DAT differs from the original outside its textures")

    replacements: dict[int, bytes] = {}
    expected: dict[int, np.ndarray] = {}
    for index in sorted(replaced):
        old, new = before[index], after[index]
        if (old.flag, old.texture_format, old.texture_name) != (new.flag, new.texture_format, new.texture_name):
            raise DatFormatError(f"Saved texture {index} no longer matches the original")
        if old.flag != 0xA1 or old.texture_format != "DXT3":
            continue
        original_alpha = _original_alpha(source_bytes, old)
        if original_alpha is None:
            continue
        size = new.width * new.height
        if new.width % 4 or new.height % 4 or new.payload_size != size:
            raise DatFormatError(f"Saved texture {index} is not a single whole DXT3 image")
        alpha = enlarge_dxt3_alpha(original_alpha, (new.width, new.height))
        raw = bytearray(saved.blocks[index].raw_bytes)
        start = new.payload_offset - new.block_offset
        payload = np.frombuffer(raw, np.uint8, size, start).reshape(-1, 16).copy()
        encoded = _dxt3_alpha_bytes(alpha)
        if np.array_equal(payload[:, :8], encoded):
            continue
        payload[:, :8] = encoded
        raw[start : start + size] = payload.tobytes()
        replacements[index] = bytes(raw)
        expected[index] = alpha

    repaired_bytes = saved.rebuild(replacements) if replacements else saved_bytes
    repaired = DatFile.from_bytes(repaired_bytes)
    validation = _validate_rebuilt(original, repaired_bytes, replaced, rebuilt=repaired)
    for index, alpha in expected.items():
        block = repaired.blocks[index]
        parsed = parse_texture(
            repaired_bytes, block.offset + BLOCK_HEADER_SIZE + BLOCK_PADDING, block.offset + block.size
        )
        if parsed is None or parsed[4].convert("RGBA").getchannel("A").tobytes() != alpha.tobytes():
            raise RuntimeError(f"Repaired alpha of texture {index} does not decode to what was written")
    for index in replaced:
        texture = after[index]
        if texture.texture_format in {"DXT1", "DXT3"} and struct.unpack_from(
            "<H", repaired.blocks[index].raw_bytes, 45
        )[0] != 1:
            raise RuntimeError(f"Saved texture {index} has more than one mip level")
    return repaired_bytes, {
        "replaced_texture_count": len(replaced),
        "repaired_texture_count": len(replacements),
        "decoded_texture_count": int(validation["extractor_texture_count"]),
        "sha256": str(validation["sha256"]),
    }


def _approved_source(
    bakeoff_root: Path,
    row: dict[str, object],
    *,
    report_field: str,
    source_folder: str,
) -> Path:
    if report_field not in row or not str(row.get(report_field) or "").strip():
        raise RuntimeError(
            f"Approved source field {report_field} is missing for block "
            f"{row.get('block_index')}. Use the project-wide Enhance action to prepare "
            "current review choices from finished work."
        )
    source = Path(str(row[report_field])).resolve()
    expected_root = (bakeoff_root / source_folder).resolve()
    if not source.is_relative_to(expected_root):
        raise RuntimeError(
            f"Approved source for block {row['block_index']} is outside {expected_root}: {source}"
        )
    if not source.is_file():
        raise FileNotFoundError(f"Approved source does not exist: {source}")
    return source


def _validate_decoded_rgb(
    rebuilt_bytes: bytes,
    textures: dict[int, TextureBlockInfo],
    replacement_rows: list[dict[str, object]],
    prepared: dict[int, dict[int, Path]],
    *,
    rebuilt: DatFile | None = None,
) -> dict[str, object]:
    rebuilt = rebuilt or DatFile.from_bytes(rebuilt_bytes)
    rows: list[dict[str, object]] = []
    for replacement_row in replacement_rows:
        block_index = int(replacement_row["block_index"])
        scale = int(replacement_row["actual_scale"])
        source_path = prepared[scale][block_index]
        block = rebuilt.blocks[block_index]
        texture = textures[block_index]
        has_mips = texture.texture_format in {"DXT1", "DXT3", "INDEX8_DXT3"}
        mip_count = (
            struct.unpack_from("<H", block.raw_bytes, 45)[0]
            if texture.texture_format in {"DXT1", "DXT3"}
            else 1
            if texture.texture_format == "INDEX8_DXT3"
            else None
        )
        if has_mips and mip_count != 1:
            raise RuntimeError(
                f"Decoded replacement block {block_index} declares {mip_count} mip levels"
            )
        parsed = parse_texture(
            rebuilt_bytes, block.offset + 16, block.offset + block.size
        )
        if parsed is None:
            raise RuntimeError(f"Cannot decode rebuilt RGB for block {block_index}")
        _, texture_format, width, height, decoded = parsed
        expected_size = (texture.width * scale, texture.height * scale)
        if (width, height) != expected_size:
            raise RuntimeError(
                f"Block {block_index} decoded at {width}x{height}; expected {expected_size[0]}x{expected_size[1]}"
            )
        if texture_format != texture.texture_format:
            raise RuntimeError(
                f"Block {block_index} decoded as {texture_format}; expected {texture.texture_format}"
            )
        with Image.open(source_path) as source_image:
            source_rgb = source_image.convert("RGB")
        decoded_rgb = decoded.convert("RGB")
        source_mean = ImageStat.Stat(source_rgb).mean
        decoded_mean = ImageStat.Stat(decoded_rgb).mean
        if sum(source_mean) > 3.0 and sum(decoded_mean) < max(1.0, sum(source_mean) * 0.10):
            raise RuntimeError(
                f"Decoded replacement block {block_index} is unexpectedly black: "
                f"source mean={source_mean}, decoded mean={decoded_mean}"
            )
        rows.append(
            {
                "block_index": block_index,
                "mipmap_count": mip_count,
                "decoded_width": width,
                "decoded_height": height,
                "decoded_format": texture_format,
                "source_rgb_mean": [round(value, 4) for value in source_mean],
                "decoded_rgb_mean": [round(value, 4) for value in decoded_mean],
                "not_unexpectedly_black": True,
            }
        )
    return {"textures_checked": len(rows), "all_single_mip": True, "textures": rows}


def _validate_decoded_content(
    rebuilt_bytes: bytes,
    textures: dict[int, TextureBlockInfo],
    replacement_rows: list[dict[str, object]],
    prepared: dict[int, dict[int, Path]],
    *,
    rebuilt: DatFile | None = None,
) -> tuple[dict[str, object], dict[str, object]]:
    """Check alpha and decoded RGB in one pass instead of decoding every texture twice."""

    rebuilt = rebuilt or DatFile.from_bytes(rebuilt_bytes)
    checked_pixels = 0
    rgb_rows: list[dict[str, object]] = []
    for replacement_row in replacement_rows:
        block_index = int(replacement_row["block_index"])
        scale = int(replacement_row["actual_scale"])
        block = rebuilt.blocks[block_index]
        texture = textures[block_index]
        has_mips = texture.texture_format in {"DXT1", "DXT3", "INDEX8_DXT3"}
        mip_count = (
            struct.unpack_from("<H", block.raw_bytes, 45)[0]
            if texture.texture_format in {"DXT1", "DXT3"}
            else 1
            if texture.texture_format == "INDEX8_DXT3"
            else None
        )
        if has_mips and mip_count != 1:
            raise RuntimeError(
                f"Decoded replacement block {block_index} declares {mip_count} mip levels"
            )

        parsed = parse_texture(
            rebuilt_bytes, block.offset + 16, block.offset + block.size
        )
        if parsed is None:
            raise RuntimeError(f"Cannot decode rebuilt texture at block {block_index}")
        _, texture_format, width, height, decoded = parsed
        expected_size = (texture.width * scale, texture.height * scale)
        if (width, height) != expected_size:
            raise RuntimeError(
                f"Block {block_index} decoded at {width}x{height}; expected "
                f"{expected_size[0]}x{expected_size[1]}"
            )
        if texture_format != texture.texture_format:
            raise RuntimeError(
                f"Block {block_index} decoded as {texture_format}; expected {texture.texture_format}"
            )

        with Image.open(prepared[scale][block_index]) as source_image:
            expected_rgba = source_image.convert("RGBA")
        actual_rgba = decoded.convert("RGBA")
        expected_alpha = expected_rgba.getchannel("A")
        if texture_format == "DXT3":
            expected_alpha = expected_alpha.point(
                lambda value: min(255, ((value + 8) // 17) * 17)
            )
        elif texture_format == "DXT1":
            expected_alpha = expected_alpha.point(lambda value: 255 if value >= 128 else 0)
        if actual_rgba.getchannel("A").tobytes() != expected_alpha.tobytes():
            raise RuntimeError(
                "Encoded alpha differs from the deterministic prepared image at block "
                f"{block_index}"
            )
        checked_pixels += actual_rgba.width * actual_rgba.height

        source_mean = ImageStat.Stat(expected_rgba.convert("RGB")).mean
        decoded_mean = ImageStat.Stat(actual_rgba.convert("RGB")).mean
        if sum(source_mean) > 3.0 and sum(decoded_mean) < max(1.0, sum(source_mean) * 0.10):
            raise RuntimeError(
                f"Decoded replacement block {block_index} is unexpectedly black: "
                f"source mean={source_mean}, decoded mean={decoded_mean}"
            )
        rgb_rows.append(
            {
                "block_index": block_index,
                "mipmap_count": mip_count,
                "decoded_width": width,
                "decoded_height": height,
                "decoded_format": texture_format,
                "source_rgb_mean": [round(value, 4) for value in source_mean],
                "decoded_rgb_mean": [round(value, 4) for value in decoded_mean],
                "not_unexpectedly_black": True,
            }
        )

    alpha = {
        "policy": (
            "source alpha resized deterministically, then quantized to the encoded "
            "DXT1/DXT3 or source-palette alpha precision"
        ),
        "recipe": ALPHA_RECIPE,
        "textures_checked": len(replacement_rows),
        "pixels_checked": checked_pixels,
        "exact_match": True,
    }
    rgb = {
        "textures_checked": len(rgb_rows),
        "all_single_mip": True,
        "textures": rgb_rows,
    }
    return alpha, rgb


def build_approved_packs(
    source_dat: Path,
    game_root: Path,
    bakeoff_root: Path,
    output_root: Path,
    texconv: Path,
    *,
    encoder: Encoder = encode_png_to_dds,
    approved_indices: Iterable[int] | None = None,
    keep_original_indices: Iterable[int] | None = None,
    variants: Iterable[str] | None = None,
    prepared_rows: Iterable[dict[str, object]] | None = None,
    texconv_sha256: str | None = None,
    source_sha256: str | None = None,
    post_write_verify: bool = True,
) -> dict[str, object]:
    build_started = time.perf_counter()
    source_bytes = source_dat.read_bytes()
    document = DatFile.from_bytes(source_bytes)
    if not document.is_block_container:
        raise RuntimeError(f"Source is not a clean block container: {document.sniff_failure}")

    if prepared_rows is None:
        bakeoff_report_path = bakeoff_root / "report.json"
        bakeoff_report = json.loads(bakeoff_report_path.read_text(encoding="utf-8"))
        if not bakeoff_report.get("preview_only") or bakeoff_report.get("dat_built"):
            raise RuntimeError("Expected the approved preview-only bake-off report")
        report_rows = list(bakeoff_report["textures"])
    else:
        report_rows = list(prepared_rows)
    rows_by_index = {int(row["block_index"]): row for row in report_rows}
    if len(rows_by_index) != len(report_rows):
        raise RuntimeError("The approved report contains duplicate block indices")

    scanned = scan_texture_blocks(source_bytes)
    textures = {texture.block_index: texture for texture in scanned}
    mechanically_eligible_indices = {
        texture.block_index for texture in scanned if _eligible(texture)
    }
    protected_indices = (
        set() if keep_original_indices is None else {int(value) for value in keep_original_indices}
    )
    unknown_protected = protected_indices - set(textures)
    if unknown_protected:
        raise RuntimeError(
            "Keep-original choices include unknown texture blocks: "
            f"{sorted(unknown_protected)}"
        )
    eligible_indices = mechanically_eligible_indices - protected_indices
    report_indices = set(rows_by_index)
    if report_indices != eligible_indices:
        raise RuntimeError(
            f"Preview blocks {sorted(report_indices)} do not exactly match eligible blocks "
            f"{sorted(eligible_indices)}"
        )
    selected_indices = (
        set(report_indices) if approved_indices is None else {int(value) for value in approved_indices}
    )
    if not selected_indices:
        raise RuntimeError("At least one reviewed texture must be included in the build")
    unknown_indices = selected_indices - report_indices
    if unknown_indices:
        raise RuntimeError(
            f"Reviewed choices include unknown or ineligible blocks: {sorted(unknown_indices)}"
        )

    selected_variants = list(VARIANTS) if variants is None else list(dict.fromkeys(variants))
    if not selected_variants:
        raise RuntimeError("At least one output variant must be selected")
    unknown_variants = set(selected_variants) - set(VARIANTS)
    if unknown_variants:
        raise RuntimeError(f"Unknown build variants: {sorted(unknown_variants)}")

    relative_dat = source_dat.resolve().relative_to(game_root.resolve())
    output_root.mkdir(parents=True, exist_ok=True)
    packs: dict[str, object] = {}
    original_alphas: dict[int, Image.Image | None] = {}
    setup_finished = time.perf_counter()
    for variant_name in selected_variants:
        variant_started = time.perf_counter()
        definition = VARIANTS[variant_name]
        scale = requested_scale(variant_name)
        replacements: dict[int, bytes] = {}
        prepared: dict[int, dict[int, Path]] = {2: {}, 3: {}, 4: {}}
        texture_rows: list[dict[str, object]] = []
        prepared_sources: dict[int, tuple[int, str, str | None, Path]] = {}
        for block_index in sorted(selected_indices):
            texture = textures[block_index]
            fitting_scales = [value for value in range(scale, 0, -1) if _replacement_fits(texture, value)]
            if not fitting_scales:
                raise DatFormatError(
                    f"No replacement scale fits the FFXI DAT ceiling for block {block_index}"
                )
            actual_scale = fitting_scales[0]
            fallback_reason = (
                None
                if actual_scale == scale
                else f"{scale}x block exceeds the FFXI DAT ceiling; used {actual_scale}x"
            )
            output_label = f"{actual_scale}x" if actual_scale == scale else f"fallback-{actual_scale}x"
            definition_to_use = _variant_definition_for_scale(variant_name, actual_scale)
            if prepared_rows is None:
                approved_source = _approved_source(
                    bakeoff_root,
                    rows_by_index[block_index],
                    report_field=str(definition_to_use["report_field"]),
                    source_folder=str(definition_to_use["source_folder"]),
                )
                approved_scale = int(definition_to_use["scale"])
            else:
                prepared_row = rows_by_index[block_index]
                if prepared_row.get("selected_variant") != variant_name:
                    raise RuntimeError(
                        f"Prepared output for block {block_index} belongs to another variant"
                    )
                if int(prepared_row.get("selected_actual_scale", -1)) != actual_scale:
                    raise RuntimeError(
                        f"Prepared output scale changed for block {block_index}"
                    )
                approved_scale = int(prepared_row.get("selected_materialized_scale", -1))
                if approved_scale != max(2, actual_scale):
                    raise RuntimeError(
                        f"Prepared materialized scale is invalid for block {block_index}"
                    )
                approved_source = Path(str(prepared_row.get("selected_output", ""))).resolve()
                if not approved_source.is_file():
                    raise FileNotFoundError(
                        f"Prepared output for block {block_index} is missing: {approved_source}"
                    )
                expected_hash = str(prepared_row.get("selected_output_sha256", "")).lower()
                if len(expected_hash) != 64 or _sha256(approved_source.read_bytes()) != expected_hash:
                    raise RuntimeError(
                        f"Prepared output identity changed for block {block_index}"
                    )
            approved_size = (texture.width * approved_scale, texture.height * approved_scale)
            target_size = (texture.width * actual_scale, texture.height * actual_scale)
            with Image.open(approved_source) as source_image:
                if source_image.size != approved_size:
                    raise RuntimeError(
                        f"Approved block {block_index} is {source_image.size}; expected {approved_size}"
                    )
                if approved_scale == actual_scale:
                    source = approved_source
                else:
                    resized = _resize_rgba_preserving_hidden_rgb(source_image, target_size)
                    source = (
                        output_root
                        / "prepared-fallback"
                        / variant_name
                        / output_label
                        / f"{block_index:04d}.png"
                    )
                    source.parent.mkdir(parents=True, exist_ok=True)
                    resized.save(source)
            if texture.flag == 0xA1 and texture.texture_format == "DXT3":
                if block_index not in original_alphas:
                    original_alphas[block_index] = _original_alpha(source_bytes, texture)
                original_alpha = original_alphas[block_index]
                if original_alpha is not None:
                    source = _with_original_dxt3_alpha(
                        source,
                        original_alpha,
                        output_root / "prepared-alpha" / variant_name / output_label / f"{block_index:04d}.png",
                    )
            prepared_sources[block_index] = (actual_scale, output_label, fallback_reason, source)

        batch_encoded: dict[Path, tuple[Path, DdsImage]] = {}
        if encoder is encode_png_to_dds:
            dxt_groups: dict[tuple[str, str], list[Path]] = {}
            for block_index, (_, output_label, _, source) in prepared_sources.items():
                texture = textures[block_index]
                if texture.flag == 0xA1 and texture.texture_format in {"DXT1", "DXT3"}:
                    dxt_groups.setdefault((texture.texture_format, output_label), []).append(source)
            for (texture_format, output_label), sources in dxt_groups.items():
                batch_encoded.update(
                    encode_pngs_to_dds(
                        texconv,
                        sources,
                        output_root / "encoded" / variant_name / output_label,
                        texture_format,
                        mipmaps=1,
                    )
                )

        for block_index in sorted(selected_indices):
            texture = textures[block_index]
            actual_scale, output_label, fallback_reason, source = prepared_sources[block_index]
            target_size = (texture.width * actual_scale, texture.height * actual_scale)
            original_block = document.blocks[block_index]
            if texture.flag == 0xA1 and texture.texture_format in {"DXT1", "DXT3"}:
                if encoder is encode_png_to_dds:
                    encoded_path, encoded_dds = batch_encoded[source.resolve()]
                else:
                    encoded_path, encoded_dds = encoder(
                        texconv,
                        source,
                        output_root / "encoded" / variant_name / output_label,
                        texture.texture_format,
                        mipmaps=1,
                    )
                if encoded_dds.mipmap_count != 1:
                    raise RuntimeError(
                        f"Encoder returned {encoded_dds.mipmap_count} mips for block {block_index}; expected 1"
                    )
                replacement = build_dxt_replacement(original_block, texture, encoded_dds)
                source_png = source
                payload_bytes = len(encoded_dds.payload)
            else:
                with Image.open(source) as source_image:
                    candidate = source_image.convert("RGBA")
                original_block = document.blocks[block_index]
                if texture.flag == 0xB1 and texture.texture_format == "INDEX8":
                    indexed = parse_b1_index8(original_block, texture)
                    quantized = quantize_rgba_to_source_palette(
                        candidate, indexed.palette_bgra, mode="balanced"
                    )
                    quantized_path = (
                        output_root / "encoded" / variant_name / output_label / f"{block_index:04d}-indexed.png"
                    )
                    quantized_path.parent.mkdir(parents=True, exist_ok=True)
                    quantized.image.save(quantized_path)
                    replacement = build_b1_index8_palette_preserving_replacement(
                        original_block,
                        texture,
                        width=target_size[0],
                        height=target_size[1],
                        indices=quantized.indices,
                    )
                    source_png = quantized_path
                    encoded_path = quantized_path
                    payload_bytes = len(quantized.indices)
                elif texture.flag == 0x81 and texture.texture_format == "INDEX8_DXT3":
                    indexed = parse_index8_dxt3(original_block, texture)
                    quantized = quantize_rgba_to_source_palette(
                        candidate, indexed.palette_bgra, mode="balanced"
                    )
                    quantized_path = (
                        output_root / "encoded" / variant_name / output_label / f"{block_index:04d}-indexed.png"
                    )
                    quantized_path.parent.mkdir(parents=True, exist_ok=True)
                    quantized.image.save(quantized_path)
                    # Production preparation uses the indexed orientation; paired DXT3
                    # is stored vertically opposite to that representation.
                    dxt3_source = quantized_path.with_name(f"{block_index:04d}-dxt3-source.png")
                    candidate.transpose(Image.Transpose.FLIP_TOP_BOTTOM).save(dxt3_source)
                    dds_path, dds = encoder(
                        texconv,
                        dxt3_source,
                        output_root / "encoded" / variant_name / output_label / "paired-dxt3",
                        "DXT3",
                        mipmaps=1,
                    )
                    replacement = build_index8_dxt3_palette_preserving_replacement(
                        original_block,
                        texture,
                        width=target_size[0],
                        height=target_size[1],
                        indices=quantized.indices,
                        dxt3=dds,
                    )
                    source_png = quantized_path
                    encoded_path = dds_path
                    payload_bytes = len(quantized.indices) + len(dds.payload)
                else:
                    raise DatFormatError(
                        f"No enhancement encoder is implemented for {texture.texture_format}"
                    )
            if actual_scale not in prepared:
                prepared[actual_scale] = {}
            replacements[block_index] = replacement
            prepared[actual_scale][block_index] = source_png
            texture_rows.append(
                {
                    "block_index": block_index,
                    "texture_name": texture.texture_name,
                    "format": texture.texture_format,
                    "requested_scale": scale,
                    "actual_scale": actual_scale,
                    "fallback_reason": fallback_reason,
                    "width": texture.width * actual_scale,
                    "height": texture.height * actual_scale,
                    "mipmap_count": 1 if texture.texture_format in {"DXT1", "DXT3", "INDEX8_DXT3"} else None,
                    "source_png": str(source_png),
                    "dds_path": str(encoded_path.resolve()),
                    "dds_payload_bytes": payload_bytes,
                    "dat_block_bytes": len(replacement),
                }
            )

        encoding_finished = time.perf_counter()
        rebuilt_bytes = document.rebuild(replacements)
        rebuilt_document = DatFile.from_bytes(rebuilt_bytes)
        validation = _validate_rebuilt(
            document,
            rebuilt_bytes,
            selected_indices,
            rebuilt=rebuilt_document,
        )
        structure_finished = time.perf_counter()
        validation["alpha_integrity"], validation["decoded_rgb"] = _validate_decoded_content(
            rebuilt_bytes,
            textures,
            texture_rows,
            prepared,
            rebuilt=rebuilt_document,
        )
        content_finished = time.perf_counter()
        pack_name = str(definition["pack_name"])
        output_dat = output_root / "xipivot" / pack_name / relative_dat
        output_dat.parent.mkdir(parents=True, exist_ok=True)
        output_dat.write_bytes(rebuilt_bytes)
        output_sha256 = str(validation["sha256"])
        if post_write_verify:
            written_hash = _sha256_file(output_dat)
            if written_hash != output_sha256:
                raise RuntimeError(
                    f"Post-write hash verification failed for {variant_name}"
                )
        write_finished = time.perf_counter()
        packs[variant_name] = {
            "pack_name": pack_name,
            "output_dat": str(output_dat.resolve()),
            "output_bytes": len(rebuilt_bytes),
            "output_sha256": output_sha256,
            "replaced_texture_count": len(replacements),
            "fallback_texture_count": sum(
                1 for row in texture_rows if int(row["actual_scale"]) < scale
            ),
            "decoded_texture_count": int(validation["extractor_texture_count"]),
            "post_write_verification": "sha256" if post_write_verify else "in-memory-sha256",
            "verification_dir": None,
            "encoder": dict(ENCODER_PROFILE),
            "alpha_recipe": ALPHA_RECIPE,
            "textures": texture_rows,
            "validation": validation,
            "timings_seconds": {
                "encode_replacements": round(encoding_finished - variant_started, 4),
                "rebuild_and_structure_check": round(structure_finished - encoding_finished, 4),
                "decoded_content_check": round(content_finished - structure_finished, 4),
                "write_and_hash": round(write_finished - content_finished, 4),
                "variant_total": round(write_finished - variant_started, 4),
            },
        }

    report = {
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "milestone": "approved palette/color one-zone in-game test",
        "source_dat": str(source_dat.resolve()),
        "source_relative_path": str(relative_dat),
        "source_bytes": len(source_bytes),
        "source_sha256": source_sha256 or _sha256(source_bytes),
        "bakeoff_report": (
            str(bakeoff_report_path.resolve()) if prepared_rows is None else None
        ),
        "texconv": str(texconv.resolve()),
        "texconv_sha256": texconv_sha256 or (_sha256(texconv.read_bytes()) if texconv.is_file() else None),
        "encoder": dict(ENCODER_PROFILE),
        "approved_texture_count": len(selected_indices),
        "approved_block_indices": sorted(selected_indices),
        "packs": packs,
        "timings_seconds": {
            "setup": round(setup_finished - build_started, 4),
            "total": round(time.perf_counter() - build_started, 4),
        },
        "installation_performed": False,
        "in_game_validation": "pending",
    }
    (output_root / "approved-pack-report.json").write_text(
        json.dumps(report, indent=2), encoding="utf-8"
    )
    return report


def main() -> None:
    project_root = Path(__file__).resolve().parents[2]
    parser = argparse.ArgumentParser(
        description="Build approved palette-locked and color-pop 2x/3x/4x XIPivot packs"
    )
    parser.add_argument("source_dat", type=Path)
    parser.add_argument("game_root", type=Path)
    parser.add_argument(
        "--bakeoff-root",
        type=Path,
        default=project_root / "work" / "palette-lock-bakeoff",
    )
    parser.add_argument(
        "--output-root",
        type=Path,
        default=project_root / "work" / "approved-palette-packs",
    )
    parser.add_argument(
        "--texconv", type=Path, default=project_root / "tools" / "texconv.exe"
    )
    args = parser.parse_args()
    report = build_approved_packs(
        args.source_dat,
        args.game_root,
        args.bakeoff_root,
        args.output_root,
        args.texconv,
    )
    print(
        json.dumps(
            {
                "report": str((args.output_root / "approved-pack-report.json").resolve()),
                "packs": {
                    name: pack["output_dat"] for name, pack in report["packs"].items()
                },
            },
            indent=2,
        )
    )


if __name__ == "__main__":
    main()
