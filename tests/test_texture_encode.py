from __future__ import annotations

import struct
import unittest

from ffxi_texture_lab.dat_writer import DatFile, DatFormatError
from ffxi_texture_lab.extract_dat import TextureBlockInfo, parse_texture, scan_texture_blocks
from pathlib import Path

from ffxi_texture_lab.texture_encode import (
    MAX_DAT_BLOCK_SIZE,
    DdsImage,
    build_dxt_replacement,
    dxt_replacement_block_size,
    dxt_replacement_fits,
    dxt_row_pitch,
    parse_dds,
    texconv_dxt_command,
    validate_replacement_header,
)


# Exact 85-byte headers read from a game client on 2026-09-13.
# Pixel payloads below are synthetic; no game installation is required by tests.
# ROM/0/1.DAT SHA256 b3ecf0e59b9da9aa27f01bd9a2cb2aa8bf163a849506d9a30a60dff134666483.
# ROM/96/70.DAT SHA256 f5a5ddd0692ddf6423aa138795199b7b3e4c83581415e7394d7bd4d13fe4ccf5.
# ROM/96/110.DAT SHA256 08d17ddc27cbb21ecefb3218af22bb3350ac5efb3224cbac96f49aeff66f4197.
# ROM/96/115.DAT SHA256 cfc89e7bf51cb03d5487cd7984e93799ac8ff86c239cdd3d6bc32670b1ccc3d2.
REAL_A1_HEADERS = {
    "dxt1-32": "79756269201300000000000000000000a16d656e7520202020797562692020202028000000200000002000000001000400000000000000000000000000000000000000000010000000315458440002000040000000",  # ROM/0/1, block 29
    "dxt1-64": "62757474204300000000000000000000a16d656e7520202020627574746f6e746f28000000400000004000000001000400000000000000000000000000000000000000000010000000315458440008000080000000",  # ROM/0/1, block 6
    "dxt3-32": "74725f67202300000000000000000000a174696d202020202074725f6732315f3328000000200000002000000001000800000000000000000000000000000000000000000020000000335458440004000080000000",  # ROM/96/70, block 1
    "dxt3-landscape": "676c5f6d200301000000000000000000a174696d2020202020676c5f6d68315f3128000000800000004000000001000800000000000000000000000000000000000000000020000000335458440020000000020000",  # ROM/96/110, block 1
    "dxt3-portrait": "676c5f62200304000000000000000000a174696d2020202020676c5f626f315f3128000000800000000001000001000800000000000000000000000000000000000000000020000000335458440080000000020000",  # ROM/96/115, block 2
}


def real_header_fixture(name: str) -> bytes:
    header = bytes.fromhex(REAL_A1_HEADERS[name])
    assert len(header) == 85
    size = ((struct.unpack_from("<I", header, 4)[0] >> 7) & 0x7FFFF) * 16
    return header + bytes(size - len(header))


def make_dxt1_block() -> bytes:
    raw = bytearray(96)
    raw[:4] = b"tex\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0xA1
    raw[start + 1 : start + 5] = b"test"
    struct.pack_into("<IiiHH", raw, start + 17, 40, 4, 4, 1, 4)
    raw[start + 57 : start + 61] = b"1TXD"
    struct.pack_into("<II", raw, start + 61, 8, 8)
    return bytes(raw)


def make_empty_a1_block() -> bytes:
    raw = bytearray(80)
    raw[:4] = b"nil\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0xA1
    raw[start + 1 : start + 17] = b"tim     empty   "
    struct.pack_into("<IiiHH", raw, start + 17, 40, 64, 64, 1, 8)
    struct.pack_into("<I", raw, start + 53, 32)
    return bytes(raw)


def make_b1_index8_block() -> bytes:
    raw = bytearray(1120)
    raw[:4] = b"idx\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0xB1
    raw[start + 1 : start + 17] = b"model   indexed "
    struct.pack_into("<IiiHH", raw, start + 17, 40, 4, 4, 1, 8)
    struct.pack_into("<I", raw, start + 53, 32)
    struct.pack_into("<I", raw, start + 57, 1)

    palette_start = start + 61
    raw[palette_start : palette_start + 4] = bytes((3, 2, 1, 64))
    raw[palette_start + 4 : palette_start + 8] = bytes((30, 20, 10, 128))
    indices_start = palette_start + 1024
    raw[indices_start : indices_start + 16] = bytes([0, 1] * 8)
    return bytes(raw)


def make_index8_dxt3_block() -> bytes:
    raw = bytearray(1152)
    raw[:4] = b"cmb\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0x81
    raw[start + 1 : start + 17] = b"model   combo   "
    struct.pack_into("<IiiHH", raw, start + 17, 40, 4, 4, 1, 8)
    struct.pack_into("<I", raw, start + 53, 32)
    palette_start = start + 57
    raw[palette_start : palette_start + 4] = bytes((3, 2, 1, 64))
    indices_start = palette_start + 1024
    raw[indices_start : indices_start + 16] = bytes([0] * 16)
    dxt_header = indices_start + 16
    raw[dxt_header : dxt_header + 4] = b"3TXD"
    struct.pack_into("<II", raw, dxt_header + 4, 16, 256)
    raw[dxt_header + 12 : dxt_header + 28] = bytes(range(16))
    return bytes(raw)


