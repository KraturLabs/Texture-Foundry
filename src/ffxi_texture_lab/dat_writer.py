from __future__ import annotations

import argparse
import hashlib
import json
import struct
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Mapping, Sequence

BLOCK_HEADER_SIZE = 8
BLOCK_ALIGNMENT = 16
BLOCK_SIZE_UNITS_MASK = 0x7FFFF
IMAGE_BLOCK_TYPE = 0x20
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


class DatFormatError(ValueError):
    """Raised when bytes cannot safely be treated as an FFXI block container."""


@dataclass(frozen=True)
class DatBlock:
    index: int
    offset: int
    block_type: int
    raw_name: bytes
    raw_bytes: bytes

    @property
    def size(self) -> int:
        return len(self.raw_bytes)

    @property
    def name(self) -> str:
        return self.raw_name.decode("ascii", errors="replace").rstrip("\0")


@dataclass(frozen=True)
class DatFile:
    """A DAT split into raw, independently copyable regions.

    Recognized block containers expose their blocks for future targeted replacement.
    Other DAT layouts remain an opaque raw region and can only be copied unchanged.
    """

    blocks: tuple[DatBlock, ...]
    trailing_bytes: bytes
    opaque_bytes: bytes | None = None
    standalone_image_bytes: bytes | None = None
    sniff_failure: str | None = None

    @property
    def is_block_container(self) -> bool:
        return self.opaque_bytes is None and self.standalone_image_bytes is None

    @property
    def is_standalone_image(self) -> bool:
        return self.standalone_image_bytes is not None

    @property
    def layout(self) -> str:
        if self.is_block_container:
            return "block-container"
        if self.is_standalone_image:
            return "standalone-png"
        return "opaque"

    @classmethod
    def from_bytes(cls, data: bytes) -> DatFile:
        if data.startswith(PNG_SIGNATURE):
            try:
                _validate_png(data)
            except DatFormatError as error:
                return cls((), b"", opaque_bytes=data, sniff_failure=str(error))
            return cls((), b"", standalone_image_bytes=data)
        try:
            blocks, trailing_bytes = _parse_blocks(data)
        except DatFormatError as error:
            return cls((), b"", opaque_bytes=data, sniff_failure=str(error))
        if trailing_bytes:
            return cls(
                (),
                b"",
                opaque_bytes=data,
                sniff_failure=(
                    f"Block walk left {len(trailing_bytes)} trailing bytes; treating the "
                    "layout as opaque rather than permitting unsafe replacement"
                ),
            )
        return cls(tuple(blocks), trailing_bytes)

    def rebuild(self, replacements: Mapping[int, bytes] | None = None) -> bytes:
        replacements = replacements or {}
        if self.is_standalone_image:
            unknown = set(replacements) - {0}
            if unknown:
                joined = ", ".join(str(index) for index in sorted(unknown))
                raise IndexError(f"Standalone image replacement index must be 0, not: {joined}")
            replacement = replacements.get(0)
            if replacement is None:
                return self.standalone_image_bytes or b""
            _validate_png(replacement)
            return replacement
        if not self.is_block_container:
            if replacements:
                raise DatFormatError("Opaque DAT layouts cannot accept block replacements")
            return self.opaque_bytes or b""

        valid_indices = {block.index for block in self.blocks}
        unknown = set(replacements) - valid_indices
        if unknown:
            joined = ", ".join(str(index) for index in sorted(unknown))
            raise IndexError(f"Replacement block index does not exist: {joined}")

        rebuilt = bytearray()
        for block in self.blocks:
            replacement = replacements.get(block.index)
            if replacement is None:
                rebuilt.extend(block.raw_bytes)
                continue
            _validate_replacement(replacement, block.index)
            rebuilt.extend(replacement)
        rebuilt.extend(self.trailing_bytes)
        return bytes(rebuilt)


