from __future__ import annotations

import unittest

from PIL import Image

from ffxi_texture_lab.m2_pack import (
    _resize_rgba_preserving_hidden_rgb,
    refine_4x_master,
)


class M2PackTests(unittest.TestCase):
    def test_resize_preserves_hidden_rgb_without_changing_alpha_path(self) -> None:
        source = Image.new("RGBA", (8, 8))
        source.putdata(
            [
                (100, 80, 60, (x * 17 + y * 11) % 137)
                for y in range(source.height)
                for x in range(source.width)
            ]
        )
        size = (4, 4)

        resized = _resize_rgba_preserving_hidden_rgb(source, size)
        expected_alpha = source.getchannel("A").resize(size, Image.Resampling.LANCZOS)

        self.assertEqual(resized.getchannel("A").tobytes(), expected_alpha.tobytes())
        self.assertEqual(resized.convert("RGB").getpixel((2, 2)), (100, 80, 60))

    def test_three_x_resize_keeps_hidden_rgb_for_every_aspect(self) -> None:
        fixtures = ((8, 8), (8, 16), (16, 8))
        for width, height in fixtures:
            source = Image.new("RGBA", (width, height), (40, 90, 130, 0))
            resized = _resize_rgba_preserving_hidden_rgb(
                source, (width * 3, height * 3)
            )
            self.assertEqual(resized.size, (width * 3, height * 3), (width, height))
            self.assertEqual(resized.convert("RGB").getpixel((1, 1)), (40, 90, 130))
            self.assertEqual(resized.getchannel("A").getextrema(), (0, 0))

    def test_refined_4x_uses_two_pass_rgb_and_direct_source_alpha(self) -> None:
        source = Image.new("RGBA", (2, 2))
        source.putdata(
            [
                (255, 0, 0, 0),
                (0, 255, 0, 64),
                (0, 0, 255, 128),
                (255, 255, 0, 255),
            ]
        )
        cleaned = _resize_rgba_preserving_hidden_rgb(source, (8, 8))

        class RecordingCleaner:
            def __init__(self) -> None:
                self.calls = 0
                self.input_size: tuple[int, int] | None = None
                self.hidden_rgb: tuple[int, int, int] | None = None

            def upscale_image(
                self, image: Image.Image, wrap_padding: int = 0
            ) -> Image.Image:
                self.calls += 1
                self.input_size = image.size
                self.hidden_rgb = image.convert("RGB").getpixel((0, 0))
                if wrap_padding != 7:
                    raise AssertionError(f"unexpected wrap padding {wrap_padding}")
                return image.resize((16, 16), Image.Resampling.NEAREST)

        cleaner = RecordingCleaner()
        refined = refine_4x_master(source, cleaned, cleaner, wrap_padding=7)

        self.assertEqual(cleaner.calls, 1)
        self.assertEqual(cleaner.input_size, (4, 4))
        self.assertIsNotNone(cleaner.hidden_rgb)
        self.assertGreater(cleaner.hidden_rgb[0], 0)  # type: ignore[index]
        self.assertEqual(refined.size, (8, 8))
        expected_alpha = source.getchannel("A").resize((8, 8), Image.Resampling.LANCZOS)
        self.assertEqual(refined.getchannel("A").tobytes(), expected_alpha.tobytes())

    def test_refined_4x_rejects_wrong_first_or_second_pass_dimensions(self) -> None:
        source = Image.new("RGBA", (2, 2), (1, 2, 3, 4))

        class WrongCleaner:
            @staticmethod
            def upscale_image(
                image: Image.Image, wrap_padding: int = 0
            ) -> Image.Image:
                return image.copy()

        with self.assertRaisesRegex(ValueError, "Cleaned master"):
            refine_4x_master(source, Image.new("RGBA", (4, 4)), WrongCleaner())
        with self.assertRaisesRegex(RuntimeError, "Second cleaner pass"):
            refine_4x_master(source, Image.new("RGBA", (8, 8)), WrongCleaner())


if __name__ == "__main__":
    unittest.main()
