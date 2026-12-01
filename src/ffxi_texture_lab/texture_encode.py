from __future__ import annotations

import os
import shutil
import struct
import subprocess
import tempfile
from dataclasses import dataclass
from pathlib import Path

from .dat_writer import BLOCK_ALIGNMENT, BLOCK_SIZE_UNITS_MASK, DatBlock, DatFormatError
from .extract_dat import (
    B1_PIXEL_PAYLOAD_OFFSET,
    FLAG05_AUXILIARY_SIZE,
    INDEXED_PIXEL_PAYLOAD_OFFSET,
    TextureBlockInfo,
)

DDS_PAYLOAD_OFFSET = 128
MAX_DAT_BLOCK_SIZE = BLOCK_SIZE_UNITS_MASK * BLOCK_ALIGNMENT
IMAGE_BLOCK_HEADER_SIZE = 85
MIP_LEVEL_COUNT_OFFSET = 45
DXT_ROW_PITCH_OFFSET = 81

_BLOCK_SIZE_FIELD_OFFSET = 4
_BLOCK_SIZE_FIELD_BYTES = 4
_BLOCK_SIZE_BITS = BLOCK_SIZE_UNITS_MASK << 7
_ALLOWED_HEADER_BYTE_OFFSETS = frozenset(
    range(37, 45)  # width and height
) | frozenset(
    range(77, 81)  # payload size
) | {
    DXT_ROW_PITCH_OFFSET, DXT_ROW_PITCH_OFFSET + 1
}
_ALLOWED_HEADER_FIELDS = (
    "block size, width, height, payload size, and DXT block-row pitch"
)


@dataclass(frozen=True)
class DdsImage:
    width: int
    height: int
    mipmap_count: int
    texture_format: str
    payload: bytes


@dataclass(frozen=True)
class B1Indexed8Image:
    """Lossless B1/INDEX8 representation.

    Palette bytes stay in their source BGRA order and the index plane remains
    untouched.  The alignment bytes are retained separately so a parse/serialize
    no-op can be proven byte-for-byte.
    """

    width: int
    height: int
    palette_entry_bits: int
    leading_value: int
    palette_bgra: bytes
    indices: bytes
    trailing_bytes: bytes


@dataclass(frozen=True)
class Indexed8Dxt3Image:
    """Lossless 0x81 palette-plus-DXT3 representation."""

    width: int
    height: int
    palette_bgra: bytes
    indices: bytes
    dxt_marker: bytes
    dxt_unknown: int
    dxt_payload: bytes
    trailing_bytes: bytes


@dataclass(frozen=True)
class IndexedPaletteImage:
    """Lossless same-size palette/index representation for one proven layout."""

    width: int
    height: int
    index_bits: int
    palette_entry_bits: int
    leading_value: int | None
    palette_bytes: bytes
    indices: bytes
    trailing_bytes: bytes


@dataclass(frozen=True)
class B1Bgr32Image:
    """Lossless same-size B1 direct BGRA representation."""

    width: int
    height: int
    leading_value: int
    pixels_bgra: bytes
    trailing_bytes: bytes


@dataclass(frozen=True)
class Bgr32Dxt3Image:
    """Lossless 0x81 direct-BGRA plus DXT3 representation."""

    width: int
    height: int
    pixels_bgra: bytes
    dxt_marker: bytes
    dxt_unknown: int
    dxt_payload: bytes
    trailing_bytes: bytes


@dataclass(frozen=True)
class AuxIndex8Image:
    """Lossless 0x05 primary indexed image plus opaque auxiliary bytes."""

    width: int
    height: int
    palette_bgra: bytes
    indices: bytes
    auxiliary_bytes: bytes
    trailing_bytes: bytes


def parse_b1_index8(original: DatBlock, texture: TextureBlockInfo) -> B1Indexed8Image:
    """Parse the exact B1/INDEX8 layout without converting its palette."""

    if texture.flag != 0xB1 or texture.texture_format != "INDEX8":
        raise DatFormatError("Only B1 INDEX8 blocks can use the indexed no-op codec")
    if texture.block_index != original.index:
        raise DatFormatError(
            f"Texture block index {texture.block_index} does not match DAT block {original.index}"
        )

    start = 16
    payload_start = start + B1_PIXEL_PAYLOAD_OFFSET
    expected_payload_size = 1024 + texture.width * texture.height
    if texture.payload_offset - texture.block_offset != payload_start:
        raise DatFormatError(
            "B1 INDEX8 extractor offset does not match the proven 57-byte-header plus "
            "4-byte-leading-field layout"
        )
    if texture.payload_size != expected_payload_size:
        raise DatFormatError(
            f"B1 INDEX8 payload is {texture.payload_size} bytes; expected {expected_payload_size}"
        )
    if payload_start + expected_payload_size > len(original.raw_bytes):
        raise DatFormatError("B1 INDEX8 payload extends past its DAT block")

    index_bits = struct.unpack_from("<H", original.raw_bytes, start + 31)[0]
    palette_entry_bits = struct.unpack_from("<I", original.raw_bytes, start + 53)[0]
    leading_value = struct.unpack_from("<I", original.raw_bytes, start + 57)[0]
    if index_bits != 8 or palette_entry_bits != 32:
        raise DatFormatError(
            "B1 INDEX8 no-op support requires 8-bit indices and 32-bit BGRA palette entries"
        )

    palette_end = payload_start + 1024
    indices_end = palette_end + texture.width * texture.height
    trailing = original.raw_bytes[indices_end:]
    if len(trailing) >= BLOCK_ALIGNMENT:
        raise DatFormatError(
            f"B1 INDEX8 block has {len(trailing)} trailing bytes; expected alignment only"
        )
    return B1Indexed8Image(
        width=texture.width,
        height=texture.height,
        palette_entry_bits=palette_entry_bits,
        leading_value=leading_value,
        palette_bgra=original.raw_bytes[payload_start:palette_end],
        indices=original.raw_bytes[palette_end:indices_end],
        trailing_bytes=trailing,
    )