@dataclass(frozen=True)
class RoundTripResult:
    path: str
    passed: bool | None
    byte_count: int
    layout: str
    block_count: int
    trailing_byte_count: int
    byte_identity_passed: bool | None
    structural_coverage_passed: bool | None
    writer_image_block_count: int | None
    extractor_texture_count: int | None
    writer_image_block_offsets: tuple[int, ...] | None
    extractor_texture_offsets: tuple[int, ...] | None
    gate_0b_passed: bool | None
    original_sha256: str
    rebuilt_sha256: str
    error: str | None = None


def _validate_png(data: bytes) -> None:
    """Validate enough PNG structure to safely recognize a whole-file image DAT."""

    if not data.startswith(PNG_SIGNATURE):
        raise DatFormatError("Standalone image replacement is not a PNG")
    offset = len(PNG_SIGNATURE)
    saw_ihdr = False
    saw_iend = False
    while offset + 12 <= len(data):
        length = struct.unpack_from(">I", data, offset)[0]
        chunk_type = data[offset + 4 : offset + 8]
        chunk_end = offset + 12 + length
        if chunk_end > len(data):
            raise DatFormatError("PNG chunk extends past the end of the DAT")
        if not saw_ihdr:
            if chunk_type != b"IHDR" or length != 13:
                raise DatFormatError("PNG DAT does not begin with a valid IHDR chunk")
            saw_ihdr = True
        if chunk_type == b"IEND":
            if length != 0 or chunk_end != len(data):
                raise DatFormatError("PNG DAT has an invalid terminal IEND chunk")
            saw_iend = True
            break
        offset = chunk_end
    if not saw_ihdr or not saw_iend:
        raise DatFormatError("PNG DAT is missing required IHDR or IEND structure")


def _parse_blocks(data: bytes) -> tuple[list[DatBlock], bytes]:
    blocks: list[DatBlock] = []
    offset = 0
    while offset < len(data):
        remaining = len(data) - offset
        if remaining < BLOCK_HEADER_SIZE:
            if blocks:
                return blocks, data[offset:]
            raise DatFormatError("File is too short to contain a block header")

        packed = struct.unpack_from("<I", data, offset + 4)[0]
        size_units = (packed >> 7) & BLOCK_SIZE_UNITS_MASK
        if size_units == 0:
            if blocks:
                return blocks, data[offset:]
            raise DatFormatError("First region does not declare a block size")

        block_size = size_units * BLOCK_ALIGNMENT
        block_end = offset + block_size
        if block_end > len(data):
            raise DatFormatError(
                f"Block {len(blocks)} at byte {offset} declares {block_size} bytes "
                f"with only {remaining} remaining"
            )

        raw_bytes = data[offset:block_end]
        blocks.append(
            DatBlock(
                index=len(blocks),
                offset=offset,
                block_type=packed & 0x7F,
                raw_name=raw_bytes[:4],
                raw_bytes=raw_bytes,
            )
        )
        offset = block_end

    if not blocks:
        raise DatFormatError("File is empty")
    return blocks, b""


def _validate_replacement(raw_bytes: bytes, block_index: int) -> None:
    if len(raw_bytes) < BLOCK_ALIGNMENT or len(raw_bytes) % BLOCK_ALIGNMENT:
        raise DatFormatError(
            f"Replacement block {block_index} must be at least 16 bytes and 16-byte aligned"
        )
    packed = struct.unpack_from("<I", raw_bytes, 4)[0]
    declared_size = ((packed >> 7) & BLOCK_SIZE_UNITS_MASK) * BLOCK_ALIGNMENT
    if declared_size != len(raw_bytes):
        raise DatFormatError(
            f"Replacement block {block_index} declares {declared_size} bytes but contains "
            f"{len(raw_bytes)}"
        )


