"""The vectorised texture decoders must reproduce the original per-pixel loops byte for byte."""
from __future__ import annotations

import math
import random
import struct

import pytest
from PIL import Image

from ffxi_texture_lab.extract_dat import decode_direct, decode_dxt, decode_indexed


# --- Reference: the per-pixel implementations the vectorised decoders replaced. ---

def _reference_rgb565(value: int) -> tuple[int, int, int]:
    r = (value >> 11) & 0x1F
    g = (value >> 5) & 0x3F
    b = value & 0x1F
    return ((r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2))


def _reference_palette(c0: int, c1: int, force_four_colors: bool) -> list[tuple[int, int, int, int]]:
    p0 = _reference_rgb565(c0)
    p1 = _reference_rgb565(c1)
    if force_four_colors or c0 > c1:
        p2 = tuple((2 * p0[i] + p1[i]) // 3 for i in range(3))
        p3 = tuple((p0[i] + 2 * p1[i]) // 3 for i in range(3))
        return [(*p0, 255), (*p1, 255), (*p2, 255), (*p3, 255)]
    p2 = tuple((p0[i] + p1[i]) // 2 for i in range(3))
    return [(*p0, 255), (*p1, 255), (*p2, 255), (0, 0, 0, 0)]


def _reference_decode_dxt(data: bytes, width: int, height: int, dxt3: bool) -> Image.Image:
    out = bytearray(width * height * 4)
    blocks_x = max(1, math.ceil(width / 4))
    blocks_y = max(1, math.ceil(height / 4))
    source = 0
    for block_y in range(blocks_y):
        for block_x in range(blocks_x):
            alpha = data[source : source + 8] if dxt3 else None
            source += 8 if dxt3 else 0
            c0, c1, indices = struct.unpack_from("<HHI", data, source)
            source += 8
            palette = _reference_palette(c0, c1, force_four_colors=dxt3)
            for pixel_y in range(4):
                for pixel_x in range(4):
                    x = block_x * 4 + pixel_x
                    y = block_y * 4 + pixel_y
                    if x >= width or y >= height:
                        continue
                    pixel_index = pixel_y * 4 + pixel_x
                    color_index = (indices >> (pixel_index * 2)) & 0x3
                    r, g, b, a = palette[color_index]
                    if alpha is not None:
                        packed_alpha = alpha[pixel_index // 2]
                        alpha4 = (packed_alpha & 0x0F) if pixel_index % 2 == 0 else (packed_alpha >> 4)
                        a = alpha4 * 17
                    destination = (y * width + x) * 4
                    out[destination : destination + 4] = bytes((r, g, b, a))
    return Image.frombytes("RGBA", (width, height), bytes(out))


def _reference_decode_indexed(data, palette_start, pixels_start, width, height, bit_count, palette_entry_bits):
    palette_entry_bytes = palette_entry_bits // 8
    palette = data[palette_start : palette_start + (1 << bit_count) * palette_entry_bytes]
    pixel_count = width * height
    encoded = data[pixels_start : pixels_start + (pixel_count * bit_count + 7) // 8]
    rgba = bytearray(pixel_count * 4)
    for index in range(pixel_count):
        if bit_count == 8:
            palette_index = encoded[index]
        else:
            packed = encoded[index // 2]
            palette_index = (packed & 0x0F) if index % 2 == 0 else (packed >> 4)
        palette_offset = palette_index * palette_entry_bytes
        if palette_entry_bits == 32:
            b, g, r, a = palette[palette_offset : palette_offset + 4]
        else:
            value = struct.unpack_from("<H", palette, palette_offset)[0]
            b5, g5, r5 = value & 0x1F, (value >> 5) & 0x1F, (value >> 10) & 0x1F
            b, g, r = (b5 << 3) | (b5 >> 2), (g5 << 3) | (g5 >> 2), (r5 << 3) | (r5 >> 2)
            a = 255 if value & 0x8000 else 0
        rgba[index * 4 : index * 4 + 4] = bytes((r, g, b, a))
    return Image.frombytes("RGBA", (width, height), bytes(rgba))


def _reference_decode_direct(data, pixels_start, width, height, bit_count):
    pixel_count = width * height
    encoded = data[pixels_start : pixels_start + pixel_count * (bit_count // 8)]
    rgba = bytearray(pixel_count * 4)
    for index in range(pixel_count):
        if bit_count == 16:
            r, g, b = _reference_rgb565(struct.unpack_from("<H", encoded, index * 2)[0])
            a = 255
        elif bit_count == 24:
            b, g, r = encoded[index * 3 : index * 3 + 3]
            a = 255
        else:
            b, g, r, a = encoded[index * 4 : index * 4 + 4]
        rgba[index * 4 : index * 4 + 4] = bytes((r, g, b, a))
    return Image.frombytes("RGBA", (width, height), bytes(rgba))


# --- Comparisons on random payloads, including sizes that do not fill whole 4x4 blocks. ---

SIZES = [(1, 1), (2, 3), (4, 4), (5, 7), (8, 8), (13, 6), (64, 32)]


def _random_bytes(rng: random.Random, count: int) -> bytes:
    return bytes(rng.getrandbits(8) for _ in range(count))


@pytest.mark.parametrize("dxt3", [False, True])
@pytest.mark.parametrize("size", SIZES)
def test_dxt_decoder_matches_the_per_pixel_reference(dxt3: bool, size: tuple[int, int]) -> None:
    rng = random.Random(f"{dxt3}-{size}")
    width, height = size
    blocks = max(1, math.ceil(width / 4)) * max(1, math.ceil(height / 4))
    data = bytearray(_random_bytes(rng, blocks * (16 if dxt3 else 8) + 5))  # trailing bytes ignored
    if not dxt3:
        # Make sure both DXT1 modes occur: c0 <= c1 selects the transparent three-colour mode.
        struct.pack_into("<HH", data, 0, 100, 200)
    expected = _reference_decode_dxt(bytes(data), width, height, dxt3)
    assert decode_dxt(bytes(data), width, height, dxt3).tobytes() == expected.tobytes()


def test_dxt_decoder_still_rejects_a_short_payload() -> None:
    with pytest.raises(ValueError, match="DXT payload is short"):
        decode_dxt(bytes(15), 8, 4, False)


@pytest.mark.parametrize("bit_count", [4, 8])
@pytest.mark.parametrize("palette_entry_bits", [16, 32])
@pytest.mark.parametrize("size", [(1, 1), (3, 3), (5, 2), (16, 9)])
def test_indexed_decoder_matches_the_per_pixel_reference(bit_count, palette_entry_bits, size) -> None:
    rng = random.Random(f"{bit_count}-{palette_entry_bits}-{size}")
    width, height = size
    palette_size = (1 << bit_count) * palette_entry_bits // 8
    encoded_size = (width * height * bit_count + 7) // 8
    data = _random_bytes(rng, 7 + palette_size + encoded_size + 3)
    arguments = (data, 7, 7 + palette_size, width, height, bit_count, palette_entry_bits)
    expected = _reference_decode_indexed(*arguments)
    assert decode_indexed(*arguments).tobytes() == expected.tobytes()
    assert decode_indexed(memoryview(data), *arguments[1:]).tobytes() == expected.tobytes()


@pytest.mark.parametrize("bit_count", [16, 24, 32])
@pytest.mark.parametrize("size", [(1, 1), (3, 5), (16, 9)])
def test_direct_decoder_matches_the_per_pixel_reference(bit_count, size) -> None:
    rng = random.Random(f"{bit_count}-{size}")
    width, height = size
    data = _random_bytes(rng, 11 + width * height * bit_count // 8 + 2)
    expected = _reference_decode_direct(data, 11, width, height, bit_count)
    assert decode_direct(data, 11, width, height, bit_count).tobytes() == expected.tobytes()
