from __future__ import annotations

import struct
import tempfile
import unittest
from io import BytesIO
from pathlib import Path

from PIL import Image

from ffxi_texture_lab.dat_writer import DatFile, DatFormatError, rebuild_file


def make_block(name: bytes, block_type: int, size: int, fill: int) -> bytes:
    if len(name) != 4 or size < 16 or size % 16:
        raise ValueError("Invalid synthetic block")
    packed = block_type | ((size // 16) << 7)
    return name + struct.pack("<I", packed) + bytes([fill]) * (size - 8)


def make_dxt1_texture_block(name: bytes = b"tex\0") -> bytes:
    raw = bytearray(96)
    raw[:4] = name
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0xA1
    raw[start + 1 : start + 5] = b"test"
    struct.pack_into("<ii", raw, start + 21, 4, 4)
    struct.pack_into("<HH", raw, start + 29, 1, 4)
    raw[start + 57 : start + 61] = b"1TXD"
    struct.pack_into("<II", raw, start + 61, 8, 16)
    return bytes(raw)


class DatWriterTests(unittest.TestCase):
    def test_unmodified_blocks_round_trip_byte_exactly(self) -> None:
        first = make_block(b"one\0", 0x20, 32, 0x11)
        second = make_block(b"two\0", 0x05, 48, 0x22)
        original = first + second

        document = DatFile.from_bytes(original)

        self.assertTrue(document.is_block_container)
        self.assertEqual([block.raw_bytes for block in document.blocks], [first, second])
        self.assertEqual(document.rebuild(), original)

    def test_terminal_region_is_preserved_but_classified_opaque(self) -> None:
        block = make_block(b"data", 0x01, 16, 0x33)
        terminal = b"TAIL" + bytes(28)
        original = block + terminal

        document = DatFile.from_bytes(original)

        self.assertFalse(document.is_block_container)
        self.assertIn("trailing bytes", document.sniff_failure or "")
        self.assertEqual(document.rebuild(), original)

    def test_replacement_changes_only_the_named_block(self) -> None:
        first = make_block(b"one\0", 0x20, 32, 0x11)
        second = make_block(b"two\0", 0x05, 48, 0x22)
        replacement = make_block(b"edit", 0x20, 64, 0x44)
        document = DatFile.from_bytes(first + second)

        rebuilt = document.rebuild({0: replacement})

        self.assertEqual(rebuilt, replacement + second)

    def test_opaque_layout_copies_exactly_but_cannot_be_modified(self) -> None:
        original = b"not a block container"
        document = DatFile.from_bytes(original)

        self.assertFalse(document.is_block_container)
        self.assertEqual(document.rebuild(), original)
        with self.assertRaises(DatFormatError):
            document.rebuild({0: b"replacement"})

    def test_malformed_replacement_is_rejected(self) -> None:
        block = make_block(b"data", 0x20, 32, 0x55)
        document = DatFile.from_bytes(block)

        with self.assertRaises(DatFormatError):
            document.rebuild({0: block + bytes(16)})

    def test_rebuild_file_compares_output_to_source(self) -> None:
        original = make_block(b"data", 0x01, 32, 0x66)
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            output = Path(directory) / "output.DAT"
            source.write_bytes(original)

            result = rebuild_file(source, output)

            self.assertTrue(result.passed)
            self.assertEqual(result.original_sha256, result.rebuilt_sha256)
            self.assertEqual(output.read_bytes(), source.read_bytes())

    def test_gate_0b_rejects_image_block_the_extractor_cannot_find(self) -> None:
        original = make_block(b"fake", 0x20, 32, 0x66)
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            output = Path(directory) / "output.DAT"
            source.write_bytes(original)

            result = rebuild_file(source, output)

            self.assertFalse(result.passed)
            self.assertFalse(result.gate_0b_passed)
            self.assertEqual(result.writer_image_block_offsets, (0,))
            self.assertEqual(result.extractor_texture_offsets, ())

    def test_gate_0b_matches_independent_texture_count_and_offset(self) -> None:
        first = make_block(b"data", 0x01, 32, 0x11)
        texture = make_dxt1_texture_block()
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory) / "source.DAT"
            output = Path(directory) / "output.DAT"
            source.write_bytes(first + texture)

            result = rebuild_file(source, output)

            self.assertTrue(result.passed)
            self.assertTrue(result.gate_0b_passed)
            self.assertEqual(result.writer_image_block_offsets, (32,))
            self.assertEqual(result.extractor_texture_offsets, (32,))

    def test_standalone_png_is_supported_but_not_counted_as_a_parsed_pass(self) -> None:
        stream = BytesIO()
        Image.new("RGBA", (2, 2), "red").save(stream, format="PNG")
        original = stream.getvalue()

        document = DatFile.from_bytes(original)

        self.assertTrue(document.is_standalone_image)
        self.assertEqual(document.layout, "standalone-png")
        self.assertEqual(document.rebuild(), original)


if __name__ == "__main__":
    unittest.main()