def _independent_texture_cross_check(
    original: bytes,
    document: DatFile,
    *,
    extractor_textures: list | None = None,
) -> tuple[tuple[int, ...], tuple[int, ...], bool]:
    """Compare writer image blocks with extractor textures without sharing a walker."""

    from .extract_dat import scan_texture_blocks

    writer_offsets = tuple(
        block.offset for block in document.blocks if block.block_type == IMAGE_BLOCK_TYPE
    )
    textures = extractor_textures if extractor_textures is not None else scan_texture_blocks(original)
    extractor_offsets = tuple(texture.block_offset for texture in textures)
    return writer_offsets, extractor_offsets, writer_offsets == extractor_offsets


def round_trip_bytes(
    original: bytes,
    display_path: str,
    *,
    document: "DatFile | None" = None,
    extractor_textures: list | None = None,
) -> RoundTripResult:
    """Run the round-trip contract against an immutable source snapshot.

    Whole-project Scan already needs the source bytes for layout and routing. Reusing
    that snapshot avoids another complete disk read while preserving the independent
    writer/extractor walkers and byte-identity checks.
    """
    try:
        document = document if document is not None else DatFile.from_bytes(original)
        rebuilt = document.rebuild()
        original_hash = hashlib.sha256(original).hexdigest()
        rebuilt_hash = hashlib.sha256(rebuilt).hexdigest()
        byte_identity = original == rebuilt
        if document.is_block_container:
            writer_offsets, extractor_offsets, gate_0b_passed = (
                _independent_texture_cross_check(
                    original, document, extractor_textures=extractor_textures,
                )
            )
            structural_coverage = len(document.trailing_bytes) == 0
            passed: bool | None = byte_identity and structural_coverage and gate_0b_passed
        else:
            writer_offsets = extractor_offsets = None
            gate_0b_passed = None
            structural_coverage = None
            passed = None
        return RoundTripResult(
            path=display_path,
            passed=passed,
            byte_count=len(original),
            layout=document.layout,
            block_count=len(document.blocks),
            trailing_byte_count=len(document.trailing_bytes),
            byte_identity_passed=byte_identity,
            structural_coverage_passed=structural_coverage,
            writer_image_block_count=len(writer_offsets) if writer_offsets is not None else None,
            extractor_texture_count=len(extractor_offsets) if extractor_offsets is not None else None,
            writer_image_block_offsets=writer_offsets,
            extractor_texture_offsets=extractor_offsets,
            gate_0b_passed=gate_0b_passed,
            original_sha256=original_hash,
            rebuilt_sha256=rebuilt_hash,
            error=document.sniff_failure,
        )
    except (OSError, ValueError) as error:
        return RoundTripResult(
            path=display_path,
            passed=False,
            byte_count=0,
            layout="error",
            block_count=0,
            trailing_byte_count=0,
            byte_identity_passed=None,
            structural_coverage_passed=None,
            writer_image_block_count=None,
            extractor_texture_count=None,
            writer_image_block_offsets=None,
            extractor_texture_offsets=None,
            gate_0b_passed=None,
            original_sha256="",
            rebuilt_sha256="",
            error=str(error),
        )


def round_trip(dat_path: Path, display_path: str | None = None) -> RoundTripResult:
    shown = display_path or str(dat_path.resolve())
    try:
        original = dat_path.read_bytes()
    except OSError as error:
        return RoundTripResult(
            path=shown,
            passed=False,
            byte_count=0,
            layout="error",
            block_count=0,
            trailing_byte_count=0,
            byte_identity_passed=None,
            structural_coverage_passed=None,
            writer_image_block_count=None,
            extractor_texture_count=None,
            writer_image_block_offsets=None,
            extractor_texture_offsets=None,
            gate_0b_passed=None,
            original_sha256="",
            rebuilt_sha256="",
            error=str(error),
        )
    return round_trip_bytes(original, shown)


