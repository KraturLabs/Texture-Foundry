"""Enlarge DXT3 alpha without enlarging the original's checkerboard dither (GitHub #13).

DXT3 stores alpha in 16 levels (multiples of 17). FFXI doubles DXT3 alpha when it loads a texture, clamped at
the top (``normal_maps.dxt_key`` hashes it the same way), so 128 is fully solid. 128 is not a DXT3 level, so the
original artists wrote "solid" as a one-pixel checkerboard of 119 and 136, and soft fades as checkerboards of
other neighbouring levels. At the original size the game's filtering blends the checkerboard away. Enlarged with
Lanczos and rounded back to 16 levels, each pixel of it becomes a 2x2 to 4x4 block that filtering can no longer
blend: 119 shows about 7 % see-through next to solid 136. A sweep of the whole game found it in about three in
four textures with transparency.

This module derives the replacement's alpha from the original texture:

1. Checkerboard pixels: 2x2 cells of two neighbouring levels (``a b / b a``) and lone dots one level away from
   four equal neighbours.
2. What each one approximates: a [1 2 1] x [1 2 1] average over the neighbours within one level of it (exactly
   127.5 on a 119/136 checkerboard; a clear pixel beside it is left out). A lone dot's neighbours take their
   average too, so a sparse dither keeps its strength. From 127 up that is solid: 136. Anything lower is a
   soft fade and keeps its average.
3. That intent is enlarged with Lanczos, as before, then held within the range of the original values around
   each pixel, so edges get no overshoot halos.
4. Rounded back to DXT3 levels, except fades, which get a 4x4 ordered (Bayer) dither at the new size: the
   finest pattern there is, which the game's filtering blends as it did at the original size.

Everything is deterministic. A texture without checkerboard changes only where Lanczos overshot the original.
"""

from __future__ import annotations

import numpy as np
from PIL import Image

ALPHA_RECIPE = "dxt3-dither-aware-v1"
"""Recorded in every build report; saved textures made with another recipe are redone by Enhance."""

STEP = 17
"""One DXT3 alpha level in 8 bits."""

SOLID = 136
"""The lowest DXT3 level the game shows fully solid (8 of 15, doubled and clamped)."""

SOLID_FROM = 127.0
"""A recovered average from here up is solid (doubled, at least 254 of 255)."""

_BAYER4 = (
    np.array([[0, 8, 2, 10], [12, 4, 14, 6], [3, 11, 1, 9], [15, 7, 13, 5]], dtype=np.float32) + 0.5
) / 16.0


def checkerboard_mask(alpha: np.ndarray) -> np.ndarray:
    """True where the original alpha is a fine dither between two neighbouring DXT3 levels."""

    a = alpha.astype(np.int16)
    mask = np.zeros(a.shape, dtype=bool)
    if a.shape[0] < 3 or a.shape[1] < 3:
        return mask
    top_left, top_right = a[:-1, :-1], a[:-1, 1:]
    bottom_left, bottom_right = a[1:, :-1], a[1:, 1:]
    cell = (
        (top_left == bottom_right)
        & (top_right == bottom_left)
        & (np.abs(top_left - top_right) == STEP)
    )
    mask[:-1, :-1] |= cell
    mask[:-1, 1:] |= cell
    mask[1:, :-1] |= cell
    mask[1:, 1:] |= cell
    centre = a[1:-1, 1:-1]
    up, down, left, right = a[:-2, 1:-1], a[2:, 1:-1], a[1:-1, :-2], a[1:-1, 2:]
    mask[1:-1, 1:-1] |= (up == down) & (up == left) & (up == right) & (np.abs(centre - up) == STEP)
    return mask


def recovered_average(alpha: np.ndarray) -> np.ndarray:
    """[1 2 1] x [1 2 1] weighted average over the neighbours within one DXT3 level of each pixel."""

    values = alpha.astype(np.float32)
    # Mirrored, not repeated: a mirrored checkerboard stays a checkerboard, so border pixels average the same.
    padded = np.pad(values, 1, mode="reflect" if min(values.shape) > 1 else "edge")
    total = np.zeros_like(values)
    weight = np.zeros_like(values)
    height, width = values.shape
    for dy, wy in ((-1, 1.0), (0, 2.0), (1, 1.0)):
        for dx, wx in ((-1, 1.0), (0, 2.0), (1, 1.0)):
            neighbour = padded[1 + dy : 1 + dy + height, 1 + dx : 1 + dx + width]
            near = np.abs(neighbour - values) <= STEP
            total += np.where(near, neighbour * (wy * wx), 0.0)
            weight += np.where(near, wy * wx, 0.0)
    return total / weight


