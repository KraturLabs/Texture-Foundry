from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import struct
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Collection

import numpy as np
from PIL import Image, ImageDraw

BLOCK_HEADER_SIZE = 8
BLOCK_PADDING = 8
IMAGE_BLOCK_TYPE = 0x20
PACKED_TEXTURE_HEADER_SIZE = 57
B1_LEADING_FIELD_SIZE = 4
B1_PIXEL_PAYLOAD_OFFSET = PACKED_TEXTURE_HEADER_SIZE + B1_LEADING_FIELD_SIZE
INDEXED_PIXEL_PAYLOAD_OFFSET = PACKED_TEXTURE_HEADER_SIZE
FLAG05_AUXILIARY_SIZE = 5888


@dataclass
class TextureInfo:
    block_index: int
    block_offset: int
    block_size: int
    block_name: str
    texture_name: str
    flag: str
    texture_format: str
    width: int
    height: int
    output_file: str


@dataclass(frozen=True)
class TextureBlockInfo:
    """Texture metadata found by the extractor's independent DAT walker."""

    block_index: int
    block_offset: int
    block_size: int
    block_name: str
    texture_name: str
    flag: int
    texture_format: str
    width: int
    height: int
    payload_offset: int
    payload_size: int


# The decoders below are vectorised with the same integer arithmetic as the per-pixel loops
# they replaced (kept in tests/test_texture_decoders.py as the reference), so every decoded
# byte is identical. Build validation decodes each 4x replacement, which the loops made the
# largest part of Build.


def _rgb565(values: np.ndarray) -> np.ndarray:
    """RGB565 words to 8-bit RGB, replicating the high bits into the low ones."""
    values = values.astype(np.int32)
    r = (values >> 11) & 0x1F
    g = (values >> 5) & 0x3F
    b = values & 0x1F
    return np.stack(((r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2)), axis=-1)