def rebuild_file(source: Path, output: Path) -> RoundTripResult:
    if source.resolve() == output.resolve():
        raise ValueError("Refusing to overwrite the source DAT")
    original = source.read_bytes()
    document = DatFile.from_bytes(original)
    rebuilt = document.rebuild()
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(rebuilt)
    original_hash = hashlib.sha256(original).hexdigest()
    rebuilt_hash = hashlib.sha256(rebuilt).hexdigest()
    byte_identity = original == rebuilt
    if document.is_block_container:
        writer_offsets, extractor_offsets, gate_0b_passed = _independent_texture_cross_check(
            original, document
        )
        structural_coverage = len(document.trailing_bytes) == 0
        passed: bool | None = byte_identity and structural_coverage and gate_0b_passed
    else:
        writer_offsets = extractor_offsets = None
        gate_0b_passed = None
        structural_coverage = None
        passed = None
    return RoundTripResult(
        path=f"{source.resolve()} -> {output.resolve()}",
        passed=passed,
        byte_count=len(original),
        layout=document.layout,
        block_count=len(document.blocks),
        trailing_byte_count=len(document.trailing_bytes),
        byte_identity_passed=byte_identity,
        structural_coverage_passed=structural_coverage,
        writer_image_block_count=len(writer_offsets) if writer_offsets is not None else None,
        extractor_texture_count=len(extractor_offsets) if extractor_offsets is not None else None,
        writer_image_block_offsets=writer_offsets,
        extractor_texture_offsets=extractor_offsets,
        gate_0b_passed=gate_0b_passed,
        original_sha256=original_hash,
        rebuilt_sha256=rebuilt_hash,
        error=document.sniff_failure,
    )


def discover_dats(game_root: Path) -> list[Path]:
    return sorted(
        (
            path
            for path in game_root.rglob("*")
            if path.is_file() and path.suffix.lower() == ".dat"
        ),
        key=lambda path: str(path.relative_to(game_root)).casefold(),
    )


