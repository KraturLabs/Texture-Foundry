import numpy as np
from PIL import Image

from ffxi_texture_lab.upscale import Blend50Cleaner


class SolidCleaner:
    def __init__(self, rgb: tuple[int, int, int]) -> None:
        self.rgb = rgb
        self.calls = 0

    def upscale_images(self, sources: list[Image.Image], wrap_padding: int = 0) -> list[Image.Image]:
        self.calls += 1
        return [Image.new("RGB", (source.width * 4, source.height * 4), self.rgb) for source in sources]


def test_blend50_runs_both_models_and_preserves_rescaled_source_alpha() -> None:
    first = SolidCleaner((10, 100, 200))
    second = SolidCleaner((20, 200, 100))
    source = Image.new("RGBA", (2, 2), (1, 2, 3, 0))
    source.putalpha(Image.fromarray(np.array([[0, 64], [128, 255]], dtype=np.uint8), "L"))

    result = Blend50Cleaner(first, second).upscale_image(source, wrap_padding=7)

    assert first.calls == second.calls == 1
    assert result.size == (8, 8)
    assert result.convert("RGB").getpixel((0, 0)) == (15, 150, 150)
    expected_alpha = source.getchannel("A").resize(result.size, Image.Resampling.LANCZOS)
    assert np.array_equal(np.asarray(result.getchannel("A")), np.asarray(expected_alpha))