def _local_range(values: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    padded = np.pad(values, 1, mode="edge")
    height, width = values.shape
    windows = [
        padded[1 + dy : 1 + dy + height, 1 + dx : 1 + dx + width]
        for dy in (-1, 0, 1)
        for dx in (-1, 0, 1)
    ]
    stack = np.stack(windows)
    return stack.min(axis=0), stack.max(axis=0)


def _with_neighbours(mask: np.ndarray) -> np.ndarray:
    padded = np.pad(mask, 1, mode="constant")
    height, width = mask.shape
    grown = np.zeros_like(mask)
    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            grown |= padded[1 + dy : 1 + dy + height, 1 + dx : 1 + dx + width]
    return grown


def _enlarge_mask(mask: np.ndarray, scale_x: int, scale_y: int) -> np.ndarray:
    return np.repeat(np.repeat(mask, scale_y, axis=0), scale_x, axis=1)


def enlarge_dxt3_alpha(alpha: np.ndarray | Image.Image, size: tuple[int, int]) -> np.ndarray:
    """The replacement alpha at ``size`` (a whole multiple of the original), already on DXT3 levels."""

    source = np.asarray(alpha.convert("L") if isinstance(alpha, Image.Image) else alpha, dtype=np.uint8)
    width, height = size
    if width % source.shape[1] or height % source.shape[0]:
        raise ValueError(f"Alpha size {size} is not a whole multiple of {source.shape[1]}x{source.shape[0]}")
    scale_x, scale_y = width // source.shape[1], height // source.shape[0]

    mask = checkerboard_mask(source)
    intent = source.astype(np.float32)
    solid = np.zeros(source.shape, dtype=bool)
    fade = np.zeros(source.shape, dtype=bool)
    if mask.any():
        average = recovered_average(source)
        # A lone dot's neighbours are smoothed with it, so the dot's share is spread rather than lost (the
        # kernel sums to one). A neighbour with nothing within one level of it, such as a clear pixel at an
        # edge, keeps its own value.
        dithered = mask | (_with_neighbours(mask) & (average != source))
        solid = dithered & (average >= SOLID_FROM)
        fade = dithered & ~solid
        intent[solid] = SOLID
        intent[fade] = average[fade]

    enlarged = np.asarray(
        Image.fromarray(intent, mode="F").resize((width, height), Image.Resampling.LANCZOS),
        dtype=np.float32,
    )
    low, high = _local_range(intent)
    enlarged = np.clip(
        enlarged,
        _enlarge_mask(low, scale_x, scale_y),
        _enlarge_mask(high, scale_x, scale_y),
    )
    result = np.minimum(255, ((np.rint(enlarged).astype(np.int32) + 8) // STEP) * STEP)
    if fade.any():
        fade_big = _enlarge_mask(fade, scale_x, scale_y)
        floor = np.floor(enlarged / STEP) * STEP
        fraction = (enlarged - floor) / STEP
        threshold = np.tile(_BAYER4, (height // 4 + 1, width // 4 + 1))[:height, :width]
        dithered = np.minimum(255, np.where(fraction > threshold, floor + STEP, floor))
        result = np.where(fade_big & (enlarged < SOLID_FROM), dithered, result)
    if solid.any():
        result = np.where(_enlarge_mask(solid, scale_x, scale_y), SOLID, result)
    return result.astype(np.uint8)


def with_enlarged_alpha(image: Image.Image, source_alpha: np.ndarray | Image.Image) -> Image.Image:
    """``image`` (RGBA at its final size) with its alpha replaced by ``enlarge_dxt3_alpha`` of the original."""

    rgba = image.convert("RGBA")
    alpha = enlarge_dxt3_alpha(source_alpha, rgba.size)
    red, green, blue, _ = rgba.split()
    return Image.merge("RGBA", (red, green, blue, Image.fromarray(alpha, "L")))