def select_broad_sample(
    paths: Sequence[Path], game_root: Path, count: int, required: Sequence[Path] = ()
) -> list[Path]:
    if count <= 0:
        raise ValueError("Sample count must be positive")
    if count >= len(paths):
        return list(paths)

    chosen: dict[str, Path] = {}

    def add(path: Path) -> None:
        chosen[str(path.resolve()).casefold()] = path

    for path in required:
        add(path)

    groups: dict[str, list[Path]] = {}
    for path in paths:
        relative = path.relative_to(game_root)
        group = relative.parts[0] if len(relative.parts) > 1 else "<root>"
        groups.setdefault(group.casefold(), []).append(path)
    for group in groups.values():
        for index in {0, len(group) // 2, len(group) - 1}:
            add(group[index])

    by_size = sorted(paths, key=lambda path: (path.stat().st_size, str(path).casefold()))
    for quantile in range(11):
        add(by_size[round(quantile * (len(by_size) - 1) / 10)])

    remaining_slots = count - len(chosen)
    if remaining_slots > 0:
        for index in _even_indices(len(paths), remaining_slots):
            add(paths[index])

    if len(chosen) < count:
        for path in paths:
            add(path)
            if len(chosen) == count:
                break

    return sorted(chosen.values(), key=lambda path: str(path.relative_to(game_root)).casefold())[:count]


def _even_indices(length: int, count: int) -> list[int]:
    if count == 1:
        return [length // 2]
    return sorted({round(index * (length - 1) / (count - 1)) for index in range(count)})


def run_sample(
    game_root: Path, count: int, required: Sequence[Path] = ()
) -> dict[str, object]:
    paths = discover_dats(game_root)
    sample = select_broad_sample(paths, game_root, count, required)
    results = [
        round_trip(path, display_path=str(path.relative_to(game_root))) for path in sample
    ]
    parsed = [result for result in results if result.layout == "block-container"]
    opaque = [result for result in results if result.layout == "opaque"]
    standalone_images = [result for result in results if result.layout == "standalone-png"]
    errors = [result for result in results if result.layout == "error"]
    parsed_passed = sum(result.passed is True for result in parsed)
    parsed_failures = [asdict(result) for result in parsed if result.passed is not True]
    texture_bearing = [
        result
        for result in parsed
        if (result.writer_image_block_count or 0) > 0
        or (result.extractor_texture_count or 0) > 0
    ]
    gate_0b_failures = [
        asdict(result) for result in texture_bearing if result.gate_0b_passed is not True
    ]
    layouts: dict[str, int] = {}
    for result in results:
        layouts[result.layout] = layouts.get(result.layout, 0) + 1
    covered_volumes = sorted(
        {
            (Path(result.path).parts[0] if len(Path(result.path).parts) > 1 else "<root>")
            for result in results
        },
        key=str.casefold,
    )
    return {
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "game_root": str(game_root.resolve()),
        "total_dat_files_discovered": len(paths),
        "sample_strategy": (
            "deterministic path-wide systematic sample, plus first/middle/last per "
            "top-level volume and file-size deciles"
        ),
        "sample_size": len(results),
        "parsed_files": len(parsed),
        "parsed_passed": parsed_passed,
        "parsed_failed": len(parsed) - parsed_passed,
        "parsed_pass_rate_percent": (
            round(100.0 * parsed_passed / len(parsed), 6) if parsed else 0.0
        ),
        "opaque_files": len(opaque),
        "standalone_png_files": len(standalone_images),
        "error_files": len(errors),
        "layout_counts": layouts,
        "covered_volumes": covered_volumes,
        "total_bytes_tested": sum(result.byte_count for result in results),
        "total_blocks_rebuilt": sum(result.block_count for result in results),
        "files_with_trailing_bytes": [
            asdict(result) for result in parsed if result.trailing_byte_count > 0
        ],
        "gate_0b": {
            "texture_bearing_files": len(texture_bearing),
            "matched": sum(result.gate_0b_passed is True for result in texture_bearing),
            "failed": len(gate_0b_failures),
            "writer_image_blocks": sum(
                result.writer_image_block_count or 0 for result in texture_bearing
            ),
            "extractor_textures": sum(
                result.extractor_texture_count or 0 for result in texture_bearing
            ),
            "failures": gate_0b_failures,
        },
        "parsed_failures": parsed_failures,
        "opaque_details": [asdict(result) for result in opaque],
        "standalone_png_details": [asdict(result) for result in standalone_images],
        "errors": [asdict(result) for result in errors],
    }


def _print_json(value: object) -> None:
    print(json.dumps(value, indent=2))


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Rebuild FFXI DATs while copying untouched blocks as raw bytes."
    )
    subparsers = parser.add_subparsers(dest="command", required=True)

    rebuild_parser = subparsers.add_parser("rebuild", help="Rebuild one DAT to a new path")
    rebuild_parser.add_argument("source", type=Path)
    rebuild_parser.add_argument("output", type=Path)

    gate_parser = subparsers.add_parser("gate", help="Run gate zero on one DAT")
    gate_parser.add_argument("source", type=Path)

    sample_parser = subparsers.add_parser("sample", help="Run gate zero on a broad game sample")
    sample_parser.add_argument("game_root", type=Path)
    sample_parser.add_argument("--count", type=int, default=4096)
    sample_parser.add_argument("--include", type=Path, action="append", default=[])
    sample_parser.add_argument("--report", type=Path)

    args = parser.parse_args()
    if args.command == "rebuild":
        result = rebuild_file(args.source, args.output)
        _print_json(asdict(result))
        raise SystemExit(0 if result.passed else 1)
    if args.command == "gate":
        result = round_trip(args.source)
        _print_json(asdict(result))
        raise SystemExit(0 if result.passed else 1)

    report = run_sample(args.game_root, args.count, args.include)
    if args.report:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2), encoding="utf-8")
    _print_json(report)
    raise SystemExit(
        0
        if report["parsed_failed"] == 0
        and report["error_files"] == 0
        and report["gate_0b"]["failed"] == 0
        else 1
    )


if __name__ == "__main__":
    main()
