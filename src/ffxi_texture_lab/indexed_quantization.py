from __future__ import annotations

from dataclasses import dataclass
from math import sqrt

import numpy as np
from PIL import Image

QUANTIZATION_MODES = (
    "balanced",
    "alpha-priority",
    "rgb-priority",
)


@dataclass(frozen=True)
class IndexedQuantization:
    mode: str
    indices: bytes
    image: Image.Image
    metrics: dict[str, object]


def bgra_palette_to_rgba(palette_bgra: bytes) -> np.ndarray:
    """Return the exact 256-entry source palette in RGBA channel order."""

    if len(palette_bgra) != 1024:
        raise ValueError("Indexed quantization requires exactly 256 BGRA entries")
    bgra = np.frombuffer(palette_bgra, dtype=np.uint8).reshape(256, 4)
    return bgra[:, [2, 1, 0, 3]].copy()


def _select_indices(
    pixels: np.ndarray,
    palette: np.ndarray,
    mode: str,
    *,
    chunk_pixels: int,
) -> np.ndarray:
    if mode not in QUANTIZATION_MODES:
        raise ValueError(f"Unknown indexed quantization mode: {mode}")
    if chunk_pixels <= 0:
        raise ValueError("chunk_pixels must be positive")

    result = np.empty(len(pixels), dtype=np.uint8)
    palette_i32 = palette.astype(np.int32)
    if mode == "balanced":
        # Equal aggregate influence for RGB and alpha: three RGB channel errors plus three times the stored-alpha
        # error. Expanded, without the pixel's own square (the same for every entry); every value stays under 2^24,
        # so float32 is exact and ties go to the first entry.
        weights = np.array([1, 1, 1, 3], dtype=np.int32)
        linear = (-2 * palette_i32 * weights).T.astype(np.float32)
        constant = (palette_i32**2 * weights).sum(axis=1).astype(np.float32)
        for start in range(0, len(pixels), chunk_pixels):
            candidates = pixels[start:start + chunk_pixels].astype(np.float32)
            result[start:start + chunk_pixels] = np.argmin(candidates @ linear + constant, axis=1)
        return result
    for start in range(0, len(pixels), chunk_pixels):
        end = min(len(pixels), start + chunk_pixels)
        candidates = pixels[start:end].astype(np.int32)
        delta = candidates[:, None, :] - palette_i32[None, :, :]
        rgb_squared = np.sum(delta[:, :, :3] ** 2, axis=2)
        alpha_absolute = np.abs(delta[:, :, 3])
        if mode == "alpha-priority":
            minimum_alpha = np.min(alpha_absolute, axis=1, keepdims=True)
            score = np.where(alpha_absolute == minimum_alpha, rgb_squared, np.iinfo(np.int32).max)
        else:
            minimum_rgb = np.min(rgb_squared, axis=1, keepdims=True)
            score = np.where(
                rgb_squared == minimum_rgb,
                alpha_absolute,
                np.iinfo(np.int32).max,
            )
        result[start:end] = np.argmin(score, axis=1).astype(np.uint8)
    return result


def _error_metrics(target: np.ndarray, encoded: np.ndarray) -> dict[str, object]:
    delta = encoded.astype(np.int32) - target.astype(np.int32)
    absolute = np.abs(delta)
    squared = delta.astype(np.float64) ** 2
    rgb_absolute = absolute[:, :3]
    rgb_squared = squared[:, :3]
    alpha_absolute = absolute[:, 3]
    alpha_squared = squared[:, 3]

    alpha_bands = (
        ("0", target[:, 3] == 0),
        ("1-63", (target[:, 3] >= 1) & (target[:, 3] <= 63)),
        ("64-127", (target[:, 3] >= 64) & (target[:, 3] <= 127)),
        ("128-255", target[:, 3] >= 128),
    )
    rgb_by_alpha: dict[str, object] = {}
    for label, mask in alpha_bands:
        count = int(np.count_nonzero(mask))
        rgb_by_alpha[label] = {
            "pixel_count": count,
            "rgb_mae": float(np.mean(rgb_absolute[mask])) if count else None,
            "rgb_rmse": float(sqrt(float(np.mean(rgb_squared[mask])))) if count else None,
        }

    return {
        "pixel_count": len(target),
        "rgba_exact_pixel_fraction": float(np.mean(np.all(absolute == 0, axis=1))),
        "rgb_mae": float(np.mean(rgb_absolute)),
        "rgb_rmse": float(sqrt(float(np.mean(rgb_squared)))),
        "rgb_max_absolute_error": int(np.max(rgb_absolute)),
        "alpha_mae": float(np.mean(alpha_absolute)),
        "alpha_rmse": float(sqrt(float(np.mean(alpha_squared)))),
        "alpha_max_absolute_error": int(np.max(alpha_absolute)),
        "alpha_exact_pixel_fraction": float(np.mean(alpha_absolute == 0)),
        "rgb_error_by_target_alpha": rgb_by_alpha,
    }


def measure_rgba_error(target: Image.Image, encoded: Image.Image) -> dict[str, object]:
    """Measure RGB and alpha error separately without choosing an approval threshold."""

    target_rgba = target.convert("RGBA")
    encoded_rgba = encoded.convert("RGBA")
    if encoded_rgba.size != target_rgba.size:
        raise ValueError(
            f"RGBA metric dimensions differ: {target_rgba.size} versus {encoded_rgba.size}"
        )
    target_pixels = np.asarray(target_rgba, dtype=np.uint8).reshape(-1, 4)
    encoded_pixels = np.asarray(encoded_rgba, dtype=np.uint8).reshape(-1, 4)
    return _error_metrics(target_pixels, encoded_pixels)


def quantize_rgba_to_source_palette(
    candidate: Image.Image,
    palette_bgra: bytes,
    *,
    mode: str,
    chunk_pixels: int = 4096,
) -> IndexedQuantization:
    """Map RGBA pixels to an unchanged FFXI BGRA palette deterministically."""

    rgba = candidate.convert("RGBA")
    target = np.asarray(rgba, dtype=np.uint8).reshape(-1, 4)
    palette = bgra_palette_to_rgba(palette_bgra)
    # Refined images often contain hundreds of thousands of repeated RGBA values.
    # Quantize each distinct color once, then expand it back to the full image.
    unique_target, inverse = np.unique(target, axis=0, return_inverse=True)
    unique_indices = _select_indices(
        unique_target,
        palette,
        mode,
        chunk_pixels=chunk_pixels,
    )
    indices = unique_indices[inverse]
    encoded = palette[indices]
    image = Image.fromarray(encoded.reshape(rgba.height, rgba.width, 4), mode="RGBA")
    metrics = _error_metrics(target, encoded)
    metrics["used_palette_entries"] = int(len(np.unique(indices)))
    return IndexedQuantization(
        mode=mode,
        indices=indices.tobytes(),
        image=image,
        metrics=metrics,
    )
