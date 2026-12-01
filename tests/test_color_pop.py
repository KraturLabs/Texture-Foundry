from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from PIL import Image

from ffxi_texture_lab.color_pop import (
    _review_replacement_fits,
    apply_palette_lock,
    apply_protected_vibrance,
    apply_vibrance,
    generate_color_pop_bakeoff,
)


class ColorPopTests(unittest.TestCase):
    def test_review_fit_uses_the_matching_texture_format_limits(self) -> None:
        self.assertTrue(_review_replacement_fits(4095, 2048, "INDEX8"))
        self.assertFalse(_review_replacement_fits(4096, 2048, "INDEX8"))
        self.assertTrue(_review_replacement_fits(2000, 2000, "INDEX8_DXT3"))
        self.assertFalse(_review_replacement_fits(2048, 2048, "INDEX8_DXT3"))
        self.assertTrue(_review_replacement_fits(1024, 2048, "DXT3"))
        self.assertFalse(_review_replacement_fits(2048, 4096, "DXT3"))
        with self.assertRaisesRegex(ValueError, "Unsupported review texture format"):
            _review_replacement_fits(8, 8, "RGBA")

    def test_protected_vibrance_preserves_warm_whites_but_boosts_dark_materials(self) -> None:
        source = Image.new("RGBA", (2, 1))
        source.putdata([(158, 152, 141, 63), (90, 70, 50, 91)])
        unprotected = apply_vibrance(source, 0.60)
        protected = apply_protected_vibrance(
            source, source, 0.60, reference_blur_radius=0.0
        )

        source_hsv = source.convert("RGB").convert("HSV")
        unprotected_hsv = unprotected.convert("RGB").convert("HSV")
        protected_hsv = protected.convert("RGB").convert("HSV")
        white_unprotected_gain = (
            unprotected_hsv.getpixel((0, 0))[1] - source_hsv.getpixel((0, 0))[1]
        )
        white_protected_gain = (
            protected_hsv.getpixel((0, 0))[1] - source_hsv.getpixel((0, 0))[1]
        )
        self.assertLess(white_protected_gain, white_unprotected_gain * 0.35)
        self.assertEqual(
            protected_hsv.getpixel((1, 0))[1],
            unprotected_hsv.getpixel((1, 0))[1],
        )
        self.assertEqual(
            protected.getchannel("A").tobytes(), source.getchannel("A").tobytes()
        )
        self.assertEqual(
            protected_hsv.getchannel("V").tobytes(),
            source_hsv.getchannel("V").tobytes(),
        )

    def test_palette_lock_restores_broad_color_and_preserves_current_alpha(self) -> None:
        original = Image.new("RGBA", (2, 2), (70, 55, 40, 255))
        current = Image.new("RGBA", (4, 4), (85, 49, 60, 63))

        locked = apply_palette_lock(original, current, blur_radius=2.0)

        self.assertEqual(locked.getpixel((0, 0)), (70, 55, 40, 63))
        self.assertEqual(locked.getchannel("A").tobytes(), current.getchannel("A").tobytes())

    def test_vibrance_preserves_alpha_brightness_and_neutral_pixels(self) -> None:
        source = Image.new("RGBA", (3, 1))
        source.putdata(
            [
                (100, 70, 50, 0),
                (80, 80, 80, 91),
                (200, 30, 20, 255),
            ]
        )

        subtle = apply_vibrance(source, 0.12)
        stronger = apply_vibrance(source, 0.25)

        self.assertEqual(subtle.getchannel("A").tobytes(), source.getchannel("A").tobytes())
        self.assertEqual(stronger.getchannel("A").tobytes(), source.getchannel("A").tobytes())
        self.assertEqual(subtle.getpixel((1, 0)), source.getpixel((1, 0)))
        self.assertEqual(stronger.getpixel((1, 0)), source.getpixel((1, 0)))
        source_hsv = source.convert("RGB").convert("HSV")
        subtle_hsv = subtle.convert("RGB").convert("HSV")
        stronger_hsv = stronger.convert("RGB").convert("HSV")
        for x in range(3):
            self.assertEqual(subtle_hsv.getpixel((x, 0))[2], source_hsv.getpixel((x, 0))[2])
            self.assertEqual(stronger_hsv.getpixel((x, 0))[2], source_hsv.getpixel((x, 0))[2])
            self.assertGreaterEqual(
                stronger_hsv.getpixel((x, 0))[1], subtle_hsv.getpixel((x, 0))[1]
            )

    def test_bakeoff_writes_preview_variants_and_gallery(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            original = root / "original"
            current = root / "current"
            current_three_x = root / "current-3x"
            current_four_x = root / "current-4x"
            output = root / "output"
            for directory in (original, current):
                (directory / "textures").mkdir(parents=True)
            current_three_x.mkdir(parents=True)
            current_four_x.mkdir(parents=True)
            original_image = original / "textures" / "original.png"
            current_image = current / "textures" / "current.png"
            Image.new("RGBA", (2, 2), (70, 55, 40, 63)).save(original_image)
            Image.new("RGBA", (4, 4), (80, 60, 45, 63)).save(current_image)
            Image.new("RGBA", (6, 6), (80, 60, 45, 63)).save(
                current_three_x / "0028_current-3x.png"
            )
            Image.new("RGBA", (8, 8), (80, 60, 45, 63)).save(
                current_four_x / "0028_current-4x.png"
            )
            self._manifest(original, "textures/original.png", 2, 2)
            self._manifest(current, "textures/current.png", 4, 4)

            gallery = generate_color_pop_bakeoff(
                original,
                current,
                current_four_x,
                output,
                three_x_dir=current_three_x,
                block_indices=[28],
                title="Color review",
            )
            page = gallery.read_text(encoding="utf-8")
            report = json.loads((output / "report.json").read_text(encoding="utf-8"))

            self.assertIn("Original", page)
            self.assertNotIn("Current 2x", page)
            self.assertIn("Palette locked 2×", page)
            self.assertIn("Enhanced color 4×", page)
            self.assertIn("Enhanced color 4× Double Pass", page)
            self.assertIn('data-layer="combined" open', page)
            self.assertIn('data-layer="alpha"', page)
            self.assertIn('data-layer="rgb"', page)
            self.assertIn("3×3 seams", page)
            self.assertIn("synchronizeSplit", page)
            self.assertNotIn("checkerboard", page.lower())
            self.assertTrue((output / "palette-locked" / "current.png").is_file())
            self.assertTrue(
                (output / "protected-color-pop" / "current.png").is_file()
            )
            self.assertTrue((output / "palette-locked-3x" / "current.png").is_file())
            self.assertTrue(
                (output / "protected-color-pop-3x" / "current.png").is_file()
            )
            self.assertTrue((output / "palette-locked-4x" / "current.png").is_file())
            self.assertTrue(
                (output / "protected-color-pop-4x" / "current.png").is_file()
            )
            self.assertTrue(
                (output / "protected-color-pop-4x-single" / "current.png").is_file()
            )
            self.assertTrue((output / "rgb-preview" / "alpha-original" / "current.png").is_file())
            self.assertTrue((output / "rgb-preview" / "alpha-protected-color-pop-4x" / "current.png").is_file())
            original_preview = Image.open(
                output / "rgb-preview" / "original" / "current.png"
            ).convert("RGBA")
            self.assertEqual(original_preview.size, (2, 2))
            self.assertEqual(original_preview.getchannel("A").getextrema(), (255, 255))
            rgb_preview = Image.open(
                output / "rgb-preview" / "protected-color-pop" / "current.png"
            ).convert("RGBA")
            self.assertEqual(rgb_preview.getchannel("A").getextrema(), (255, 255))
            actual_variant = Image.open(
                output / "protected-color-pop" / "current.png"
            ).convert("RGBA")
            self.assertEqual(actual_variant.getchannel("A").getextrema(), (63, 63))
            actual_three_x = Image.open(
                output / "protected-color-pop-3x" / "current.png"
            ).convert("RGBA")
            self.assertEqual(actual_three_x.size, (6, 6))
            self.assertEqual(actual_three_x.getchannel("A").getextrema(), (63, 63))
            actual_four_x = Image.open(
                output / "protected-color-pop-4x" / "current.png"
            ).convert("RGBA")
            self.assertEqual(actual_four_x.size, (8, 8))
            self.assertEqual(actual_four_x.getchannel("A").getextrema(), (63, 63))
            self.assertFalse(report["dat_built"])
            self.assertTrue(report["textures"][0]["alpha_preserved"])
            self.assertTrue(report["textures"][0]["brightness_preserved"])
            self.assertEqual(report["textures"][0]["texture_format"], "DXT3")
            self.assertEqual(report["textures"][0]["source_width"], 2)
            self.assertEqual(report["textures"][0]["source_height"], 2)
            self.assertTrue(report["textures"][0]["four_x_supported"])
            self.assertTrue(report["textures"][0]["three_x_supported"])
            self.assertIn("palette_locked_3x", report["textures"][0])
            self.assertIn("color_pop_3x", report["textures"][0])
            self.assertIn("palette_locked_4x", report["textures"][0])
            self.assertIn("color_pop_4x", report["textures"][0])
            self.assertTrue(
                (output / "rgb-preview" / "protected-color-pop-3x" / "current.png").is_file()
            )

    def test_bakeoff_accepts_palette_texture_formats(self) -> None:
        for texture_format in ("INDEX8", "INDEX8_DXT3"):
            with self.subTest(texture_format=texture_format), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                original = root / "original"
                current = root / "current"
                current_three_x = root / "current-3x"
                current_four_x = root / "current-4x"
                output = root / "output"
                for directory in (original, current):
                    (directory / "textures").mkdir(parents=True)
                current_three_x.mkdir(parents=True)
                current_four_x.mkdir(parents=True)
                Image.new("RGBA", (2, 2), (70, 55, 40, 63)).save(
                    original / "textures" / "original.png"
                )
                Image.new("RGBA", (4, 4), (80, 60, 45, 63)).save(
                    current / "textures" / "current.png"
                )
                Image.new("RGBA", (6, 6), (80, 60, 45, 63)).save(
                    current_three_x / "0028_current-3x.png"
                )
                Image.new("RGBA", (8, 8), (80, 60, 45, 63)).save(
                    current_four_x / "0028_current-4x.png"
                )
                self._manifest(
                    original,
                    "textures/original.png",
                    2,
                    2,
                    texture_format=texture_format,
                )
                self._manifest(
                    current,
                    "textures/current.png",
                    4,
                    4,
                    texture_format=texture_format,
                )

                generate_color_pop_bakeoff(
                    original,
                    current,
                    current_four_x,
                    output,
                    three_x_dir=current_three_x,
                    block_indices=[28],
                )

                report = json.loads((output / "report.json").read_text(encoding="utf-8"))
                self.assertEqual(report["textures"][0]["texture_format"], texture_format)
                self.assertTrue(report["textures"][0]["three_x_supported"])
                self.assertTrue(report["textures"][0]["four_x_supported"])

    @staticmethod
    def _manifest(
        directory: Path,
        output_file: str,
        width: int,
        height: int,
        *,
        texture_format: str = "DXT3",
    ) -> None:
        (directory / "manifest.json").write_text(
            json.dumps(
                {
                    "textures": [
                        {
                            "block_index": 28,
                            "texture_name": "model s_stone",
                            "texture_format": texture_format,
                            "width": width,
                            "height": height,
                            "output_file": output_file,
                        }
                    ]
                }
            ),
            encoding="utf-8",
        )


if __name__ == "__main__":
    unittest.main()
