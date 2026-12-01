from __future__ import annotations

import hashlib
import json
import struct
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from PIL import Image

from ffxi_texture_lab.approved_pack import (
    VARIANTS,
    build_approved_packs,
    compact_variant_root,
    requested_scale,
)
from ffxi_texture_lab.texture_encode import DdsImage
from ffxi_texture_lab.dat_writer import DatFile
from ffxi_texture_lab.extract_dat import scan_texture_blocks
from tests.test_texture_encode import (
    make_b1_index8_block,
    make_dxt1_block,
    make_empty_a1_block,
    make_index8_dxt3_block,
)


class ApprovedPackTests(unittest.TestCase):
    def test_build_variant_protocol_is_explicit(self) -> None:
        self.assertEqual(
            set(VARIANTS),
            {
                "palette",
                "color-pop",
                "palette-3x",
                "color-pop-3x",
                "palette-4x",
                "color-pop-4x",
                "palette-4x-single",
                "color-pop-4x-single",
            },
        )
        self.assertEqual(requested_scale("palette"), 2)
        self.assertEqual(requested_scale("color-pop-3x"), 3)
        self.assertEqual(requested_scale("palette-4x"), 4)
        self.assertEqual(requested_scale("palette-4x-single"), 4)
        self.assertEqual(compact_variant_root("palette-3x"), "s3")
        self.assertEqual(compact_variant_root("color-pop-3x"), "e3")
        with self.assertRaises(ValueError):
            requested_scale("invented-variant")
        with self.assertRaises(ValueError):
            compact_variant_root("invented-variant")

    def test_scan_keep_original_block_is_excluded_and_preserved_byte_exact(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            game_root = root / "game"
            source_dat = game_root / "ROM" / "1" / "35.DAT"
            source_dat.parent.mkdir(parents=True)
            first = bytearray(make_dxt1_block())
            first[17:22] = b"model"
            second = bytearray(make_empty_a1_block())
            second[17:22] = b"light"
            source_dat.write_bytes(first + second)

            bakeoff = root / "bakeoff"
            approved = bakeoff / "palette-locked" / "approved.png"
            approved.parent.mkdir(parents=True)
            Image.new("RGBA", (8, 8), (255, 0, 0, 255)).save(approved)
            (bakeoff / "report.json").write_text(
                json.dumps(
                    {
                        "preview_only": True,
                        "dat_built": False,
                        "textures": [
                            {"block_index": 0, "palette_locked": str(approved.resolve())}
                        ],
                    }
                ),
                encoding="utf-8",
            )

            def fake_encoder(
                _texconv: Path,
                source_png: Path,
                output_dir: Path,
                _texture_format: str,
                *,
                mipmaps: int,
            ) -> tuple[Path, DdsImage]:
                self.assertEqual(mipmaps, 1)
                output_dir.mkdir(parents=True, exist_ok=True)
                dds_path = output_dir / "approved.DDS"
                dds_path.write_bytes(b"test")
                with Image.open(source_png) as image:
                    width, height = image.size
                block_count = ((width + 3) // 4) * ((height + 3) // 4)
                return dds_path, DdsImage(
                    width,
                    height,
                    1,
                    "DXT1",
                    struct.pack("<HHI", 0xF800, 0x0000, 0) * block_count,
                )

            report = build_approved_packs(
                source_dat,
                game_root,
                bakeoff,
                root / "output",
                root / "unused-texconv.exe",
                encoder=fake_encoder,
                keep_original_indices=[1],
                variants=["palette"],
            )

            pack = report["packs"]["palette"]
            rebuilt = Path(str(pack["output_dat"])).read_bytes()
            self.assertEqual(
                DatFile.from_bytes(rebuilt).blocks[1].raw_bytes,
                DatFile.from_bytes(source_dat.read_bytes()).blocks[1].raw_bytes,
            )
            self.assertTrue(pack["validation"]["untouched_blocks_byte_exact"])

    def test_builds_all_approved_variants_from_single_mip_sources(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            game_root = root / "game"
            source_dat = game_root / "ROM" / "1" / "35.DAT"
            source_dat.parent.mkdir(parents=True)
            source = bytearray(make_dxt1_block())
            source[17:22] = b"model"
            source_dat.write_bytes(source)

            bakeoff = root / "bakeoff"
            palette = bakeoff / "palette-locked" / "approved.png"
            color_pop = bakeoff / "protected-color-pop" / "approved.png"
            palette_three_x = bakeoff / "palette-locked-3x" / "approved.png"
            color_pop_three_x = bakeoff / "protected-color-pop-3x" / "approved.png"
            palette_four_x = bakeoff / "palette-locked-4x" / "approved.png"
            color_pop_four_x = bakeoff / "protected-color-pop-4x" / "approved.png"
            palette_four_x_single = bakeoff / "palette-locked-4x-single" / "approved.png"
            color_pop_four_x_single = bakeoff / "protected-color-pop-4x-single" / "approved.png"
            palette.parent.mkdir(parents=True)
            color_pop.parent.mkdir(parents=True)
            palette_three_x.parent.mkdir(parents=True)
            color_pop_three_x.parent.mkdir(parents=True)
            palette_four_x.parent.mkdir(parents=True)
            color_pop_four_x.parent.mkdir(parents=True)
            palette_four_x_single.parent.mkdir(parents=True)
            color_pop_four_x_single.parent.mkdir(parents=True)
            Image.new("RGBA", (8, 8), (255, 0, 0, 255)).save(palette)
            Image.new("RGBA", (8, 8), (220, 20, 10, 255)).save(color_pop)
            Image.new("RGBA", (12, 12), (255, 0, 0, 255)).save(palette_three_x)
            Image.new("RGBA", (12, 12), (220, 20, 10, 255)).save(color_pop_three_x)
            Image.new("RGBA", (16, 16), (255, 0, 0, 255)).save(palette_four_x)
            Image.new("RGBA", (16, 16), (220, 20, 10, 255)).save(color_pop_four_x)
            Image.new("RGBA", (16, 16), (255, 0, 0, 255)).save(palette_four_x_single)
            Image.new("RGBA", (16, 16), (220, 20, 10, 255)).save(color_pop_four_x_single)
            (bakeoff / "report.json").write_text(
                json.dumps(
                    {
                        "preview_only": True,
                        "dat_built": False,
                        "textures": [
                            {
                                "block_index": 0,
                                "palette_locked": str(palette.resolve()),
                                "color_pop": str(color_pop.resolve()),
                                "palette_locked_3x": str(palette_three_x.resolve()),
                                "color_pop_3x": str(color_pop_three_x.resolve()),
                                "palette_locked_4x": str(palette_four_x.resolve()),
                                "color_pop_4x": str(color_pop_four_x.resolve()),
                                "palette_locked_4x_single": str(palette_four_x_single.resolve()),
                                "color_pop_4x_single": str(color_pop_four_x_single.resolve()),
                            }
                        ],
                    }
                ),
                encoding="utf-8",
            )

            def fake_encoder(
                _texconv: Path,
                source_png: Path,
                output_dir: Path,
                _texture_format: str,
                *,
                mipmaps: int,
            ) -> tuple[Path, DdsImage]:
                self.assertEqual(mipmaps, 1)
                output_dir.mkdir(parents=True, exist_ok=True)
                dds_path = output_dir / f"{source_png.stem}.DDS"
                dds_path.write_bytes(b"test")
                red_dxt1_block = struct.pack("<HHI", 0xF800, 0x0000, 0)
                with Image.open(source_png) as source_image:
                    width, height = source_image.size
                block_count = ((width + 3) // 4) * ((height + 3) // 4)
                return dds_path, DdsImage(
                    width, height, 1, "DXT1", red_dxt1_block * block_count
                )

            output_root = root / "output"
            report = build_approved_packs(
                source_dat,
                game_root,
                bakeoff,
                output_root,
                root / "unused-texconv.exe",
                encoder=fake_encoder,
            )

            self.assertEqual(
                set(report["packs"]),
                {
                    "palette",
                    "color-pop",
                    "palette-3x",
                    "color-pop-3x",
                    "palette-4x",
                    "color-pop-4x",
                    "palette-4x-single",
                    "color-pop-4x-single",
                },
            )
            self.assertEqual(report["approved_block_indices"], [0])
            self.assertEqual(report["encoder"]["block_compression"], "uniform")
            self.assertEqual(report["encoder"]["block_compression_flag"], "-bc u")
            self.assertEqual(report["encoder"]["filter"], "FANT")
            self.assertEqual(report["encoder"]["mipmaps"], 1)
            color_pop_4x = report["packs"]["color-pop-4x"]
            self.assertEqual(color_pop_4x["fallback_texture_count"], 0)
            self.assertEqual(color_pop_4x["textures"][0]["requested_scale"], 4)
            self.assertEqual(color_pop_4x["textures"][0]["actual_scale"], 4)
            for variant_name in ("palette-3x", "color-pop-3x"):
                pack = report["packs"][variant_name]
                self.assertEqual(pack["fallback_texture_count"], 0)
                self.assertEqual(pack["textures"][0]["requested_scale"], 3)
                self.assertEqual(pack["textures"][0]["actual_scale"], 3)
                self.assertEqual(pack["textures"][0]["width"], 12)
                self.assertEqual(pack["textures"][0]["height"], 12)
                self.assertEqual(pack["textures"][0]["mipmap_count"], 1)
                self.assertEqual(pack["encoder"]["block_compression"], "uniform")
            self.assertEqual(source_dat.read_bytes(), bytes(source))
            for pack in report["packs"].values():
                output_dat = Path(str(pack["output_dat"]))
                self.assertTrue(output_dat.is_file())
                self.assertEqual(
                    pack["output_sha256"],
                    hashlib.sha256(output_dat.read_bytes()).hexdigest(),
                )
                self.assertEqual(pack["replaced_texture_count"], 1)
                self.assertEqual(pack["post_write_verification"], "sha256")
                self.assertIsNone(pack["verification_dir"])
                self.assertTrue(pack["validation"]["untouched_blocks_byte_exact"])
                self.assertTrue(pack["validation"]["decoded_rgb"]["all_single_mip"])
                self.assertTrue(pack["validation"]["alpha_integrity"]["exact_match"])
            self.assertFalse((output_root / "verification").exists())

            encoded_sources: list[Path] = []

            def tracking_encoder(*args: object, **kwargs: object) -> tuple[Path, DdsImage]:
                encoded_sources.append(Path(args[1]))
                return fake_encoder(*args, **kwargs)  # type: ignore[arg-type]

            with patch(
                "ffxi_texture_lab.approved_pack.dxt_replacement_fits",
                side_effect=lambda width, _height, _format: width <= 8,
            ):
                predicted_fallback = build_approved_packs(
                    source_dat,
                    game_root,
                    bakeoff,
                    root / "predicted-fallback-output",
                    root / "unused-texconv.exe",
                    encoder=tracking_encoder,
                    variants=["color-pop-4x"],
                )
            self.assertEqual(encoded_sources, [color_pop])
            self.assertEqual(
                predicted_fallback["packs"]["color-pop-4x"]["fallback_texture_count"],
                1,
            )

            encoded_sources.clear()
            with patch(
                "ffxi_texture_lab.approved_pack.dxt_replacement_fits",
                side_effect=lambda width, _height, _format: width <= 12,
            ):
                three_x_fallback = build_approved_packs(
                    source_dat,
                    game_root,
                    bakeoff,
                    root / "three-x-fallback-output",
                    root / "unused-texconv.exe",
                    encoder=tracking_encoder,
                    variants=["color-pop-4x"],
                )
            fallback_texture = three_x_fallback["packs"]["color-pop-4x"]["textures"][0]
            self.assertEqual(fallback_texture["requested_scale"], 4)
            self.assertEqual(fallback_texture["actual_scale"], 3)
            self.assertEqual(encoded_sources, [color_pop_three_x])

            encoded_sources.clear()
            with patch(
                "ffxi_texture_lab.approved_pack.dxt_replacement_fits",
                side_effect=lambda width, _height, _format: width <= 12,
            ):
                single_pass_fallback = build_approved_packs(
                    source_dat,
                    game_root,
                    bakeoff,
                    root / "single-pass-fallback-output",
                    root / "unused-texconv.exe",
                    encoder=tracking_encoder,
                    variants=["color-pop-4x-single"],
                )
            fallback_texture = single_pass_fallback["packs"]["color-pop-4x-single"]["textures"][0]
            self.assertEqual(fallback_texture["requested_scale"], 4)
            self.assertEqual(fallback_texture["actual_scale"], 3)
            self.assertEqual(encoded_sources, [color_pop_three_x])

            selected_report = build_approved_packs(
                source_dat,
                game_root,
                bakeoff,
                root / "selected-output",
                root / "unused-texconv.exe",
                encoder=fake_encoder,
                approved_indices=[0],
                variants=["color-pop"],
            )
            self.assertEqual(set(selected_report["packs"]), {"color-pop"})
            self.assertEqual(selected_report["approved_block_indices"], [0])

            with patch(
                "ffxi_texture_lab.approved_pack._sha256_file",
                return_value="0" * 64,
            ):
                with self.assertRaisesRegex(RuntimeError, "Post-write hash verification failed"):
                    build_approved_packs(
                        source_dat,
                        game_root,
                        bakeoff,
                        root / "failed-write-verification",
                        root / "unused-texconv.exe",
                        encoder=fake_encoder,
                        approved_indices=[0],
                        variants=["color-pop"],
                    )

            three_x_report = build_approved_packs(
                source_dat,
                game_root,
                bakeoff,
                root / "three-x-output",
                root / "unused-texconv.exe",
                encoder=fake_encoder,
                approved_indices=[0],
                variants=["palette-3x", "color-pop-3x"],
            )
            self.assertEqual(set(three_x_report["packs"]), {"palette-3x", "color-pop-3x"})
            for pack in three_x_report["packs"].values():
                self.assertEqual(pack["textures"][0]["actual_scale"], 3)
                self.assertTrue(pack["validation"]["untouched_blocks_byte_exact"])
                self.assertTrue(pack["validation"]["decoded_rgb"]["all_single_mip"])
                self.assertTrue(pack["validation"]["alpha_integrity"]["exact_match"])

            with patch(
                "ffxi_texture_lab.approved_pack.dxt_replacement_fits",
                return_value=False,
            ):
                with self.assertRaisesRegex(
                    Exception,
                    r"No replacement scale fits the FFXI DAT ceiling for block 0",
                ):
                    build_approved_packs(
                        source_dat,
                        game_root,
                        bakeoff,
                        root / "three-x-ceiling",
                        root / "unused-texconv.exe",
                        encoder=fake_encoder,
                        variants=["color-pop-3x"],
                    )

    def test_builds_broad_indexed_formats_with_balanced_source_palette(self) -> None:
        for label, source_bytes in (
            ("b1", make_b1_index8_block()),
            ("paired", make_index8_dxt3_block()),
        ):
            with self.subTest(label=label), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                game_root = root / "game"
                source_dat = game_root / "ROM" / "1" / "35.DAT"
                source_dat.parent.mkdir(parents=True)
                source_dat.write_bytes(source_bytes)

                bakeoff = root / "bakeoff"
                approved = bakeoff / "palette-locked" / "approved.png"
                approved.parent.mkdir(parents=True)
                Image.new("RGBA", (8, 8), (10, 20, 30, 128)).save(approved)
                (bakeoff / "report.json").write_text(
                    json.dumps(
                        {
                            "preview_only": True,
                            "dat_built": False,
                            "textures": [
                                {"block_index": 0, "palette_locked": str(approved.resolve())}
                            ],
                        }
                    ),
                    encoding="utf-8",
                )

                def fake_encoder(
                    _texconv: Path,
                    source_png: Path,
                    output_dir: Path,
                    texture_format: str,
                    *,
                    mipmaps: int,
                ) -> tuple[Path, DdsImage]:
                    self.assertEqual((texture_format, mipmaps), ("DXT3", 1))
                    output_dir.mkdir(parents=True, exist_ok=True)
                    dds_path = output_dir / "paired.DDS"
                    dds_path.write_bytes(b"test")
                    with Image.open(source_png) as image:
                        width, height = image.size
                    block_count = ((width + 3) // 4) * ((height + 3) // 4)
                    return dds_path, DdsImage(width, height, 1, "DXT3", bytes(16 * block_count))

                report = build_approved_packs(
                    source_dat,
                    game_root,
                    bakeoff,
                    root / "output",
                    root / "unused-texconv.exe",
                    encoder=fake_encoder,
                    variants=["palette"],
                )
                pack = report["packs"]["palette"]
                rebuilt = Path(str(pack["output_dat"])).read_bytes()
                texture = scan_texture_blocks(rebuilt)[0]
                self.assertEqual((texture.width, texture.height), (8, 8))
                self.assertEqual(texture.texture_format, "INDEX8" if label == "b1" else "INDEX8_DXT3")
                self.assertTrue(pack["validation"]["untouched_blocks_byte_exact"])
                self.assertTrue(pack["validation"]["alpha_integrity"]["exact_match"])


if __name__ == "__main__":
    unittest.main()