def decode_dxt(data: bytes, width: int, height: int, dxt3: bool) -> Image.Image:
    blocks_x = max(1, math.ceil(width / 4))
    blocks_y = max(1, math.ceil(height / 4))
    block_bytes = 16 if dxt3 else 8
    expected = blocks_x * blocks_y * block_bytes
    if len(data) < expected:
        raise ValueError(f"DXT payload is short: expected {expected}, found {len(data)}")

    blocks = np.frombuffer(data, dtype=np.uint8, count=expected).reshape(-1, block_bytes)
    colour = blocks[:, 8:] if dxt3 else blocks
    c0 = colour[:, 0].astype(np.int32) | (colour[:, 1].astype(np.int32) << 8)
    c1 = colour[:, 2].astype(np.int32) | (colour[:, 3].astype(np.int32) << 8)
    indices = np.ascontiguousarray(colour[:, 4:8]).view("<u4").reshape(-1)
    p0, p1 = _rgb565(c0), _rgb565(c1)
    # DXT3 always uses four opaque colours; DXT1 does when c0 > c1, else three plus transparent.
    four = np.ones(len(c0), dtype=bool) if dxt3 else c0 > c1
    four_rgb = four[:, None]
    palette = np.empty((len(c0), 4, 4), dtype=np.uint8)
    palette[:, :, 3] = 255
    palette[:, 0, :3] = p0
    palette[:, 1, :3] = p1
    palette[:, 2, :3] = np.where(four_rgb, (2 * p0 + p1) // 3, (p0 + p1) // 2)
    palette[:, 3, :3] = np.where(four_rgb, (p0 + 2 * p1) // 3, 0)
    palette[:, 3, 3] = np.where(four, 255, 0)

    # Pixel k of a block (row-major within the 4x4) uses index bits 2k..2k+1.
    selectors = (indices[:, None] >> (2 * np.arange(16, dtype=np.uint32))) & 3
    pixels = palette[np.arange(len(c0))[:, None], selectors]
    if dxt3:
        explicit = blocks[:, :8]
        alpha4 = np.empty((len(c0), 16), dtype=np.uint8)
        alpha4[:, 0::2] = explicit & 0x0F
        alpha4[:, 1::2] = explicit >> 4
        pixels[:, :, 3] = alpha4 * 17

    image = (
        pixels.reshape(blocks_y, blocks_x, 4, 4, 4)
        .transpose(0, 2, 1, 3, 4)
        .reshape(blocks_y * 4, blocks_x * 4, 4)[:height, :width]
    )
    return Image.frombytes("RGBA", (width, height), np.ascontiguousarray(image).tobytes())


def decode_indexed(
    data: bytes | memoryview,
    palette_start: int,
    pixels_start: int,
    width: int,
    height: int,
    bit_count: int = 8,
    palette_entry_bits: int = 32,
) -> Image.Image:
    palette_entries = 1 << bit_count
    if palette_entry_bits not in {16, 32}:
        raise ValueError(f"Unsupported indexed palette entry depth: {palette_entry_bits}")
    palette_entry_bytes = palette_entry_bits // 8
    palette_size = palette_entries * palette_entry_bytes
    pixel_count = width * height
    encoded_size = (pixel_count * bit_count + 7) // 8
    if palette_start + palette_size > len(data) or pixels_start + encoded_size > len(data):
        raise ValueError("Indexed texture does not fit inside its block")
    palette = np.frombuffer(data, dtype=np.uint8, count=palette_size, offset=palette_start)
    encoded = np.frombuffer(data, dtype=np.uint8, count=encoded_size, offset=pixels_start)
    if palette_entry_bits == 32:
        # BGRA entries. Preserve the stored alpha byte: collapsing non-zero values to 255
        # makes previews convenient but destroys the parity a safe indexed encoder needs.
        colours = palette.reshape(palette_entries, 4)[:, [2, 1, 0, 3]]
    else:
        value = palette.view("<u2").astype(np.int32)
        b5, g5, r5 = value & 0x1F, (value >> 5) & 0x1F, (value >> 10) & 0x1F
        colours = np.stack(
            (
                (r5 << 3) | (r5 >> 2),
                (g5 << 3) | (g5 >> 2),
                (b5 << 3) | (b5 >> 2),
                np.where(value & 0x8000, 255, 0),
            ),
            axis=-1,
        ).astype(np.uint8)
    if bit_count == 8:
        palette_indices = encoded[:pixel_count]
    else:
        # Two pixels per byte, low nibble first.
        palette_indices = np.empty(pixel_count, dtype=np.uint8)
        palette_indices[0::2] = encoded[: (pixel_count + 1) // 2] & 0x0F
        palette_indices[1::2] = encoded[: pixel_count // 2] >> 4
    return Image.frombytes("RGBA", (width, height), colours[palette_indices].tobytes())


def decode_direct(
    data: bytes | memoryview,
    pixels_start: int,
    width: int,
    height: int,
    bit_count: int,
) -> Image.Image:
    pixel_count = width * height
    encoded_size = pixel_count * (bit_count // 8)
    if pixels_start + encoded_size > len(data):
        raise ValueError("Direct-color texture does not fit inside its block")
    encoded = np.frombuffer(data, dtype=np.uint8, count=encoded_size, offset=pixels_start)
    rgba = np.empty((pixel_count, 4), dtype=np.uint8)
    if bit_count == 16:
        rgba[:, :3] = _rgb565(encoded.view("<u2"))
        rgba[:, 3] = 255
    elif bit_count == 24:
        rgba[:, :3] = encoded.reshape(pixel_count, 3)[:, ::-1]  # stored BGR
        rgba[:, 3] = 255
    else:
        rgba[:] = encoded.reshape(pixel_count, 4)[:, [2, 1, 0, 3]]  # stored BGRA
    return Image.frombytes("RGBA", (width, height), rgba.tobytes())


def inspect_texture(
    data: bytes,
    start: int,
    block_end: int,
    *,
    block_index: int,
    block_offset: int,
    block_size: int,
    block_name: str,
) -> TextureBlockInfo | None:
    """Validate and describe a supported image block without decoding its pixels."""

    if start + 29 > block_end:
        return None
    flag = data[start]
    if flag not in {0x01, 0x05, 0x81, 0x91, 0xA1, 0xB1}:
        return None
    raw_name = data[start + 1 : start + 17].split(b"\0", 1)[0]
    texture_name = raw_name.decode("ascii", errors="replace").strip() or "unnamed"
    width, height = struct.unpack_from("<ii", data, start + 21)
    if width <= 0 or height <= 0 or width > 4096 or height > 4096:
        return None

    bit_count = struct.unpack_from("<H", data, start + 31)[0]
    palette_entry_bits = struct.unpack_from("<I", data, start + 53)[0]
    if flag == 0xB1:
        if bit_count not in {4, 8, 16, 24, 32}:
            return None
        # B1 carries the normal packed 57-byte texture header followed by one
        # four-byte field before its pixels.  The old +64 offset skipped the
        # first three palette bytes and treated alignment padding as pixels.
        payload_offset = start + B1_PIXEL_PAYLOAD_OFFSET
        if bit_count in {4, 8}:
            if palette_entry_bits != 32:
                return None
            palette_size = (1 << bit_count) * 4
            index_size = (width * height * bit_count + 7) // 8
            payload_size = palette_size + index_size
            texture_format = f"INDEX{bit_count}"
        else:
            payload_size = width * height * (bit_count // 8)
            texture_format = f"BGR{bit_count}"
        if payload_offset + payload_size > block_end:
            raise ValueError(f"Indexed texture {texture_name} does not fit inside its block")
    elif flag in {0x01, 0x91}:
        if bit_count != 8:
            return None
        if palette_entry_bits not in {16, 32}:
            return None
        palette_size = 256 * (palette_entry_bits // 8)
        payload_offset = start + INDEXED_PIXEL_PAYLOAD_OFFSET
        payload_size = palette_size + width * height
        if payload_offset + payload_size > block_end:
            raise ValueError(f"Indexed texture {texture_name} does not fit inside its block")
        texture_format = f"INDEX8_PAL{palette_entry_bits}"
    elif flag == 0x05:
        if bit_count != 8 or palette_entry_bits != 32:
            return None
        payload_offset = start + INDEXED_PIXEL_PAYLOAD_OFFSET
        payload_size = 1024 + width * height + FLAG05_AUXILIARY_SIZE
        if payload_offset + payload_size > block_end:
            raise ValueError(
                f"0x05 indexed texture {texture_name} does not fit inside its block"
            )
        texture_format = "INDEX8_AUX5888"
    elif flag == 0x81:
        if bit_count not in {8, 32} or palette_entry_bits != 32:
            return None
        payload_offset = start + INDEXED_PIXEL_PAYLOAD_OFFSET
        primary_size = 1024 + width * height if bit_count == 8 else width * height * 4
        dxt_header = payload_offset + primary_size
        if dxt_header + 12 > block_end:
            raise ValueError(
                f"Indexed-plus-DXT texture {texture_name} is missing its DXT header"
            )
        dds_type = data[dxt_header : dxt_header + 4]
        dds_size = struct.unpack_from("<I", data, dxt_header + 4)[0]
        if dds_type != b"3TXD":
            return None
        payload_size = primary_size + 12 + dds_size
        if payload_offset + payload_size > block_end:
            raise ValueError(
                f"Indexed-plus-DXT texture {texture_name} does not fit inside its block"
            )
        texture_format = "INDEX8_DXT3" if bit_count == 8 else "BGR32_DXT3"
    else:
        if start + 64 == block_end and data[start + 57 : block_end] == bytes(7):
            return TextureBlockInfo(
                block_index=block_index,
                block_offset=block_offset,
                block_size=block_size,
                block_name=block_name,
                texture_name=texture_name,
                flag=flag,
                texture_format="EMPTY_A1",
                width=width,
                height=height,
                payload_offset=block_end,
                payload_size=0,
            )
        if start + 69 > block_end:
            return None
        dds_type = data[start + 57 : start + 61]
        payload_size = struct.unpack_from("<I", data, start + 61)[0]
        payload_offset = start + 69
        if payload_offset + payload_size > block_end:
            raise ValueError(f"Texture {texture_name} payload extends past its DAT block")
        if dds_type == b"3TXD":
            texture_format = "DXT3"
        elif dds_type == b"1TXD":
            texture_format = "DXT1"
        else:
            return None

    return TextureBlockInfo(
        block_index=block_index,
        block_offset=block_offset,
        block_size=block_size,
        block_name=block_name,
        texture_name=texture_name,
        flag=flag,
        texture_format=texture_format,
        width=width,
        height=height,
        payload_offset=payload_offset,
        payload_size=payload_size,
    )


def scan_texture_blocks(data: bytes) -> list[TextureBlockInfo]:
    """Walk a DAT without using the writer and return supported texture offsets.

    This deliberately duplicates the container walk instead of importing or calling
    ``dat_writer``. Gate Zero 0b depends on these being separate implementations.
    """

    records: list[TextureBlockInfo] = []
    offset = 0
    block_index = 0
    while offset + BLOCK_HEADER_SIZE <= len(data):
        block_name = data[offset : offset + 4].decode("ascii", errors="replace").rstrip("\0")
        packed = struct.unpack_from("<I", data, offset + 4)[0]
        block_type = packed & 0x7F
        next_units = (packed >> 7) & 0x7FFFF
        if next_units == 0:
            break
        block_size = next_units * 16
        block_end = offset + block_size
        if block_size < 16 or block_end > len(data):
            raise ValueError(f"Invalid DAT block {block_index} at byte {offset}")
        if block_type == IMAGE_BLOCK_TYPE:
            parsed = inspect_texture(
                data,
                offset + BLOCK_HEADER_SIZE + BLOCK_PADDING,
                block_end,
                block_index=block_index,
                block_offset=offset,
                block_size=block_size,
                block_name=block_name,
            )
            if parsed is not None:
                records.append(parsed)
        offset = block_end
        block_index += 1
    return records


def parse_texture(data: bytes, start: int, block_end: int) -> tuple[str, str, int, int, Image.Image] | None:
    if start + 29 > block_end:
        return None
    flag = data[start]
    if flag not in {0x01, 0x05, 0x81, 0x91, 0xA1, 0xB1}:
        return None
    raw_name = data[start + 1 : start + 17].split(b"\0", 1)[0]
    texture_name = raw_name.decode("ascii", errors="replace").strip() or "unnamed"
    width, height = struct.unpack_from("<ii", data, start + 21)
    if width <= 0 or height <= 0 or width > 4096 or height > 4096:
        return None
    bit_count = struct.unpack_from("<H", data, start + 31)[0]
    palette_entry_bits = struct.unpack_from("<I", data, start + 53)[0]
    bounded_data = memoryview(data)[:block_end]
    if flag == 0xB1:
        if bit_count not in {4, 8, 16, 24, 32}:
            return None
        if bit_count in {4, 8}:
            if palette_entry_bits != 32:
                return None
            palette_start = start + B1_PIXEL_PAYLOAD_OFFSET
            pixels_start = palette_start + (1 << bit_count) * 4
            image = decode_indexed(
                bounded_data, palette_start, pixels_start, width, height, bit_count
            )
            texture_format = f"INDEX{bit_count}"
        else:
            image = decode_direct(
                bounded_data, start + B1_PIXEL_PAYLOAD_OFFSET, width, height, bit_count
            )
            texture_format = f"BGR{bit_count}"
        return texture_name, texture_format, width, height, image
    if flag in {0x01, 0x05, 0x81, 0x91}:
        if flag != 0x81 and bit_count != 8:
            return None
        if flag == 0x81 and bit_count not in {8, 32}:
            return None
        if flag in {0x01, 0x91} and palette_entry_bits not in {16, 32}:
            return None
        if flag == 0x05 and palette_entry_bits != 32:
            return None
        if flag == 0x81 and palette_entry_bits != 32:
            return None
        palette_start = start + INDEXED_PIXEL_PAYLOAD_OFFSET
        if flag == 0x81 and bit_count == 32:
            pixels_start = palette_start
            image = decode_direct(bounded_data, pixels_start, width, height, bit_count)
        else:
            palette_size = 256 * (palette_entry_bits // 8)
            pixels_start = palette_start + palette_size
            image = decode_indexed(
                bounded_data,
                palette_start,
                pixels_start,
                width,
                height,
                palette_entry_bits=palette_entry_bits,
            )
        if flag == 0x81:
            primary_size = width * height if bit_count == 8 else width * height * 4
            dxt_header = pixels_start + primary_size
            if dxt_header + 12 > block_end or data[dxt_header : dxt_header + 4] != b"3TXD":
                return None
            dds_size = struct.unpack_from("<I", data, dxt_header + 4)[0]
            if dxt_header + 12 + dds_size > block_end:
                raise ValueError(
                    f"Indexed-plus-DXT texture {texture_name} extends past its DAT block"
                )
            texture_format = "INDEX8_DXT3" if bit_count == 8 else "BGR32_DXT3"
        elif flag == 0x05:
            auxiliary_end = pixels_start + width * height + FLAG05_AUXILIARY_SIZE
            if auxiliary_end > block_end:
                raise ValueError(
                    f"0x05 indexed texture {texture_name} extends past its DAT block"
                )
            texture_format = "INDEX8_AUX5888"
        else:
            texture_format = f"INDEX8_PAL{palette_entry_bits}"
        return texture_name, texture_format, width, height, image

    if start + 64 == block_end and data[start + 57 : block_end] == bytes(7):
        return texture_name, "EMPTY_A1", width, height, Image.new(
            "RGBA", (width, height), (0, 0, 0, 0)
        )

    dds_type = data[start + 57 : start + 61].decode("ascii", errors="replace")
    dds_size = struct.unpack_from("<I", data, start + 61)[0]
    pixels_start = start + 69
    pixels_end = pixels_start + dds_size
    if pixels_end > block_end:
        raise ValueError(f"Texture {texture_name} payload extends past its DAT block")
    if dds_type == "3TXD":
        return texture_name, "DXT3", width, height, decode_dxt(data[pixels_start:pixels_end], width, height, True)
    if dds_type == "1TXD":
        return texture_name, "DXT1", width, height, decode_dxt(data[pixels_start:pixels_end], width, height, False)
    return None


def safe_name(value: str) -> str:
    cleaned = re.sub(r"[^A-Za-z0-9_.-]+", "_", value).strip("._")
    return cleaned or "unnamed"


def extract(
    dat_path: Path,
    output_dir: Path,
    *,
    block_indices: Collection[int] | None = None,
    write_contact_sheet: bool = True,
    source_sha256: str | None = None,
    source_mtime_ns: int | None = None,
) -> list[TextureInfo]:
    """Decode selected texture blocks and write a deterministic extraction manifest.

    Catalog/Lab preview keeps the historical all-texture contact sheet. The broad pack
    workflow can request only enhancement-eligible blocks and defer contact sheets,
    avoiding tens of thousands of review images that are never opened.
    """
    data = dat_path.read_bytes()
    selected = None if block_indices is None else set(block_indices)
    texture_dir = output_dir / "textures"
    texture_dir.mkdir(parents=True, exist_ok=True)
    records: list[TextureInfo] = []
    offset = 0
    block_index = 0
    while offset + BLOCK_HEADER_SIZE <= len(data):
        block_name = data[offset : offset + 4].decode("ascii", errors="replace").rstrip("\0")
        packed = struct.unpack_from("<I", data, offset + 4)[0]
        block_type = packed & 0x7F
        next_units = (packed >> 7) & 0x7FFFF
        if next_units == 0:
            break
        block_size = next_units * 16
        block_end = offset + block_size
        if block_size < 16 or block_end > len(data):
            raise ValueError(f"Invalid DAT block {block_index} at byte {offset}")
        if block_type == IMAGE_BLOCK_TYPE and (selected is None or block_index in selected):
            start = offset + BLOCK_HEADER_SIZE + BLOCK_PADDING
            try:
                parsed = parse_texture(data, start, block_end)
            except ValueError as error:
                print(f"Skipping image block {block_index}: {error}")
                parsed = None
            if parsed:
                texture_name, texture_format, width, height, image = parsed
                filename = f"{block_index:04d}_{safe_name(texture_name)}_{width}x{height}.png"
                image.save(texture_dir / filename, compress_level=1)
                records.append(
                    TextureInfo(
                        block_index=block_index,
                        block_offset=offset,
                        block_size=block_size,
                        block_name=block_name,
                        texture_name=texture_name,
                        flag=f"0x{data[start]:02X}",
                        texture_format=texture_format,
                        width=width,
                        height=height,
                        output_file=f"textures/{filename}",
                    )
                )
        offset = block_end
        block_index += 1

    manifest = {
        "source_dat": str(dat_path.resolve()),
        "source_size": len(data),
        "source_sha256": source_sha256 or hashlib.sha256(data).hexdigest(),
        "source_mtime_ns": source_mtime_ns if source_mtime_ns is not None else dat_path.stat().st_mtime_ns,
        "selection": "all" if selected is None else "selected",
        "texture_count": len(records),
        "textures": [asdict(record) for record in records],
    }
    output_dir.mkdir(parents=True, exist_ok=True)
    (output_dir / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    contact_sheet = output_dir / "contact-sheet.png"
    if write_contact_sheet:
        make_contact_sheet(output_dir, records)
    else:
        contact_sheet.unlink(missing_ok=True)
    return records


def make_contact_sheet(output_dir: Path, records: list[TextureInfo]) -> None:
    if not records:
        return
    columns = 5
    cell_width, cell_height = 210, 245
    rows = math.ceil(len(records) / columns)
    sheet = Image.new("RGB", (columns * cell_width, rows * cell_height), "#202228")
    draw = ImageDraw.Draw(sheet)
    for index, record in enumerate(records):
        x = (index % columns) * cell_width
        y = (index // columns) * cell_height
        image = Image.open(output_dir / record.output_file).convert("RGBA")
        checker = Image.new("RGB", image.size, "#777777")
        checker.paste(image, mask=image.getchannel("A"))
        checker.thumbnail((190, 190), Image.Resampling.NEAREST)
        image_x = x + (cell_width - checker.width) // 2
        sheet.paste(checker, (image_x, y + 8))
        draw.text((x + 8, y + 202), f"#{record.block_index} {record.texture_name[:22]}", fill="white")
        draw.text((x + 8, y + 219), f"{record.width}x{record.height} {record.texture_format}", fill="#b8c2d8")
    sheet.save(output_dir / "contact-sheet.png")


def main() -> None:
    parser = argparse.ArgumentParser(description="Extract supported textures from one original FFXI DAT.")
    parser.add_argument("dat", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    records = extract(args.dat, args.output)
    print(f"Extracted {len(records)} textures to {args.output.resolve()}")


if __name__ == "__main__":
    main()