def build_b1_index8_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    image: B1Indexed8Image,
) -> bytes:
    """Serialize a same-size B1/INDEX8 image while preserving opaque fields."""

    source = parse_b1_index8(original, texture)
    if image.width != source.width or image.height != source.height:
        raise DatFormatError(
            "B1 INDEX8 dimension changes are not approved; only same-size no-op parity is proven"
        )
    if image.palette_entry_bits != source.palette_entry_bits:
        raise DatFormatError("B1 INDEX8 palette entry depth cannot change")
    if image.leading_value != source.leading_value:
        raise DatFormatError("B1 INDEX8 leading field cannot change")
    if len(image.palette_bgra) != 1024:
        raise DatFormatError("B1 INDEX8 palette must contain exactly 256 BGRA entries")
    if len(image.indices) != source.width * source.height:
        raise DatFormatError("B1 INDEX8 index plane length does not match its dimensions")
    if image.trailing_bytes != source.trailing_bytes:
        raise DatFormatError("B1 INDEX8 alignment bytes must be preserved exactly")

    payload_start = 16 + B1_PIXEL_PAYLOAD_OFFSET
    replacement = (
        original.raw_bytes[:payload_start]
        + image.palette_bgra
        + image.indices
        + image.trailing_bytes
    )
    if len(replacement) != len(original.raw_bytes):
        raise DatFormatError("B1 INDEX8 replacement changed the DAT block size")
    return replacement


def b1_index8_replacement_block_size(width: int, height: int) -> int:
    """Return the aligned block size for a palette-preserving B1 INDEX8 image."""

    if width <= 0 or height <= 0:
        raise ValueError("Texture dimensions must be positive")
    if width > 0x7FFFFFFF or height > 0x7FFFFFFF:
        raise ValueError("B1 INDEX8 dimensions must fit signed 32-bit header fields")
    unaligned_size = 16 + B1_PIXEL_PAYLOAD_OFFSET + 1024 + width * height
    return unaligned_size + ((-unaligned_size) % BLOCK_ALIGNMENT)


def b1_index8_replacement_fits(width: int, height: int) -> bool:
    """Whether a palette-preserving B1 INDEX8 block fits the DAT size field."""

    return b1_index8_replacement_block_size(width, height) <= MAX_DAT_BLOCK_SIZE


def nearest_integer_scale_indices(
    indices: bytes,
    width: int,
    height: int,
    scale: int,
) -> bytes:
    """Repeat palette indices without interpreting or blending palette entries."""

    if len(indices) != width * height:
        raise DatFormatError("B1 INDEX8 source index plane length does not match its dimensions")
    rows: list[bytes] = []
    for row_index in range(height):
        row = indices[row_index * width : (row_index + 1) * width]
        expanded = bytes(value for value in row for _ in range(scale))
        rows.extend([expanded] * scale)
    return b"".join(rows)


def _validate_b1_resized_header(original: bytes, replacement: bytes) -> None:
    """Permit only B1 block-size and dimension fields to change before its palette."""

    payload_start = 16 + B1_PIXEL_PAYLOAD_OFFSET
    if len(original) < payload_start or len(replacement) < payload_start:
        raise DatFormatError("B1 INDEX8 block is shorter than its packed header")
    original_packed = struct.unpack_from("<I", original, _BLOCK_SIZE_FIELD_OFFSET)[0]
    replacement_packed = struct.unpack_from("<I", replacement, _BLOCK_SIZE_FIELD_OFFSET)[0]
    fixed_block_bits = (~_BLOCK_SIZE_BITS) & 0xFFFFFFFF
    if (original_packed & fixed_block_bits) != (replacement_packed & fixed_block_bits):
        raise DatFormatError("B1 replacement changed header bits outside the block-size field")
    allowed_offsets = frozenset(range(4, 8)) | frozenset(range(37, 45))
    for offset in range(payload_start):
        if offset in allowed_offsets:
            continue
        if original[offset] != replacement[offset]:
            raise DatFormatError(
                f"B1 replacement changed protected header byte +{offset}: "
                f"0x{original[offset]:02X} -> 0x{replacement[offset]:02X}"
            )


def build_b1_index8_nearest_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    *,
    scale: int,
) -> bytes:
    """Build a larger B1 INDEX8 block by repeating indices and preserving its palette.

    This is the conservative dimension-changing proof path. It deliberately adds no
    colors and performs no alpha blending: every output pixel references the exact
    same BGRA palette entry as its source pixel. Artistic restoration and palette
    requantization require a separate reviewable encoder.
    """

    if scale not in {2, 3, 4}:
        raise DatFormatError("B1 INDEX8 nearest resize supports only 2x, 3x, or 4x")
    source = parse_b1_index8(original, texture)
    width = source.width * scale
    height = source.height * scale
    resized_indices = nearest_integer_scale_indices(
        source.indices,
        source.width,
        source.height,
        scale,
    )
    return build_b1_index8_palette_preserving_replacement(
        original,
        texture,
        width=width,
        height=height,
        indices=resized_indices,
    )