class TextureEncodeTests(unittest.TestCase):
    def test_real_headers_write_literal_pitches_at_all_scales(self) -> None:
        cases = [
            ("dxt1-32", (0x0040, 0x0080, 0x00C0, 0x0100)),
            ("dxt1-64", (0x0080, 0x0100, 0x0180, 0x0200)),
            ("dxt3-32", (0x0080, 0x0100, 0x0180, 0x0200)),
            ("dxt3-landscape", (0x0200, 0x0400, 0x0600, 0x0800)),
            ("dxt3-portrait", (0x0200, 0x0400, 0x0600, 0x0800)),
        ]
        for name, pitches in cases:
            raw = real_header_fixture(name)
            document = DatFile.from_bytes(raw)
            texture = scan_texture_blocks(raw)[0]
            for scale, expected in enumerate(pitches, 1):
                with self.subTest(name=name, scale=scale):
                    width, height = texture.width * scale, texture.height * scale
                    payload_size = (width // 4) * (height // 4) * (8 if texture.texture_format == "DXT1" else 16)
                    dds = DdsImage(width, height, 1, texture.texture_format, bytes(payload_size))
                    result = build_dxt_replacement(document.blocks[0], texture, dds)
                    self.assertEqual(struct.unpack_from("<H", result, 81)[0], expected)
                    self.assertEqual(result[85:85 + payload_size], dds.payload)
                    allowed = set(range(4, 8)) | set(range(37, 45)) | set(range(77, 83))
                    for offset in set(range(85)) - allowed:
                        self.assertEqual(result[offset], raw[offset], f"header byte {offset}")
                    self.assertEqual(result[83:85], raw[83:85])
                    self.assertEqual(scan_texture_blocks(result)[0].width, width)
                    if scale == 1:
                        self.assertEqual(result, raw)

    def test_pitch_small_and_rectangular_destinations(self) -> None:
        # DXT1 rectangles are derived from a real square header, not claimed originals.
        for fmt, name, cases in [
            ("DXT1", "dxt1-32", [(1, 4, 8), (5, 8, 16), (8, 16, 16), (16, 8, 32), (32, 64, 64), (64, 32, 128)]),
            ("DXT3", "dxt3-32", [(1, 4, 16), (5, 8, 32), (8, 16, 32), (16, 8, 64), (32, 64, 128), (64, 32, 256)]),
        ]:
            raw = real_header_fixture(name)
            doc = DatFile.from_bytes(raw)
            texture = scan_texture_blocks(raw)[0]
            for width, height, expected in cases:
                with self.subTest(fmt=fmt, width=width, height=height):
                    payload = bytes(expected * max(1, (height + 3) // 4))
                    result = build_dxt_replacement(doc.blocks[0], texture, DdsImage(width, height, 1, fmt, payload))
                    self.assertEqual(struct.unpack_from("<H", result, 81)[0], expected)

    def test_each_bad_pitch_byte_rejected_even_when_pixels_decode_identically(self) -> None:
        from ffxi_texture_lab.m2_pack import _validate_rebuilt

        for name in ("dxt1-32", "dxt1-64", "dxt3-32", "dxt3-landscape", "dxt3-portrait"):
            raw = real_header_fixture(name)
            doc = DatFile.from_bytes(raw)
            for offset in (81, 82):
                with self.subTest(name=name, offset=offset):
                    malformed = bytearray(raw)
                    malformed[offset] ^= 1
                    malformed = bytes(malformed)
                    self.assertEqual(malformed[85:], raw[85:])
                    good = parse_texture(raw, 16, len(raw))
                    bad = parse_texture(malformed, 16, len(malformed))
                    self.assertEqual(good[:4], bad[:4])
                    self.assertEqual(good[4].tobytes(), bad[4].tobytes())
                    with self.assertRaisesRegex(DatFormatError, "pitch at \\+81/\\+82"):
                        validate_replacement_header(raw, malformed)
                    with self.assertRaisesRegex(DatFormatError, "pitch at \\+81/\\+82"):
                        _validate_rebuilt(doc, malformed, {0})

    def test_pitch_guard_preserves_adjacent_bytes(self) -> None:
        raw = real_header_fixture("dxt3-32")
        for offset in (83, 84):
            modified = bytearray(raw)
            modified[offset] = 0xA5
            with self.assertRaisesRegex(DatFormatError, f"offset \\+{offset} changed"):
                validate_replacement_header(raw, modified)

    def test_pitch_range_is_checked_before_uint16_write(self) -> None:
        self.assertEqual(dxt_row_pitch(16380, "DXT3"), 65520)
        self.assertEqual(dxt_row_pitch(32764, "DXT1"), 65528)
        raw = real_header_fixture("dxt3-32")
        texture = scan_texture_blocks(raw)[0]
        with self.assertRaisesRegex(DatFormatError, "exceeds the uint16"):
            build_dxt_replacement(DatFile.from_bytes(raw).blocks[0], texture, DdsImage(16381, 4, 1, "DXT3", b""))
        self.assertFalse(dxt_replacement_fits(16381, 4, "DXT3"))
        with self.assertRaisesRegex(DatFormatError, "exceeds the uint16"):
            dxt_row_pitch(32765, "DXT1")

    def test_exact_empty_a1_signature_is_a_protected_placeholder(self) -> None:
        raw = make_empty_a1_block()

        scanned = scan_texture_blocks(raw)

        self.assertEqual(len(scanned), 1)
        self.assertEqual(scanned[0].texture_format, "EMPTY_A1")
        self.assertEqual(scanned[0].payload_size, 0)
        parsed = parse_texture(raw, 16, len(raw))
        self.assertIsNotNone(parsed)
        assert parsed is not None
        self.assertEqual(parsed[1], "EMPTY_A1")
        self.assertEqual(parsed[4].getbbox(), None)

    def test_texconv_command_uses_uniform_block_compression_once(self) -> None:
        command = texconv_dxt_command(
            Path("tools/texconv.exe"),
            Path("source.png"),
            Path("out"),
            "DXT3",
            mipmaps=1,
        )
        joined = " ".join(command)
        self.assertEqual(joined.count("-bc u"), 1)
        self.assertEqual(command[command.index("-bc") + 1], "u")
        self.assertEqual(command[command.index("-if") + 1], "FANT")
        self.assertEqual(command[command.index("-m") + 1], "1")
        self.assertEqual(command[command.index("-f") + 1], "DXT3")

    def test_predicts_exact_four_x_dat_ceiling_before_encoding(self) -> None:
        self.assertEqual(dxt_replacement_block_size(2048, 4096, "DXT3"), 8_388_704)
        self.assertEqual(MAX_DAT_BLOCK_SIZE, 8_388_592)
        self.assertFalse(dxt_replacement_fits(2048, 4096, "DXT3"))
        self.assertTrue(dxt_replacement_fits(1024, 2048, "DXT3"))

    def test_parse_dds_validates_full_mipmap_chain(self) -> None:
        header = bytearray(128)
        header[:4] = b"DDS "
        struct.pack_into("<I", header, 4, 124)
        struct.pack_into("<II", header, 12, 4, 4)
        struct.pack_into("<I", header, 28, 3)
        header[84:88] = b"DXT1"

        parsed = parse_dds(bytes(header) + bytes(24))

        self.assertEqual(parsed.width, 4)
        self.assertEqual(parsed.height, 4)
        self.assertEqual(parsed.mipmap_count, 3)
        self.assertEqual(len(parsed.payload), 24)

    def test_build_replacement_updates_only_allowed_size_fields(self) -> None:
        original = DatFile.from_bytes(make_dxt1_block())
        texture = TextureBlockInfo(
            block_index=0,
            block_offset=0,
            block_size=96,
            block_name="tex",
            texture_name="test",
            flag=0xA1,
            texture_format="DXT1",
            width=4,
            height=4,
            payload_offset=85,
            payload_size=8,
        )
        dds = DdsImage(8, 8, 1, "DXT1", bytes(32))

        replacement = build_dxt_replacement(original.blocks[0], texture, dds)
        rebuilt = original.rebuild({0: replacement})
        scanned = scan_texture_blocks(rebuilt)

        self.assertEqual(len(replacement) % 16, 0)
        self.assertEqual(scanned[0].width, 8)
        self.assertEqual(scanned[0].height, 8)
        self.assertEqual(scanned[0].payload_size, 32)
        self.assertEqual(struct.unpack_from("<H", replacement, 16 + 29)[0], 1)

    def test_replacement_header_guard_rejects_multi_mip_block(self) -> None:
        original = DatFile.from_bytes(make_dxt1_block())
        texture = TextureBlockInfo(
            block_index=0,
            block_offset=0,
            block_size=96,
            block_name="tex",
            texture_name="test",
            flag=0xA1,
            texture_format="DXT1",
            width=4,
            height=4,
            payload_offset=85,
            payload_size=8,
        )
        multi_mip_dds = DdsImage(8, 8, 4, "DXT1", bytes(56))

        with self.assertRaises(DatFormatError) as raised:
            build_dxt_replacement(original.blocks[0], texture, multi_mip_dds)

        message = str(raised.exception)
        self.assertIn("offset +45", message)
        self.assertIn("original=1", message)
        self.assertIn("replacement=4", message)


if __name__ == "__main__":
    unittest.main()
