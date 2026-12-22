"""GitHub #13: DXT3 alpha is enlarged without enlarging the original's checkerboard dither."""

from __future__ import annotations

import numpy as np
import pytest
from PIL import Image

from ffxi_texture_lab.dxt3_alpha import (
    ALPHA_RECIPE,
    SOLID,
    checkerboard_mask,
    enlarge_dxt3_alpha,
    recovered_average,
    with_enlarged_alpha,
)


def checkerboard(height: int, width: int, low: int, high: int) -> np.ndarray:
    rows, columns = np.indices((height, width))
    return np.where((rows + columns) % 2 == 0, high, low).astype(np.uint8)


def test_solid_checkerboard_becomes_solid_at_every_scale() -> None:
    source = checkerboard(16, 8, 119, 136)
    for scale in (2, 3, 4):
        result = enlarge_dxt3_alpha(source, (8 * scale, 16 * scale))
        assert result.shape == (16 * scale, 8 * scale)
        assert np.unique(result).tolist() == [SOLID]


def test_the_old_enlargement_made_blocks_and_this_one_does_not() -> None:
    source = checkerboard(16, 16, 119, 136)
    old = np.asarray(Image.fromarray(source).resize((64, 64), Image.Resampling.LANCZOS))
    old = np.minimum(255, ((old.astype(np.int32) + 8) // 17) * 17)
    assert (old[4:8, 4:8] == old[4, 4]).all() and old[4, 4] != old[4, 8]  # the 4x4 blocks of #13
    assert (enlarge_dxt3_alpha(source, (64, 64)) == SOLID).all()


def test_a_fade_checkerboard_keeps_its_average_as_a_fine_pattern() -> None:
    source = checkerboard(16, 16, 51, 68)
    result = enlarge_dxt3_alpha(source, (64, 64)).astype(np.float64)
    assert set(np.unique(result).tolist()) == {51, 68}
    assert abs(result.mean() - 59.5) < 0.6
    # Ordered dither: every 4x4 cell holds both levels, so no block is larger than the original's pixels.
    cells = result.reshape(16, 4, 16, 4).transpose(0, 2, 1, 3).reshape(-1, 16)
    assert (cells.min(axis=1) == 51).all() and (cells.max(axis=1) == 68).all()


def test_a_sparse_dither_keeps_its_strength() -> None:
    # One 51 in every 4x4 of 68 (or the reverse): each lone dot's share must be spread, not dropped.
    for field, dot in ((68, 51), (51, 68), (119, 136)):
        source = np.full((32, 32), field, dtype=np.uint8)
        source[1::4, 1::4] = dot
        result = enlarge_dxt3_alpha(source, (128, 128)).astype(np.float64)
        assert abs(result.mean() - source.mean()) < 0.3, (field, dot, result.mean(), source.mean())
        assert set(np.unique(result).tolist()) <= {min(field, dot), max(field, dot)}


def test_checkerboard_next_to_clear_keeps_a_clean_edge() -> None:
    source = checkerboard(16, 16, 119, 136)
    source[:, :6] = 0
    result = enlarge_dxt3_alpha(source, (64, 64))
    assert (result[:, :22] == 0).all()
    assert (result[:, 26:] == SOLID).all()
    assert set(np.unique(result).tolist()) <= {0, 17, 34, 51, 68, 85, 102, 119, SOLID}


def test_hard_edges_get_no_overshoot_halos() -> None:
    source = np.zeros((16, 16), dtype=np.uint8)
    source[:, 8:] = 136
    result = enlarge_dxt3_alpha(source, (64, 64))
    assert result.max() == 136  # Lanczos alone overshoots to 153 beside the edge
    assert (result[:, :28] == 0).all()  # and leaves no faint ring on the clear side


def test_values_stay_on_dxt3_levels_and_unchanged_alpha_stays_unchanged() -> None:
    rng = np.random.default_rng(13)
    source = (rng.integers(0, 16, (32, 32)) * 17).astype(np.uint8)
    result = enlarge_dxt3_alpha(source, (128, 128))
    assert (result % 17 == 0).all()
    flat = np.full((8, 8), 85, dtype=np.uint8)
    assert (enlarge_dxt3_alpha(flat, (32, 32)) == 85).all()


def test_masks_and_averages() -> None:
    source = checkerboard(6, 6, 119, 136)
    assert checkerboard_mask(source).all()
    assert np.allclose(recovered_average(source), 127.5)
    dot = np.full((5, 5), 136, dtype=np.uint8)
    dot[2, 2] = 119
    mask = checkerboard_mask(dot)
    assert mask[2, 2] and mask.sum() == 1
    edge = np.zeros((6, 6), dtype=np.uint8)
    edge[:, 3:] = 136
    assert not checkerboard_mask(edge).any()


def test_the_result_is_deterministic_and_rejects_other_sizes() -> None:
    source = checkerboard(8, 8, 102, 119)
    source[2:5, 2:5] = 136
    assert enlarge_dxt3_alpha(source, (32, 32)).tobytes() == enlarge_dxt3_alpha(source, (32, 32)).tobytes()
    with pytest.raises(ValueError):
        enlarge_dxt3_alpha(source, (30, 32))


def test_with_enlarged_alpha_keeps_colour_and_hidden_colour() -> None:
    colour = np.zeros((32, 32, 4), dtype=np.uint8)
    colour[..., 0] = np.arange(32, dtype=np.uint8)[None, :] * 7
    colour[..., 1] = 200
    colour[..., 3] = 0
    image = Image.fromarray(colour, "RGBA")
    result = with_enlarged_alpha(image, Image.fromarray(checkerboard(8, 8, 119, 136), "L"))
    assert result.convert("RGB").tobytes() == image.convert("RGB").tobytes()
    assert (np.asarray(result.getchannel("A")) == SOLID).all()
    assert ALPHA_RECIPE == "dxt3-dither-aware-v1"