def build_b1_index8_palette_preserving_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    *,
    width: int,
    height: int,
    indices: bytes,
) -> bytes:
    """Build a B1 INDEX8 replacement using the exact source BGRA palette."""

    source = parse_b1_index8(original, texture)
    if len(indices) != width * height:
        raise DatFormatError("B1 INDEX8 replacement indices do not match its dimensions")
    if not b1_index8_replacement_fits(width, height):
        required = b1_index8_replacement_block_size(width, height)
        raise DatFormatError(
            f"B1 INDEX8 replacement block is {required} bytes, above the "
            f"{MAX_DAT_BLOCK_SIZE} byte ceiling"
        )

    payload_start = 16 + B1_PIXEL_PAYLOAD_OFFSET
    raw = bytearray(original.raw_bytes[:payload_start])
    struct.pack_into("<ii", raw, 16 + 21, width, height)
    raw.extend(source.palette_bgra)
    raw.extend(indices)
    raw.extend(bytes((-len(raw)) % BLOCK_ALIGNMENT))
    packed = struct.unpack_from("<I", raw, _BLOCK_SIZE_FIELD_OFFSET)[0]
    packed &= ~_BLOCK_SIZE_BITS
    packed |= (len(raw) // BLOCK_ALIGNMENT) << 7
    struct.pack_into("<I", raw, _BLOCK_SIZE_FIELD_OFFSET, packed)
    _validate_b1_resized_header(original.raw_bytes, raw)
    return bytes(raw)


def parse_index8_dxt3(
    original: DatBlock, texture: TextureBlockInfo
) -> Indexed8Dxt3Image:
    """Parse a 0x81 palette followed by its same-size DXT3 representation."""

    if texture.flag != 0x81 or texture.texture_format != "INDEX8_DXT3":
        raise DatFormatError("Only 0x81 INDEX8_DXT3 blocks can use the combo no-op codec")
    if texture.block_index != original.index:
        raise DatFormatError(
            f"Texture block index {texture.block_index} does not match DAT block {original.index}"
        )

    start = 16
    payload_start = start + INDEXED_PIXEL_PAYLOAD_OFFSET
    if texture.payload_offset - texture.block_offset != payload_start:
        raise DatFormatError("0x81 extractor offset does not match the packed texture header")
    index_bits = struct.unpack_from("<H", original.raw_bytes, start + 31)[0]
    if index_bits != 8:
        raise DatFormatError("0x81 combo support requires 8-bit palette indices")

    palette_end = payload_start + 1024
    indices_end = palette_end + texture.width * texture.height
    dxt_header_end = indices_end + 12
    if dxt_header_end > len(original.raw_bytes):
        raise DatFormatError("0x81 combo block is missing its DXT header")
    marker = original.raw_bytes[indices_end : indices_end + 4]
    declared_size = struct.unpack_from("<I", original.raw_bytes, indices_end + 4)[0]
    unknown = struct.unpack_from("<I", original.raw_bytes, indices_end + 8)[0]
    if marker != b"3TXD":
        raise DatFormatError(f"0x81 combo DXT marker is not DXT3: {marker!r}")
    expected_dxt_size = (
        max(1, (texture.width + 3) // 4)
        * max(1, (texture.height + 3) // 4)
        * 16
    )
    if declared_size != expected_dxt_size:
        raise DatFormatError(
            f"0x81 DXT3 payload is {declared_size} bytes; expected {expected_dxt_size}"
        )
    expected_payload_size = 1024 + texture.width * texture.height + 12 + declared_size
    if texture.payload_size != expected_payload_size:
        raise DatFormatError(
            f"0x81 combined payload is {texture.payload_size} bytes; expected {expected_payload_size}"
        )
    dxt_end = dxt_header_end + declared_size
    if dxt_end > len(original.raw_bytes):
        raise DatFormatError("0x81 DXT3 payload extends past its DAT block")
    trailing = original.raw_bytes[dxt_end:]
    if len(trailing) >= BLOCK_ALIGNMENT:
        raise DatFormatError(
            f"0x81 combo block has {len(trailing)} trailing bytes; expected alignment only"
        )
    return Indexed8Dxt3Image(
        width=texture.width,
        height=texture.height,
        palette_bgra=original.raw_bytes[payload_start:palette_end],
        indices=original.raw_bytes[palette_end:indices_end],
        dxt_marker=marker,
        dxt_unknown=unknown,
        dxt_payload=original.raw_bytes[dxt_header_end:dxt_end],
        trailing_bytes=trailing,
    )


def build_index8_dxt3_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    image: Indexed8Dxt3Image,
) -> bytes:
    """Serialize a same-size 0x81 combo while preserving both image forms."""

    source = parse_index8_dxt3(original, texture)
    if image.width != source.width or image.height != source.height:
        raise DatFormatError(
            "0x81 INDEX8_DXT3 dimension changes are not approved; only same-size parity is proven"
        )
    if len(image.palette_bgra) != 1024:
        raise DatFormatError("0x81 palette must contain exactly 256 BGRA entries")
    if len(image.indices) != source.width * source.height:
        raise DatFormatError("0x81 index plane length does not match its dimensions")
    if image.dxt_marker != source.dxt_marker:
        raise DatFormatError("0x81 DXT marker cannot change")
    if image.dxt_unknown != source.dxt_unknown:
        raise DatFormatError("0x81 opaque DXT header field cannot change")
    if len(image.dxt_payload) != len(source.dxt_payload):
        raise DatFormatError("0x81 DXT3 payload size cannot change")
    if image.trailing_bytes != source.trailing_bytes:
        raise DatFormatError("0x81 alignment bytes must be preserved exactly")

    payload_start = 16 + INDEXED_PIXEL_PAYLOAD_OFFSET
    dxt_header = (
        image.dxt_marker
        + struct.pack("<I", len(image.dxt_payload))
        + struct.pack("<I", image.dxt_unknown)
    )
    replacement = (
        original.raw_bytes[:payload_start]
        + image.palette_bgra
        + image.indices
        + dxt_header
        + image.dxt_payload
        + image.trailing_bytes
    )
    if len(replacement) != len(original.raw_bytes):
        raise DatFormatError("0x81 replacement changed the DAT block size")
    return replacement


def index8_dxt3_replacement_block_size(width: int, height: int) -> int:
    """Return the aligned size of a paired palette/index plus single-mip DXT3 block."""

    if width <= 0 or height <= 0:
        raise ValueError("Texture dimensions must be positive")
    if width > 0x7FFFFFFF or height > 0x7FFFFFFF:
        raise ValueError("0x81 dimensions must fit signed 32-bit header fields")
    dxt_size = max(1, (width + 3) // 4) * max(1, (height + 3) // 4) * 16
    unaligned_size = 16 + INDEXED_PIXEL_PAYLOAD_OFFSET + 1024 + width * height + 12 + dxt_size
    return unaligned_size + ((-unaligned_size) % BLOCK_ALIGNMENT)


def index8_dxt3_replacement_fits(width: int, height: int) -> bool:
    return index8_dxt3_replacement_block_size(width, height) <= MAX_DAT_BLOCK_SIZE


def _validate_index8_dxt3_resized_header(original: bytes, replacement: bytes) -> None:
    payload_start = 16 + INDEXED_PIXEL_PAYLOAD_OFFSET
    if len(original) < payload_start or len(replacement) < payload_start:
        raise DatFormatError("0x81 block is shorter than its packed header")
    original_packed = struct.unpack_from("<I", original, _BLOCK_SIZE_FIELD_OFFSET)[0]
    replacement_packed = struct.unpack_from("<I", replacement, _BLOCK_SIZE_FIELD_OFFSET)[0]
    fixed_block_bits = (~_BLOCK_SIZE_BITS) & 0xFFFFFFFF
    if (original_packed & fixed_block_bits) != (replacement_packed & fixed_block_bits):
        raise DatFormatError("0x81 replacement changed header bits outside the block-size field")
    allowed_offsets = frozenset(range(4, 8)) | frozenset(range(37, 45))
    for offset in range(payload_start):
        if offset in allowed_offsets:
            continue
        if original[offset] != replacement[offset]:
            raise DatFormatError(
                f"0x81 replacement changed protected header byte +{offset}: "
                f"0x{original[offset]:02X} -> 0x{replacement[offset]:02X}"
            )


def build_index8_dxt3_palette_preserving_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    *,
    width: int,
    height: int,
    indices: bytes,
    dxt3: DdsImage,
) -> bytes:
    """Resize both 0x81 representations while retaining its exact BGRA palette."""

    source = parse_index8_dxt3(original, texture)
    if len(indices) != width * height:
        raise DatFormatError("0x81 replacement indices do not match its dimensions")
    if (dxt3.width, dxt3.height) != (width, height):
        raise DatFormatError("0x81 DXT3 dimensions must match the palette/index representation")
    if dxt3.texture_format != "DXT3" or dxt3.mipmap_count != 1:
        raise DatFormatError("0x81 replacement requires one single-mip DXT3 payload")
    expected_dxt_size = max(1, (width + 3) // 4) * max(1, (height + 3) // 4) * 16
    if len(dxt3.payload) != expected_dxt_size:
        raise DatFormatError(
            f"0x81 DXT3 payload is {len(dxt3.payload)} bytes; expected {expected_dxt_size}"
        )
    if not index8_dxt3_replacement_fits(width, height):
        required = index8_dxt3_replacement_block_size(width, height)
        raise DatFormatError(
            f"0x81 replacement block is {required} bytes, above the "
            f"{MAX_DAT_BLOCK_SIZE} byte ceiling"
        )

    payload_start = 16 + INDEXED_PIXEL_PAYLOAD_OFFSET
    raw = bytearray(original.raw_bytes[:payload_start])
    struct.pack_into("<ii", raw, 16 + 21, width, height)
    raw.extend(source.palette_bgra)
    raw.extend(indices)
    raw.extend(source.dxt_marker)
    raw.extend(struct.pack("<II", len(dxt3.payload), source.dxt_unknown))
    raw.extend(dxt3.payload)
    raw.extend(bytes((-len(raw)) % BLOCK_ALIGNMENT))
    packed = struct.unpack_from("<I", raw, _BLOCK_SIZE_FIELD_OFFSET)[0]
    packed &= ~_BLOCK_SIZE_BITS
    packed |= (len(raw) // BLOCK_ALIGNMENT) << 7
    struct.pack_into("<I", raw, _BLOCK_SIZE_FIELD_OFFSET, packed)
    _validate_index8_dxt3_resized_header(original.raw_bytes, raw)
    return bytes(raw)


def parse_plain_index8(
    original: DatBlock, texture: TextureBlockInfo
) -> IndexedPaletteImage:
    """Parse a plain 0x01/0x91 INDEX8 block with 16/32-bit palette entries."""

    if texture.flag not in {0x01, 0x91} or texture.texture_format not in {
        "INDEX8_PAL16",
        "INDEX8_PAL32",
    }:
        raise DatFormatError("Only plain 0x01/0x91 INDEX8 blocks can use this no-op codec")
    if texture.block_index != original.index:
        raise DatFormatError("Plain INDEX8 texture and DAT block indices do not match")
    start = 16
    payload_start = start + INDEXED_PIXEL_PAYLOAD_OFFSET
    index_bits = struct.unpack_from("<H", original.raw_bytes, start + 31)[0]
    palette_entry_bits = struct.unpack_from("<I", original.raw_bytes, start + 53)[0]
    if index_bits != 8 or palette_entry_bits not in {16, 32}:
        raise DatFormatError("Plain INDEX8 requires 8-bit indices and a 16/32-bit palette")
    if texture.payload_offset - texture.block_offset != payload_start:
        raise DatFormatError("Plain INDEX8 extractor offset does not match the packed header")
    palette_size = 256 * (palette_entry_bits // 8)
    index_size = texture.width * texture.height
    expected_payload_size = palette_size + index_size
    if texture.payload_size != expected_payload_size:
        raise DatFormatError(
            f"Plain INDEX8 payload is {texture.payload_size} bytes; expected {expected_payload_size}"
        )
    palette_end = payload_start + palette_size
    indices_end = palette_end + index_size
    if indices_end > len(original.raw_bytes):
        raise DatFormatError("Plain INDEX8 payload extends past its DAT block")
    trailing = original.raw_bytes[indices_end:]
    alignment_size = (-indices_end) % BLOCK_ALIGNMENT
    # All observed PAL16 blocks retain one additional opaque 512-byte region
    # after the primary palette/index image.  Its semantics are not claimed;
    # same-size no-op support preserves it byte-for-byte.
    expected_trailing_size = alignment_size + (512 if palette_entry_bits == 16 else 0)
    if len(trailing) != expected_trailing_size:
        raise DatFormatError(
            f"Plain INDEX8 trailing region is {len(trailing)} bytes; expected "
            f"{expected_trailing_size} for this observed layout"
        )
    return IndexedPaletteImage(
        width=texture.width,
        height=texture.height,
        index_bits=index_bits,
        palette_entry_bits=palette_entry_bits,
        leading_value=None,
        palette_bytes=original.raw_bytes[payload_start:palette_end],
        indices=original.raw_bytes[palette_end:indices_end],
        trailing_bytes=trailing,
    )


def build_plain_index8_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    image: IndexedPaletteImage,
) -> bytes:
    """Serialize a same-size plain 0x01/0x91 INDEX8 block."""

    source = parse_plain_index8(original, texture)
    if (image.width, image.height) != (source.width, source.height):
        raise DatFormatError("Plain INDEX8 dimension changes are not approved")
    if image.index_bits != source.index_bits or image.palette_entry_bits != source.palette_entry_bits:
        raise DatFormatError("Plain INDEX8 palette/index depths cannot change")
    if image.leading_value is not None:
        raise DatFormatError("Plain INDEX8 has no leading field")
    if len(image.palette_bytes) != len(source.palette_bytes):
        raise DatFormatError("Plain INDEX8 palette length cannot change")
    if len(image.indices) != len(source.indices):
        raise DatFormatError("Plain INDEX8 index plane length cannot change")
    if image.trailing_bytes != source.trailing_bytes:
        raise DatFormatError("Plain INDEX8 trailing bytes must be preserved exactly")
    payload_start = 16 + INDEXED_PIXEL_PAYLOAD_OFFSET
    replacement = (
        original.raw_bytes[:payload_start]
        + image.palette_bytes
        + image.indices
        + image.trailing_bytes
    )
    if len(replacement) != len(original.raw_bytes):
        raise DatFormatError("Plain INDEX8 replacement changed the DAT block size")
    return replacement


def parse_b1_index4(original: DatBlock, texture: TextureBlockInfo) -> IndexedPaletteImage:
    """Parse the observed B1 INDEX4 layout without expanding its packed nibbles."""

    if texture.flag != 0xB1 or texture.texture_format != "INDEX4":
        raise DatFormatError("Only B1 INDEX4 blocks can use this no-op codec")
    if texture.block_index != original.index:
        raise DatFormatError("B1 INDEX4 texture and DAT block indices do not match")
    start = 16
    payload_start = start + B1_PIXEL_PAYLOAD_OFFSET
    index_bits = struct.unpack_from("<H", original.raw_bytes, start + 31)[0]
    palette_entry_bits = struct.unpack_from("<I", original.raw_bytes, start + 53)[0]
    leading_value = struct.unpack_from("<I", original.raw_bytes, start + 57)[0]
    if index_bits != 4 or palette_entry_bits != 32:
        raise DatFormatError("B1 INDEX4 requires packed 4-bit indices and 32-bit BGRA palette entries")
    if texture.payload_offset - texture.block_offset != payload_start:
        raise DatFormatError("B1 INDEX4 extractor offset does not match its leading field")
    palette_size = 16 * 4
    index_size = (texture.width * texture.height + 1) // 2
    expected_payload_size = palette_size + index_size
    if texture.payload_size != expected_payload_size:
        raise DatFormatError(
            f"B1 INDEX4 payload is {texture.payload_size} bytes; expected {expected_payload_size}"
        )
    palette_end = payload_start + palette_size
    indices_end = palette_end + index_size
    if indices_end > len(original.raw_bytes):
        raise DatFormatError("B1 INDEX4 payload extends past its DAT block")
    trailing = original.raw_bytes[indices_end:]
    if len(trailing) >= BLOCK_ALIGNMENT:
        raise DatFormatError("B1 INDEX4 has more than alignment bytes after its payload")
    return IndexedPaletteImage(
        width=texture.width,
        height=texture.height,
        index_bits=index_bits,
        palette_entry_bits=palette_entry_bits,
        leading_value=leading_value,
        palette_bytes=original.raw_bytes[payload_start:palette_end],
        indices=original.raw_bytes[palette_end:indices_end],
        trailing_bytes=trailing,
    )


def build_b1_index4_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    image: IndexedPaletteImage,
) -> bytes:
    """Serialize a same-size B1 INDEX4 block."""

    source = parse_b1_index4(original, texture)
    if (image.width, image.height) != (source.width, source.height):
        raise DatFormatError("B1 INDEX4 dimension changes are not approved")
    if image.index_bits != 4 or image.palette_entry_bits != 32:
        raise DatFormatError("B1 INDEX4 palette/index depths cannot change")
    if image.leading_value != source.leading_value:
        raise DatFormatError("B1 INDEX4 leading field cannot change")
    if len(image.palette_bytes) != len(source.palette_bytes) or len(image.indices) != len(source.indices):
        raise DatFormatError("B1 INDEX4 palette and packed index lengths cannot change")
    if image.trailing_bytes != source.trailing_bytes:
        raise DatFormatError("B1 INDEX4 alignment bytes must be preserved exactly")
    payload_start = 16 + B1_PIXEL_PAYLOAD_OFFSET
    replacement = (
        original.raw_bytes[:payload_start]
        + image.palette_bytes
        + image.indices
        + image.trailing_bytes
    )
    if len(replacement) != len(original.raw_bytes):
        raise DatFormatError("B1 INDEX4 replacement changed the DAT block size")
    return replacement


def parse_b1_bgr32(original: DatBlock, texture: TextureBlockInfo) -> B1Bgr32Image:
    """Parse the observed B1 direct 32-bit BGRA layout."""

    if texture.flag != 0xB1 or texture.texture_format != "BGR32":
        raise DatFormatError("Only B1 BGR32 blocks can use this no-op codec")
    if texture.block_index != original.index:
        raise DatFormatError("B1 BGR32 texture and DAT block indices do not match")
    start = 16
    payload_start = start + B1_PIXEL_PAYLOAD_OFFSET
    pixel_bits = struct.unpack_from("<H", original.raw_bytes, start + 31)[0]
    leading_value = struct.unpack_from("<I", original.raw_bytes, start + 57)[0]
    if pixel_bits != 32:
        raise DatFormatError("B1 BGR32 requires four stored BGRA bytes per pixel")
    if texture.payload_offset - texture.block_offset != payload_start:
        raise DatFormatError("B1 BGR32 extractor offset does not match its leading field")
    expected_size = texture.width * texture.height * 4
    if texture.payload_size != expected_size:
        raise DatFormatError(
            f"B1 BGR32 payload is {texture.payload_size} bytes; expected {expected_size}"
        )
    pixels_end = payload_start + expected_size
    if pixels_end > len(original.raw_bytes):
        raise DatFormatError("B1 BGR32 pixels extend past its DAT block")
    trailing = original.raw_bytes[pixels_end:]
    if len(trailing) >= BLOCK_ALIGNMENT:
        raise DatFormatError("B1 BGR32 has more than alignment bytes after its payload")
    return B1Bgr32Image(
        width=texture.width,
        height=texture.height,
        leading_value=leading_value,
        pixels_bgra=original.raw_bytes[payload_start:pixels_end],
        trailing_bytes=trailing,
    )


def build_b1_bgr32_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    image: B1Bgr32Image,
) -> bytes:
    """Serialize a same-size B1 direct BGRA block."""

    source = parse_b1_bgr32(original, texture)
    if (image.width, image.height) != (source.width, source.height):
        raise DatFormatError("B1 BGR32 dimension changes are not approved")
    if image.leading_value != source.leading_value:
        raise DatFormatError("B1 BGR32 leading field cannot change")
    if len(image.pixels_bgra) != len(source.pixels_bgra):
        raise DatFormatError("B1 BGR32 pixel payload size cannot change")
    if image.trailing_bytes != source.trailing_bytes:
        raise DatFormatError("B1 BGR32 alignment bytes must be preserved exactly")
    payload_start = 16 + B1_PIXEL_PAYLOAD_OFFSET
    replacement = (
        original.raw_bytes[:payload_start]
        + image.pixels_bgra
        + image.trailing_bytes
    )
    if len(replacement) != len(original.raw_bytes):
        raise DatFormatError("B1 BGR32 replacement changed the DAT block size")
    return replacement


def parse_bgr32_dxt3(original: DatBlock, texture: TextureBlockInfo) -> Bgr32Dxt3Image:
    """Parse an observed 0x81 direct BGRA image followed by DXT3."""

    if texture.flag != 0x81 or texture.texture_format != "BGR32_DXT3":
        raise DatFormatError("Only 0x81 BGR32_DXT3 blocks can use this no-op codec")
    if texture.block_index != original.index:
        raise DatFormatError("0x81 BGR32 texture and DAT block indices do not match")
    start = 16
    payload_start = start + INDEXED_PIXEL_PAYLOAD_OFFSET
    pixel_bits = struct.unpack_from("<H", original.raw_bytes, start + 31)[0]
    if pixel_bits != 32 or texture.payload_offset - texture.block_offset != payload_start:
        raise DatFormatError("0x81 BGR32 header does not match the observed direct-color layout")
    pixels_size = texture.width * texture.height * 4
    pixels_end = payload_start + pixels_size
    dxt_header_end = pixels_end + 12
    if dxt_header_end > len(original.raw_bytes):
        raise DatFormatError("0x81 BGR32 block is missing its DXT3 header")
    marker = original.raw_bytes[pixels_end : pixels_end + 4]
    declared_size, unknown = struct.unpack_from("<II", original.raw_bytes, pixels_end + 4)
    expected_dxt_size = (
        max(1, (texture.width + 3) // 4)
        * max(1, (texture.height + 3) // 4)
        * 16
    )
    if marker != b"3TXD" or declared_size != expected_dxt_size:
        raise DatFormatError("0x81 BGR32 DXT3 header does not match its dimensions")
    expected_payload_size = pixels_size + 12 + declared_size
    if texture.payload_size != expected_payload_size:
        raise DatFormatError(
            f"0x81 BGR32 combined payload is {texture.payload_size} bytes; "
            f"expected {expected_payload_size}"
        )
    dxt_end = dxt_header_end + declared_size
    if dxt_end > len(original.raw_bytes):
        raise DatFormatError("0x81 BGR32 DXT3 payload extends past its DAT block")
    trailing = original.raw_bytes[dxt_end:]
    if len(trailing) >= BLOCK_ALIGNMENT:
        raise DatFormatError("0x81 BGR32 has more than alignment bytes after its DXT3 payload")
    return Bgr32Dxt3Image(
        width=texture.width,
        height=texture.height,
        pixels_bgra=original.raw_bytes[payload_start:pixels_end],
        dxt_marker=marker,
        dxt_unknown=unknown,
        dxt_payload=original.raw_bytes[dxt_header_end:dxt_end],
        trailing_bytes=trailing,
    )


def build_bgr32_dxt3_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    image: Bgr32Dxt3Image,
) -> bytes:
    """Serialize a same-size 0x81 direct-BGRA plus DXT3 block."""

    source = parse_bgr32_dxt3(original, texture)
    if (image.width, image.height) != (source.width, source.height):
        raise DatFormatError("0x81 BGR32_DXT3 dimension changes are not approved")
    if len(image.pixels_bgra) != len(source.pixels_bgra):
        raise DatFormatError("0x81 BGR32 pixel payload size cannot change")
    if image.dxt_marker != source.dxt_marker or image.dxt_unknown != source.dxt_unknown:
        raise DatFormatError("0x81 BGR32 opaque DXT3 header fields cannot change")
    if len(image.dxt_payload) != len(source.dxt_payload):
        raise DatFormatError("0x81 BGR32 DXT3 payload size cannot change")
    if image.trailing_bytes != source.trailing_bytes:
        raise DatFormatError("0x81 BGR32 alignment bytes must be preserved exactly")
    payload_start = 16 + INDEXED_PIXEL_PAYLOAD_OFFSET
    dxt_header = image.dxt_marker + struct.pack(
        "<II", len(image.dxt_payload), image.dxt_unknown
    )
    replacement = (
        original.raw_bytes[:payload_start]
        + image.pixels_bgra
        + dxt_header
        + image.dxt_payload
        + image.trailing_bytes
    )
    if len(replacement) != len(original.raw_bytes):
        raise DatFormatError("0x81 BGR32_DXT3 replacement changed the DAT block size")
    return replacement


def parse_aux_index8(original: DatBlock, texture: TextureBlockInfo) -> AuxIndex8Image:
    """Parse the observed 0x05 indexed layout while keeping its auxiliary region opaque."""

    if texture.flag != 0x05 or texture.texture_format != "INDEX8_AUX5888":
        raise DatFormatError("Only 0x05 INDEX8_AUX5888 blocks can use this no-op codec")
    if texture.block_index != original.index:
        raise DatFormatError("0x05 texture and DAT block indices do not match")
    start = 16
    payload_start = start + INDEXED_PIXEL_PAYLOAD_OFFSET
    index_bits = struct.unpack_from("<H", original.raw_bytes, start + 31)[0]
    palette_entry_bits = struct.unpack_from("<I", original.raw_bytes, start + 53)[0]
    if index_bits != 8 or palette_entry_bits != 32:
        raise DatFormatError("0x05 requires 8-bit indices and 32-bit BGRA palette entries")
    if texture.payload_offset - texture.block_offset != payload_start:
        raise DatFormatError("0x05 extractor offset does not match the packed texture header")
    palette_end = payload_start + 1024
    indices_end = palette_end + texture.width * texture.height
    auxiliary_end = indices_end + FLAG05_AUXILIARY_SIZE
    expected_payload_size = 1024 + texture.width * texture.height + FLAG05_AUXILIARY_SIZE
    if texture.payload_size != expected_payload_size or auxiliary_end > len(original.raw_bytes):
        raise DatFormatError("0x05 primary image or auxiliary region does not fit its block")
    trailing = original.raw_bytes[auxiliary_end:]
    if len(trailing) >= BLOCK_ALIGNMENT:
        raise DatFormatError("0x05 has more than alignment bytes after its auxiliary region")
    return AuxIndex8Image(
        width=texture.width,
        height=texture.height,
        palette_bgra=original.raw_bytes[payload_start:palette_end],
        indices=original.raw_bytes[palette_end:indices_end],
        auxiliary_bytes=original.raw_bytes[indices_end:auxiliary_end],
        trailing_bytes=trailing,
    )


def build_aux_index8_replacement(
    original: DatBlock,
    texture: TextureBlockInfo,
    image: AuxIndex8Image,
) -> bytes:
    """Serialize a same-size 0x05 block without interpreting its auxiliary region."""

    source = parse_aux_index8(original, texture)
    if (image.width, image.height) != (source.width, source.height):
        raise DatFormatError("0x05 INDEX8 dimension changes are not approved")
    if len(image.palette_bgra) != 1024 or len(image.indices) != len(source.indices):
        raise DatFormatError("0x05 palette or index plane size cannot change")
    if image.auxiliary_bytes != source.auxiliary_bytes:
        raise DatFormatError("0x05 opaque auxiliary bytes must be preserved exactly")
    if image.trailing_bytes != source.trailing_bytes:
        raise DatFormatError("0x05 alignment bytes must be preserved exactly")
    payload_start = 16 + INDEXED_PIXEL_PAYLOAD_OFFSET
    replacement = (
        original.raw_bytes[:payload_start]
        + image.palette_bgra
        + image.indices
        + image.auxiliary_bytes
        + image.trailing_bytes
    )
    if len(replacement) != len(original.raw_bytes):
        raise DatFormatError("0x05 replacement changed the DAT block size")
    return replacement


def _mip_payload_size(width: int, height: int, mipmap_count: int, block_bytes: int) -> int:
    total = 0
    for _ in range(mipmap_count):
        total += max(1, (width + 3) // 4) * max(1, (height + 3) // 4) * block_bytes
        width = max(1, width // 2)
        height = max(1, height // 2)
    return total


def dxt_replacement_block_size(width: int, height: int, texture_format: str) -> int:
    """Return the aligned FFXI block size for one single-mip DXT texture."""

    if width <= 0 or height <= 0:
        raise ValueError("Texture dimensions must be positive")
    block_bytes = {"DXT1": 8, "DXT3": 16}.get(texture_format)
    if block_bytes is None:
        raise ValueError(f"Unsupported DXT texture format: {texture_format}")
    payload_size = _mip_payload_size(width, height, 1, block_bytes)
    unaligned_size = IMAGE_BLOCK_HEADER_SIZE + payload_size
    return unaligned_size + ((-unaligned_size) % BLOCK_ALIGNMENT)


def dxt_replacement_fits(width: int, height: int, texture_format: str) -> bool:
    """Whether a single-mip replacement can be represented by the DAT header."""

    try:
        dxt_row_pitch(width, texture_format)
    except DatFormatError:
        return False
    return (
        width < 16384  # Preserve the existing destination-width ceiling.
        and dxt_replacement_block_size(width, height, texture_format)
        <= MAX_DAT_BLOCK_SIZE
    )


def parse_dds(data: bytes) -> DdsImage:
    if len(data) < DDS_PAYLOAD_OFFSET or data[:4] != b"DDS ":
        raise ValueError("Encoder output is not a classic DDS file")
    if struct.unpack_from("<I", data, 4)[0] != 124:
        raise ValueError("DDS header has an unexpected size")
    height, width = struct.unpack_from("<II", data, 12)
    mipmap_count = max(1, struct.unpack_from("<I", data, 28)[0])
    four_cc = data[84:88]
    if four_cc == b"DXT1":
        texture_format, block_bytes = "DXT1", 8
    elif four_cc == b"DXT3":
        texture_format, block_bytes = "DXT3", 16
    else:
        raise ValueError(f"Unsupported DDS FourCC: {four_cc!r}")
    payload = data[DDS_PAYLOAD_OFFSET:]
    expected = _mip_payload_size(width, height, mipmap_count, block_bytes)
    if len(payload) != expected:
        raise ValueError(
            f"DDS mip payload is {len(payload)} bytes; expected {expected} for "
            f"{width}x{height} {texture_format} with {mipmap_count} levels"
        )
    return DdsImage(width, height, mipmap_count, texture_format, payload)


def texconv_dxt_command(
    texconv: Path,
    source_png: Path,
    output_dir: Path,
    texture_format: str,
    *,
    mipmaps: int = 1,
) -> list[str]:
    if texture_format not in {"DXT1", "DXT3"}:
        raise ValueError(f"texconv path only supports DXT1/DXT3, not {texture_format}")
    return [
        str(texconv.resolve()),
        "-nologo",
        "-y",
        "-f",
        texture_format,
        "-m",
        str(mipmaps),
        "-if",
        "FANT",
        "-bc",
        "u",
        "-o",
        str(output_dir.resolve()),
        str(source_png.resolve()),
    ]


def encode_png_to_dds(
    texconv: Path,
    source_png: Path,
    output_dir: Path,
    texture_format: str,
    *,
    mipmaps: int = 1,
) -> tuple[Path, DdsImage]:
    if texture_format not in {"DXT1", "DXT3"}:
        raise ValueError(f"texconv path only supports DXT1/DXT3, not {texture_format}")
    output_dir.mkdir(parents=True, exist_ok=True)
    command = texconv_dxt_command(
        texconv,
        source_png,
        output_dir,
        texture_format,
        mipmaps=mipmaps,
    )
    completed = subprocess.run(command, capture_output=True, text=True, check=False)
    if completed.returncode != 0:
        raise RuntimeError(
            f"texconv failed for {source_png}:\n{completed.stdout}\n{completed.stderr}"
        )
    output = output_dir / f"{source_png.stem}.DDS"
    if not output.is_file():
        raise RuntimeError(f"texconv reported success but did not create {output}")
    return output, parse_dds(output.read_bytes())


def encode_pngs_to_dds(
    texconv: Path,
    source_pngs: list[Path],
    output_dir: Path,
    texture_format: str,
    *,
    mipmaps: int = 1,
) -> dict[Path, tuple[Path, DdsImage]]:
    """Encode a same-format group in one texconv launch and return each parsed DDS."""

    if texture_format not in {"DXT1", "DXT3"}:
        raise ValueError(f"texconv path only supports DXT1/DXT3, not {texture_format}")
    sources = [source.resolve() for source in source_pngs]
    if not sources:
        return {}
    stems = [source.stem.casefold() for source in sources]
    if len(stems) != len(set(stems)):
        raise ValueError("Batch texconv inputs must have unique filenames")
    output_dir = output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="texconv-", dir=output_dir) as staging_text:
        staging = Path(staging_text)
        for source in sources:
            staged = staging / source.name
            try:
                os.link(source, staged)
            except OSError:
                shutil.copy2(source, staged)
        command = texconv_dxt_command(
            texconv,
            staging / "*.png",
            output_dir,
            texture_format,
            mipmaps=mipmaps,
        )
        completed = subprocess.run(command, capture_output=True, text=True, check=False)
        if completed.returncode != 0:
            raise RuntimeError(
                f"texconv failed for {len(sources)} {texture_format} textures:\n"
                f"{completed.stdout}\n{completed.stderr}"
            )
    result: dict[Path, tuple[Path, DdsImage]] = {}
    for source in sources:
        output = output_dir / f"{source.stem}.DDS"
        if not output.is_file():
            raise RuntimeError(f"texconv reported success but did not create {output}")
        result[source] = (output, parse_dds(output.read_bytes()))
    return result


def dxt_row_pitch(width: int, texture_format: str) -> int:
    """Bytes in one row of 4x4 compressed blocks, stored as uint16 in A1."""
    if width <= 0:
        raise DatFormatError("DXT pitch requires a positive width")
    block_bytes = {"DXT1": 8, "DXT3": 16}.get(texture_format)
    if block_bytes is None:
        raise DatFormatError(f"Unsupported A1 DXT pitch format: {texture_format}")
    pitch = max(1, (width + 3) // 4) * block_bytes
    if pitch > 0xFFFF:
        raise DatFormatError(f"DXT block-row pitch {pitch} exceeds the uint16 field at +81")
    return pitch


def validate_dxt_pitch(raw: bytes | bytearray) -> None:
    """Validate an A1 DXT header independently of pixel decoding or source bytes."""
    if len(raw) < IMAGE_BLOCK_HEADER_SIZE or raw[16] != 0xA1:
        raise DatFormatError("DXT pitch validation requires a complete A1 image header")
    texture_format = {b"1TXD": "DXT1", b"3TXD": "DXT3"}.get(bytes(raw[73:77]))
    if texture_format is None:
        raise DatFormatError("A1 pitch validation requires a DXT1 or DXT3 format tag")
    width = struct.unpack_from("<i", raw, 37)[0]
    expected = dxt_row_pitch(width, texture_format)
    actual = struct.unpack_from("<H", raw, DXT_ROW_PITCH_OFFSET)[0]
    if actual != expected:
        raise DatFormatError(
            f"A1 {texture_format} block-row pitch at +81/+82 is 0x{actual:04X}; "
            f"expected 0x{expected:04X} for width {width}"
        )


def validate_replacement_header(original: bytes, replacement: bytes) -> None:
    """Allow only the measured, size-dependent image-header fields to change."""
    if len(original) < IMAGE_BLOCK_HEADER_SIZE or len(replacement) < IMAGE_BLOCK_HEADER_SIZE:
        raise DatFormatError(
            f"Image blocks must contain the full {IMAGE_BLOCK_HEADER_SIZE}-byte header"
        )

    original_mips = struct.unpack_from("<H", original, MIP_LEVEL_COUNT_OFFSET)[0]
    replacement_mips = struct.unpack_from("<H", replacement, MIP_LEVEL_COUNT_OFFSET)[0]
    if replacement_mips != 1:
        raise DatFormatError(
            "Replacement header field 'mip level count' at offset +45 changed: "
            f"original={original_mips}, replacement={replacement_mips}; "
            f"only {_ALLOWED_HEADER_FIELDS} may differ"
        )

    validate_dxt_pitch(replacement)
    original_packed = struct.unpack_from("<I", original, _BLOCK_SIZE_FIELD_OFFSET)[0]
    replacement_packed = struct.unpack_from(
        "<I", replacement, _BLOCK_SIZE_FIELD_OFFSET
    )[0]
    fixed_block_bits = (~_BLOCK_SIZE_BITS) & 0xFFFFFFFF
    if (original_packed & fixed_block_bits) != (replacement_packed & fixed_block_bits):
        raise DatFormatError(
            "Replacement header field at offset +4 changed outside the block-size bits: "
            f"original=0x{original_packed:08X}, replacement=0x{replacement_packed:08X}; "
            f"only {_ALLOWED_HEADER_FIELDS} may differ"
        )

    block_size_offsets = range(
        _BLOCK_SIZE_FIELD_OFFSET,
        _BLOCK_SIZE_FIELD_OFFSET + _BLOCK_SIZE_FIELD_BYTES,
    )
    for offset in range(IMAGE_BLOCK_HEADER_SIZE):
        if offset in block_size_offsets or offset in _ALLOWED_HEADER_BYTE_OFFSETS:
            continue
        if original[offset] != replacement[offset]:
            raise DatFormatError(
                f"Replacement header field at offset +{offset} changed: "
                f"original=0x{original[offset]:02X}, replacement=0x{replacement[offset]:02X}; "
                f"only {_ALLOWED_HEADER_FIELDS} may differ"
            )


def build_dxt_replacement(
    original: DatBlock, texture: TextureBlockInfo, dds: DdsImage
) -> bytes:
    if texture.flag != 0xA1 or texture.texture_format not in {"DXT1", "DXT3"}:
        raise DatFormatError("Only A1 DXT1/DXT3 blocks can use the M2 replacement path")
    if dds.texture_format != texture.texture_format:
        raise DatFormatError(
            f"DDS format {dds.texture_format} does not match source {texture.texture_format}"
        )
    start = 16
    header_end = IMAGE_BLOCK_HEADER_SIZE
    raw = bytearray(original.raw_bytes[:header_end])
    struct.pack_into("<ii", raw, start + 21, dds.width, dds.height)
    struct.pack_into("<H", raw, start + 29, dds.mipmap_count)
    raw[start + 57 : start + 61] = b"1TXD" if dds.texture_format == "DXT1" else b"3TXD"
    struct.pack_into("<I", raw, start + 61, len(dds.payload))
    struct.pack_into("<H", raw, DXT_ROW_PITCH_OFFSET, dxt_row_pitch(dds.width, dds.texture_format))
    raw.extend(dds.payload)
    padding = (-len(raw)) % BLOCK_ALIGNMENT
    raw.extend(bytes(padding))
    if len(raw) > MAX_DAT_BLOCK_SIZE:
        raise DatFormatError(
            f"Encoded block is {len(raw)} bytes, above the {MAX_DAT_BLOCK_SIZE} byte ceiling"
        )
    packed = struct.unpack_from("<I", raw, 4)[0]
    packed &= ~(BLOCK_SIZE_UNITS_MASK << 7)
    packed |= (len(raw) // BLOCK_ALIGNMENT) << 7
    struct.pack_into("<I", raw, 4, packed)
    validate_replacement_header(original.raw_bytes, raw)
    return bytes(raw)
