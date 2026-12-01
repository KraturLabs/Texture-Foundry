from __future__ import annotations

import argparse
import hashlib
import html
import json
import os
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import quote

import numpy as np
from PIL import Image, ImageFilter

from .m2_pack import _resize_rgba_preserving_hidden_rgb
from .texture_encode import (
    b1_index8_replacement_fits,
    dxt_replacement_fits,
    index8_dxt3_replacement_fits,
)
from .texture_review_template import TextureReviewItem, TextureReviewVariant, render_texture_review


_SELECTED_VARIANTS = {
    "palette": (False, 2, "palette-locked", "palette_locked", "palette_locked_preview"),
    "color-pop": (True, 2, "protected-color-pop", "color_pop", "color_pop_preview"),
    "palette-3x": (False, 3, "palette-locked-3x", "palette_locked_3x", "palette_locked_3x_preview"),
    "color-pop-3x": (True, 3, "protected-color-pop-3x", "color_pop_3x", "color_pop_3x_preview"),
    "palette-4x": (False, 4, "palette-locked-4x", "palette_locked_4x", "palette_locked_4x_preview"),
    "color-pop-4x": (True, 4, "protected-color-pop-4x", "color_pop_4x", "color_pop_4x_preview"),
    "palette-4x-single": (False, 4, "palette-locked-4x-single", "palette_locked_4x_single", "palette_locked_4x_single_preview"),
    "color-pop-4x-single": (True, 4, "protected-color-pop-4x-single", "color_pop_4x_single", "color_pop_4x_single_preview"),
}


@dataclass(frozen=True)
class ColorPopTexture:
    block_index: int
    texture_name: str
    texture_format: str
    width: int
    height: int
    source_width: int
    source_height: int
    original_url: str
    twox_url: str
    color_pop_twox_url: str
    three_x_url: str
    color_pop_three_x_url: str
    single_four_x_url: str
    color_pop_single_four_x_url: str
    four_x_url: str
    color_pop_four_x_url: str
    original_alpha_url: str
    twox_alpha_url: str
    color_pop_twox_alpha_url: str
    three_x_alpha_url: str
    color_pop_three_x_alpha_url: str
    single_four_x_alpha_url: str
    color_pop_single_four_x_alpha_url: str
    four_x_alpha_url: str
    color_pop_four_x_alpha_url: str


def _review_replacement_fits(width: int, height: int, texture_format: str) -> bool:
    """Route review-size checks through the matching DAT texture encoder."""

    if texture_format in {"DXT1", "DXT3"}:
        return dxt_replacement_fits(width, height, texture_format)
    if texture_format == "INDEX8":
        return b1_index8_replacement_fits(width, height)
    if texture_format == "INDEX8_DXT3":
        return index8_dxt3_replacement_fits(width, height)
    raise ValueError(f"Unsupported review texture format: {texture_format}")


def _variant_for_scale(selected_variant: str, scale: int) -> tuple[bool, int, str, str, str]:
    if scale == 4 and selected_variant.endswith("-4x-single"):
        return _SELECTED_VARIANTS[selected_variant]
    enhanced, _, _, _, _ = _SELECTED_VARIANTS[selected_variant]
    materialized_scale = max(2, scale)
    suffix = "" if materialized_scale == 2 else f"-{materialized_scale}x"
    return _SELECTED_VARIANTS[f"{'color-pop' if enhanced else 'palette'}{suffix}"]


def _sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _automatic_blur_radius(size: tuple[int, int]) -> float:
    return max(2.0, min(size) / 64.0)


def apply_palette_lock(
    original: Image.Image,
    current: Image.Image,
    *,
    blur_radius: float | None = None,
) -> Image.Image:
    """Restore the original's broad color while retaining current fine detail."""

    current_rgba = current.convert("RGBA")
    current_rgb = current_rgba.convert("RGB")
    original_rgb = original.convert("RGB").resize(
        current_rgb.size, Image.Resampling.LANCZOS
    )
    radius = _automatic_blur_radius(current_rgb.size) if blur_radius is None else blur_radius
    if radius <= 0:
        raise ValueError(f"Palette-lock blur radius must be positive, got {radius}")

    original_low = original_rgb.filter(ImageFilter.GaussianBlur(radius=radius))
    current_low = current_rgb.filter(ImageFilter.GaussianBlur(radius=radius))
    current_array = np.asarray(current_rgb, dtype=np.float32)
    correction = np.asarray(original_low, dtype=np.float32) - np.asarray(
        current_low, dtype=np.float32
    )
    locked_array = np.clip(np.rint(current_array + correction), 0, 255).astype(
        np.uint8
    )
    locked = Image.fromarray(locked_array, mode="RGB").convert("RGBA")
    locked.putalpha(current_rgba.getchannel("A"))
    return locked


def apply_vibrance(source: Image.Image, amount: float) -> Image.Image:
    """Increase muted saturation while preserving HSV brightness and RGBA alpha.

    ``amount`` is deliberately not a simple saturation multiplier. The boost fades
    as a pixel becomes more saturated, so already-colorful pixels move less than
    drab pixels. RGB is processed independently from alpha to preserve FFXI's
    hidden color data.
    """

    if not 0.0 <= amount <= 1.0:
        raise ValueError(f"Vibrance amount must be between 0 and 1, got {amount}")
    rgba = source.convert("RGBA")
    if amount == 0.0:
        return rgba.copy()

    red, green, blue, alpha = rgba.split()
    hue, saturation, value = Image.merge("RGB", (red, green, blue)).convert("HSV").split()
    saturation_lut = [
        min(255, round(level * (1.0 + amount * (1.0 - level / 255.0))))
        for level in range(256)
    ]
    adjusted_rgb = Image.merge(
        "HSV", (hue, saturation.point(saturation_lut), value)
    ).convert("RGB")
    adjusted = adjusted_rgb.convert("RGBA")
    adjusted.putalpha(alpha)
    return adjusted


def _smoothstep(values: np.ndarray, edge0: float, edge1: float) -> np.ndarray:
    position = np.clip((values - edge0) / (edge1 - edge0), 0.0, 1.0)
    return position * position * (3.0 - 2.0 * position)


def apply_protected_vibrance(
    source: Image.Image,
    reference: Image.Image,
    amount: float,
    *,
    neutral_start: float = 0.10,
    neutral_end: float = 0.20,
    brightness_start: float = 0.45,
    brightness_end: float = 0.65,
    reference_blur_radius: float | None = None,
) -> Image.Image:
    """Add vibrance while protecting bright neutrals identified in the original."""

    if not 0.0 <= amount <= 1.0:
        raise ValueError(f"Vibrance amount must be between 0 and 1, got {amount}")
    if not 0.0 <= neutral_start < neutral_end <= 1.0:
        raise ValueError("Neutral protection thresholds must increase within 0..1")
    if not 0.0 <= brightness_start < brightness_end <= 1.0:
        raise ValueError("Brightness protection thresholds must increase within 0..1")

    source_rgba = source.convert("RGBA")
    if amount == 0.0:
        return source_rgba.copy()
    source_rgb = source_rgba.convert("RGB")
    source_hsv = np.asarray(source_rgb.convert("HSV"), dtype=np.uint8).copy()

    reference_rgb = reference.convert("RGB").resize(
        source_rgb.size, Image.Resampling.LANCZOS
    )
    blur_radius = (
        max(1.0, min(source_rgb.size) / 128.0)
        if reference_blur_radius is None
        else reference_blur_radius
    )
    if blur_radius < 0:
        raise ValueError("Reference blur radius cannot be negative")
    if blur_radius:
        reference_rgb = reference_rgb.filter(
            ImageFilter.GaussianBlur(radius=blur_radius)
        )
    reference_hsv = np.asarray(reference_rgb.convert("HSV"), dtype=np.float32) / 255.0

    saturation = source_hsv[:, :, 1].astype(np.float32) / 255.0
    target_saturation = np.clip(
        saturation * (1.0 + amount * (1.0 - saturation)), 0.0, 1.0
    )
    neutral_protection = 1.0 - _smoothstep(
        reference_hsv[:, :, 1], neutral_start, neutral_end
    )
    bright_protection = _smoothstep(
        reference_hsv[:, :, 2], brightness_start, brightness_end
    )
    adjustment_weight = 1.0 - neutral_protection * bright_protection
    protected_saturation = saturation + (
        target_saturation - saturation
    ) * adjustment_weight
    source_hsv[:, :, 1] = np.clip(
        np.rint(protected_saturation * 255.0), 0, 255
    ).astype(np.uint8)

    adjusted_rgb = Image.fromarray(source_hsv, mode="HSV").convert("RGB")
    adjusted = adjusted_rgb.convert("RGBA")
    adjusted.putalpha(source_rgba.getchannel("A"))
    return adjusted


def _read_manifest(directory: Path) -> dict[int, dict[str, object]]:
    path = directory / "manifest.json"
    if not path.is_file():
        raise FileNotFoundError(f"Required manifest does not exist: {path}")
    document = json.loads(path.read_text(encoding="utf-8"))
    return {int(row["block_index"]): row for row in document["textures"]}


def _image_url(image_path: Path, output_dir: Path) -> str:
    relative = os.path.relpath(image_path.resolve(), output_dir.resolve())
    return quote(Path(relative).as_posix(), safe="/.")


def _save_rgb_preview(source: Image.Image, path: Path) -> None:
    """Save an opaque inspection copy so low FFXI alpha cannot hide useful RGB."""

    preview = source.convert("RGB").convert("RGBA")
    preview.putalpha(255)
    path.parent.mkdir(parents=True, exist_ok=True)
    preview.save(path, compress_level=1)


def _save_alpha_preview(source: Image.Image | Path, path: Path) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if isinstance(source, Path):
        with Image.open(source) as image:
            image.convert("RGBA").getchannel("A").save(path, compress_level=1)
    else:
        source.convert("RGBA").getchannel("A").save(path, compress_level=1)


def _render_card(texture: ColorPopTexture) -> str:
    name = html.escape(texture.texture_name)
    texture_format = html.escape(texture.texture_format)
    ratio = f"{texture.width} / {texture.height}"
    search = html.escape(
        f"{texture.block_index} {texture.texture_name} {texture.texture_format}".lower(),
        quote=True,
    )
    original_url = html.escape(texture.original_url, quote=True)
    twox_url = html.escape(texture.twox_url, quote=True)
    color_pop_twox_url = html.escape(texture.color_pop_twox_url, quote=True)
    three_x_url = html.escape(texture.three_x_url, quote=True)
    color_pop_three_x_url = html.escape(texture.color_pop_three_x_url, quote=True)
    four_x_url = html.escape(texture.four_x_url, quote=True)
    color_pop_four_x_url = html.escape(texture.color_pop_four_x_url, quote=True)
    preview_width = min(1200, max(220, round(440 * texture.width / texture.height)))
    return f"""
      <article class="texture-card" data-search="{search}" style="--split: 50%; --preview-width: {preview_width}px">
        <header class="card-header">
          <div>
            <p class="eyebrow">Block #{texture.block_index}</p>
            <h2>{name}</h2>
          </div>
          <div class="metadata">
            <span>{texture_format}</span>
            <span>2x {texture.source_width * 2}×{texture.source_height * 2}</span>
            <span>3x {texture.source_width * 3}×{texture.source_height * 3}</span>
            <span>4x {texture.source_width * 4}×{texture.source_height * 4}</span>
          </div>
        </header>
        <div class="choice-row">
          <div class="variant-controls" role="group" aria-label="Choose comparison for {name}">
            <span>Comparison</span>
            <button class="option-button comparison-button active" type="button" data-comparison="original-2x" aria-pressed="true">Original ↔ 2x</button>
            <button class="option-button comparison-button" type="button" data-comparison="original-3x" aria-pressed="false">Original ↔ 3x</button>
            <button class="option-button comparison-button" type="button" data-comparison="original-4x" aria-pressed="false">Original ↔ 4x</button>
            <button class="option-button comparison-button" type="button" data-comparison="2x-4x" aria-pressed="false">2x ↔ 4x</button>
          </div>
          <div class="variant-controls" role="group" aria-label="Choose color treatment for {name}">
            <span>Treatment</span>
            <button class="option-button treatment-button active" type="button" data-treatment="palette" aria-pressed="true">Palette locked</button>
            <button class="option-button treatment-button" type="button" data-treatment="color-pop" aria-pressed="false">Color pop</button>
          </div>
        </div>
        <div class="comparison-frame">
          <div class="wipe-stage" style="aspect-ratio: {ratio}"
               data-original-url="{original_url}"
               data-twox-url="{twox_url}"
               data-color-pop-twox-url="{color_pop_twox_url}"
               data-three-x-url="{three_x_url}"
               data-color-pop-three-x-url="{color_pop_three_x_url}"
               data-four-x-url="{four_x_url}"
               data-color-pop-four-x-url="{color_pop_four_x_url}">
            <img class="wipe-image left-image" src="{original_url}" alt="Original {name}" loading="lazy">
            <img class="wipe-image right-image" src="{twox_url}" alt="Palette-locked 2x {name}" loading="lazy">
            <span class="wipe-label left-label">Original</span>
            <span class="wipe-label right-label">Palette-locked 2x</span>
            <div class="wipe-divider"><span class="wipe-handle" aria-hidden="true">↔</span></div>
            <input class="wipe-slider" type="range" min="0" max="100" value="50"
                   aria-label="Compare Original and Palette-locked 2x {name}"
                   aria-valuetext="50% Original, 50% Palette-locked 2x">
          </div>
        </div>
        <div class="full-resolution-links">
          <a class="left-link" href="{original_url}" target="_blank">Open Original at full resolution</a>
          <a class="right-link" href="{twox_url}" target="_blank">Open Palette-locked 2x at full resolution</a>
        </div>
        <details class="tile-review">
          <summary>Show synchronized 3×3 tiled comparison</summary>
          <div class="comparison-frame">
            <div class="wipe-stage tiled-wipe" style="aspect-ratio: {ratio}">
              <div class="tile-layer left-tile" style="background-image: url('{original_url}')"></div>
              <div class="tile-layer right-tile" style="background-image: url('{twox_url}')"></div>
              <span class="wipe-label left-label">Original tiled</span>
              <span class="wipe-label right-label">Palette-locked 2x tiled</span>
              <div class="wipe-divider"><span class="wipe-handle" aria-hidden="true">↔</span></div>
            </div>
          </div>
        </details>
      </article>"""


def _legacy_render_gallery(textures: list[ColorPopTexture], *, title: str) -> str:
    cards = "\n".join(_render_card(texture) for texture in textures)
    return f"""<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>{html.escape(title)}</title>
  <style>
    :root {{ color-scheme: dark; --background: #0d1015; --surface: #151a22; --raised: #1c2330; --border: #303a4a; --text: #f3f6fb; --muted: #9aa7b8; --accent: #67d5a5; }}
    * {{ box-sizing: border-box; }}
    body {{ margin: 0; min-width: 320px; background: radial-gradient(circle at top, #172131 0, var(--background) 34rem); color: var(--text); font-family: Inter, ui-sans-serif, system-ui, -apple-system, "Segoe UI", sans-serif; }}
    .page-header {{ max-width: 1900px; margin: auto; padding: 3.5rem clamp(1rem, 3vw, 3rem) 2rem; }}
    .eyebrow {{ margin: 0 0 .45rem; color: var(--accent); font-size: .72rem; font-weight: 800; letter-spacing: .13em; text-transform: uppercase; }}
    h1 {{ margin: 0; font-size: clamp(2rem, 5vw, 4rem); line-height: 1; letter-spacing: -.045em; }}
    .intro {{ max-width: 72ch; margin: 1rem 0 0; color: var(--muted); line-height: 1.65; }}
    .notice {{ display: inline-block; margin-top: 1rem; padding: .55rem .75rem; border: 1px solid #725c2c; border-radius: .55rem; background: #302711; color: #f2d88e; font-size: .85rem; }}
    .toolbar {{ position: sticky; top: 0; z-index: 10; display: flex; gap: .75rem; align-items: center; padding: .9rem clamp(1rem, 3vw, 3rem); border-block: 1px solid var(--border); background: #0d1015ed; backdrop-filter: blur(18px); }}
    .search {{ flex: 1; padding: .78rem 1rem; border: 1px solid var(--border); border-radius: .7rem; background: var(--surface); color: var(--text); font: inherit; }}
    .reset-button {{ padding: .72rem .9rem; border: 1px solid var(--border); border-radius: .7rem; background: var(--surface); color: var(--muted); cursor: pointer; font-weight: 700; }}
    .reset-button:hover {{ color: var(--text); border-color: var(--muted); }}
    .count {{ min-width: 7rem; color: var(--muted); text-align: right; font-size: .9rem; }}
    main {{ display: grid; gap: 1rem; max-width: 1360px; margin: auto; padding: 1.25rem clamp(1rem, 3vw, 3rem) 5rem; }}
    .texture-card {{ width: 100%; overflow: clip; border: 1px solid var(--border); border-radius: 1rem; background: linear-gradient(145deg, var(--raised), var(--surface)); box-shadow: 0 14px 45px #0005; }}
    .texture-card[hidden] {{ display: none; }}
    .card-header {{ display: flex; justify-content: space-between; gap: 1rem; align-items: end; padding: 1.15rem 1.25rem; }}
    .card-header h2 {{ margin: 0; font-size: 1.2rem; }}
    .metadata {{ display: flex; gap: .45rem; color: var(--muted); font-size: .78rem; }}
    .metadata span {{ padding: .36rem .55rem; border: 1px solid var(--border); border-radius: .45rem; background: #0c1016aa; }}
    .choice-row {{ display: flex; flex-wrap: wrap; gap: .65rem 1.25rem; padding: 0 1.25rem .9rem; }}
    .variant-controls {{ display: flex; flex-wrap: wrap; gap: .5rem; align-items: center; color: var(--muted); font-size: .84rem; font-weight: 700; }}
    .option-button {{ padding: .45rem .7rem; border: 1px solid var(--border); border-radius: .55rem; background: #0c1016aa; color: var(--muted); cursor: pointer; font: inherit; }}
    .option-button:hover {{ color: var(--text); border-color: var(--muted); }}
    .option-button.active {{ border-color: #67d5a588; background: #18352d; color: #b9f4d9; box-shadow: inset 0 0 0 1px #67d5a533; }}
    .comparison-frame {{ padding-inline: 1rem; }}
    .wipe-stage {{ position: relative; width: min(100%, var(--preview-width)); max-height: 440px; margin-inline: auto; overflow: hidden; background: #727780; isolation: isolate; }}
    .wipe-image, .tile-layer {{ position: absolute; inset: 0; width: 100%; height: 100%; }}
    .wipe-image {{ display: block; object-fit: contain; user-select: none; pointer-events: none; }}
    .right-image, .right-tile {{ clip-path: inset(0 0 0 var(--split)); }}
    .wipe-label {{ position: absolute; top: .85rem; z-index: 4; padding: .5rem .65rem; border: 1px solid #ffffff35; border-radius: .45rem; background: #0a0d12c9; color: #fff; font-size: .76rem; font-weight: 800; letter-spacing: .02em; pointer-events: none; }}
    .left-label {{ left: .85rem; }}
    .right-label {{ right: .85rem; }}
    .wipe-divider {{ position: absolute; z-index: 4; top: 0; bottom: 0; left: var(--split); width: 2px; transform: translateX(-1px); background: #fff; box-shadow: 0 0 0 1px #0008, 0 0 18px #000b; pointer-events: none; }}
    .wipe-handle {{ position: absolute; top: 50%; left: 50%; display: grid; width: 2.7rem; height: 2.7rem; place-items: center; transform: translate(-50%, -50%); border: 2px solid #fff; border-radius: 50%; background: #111923e8; color: #fff; font-size: 1.15rem; box-shadow: 0 4px 18px #000a; }}
    .wipe-slider {{ position: absolute; z-index: 6; inset: 0; width: 100%; height: 100%; margin: 0; cursor: ew-resize; opacity: 0; }}
    .wipe-stage:has(.wipe-slider:focus-visible) .wipe-handle {{ outline: 3px solid #70a7ff; outline-offset: 3px; }}
    .full-resolution-links {{ display: flex; flex-wrap: wrap; gap: .55rem; padding: .8rem 1rem; border-top: 1px solid var(--border); }}
    .full-resolution-links a {{ color: var(--muted); font-size: .82rem; font-weight: 700; text-decoration: none; }}
    .full-resolution-links a:hover {{ color: var(--text); text-decoration: underline; }}
    .tile-review {{ border-top: 1px solid var(--border); }}
    .tile-review summary {{ padding: .85rem 1.25rem; cursor: pointer; color: var(--muted); font-weight: 700; }}
    .tiled-wipe {{ margin-bottom: 1rem; }}
    .tile-layer {{ background-repeat: repeat; background-size: 33.333333% auto; background-position: center; }}
    .empty-state {{ display: none; padding: 5rem 1rem; text-align: center; color: var(--muted); }}
    .empty-state.visible {{ display: block; }}
    @media (max-width: 700px) {{ .card-header {{ align-items: start; flex-direction: column; }} .comparison-frame {{ padding-inline: 0; }} .wipe-label {{ font-size: .68rem; }} .count {{ display: none; }} }}
  </style>
</head>
<body>
  <header class="page-header">
    <p class="eyebrow">FFXI Texture Foundry</p>
    <h1>{html.escape(title)}</h1>
    <p class="intro">Choose Original ↔ 2x, Original ↔ 3x, Original ↔ 4x, or the direct 2x ↔ 4x test, then choose Palette locked or Color pop. Every version shares the same compact 440-pixel viewer so the comparison measures visible relevance rather than raw pixel count.</p>
    <span class="notice">RGB inspection view: transparency is ignored here so hidden surface color stays visible. Actual alpha is unchanged. Preview experiment only — no DAT was built or installed.</span>
  </header>
  <section class="toolbar" aria-label="Review controls">
    <input id="search" class="search" type="search" placeholder="Search name or block number…" autocomplete="off">
    <button id="reset" class="reset-button" type="button">Reset comparisons</button>
    <div id="count" class="count">{len(textures)} textures</div>
  </section>
  <main>
    {cards}
    <div id="empty" class="empty-state">No textures match that search.</div>
  </main>
  <script>
    const search = document.querySelector('#search');
    const cards = [...document.querySelectorAll('.texture-card')];
    const count = document.querySelector('#count');
    const empty = document.querySelector('#empty');
    const reset = document.querySelector('#reset');
    cards.forEach(card => {{
      const slider = card.querySelector('.wipe-slider');
      const stage = card.querySelector('.wipe-stage:not(.tiled-wipe)');
      const title = card.querySelector('h2').textContent;
      const leftImage = card.querySelector('.left-image');
      const rightImage = card.querySelector('.right-image');
      const leftTile = card.querySelector('.left-tile');
      const rightTile = card.querySelector('.right-tile');
      const leftLabels = card.querySelectorAll('.left-label');
      const rightLabels = card.querySelectorAll('.right-label');
      const leftLink = card.querySelector('.left-link');
      const rightLink = card.querySelector('.right-link');
      let comparison = 'original-2x';
      let treatment = 'palette';
      let leftName = 'Original';
      let rightName = 'Palette-locked 2x';
      const source = key => {{
        if (key === 'original') return {{name: 'Original', url: stage.dataset.originalUrl}};
        const colorPop = treatment === 'color-pop';
        const urls = {{
          '2x': colorPop ? stage.dataset.colorPopTwoxUrl : stage.dataset.twoxUrl,
          '3x': colorPop ? stage.dataset.colorPopThreeXUrl : stage.dataset.threeXUrl,
          '4x': colorPop ? stage.dataset.colorPopFourXUrl : stage.dataset.fourXUrl,
        }};
        return {{name: `${{colorPop ? 'Color-pop' : 'Palette-locked'}} ${{key}}`, url: urls[key]}};
      }};
      const updateSplit = () => {{
        const left = Number(slider.value);
        card.style.setProperty('--split', `${{left}}%`);
        slider.setAttribute('aria-valuetext', `${{left}}% ${{leftName}}, ${{100 - left}}% ${{rightName}}`);
      }};
      const setActive = (selector, activeButton) => {{
        card.querySelectorAll(selector).forEach(candidate => {{
          const active = candidate === activeButton;
          candidate.classList.toggle('active', active);
          candidate.setAttribute('aria-pressed', String(active));
        }});
      }};
      const renderSelection = () => {{
        const keys = {{
          'original-2x': ['original', '2x'],
          'original-3x': ['original', '3x'],
          'original-4x': ['original', '4x'],
          '2x-4x': ['2x', '4x'],
        }}[comparison] || ['original', '2x'];
        const left = source(keys[0]);
        const right = source(keys[1]);
        leftName = left.name;
        rightName = right.name;
        leftImage.src = left.url;
        rightImage.src = right.url;
        leftImage.alt = `${{left.name}} ${{title}}`;
        rightImage.alt = `${{right.name}} ${{title}}`;
        leftTile.style.backgroundImage = `url("${{left.url}}")`;
        rightTile.style.backgroundImage = `url("${{right.url}}")`;
        leftLabels.forEach((label, index) => {{ label.textContent = `${{left.name}}${{index ? ' tiled' : ''}}`; }});
        rightLabels.forEach((label, index) => {{ label.textContent = `${{right.name}}${{index ? ' tiled' : ''}}`; }});
        leftLink.href = left.url;
        rightLink.href = right.url;
        leftLink.textContent = `Open ${{left.name}} at full resolution`;
        rightLink.textContent = `Open ${{right.name}} at full resolution`;
        slider.setAttribute('aria-label', `Compare ${{left.name}} and ${{right.name}} ${{title}}`);
        updateSplit();
      }};
      slider.addEventListener('input', updateSplit);
      card.querySelectorAll('.comparison-button').forEach(button => {{
        button.addEventListener('click', () => {{
          comparison = button.dataset.comparison;
          setActive('.comparison-button', button);
          renderSelection();
        }});
      }});
      card.querySelectorAll('.treatment-button').forEach(button => {{
        button.addEventListener('click', () => {{
          treatment = button.dataset.treatment;
          setActive('.treatment-button', button);
          renderSelection();
        }});
      }});
      renderSelection();
    }});
    reset.addEventListener('click', () => {{
      cards.forEach(card => {{
        const slider = card.querySelector('.wipe-slider');
        slider.value = 50;
        slider.dispatchEvent(new Event('input'));
        card.querySelector('[data-comparison="original-2x"]').click();
        card.querySelector('[data-treatment="palette"]').click();
      }});
    }});
    search.addEventListener('input', () => {{
      const query = search.value.trim().toLowerCase();
      let visible = 0;
      cards.forEach(card => {{ card.hidden = !!query && !card.dataset.search.includes(query); if (!card.hidden) visible += 1; }});
      count.textContent = `${{visible}} texture${{visible === 1 ? '' : 's'}}`;
      empty.classList.toggle('visible', visible === 0);
    }});
  </script>
</body>
</html>
"""


def _find_block_png(directory: Path, block_index: int) -> Path:
    matches = sorted(directory.glob(f"{block_index:04d}_*.png"))
    if len(matches) != 1:
        raise FileNotFoundError(
            f"Expected one PNG for block {block_index} in {directory}, found {len(matches)}"
        )
    return matches[0]


def _write_treatment_pair(
    original: Image.Image,
    current_path: Path,
    locked_path: Path,
    color_pop_path: Path,
    locked_preview_path: Path,
    color_pop_preview_path: Path,
    *,
    block_index: int,
    scale: int,
    pop_amount: float,
    blur_radius: float | None,
) -> tuple[int, int]:
    with Image.open(current_path) as current_image:
        current = current_image.convert("RGBA")
    locked = apply_palette_lock(original, current, blur_radius=blur_radius)
    color_pop = apply_protected_vibrance(locked, original, pop_amount)
    expected_alpha = current.getchannel("A").tobytes()
    if locked.getchannel("A").tobytes() != expected_alpha:
        raise RuntimeError(f"{scale}x palette lock changed alpha at block {block_index}")
    if color_pop.getchannel("A").tobytes() != expected_alpha:
        raise RuntimeError(f"{scale}x color-pop pass changed alpha at block {block_index}")
    locked_value = locked.convert("RGB").convert("HSV").getchannel("V")
    color_pop_value = color_pop.convert("RGB").convert("HSV").getchannel("V")
    if color_pop_value.tobytes() != locked_value.tobytes():
        raise RuntimeError(f"{scale}x color-pop pass changed brightness at block {block_index}")
    locked_path.parent.mkdir(parents=True, exist_ok=True)
    color_pop_path.parent.mkdir(parents=True, exist_ok=True)
    locked.save(locked_path)
    color_pop.save(color_pop_path)
    _save_rgb_preview(locked, locked_preview_path)
    _save_rgb_preview(color_pop, color_pop_preview_path)
    return current.size


def _render_gallery(textures: list[ColorPopTexture], *, title: str) -> str:
    items = []
    for texture in textures:
        definitions = [
            ("original", "Original", texture.original_url, texture.original_alpha_url),
            ("palette-2x", "Palette locked 2×", texture.twox_url, texture.twox_alpha_url),
            ("color-2x", "Color pop 2×", texture.color_pop_twox_url, texture.color_pop_twox_alpha_url),
            ("palette-3x", "Palette locked 3×", texture.three_x_url, texture.three_x_alpha_url),
            ("color-3x", "Color pop 3×", texture.color_pop_three_x_url, texture.color_pop_three_x_alpha_url),
            ("palette-4x-single", "Standard color 4×", texture.single_four_x_url, texture.single_four_x_alpha_url),
            ("color-4x-single", "Enhanced color 4×", texture.color_pop_single_four_x_url, texture.color_pop_single_four_x_alpha_url),
        ]
        if texture.four_x_url and texture.color_pop_four_x_url:
            definitions.extend([
                ("palette-4x", "Standard color 4× Double Pass", texture.four_x_url, texture.four_x_alpha_url),
                ("color-4x", "Enhanced color 4× Double Pass", texture.color_pop_four_x_url, texture.color_pop_four_x_alpha_url),
            ])
        items.append(TextureReviewItem(
            key=f"block-{texture.block_index}", name=f"#{texture.block_index} — {texture.texture_name}",
            metadata=(texture.texture_format, f"source {texture.source_width}×{texture.source_height}"),
            variants=tuple(TextureReviewVariant(key, label, rgb, alpha, rgb) for key, label, rgb, alpha in definitions),
        ))
    return render_texture_review(
        items, title=title,
        intro="Preview-only palette-lock and protected color-pop candidates. Combined is the opaque inspection RGB because no material-aware game composite exists; alpha is preserved and shown separately.",
        default_left="original", default_right="palette-2x", storage_key="ffxi-color-pop-review-standard-v1",
    )


def generate_color_pop_bakeoff(
    original_dir: Path,
    current_dir: Path,
    four_x_dir: Path | None,
    output_dir: Path,
    *,
    three_x_dir: Path,
    single_four_x_dir: Path | None = None,
    block_indices: list[int],
    pop_amount: float = 0.60,
    blur_radius: float | None = None,
    title: str = "Palette-lock and color-pop bake-off",
) -> Path:
    if not block_indices:
        raise ValueError("At least one texture block is required")
    if not 0.0 <= pop_amount <= 1.0:
        raise ValueError("Expected 0 <= color-pop amount <= 1")
    if blur_radius is not None and blur_radius <= 0:
        raise ValueError("Palette-lock blur radius must be positive")

    original_rows = _read_manifest(original_dir)
    current_rows = _read_manifest(current_dir)
    output_dir.mkdir(parents=True, exist_ok=True)
    locked_dir = output_dir / "palette-locked"
    pop_dir = output_dir / "protected-color-pop"
    locked_three_x_dir = output_dir / "palette-locked-3x"
    pop_three_x_dir = output_dir / "protected-color-pop-3x"
    locked_four_x_dir = output_dir / "palette-locked-4x"
    pop_four_x_dir = output_dir / "protected-color-pop-4x"
    locked_single_four_x_dir = output_dir / "palette-locked-4x-single"
    pop_single_four_x_dir = output_dir / "protected-color-pop-4x-single"
    preview_dir = output_dir / "rgb-preview"
    directories = [
        locked_dir,
        pop_dir,
        locked_three_x_dir,
        pop_three_x_dir,
        locked_single_four_x_dir,
        pop_single_four_x_dir,
    ]
    if four_x_dir is not None:
        directories.extend([locked_four_x_dir, pop_four_x_dir])
    for directory in directories:
        directory.mkdir(exist_ok=True)

    textures: list[ColorPopTexture] = []
    report_rows: list[dict[str, object]] = []
    for block_index in block_indices:
        if block_index not in original_rows or block_index not in current_rows:
            raise ValueError(f"Block {block_index} is missing from an input manifest")
        original_row = original_rows[block_index]
        current_row = current_rows[block_index]
        original_path = original_dir / str(original_row["output_file"])
        current_path = current_dir / str(current_row["output_file"])
        three_x_path = _find_block_png(three_x_dir, block_index)
        four_x_path = _find_block_png(four_x_dir, block_index) if four_x_dir is not None else None
        single_four_x_path = _find_block_png(single_four_x_dir or four_x_dir, block_index)
        if (
            not original_path.is_file()
            or not current_path.is_file()
            or not three_x_path.is_file()
            or (four_x_path is not None and not four_x_path.is_file())
            or not single_four_x_path.is_file()
        ):
            raise FileNotFoundError(
                f"Images for block {block_index} are missing: {original_path}, "
                f"{current_path}, {three_x_path}, {single_four_x_path}, {four_x_path}"
            )

        output_name = Path(str(current_row["output_file"])).name
        locked_path = locked_dir / output_name
        pop_path = pop_dir / output_name
        locked_preview_path = preview_dir / "palette-locked" / output_name
        pop_preview_path = preview_dir / "protected-color-pop" / output_name
        locked_three_x_path = locked_three_x_dir / output_name
        pop_three_x_path = pop_three_x_dir / output_name
        locked_three_x_preview_path = preview_dir / "palette-locked-3x" / output_name
        pop_three_x_preview_path = preview_dir / "protected-color-pop-3x" / output_name
        locked_four_x_path = locked_four_x_dir / output_name
        pop_four_x_path = pop_four_x_dir / output_name
        locked_four_x_preview_path = preview_dir / "palette-locked-4x" / output_name
        pop_four_x_preview_path = preview_dir / "protected-color-pop-4x" / output_name
        locked_single_four_x_path = locked_single_four_x_dir / output_name
        pop_single_four_x_path = pop_single_four_x_dir / output_name
        locked_single_four_x_preview_path = preview_dir / "palette-locked-4x-single" / output_name
        pop_single_four_x_preview_path = preview_dir / "protected-color-pop-4x-single" / output_name
        original_preview_path = preview_dir / "original" / output_name
        with Image.open(original_path) as original_image:
            original_rgba = original_image.convert("RGBA")
        twox_size = _write_treatment_pair(
            original_rgba,
            current_path,
            locked_path,
            pop_path,
            locked_preview_path,
            pop_preview_path,
            block_index=block_index,
            scale=2,
            pop_amount=pop_amount,
            blur_radius=blur_radius,
        )
        three_x_size = _write_treatment_pair(
            original_rgba,
            three_x_path,
            locked_three_x_path,
            pop_three_x_path,
            locked_three_x_preview_path,
            pop_three_x_preview_path,
            block_index=block_index,
            scale=3,
            pop_amount=pop_amount,
            blur_radius=blur_radius,
        )
        four_x_size = None
        if four_x_path is not None:
            four_x_size = _write_treatment_pair(
                original_rgba,
                four_x_path,
                locked_four_x_path,
                pop_four_x_path,
                locked_four_x_preview_path,
                pop_four_x_preview_path,
                block_index=block_index,
                scale=4,
                pop_amount=pop_amount,
                blur_radius=blur_radius,
            )
        single_four_x_size = _write_treatment_pair(
            original_rgba,
            single_four_x_path,
            locked_single_four_x_path,
            pop_single_four_x_path,
            locked_single_four_x_preview_path,
            pop_single_four_x_preview_path,
            block_index=block_index,
            scale=4,
            pop_amount=pop_amount,
            blur_radius=blur_radius,
        )
        source_width = int(original_row["width"])
        source_height = int(original_row["height"])
        if three_x_size != (source_width * 3, source_height * 3):
            raise RuntimeError(
                f"Block {block_index} 3x source is {three_x_size}; expected "
                f"{source_width * 3}x{source_height * 3}"
            )
        if four_x_size is not None and four_x_size != (twox_size[0] * 2, twox_size[1] * 2):
            raise RuntimeError(
                f"Block {block_index} 4x source is {four_x_size}; expected twice 2x {twox_size}"
            )
        if single_four_x_size != (source_width * 4, source_height * 4):
            raise RuntimeError(
                f"Block {block_index} regular 4x source is {single_four_x_size}; expected "
                f"{source_width * 4}x{source_height * 4}"
            )
        _save_rgb_preview(original_rgba, original_preview_path)
        alpha_paths = {
            "original": preview_dir / "alpha-original" / output_name,
            "twox": preview_dir / "alpha-palette-locked" / output_name,
            "color_twox": preview_dir / "alpha-protected-color-pop" / output_name,
            "three_x": preview_dir / "alpha-palette-locked-3x" / output_name,
            "color_three_x": preview_dir / "alpha-protected-color-pop-3x" / output_name,
            "single_four_x": preview_dir / "alpha-palette-locked-4x-single" / output_name,
            "color_single_four_x": preview_dir / "alpha-protected-color-pop-4x-single" / output_name,
        }
        alpha_sources = [
            (original_rgba, alpha_paths["original"]), (locked_path, alpha_paths["twox"]),
            (pop_path, alpha_paths["color_twox"]), (locked_three_x_path, alpha_paths["three_x"]),
            (pop_three_x_path, alpha_paths["color_three_x"]),
            (locked_single_four_x_path, alpha_paths["single_four_x"]),
            (pop_single_four_x_path, alpha_paths["color_single_four_x"]),
        ]
        if four_x_path is not None:
            alpha_paths["four_x"] = preview_dir / "alpha-palette-locked-4x" / output_name
            alpha_paths["color_four_x"] = preview_dir / "alpha-protected-color-pop-4x" / output_name
            alpha_sources.extend([
                (locked_four_x_path, alpha_paths["four_x"]),
                (pop_four_x_path, alpha_paths["color_four_x"]),
            ])
        for source, alpha_path in alpha_sources:
            _save_alpha_preview(source, alpha_path)

        textures.append(
            ColorPopTexture(
                block_index=block_index,
                texture_name=str(current_row["texture_name"]).strip(),
                texture_format=str(current_row["texture_format"]),
                width=int(current_row["width"]),
                height=int(current_row["height"]),
                source_width=source_width,
                source_height=source_height,
                original_url=_image_url(original_preview_path, output_dir),
                twox_url=_image_url(locked_preview_path, output_dir),
                color_pop_twox_url=_image_url(pop_preview_path, output_dir),
                three_x_url=_image_url(locked_three_x_preview_path, output_dir),
                color_pop_three_x_url=_image_url(pop_three_x_preview_path, output_dir),
                single_four_x_url=_image_url(locked_single_four_x_preview_path, output_dir),
                color_pop_single_four_x_url=_image_url(pop_single_four_x_preview_path, output_dir),
                four_x_url=_image_url(locked_four_x_preview_path, output_dir) if four_x_path is not None else "",
                color_pop_four_x_url=_image_url(pop_four_x_preview_path, output_dir) if four_x_path is not None else "",
                original_alpha_url=_image_url(alpha_paths["original"], output_dir),
                twox_alpha_url=_image_url(alpha_paths["twox"], output_dir),
                color_pop_twox_alpha_url=_image_url(alpha_paths["color_twox"], output_dir),
                three_x_alpha_url=_image_url(alpha_paths["three_x"], output_dir),
                color_pop_three_x_alpha_url=_image_url(alpha_paths["color_three_x"], output_dir),
                single_four_x_alpha_url=_image_url(alpha_paths["single_four_x"], output_dir),
                color_pop_single_four_x_alpha_url=_image_url(alpha_paths["color_single_four_x"], output_dir),
                four_x_alpha_url=_image_url(alpha_paths["four_x"], output_dir) if four_x_path is not None else "",
                color_pop_four_x_alpha_url=_image_url(alpha_paths["color_four_x"], output_dir) if four_x_path is not None else "",
            )
        )
        report_rows.append(
            {
                "block_index": block_index,
                "texture_name": str(current_row["texture_name"]).strip(),
                "texture_format": str(original_row["texture_format"]),
                "asset_class": str(current_row.get("asset_class", "")),
                "classification_source": str(current_row.get("classification_source", "")),
                "classification_confidence": str(
                    current_row.get("classification_confidence", "")
                ),
                "policy_id": str(current_row.get("policy_id", "")),
                "policy_version": current_row.get("policy_version"),
                "policy_label": str(current_row.get("policy_label", "")),
                "policy_action": str(current_row.get("policy_action", "")),
                "policy_reason": str(current_row.get("policy_reason", "")),
                "creative_enabled": bool(current_row.get("creative_enabled", False)),
                "source_width": int(original_row["width"]),
                "source_height": int(original_row["height"]),
                "four_x_supported": _review_replacement_fits(
                    int(original_row["width"]) * 4,
                    int(original_row["height"]) * 4,
                    str(original_row["texture_format"]),
                ),
                "three_x_supported": _review_replacement_fits(
                    int(original_row["width"]) * 3,
                    int(original_row["height"]) * 3,
                    str(original_row["texture_format"]),
                ),
                "alpha_preserved": True,
                "brightness_preserved": True,
                "current": str(current_path.resolve()),
                "current_3x": str(three_x_path.resolve()),
                "palette_locked": str(locked_path.resolve()),
                "color_pop": str(pop_path.resolve()),
                "palette_locked_3x": str(locked_three_x_path.resolve()),
                "color_pop_3x": str(pop_three_x_path.resolve()),
                "palette_locked_4x_single": str(locked_single_four_x_path.resolve()),
                "color_pop_4x_single": str(pop_single_four_x_path.resolve()),
                "original_preview": str(original_preview_path.resolve()),
                "palette_locked_preview": str(locked_preview_path.resolve()),
                "color_pop_preview": str(pop_preview_path.resolve()),
                "palette_locked_3x_preview": str(locked_three_x_preview_path.resolve()),
                "color_pop_3x_preview": str(pop_three_x_preview_path.resolve()),
                "palette_locked_4x_single_preview": str(locked_single_four_x_preview_path.resolve()),
                "color_pop_4x_single_preview": str(pop_single_four_x_preview_path.resolve()),
                "palette_lock_blur_radius_2x": blur_radius if blur_radius is not None else _automatic_blur_radius(twox_size),
                "palette_lock_blur_radius_3x": blur_radius if blur_radius is not None else _automatic_blur_radius(three_x_size),
                "palette_lock_blur_radius_4x": blur_radius if blur_radius is not None else _automatic_blur_radius(single_four_x_size),
            }
        )
        if four_x_path is not None:
            report_rows[-1].update({
                "current_4x": str(four_x_path.resolve()),
                "palette_locked_4x": str(locked_four_x_path.resolve()),
                "color_pop_4x": str(pop_four_x_path.resolve()),
                "palette_locked_4x_preview": str(locked_four_x_preview_path.resolve()),
                "color_pop_4x_preview": str(pop_four_x_preview_path.resolve()),
            })

    output = output_dir / "index.html"
    output.write_text(_render_gallery(textures, title=title), encoding="utf-8")
    (output_dir / "report.json").write_text(
        json.dumps(
            {
                "preview_only": True,
                "dat_built": False,
                "display_mode": "RGB with alpha forced opaque for inspection only",
                "color_pop_amount": pop_amount,
                "neutral_protection": {
                    "reference": "original texture",
                    "neutral_saturation_range": [0.10, 0.20],
                    "brightness_range": [0.45, 0.65],
                    "mask": "smooth",
                },
                "palette_lock": "current RGB plus low-frequency original-minus-current correction",
                "textures": report_rows,
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    return output


def _write_selected_treatment(
    original: Image.Image,
    current_path: Path,
    output_path: Path,
    preview_path: Path | None,
    *,
    enhanced: bool,
    block_index: int,
    scale: int,
    pop_amount: float,
    blur_radius: float | None,
) -> tuple[int, int]:
    with Image.open(current_path) as current_image:
        current = current_image.convert("RGBA")
    locked = apply_palette_lock(original, current, blur_radius=blur_radius)
    selected = apply_protected_vibrance(locked, original, pop_amount) if enhanced else locked
    if selected.getchannel("A").tobytes() != current.getchannel("A").tobytes():
        raise RuntimeError(f"{scale}x selected treatment changed alpha at block {block_index}")
    if enhanced:
        locked_value = locked.convert("RGB").convert("HSV").getchannel("V")
        selected_value = selected.convert("RGB").convert("HSV").getchannel("V")
        if selected_value.tobytes() != locked_value.tobytes():
            raise RuntimeError(f"{scale}x selected color treatment changed brightness at block {block_index}")
    output_path.parent.mkdir(parents=True, exist_ok=True)
    selected.save(output_path, compress_level=1)
    if preview_path is not None:
        _save_rgb_preview(selected, preview_path)
    return current.size


def _render_selected_gallery(rows: list[dict[str, object]], *, title: str) -> str:
    cards = []
    for row in rows:
        original_url = _image_url(Path(str(row["original_preview"])), Path(str(row["review_root"])))
        selected_url = _image_url(Path(str(row["selected_preview"])), Path(str(row["review_root"])))
        label = html.escape(str(row["selected_label"]))
        name = html.escape(str(row["texture_name"]))
        cards.append(
            f'<article><h2>{name}</h2><p>{label}</p><div class="pair">'
            f'<figure><img src="{original_url}" alt="Original {name}"><figcaption>Original</figcaption></figure>'
            f'<figure><img src="{selected_url}" alt="{label} {name}"><figcaption>{label}</figcaption></figure>'
            "</div></article>"
        )
    return f"""<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>{html.escape(title)}</title><style>
body{{font-family:Segoe UI,sans-serif;background:#111820;color:#edf1f4;margin:0;padding:2rem}}main{{max-width:1100px;margin:auto}}
article{{background:#1b2530;border:1px solid #354351;border-radius:12px;padding:1rem;margin:1rem 0}}h1,h2{{font-family:Georgia,serif}}
.pair{{display:grid;grid-template-columns:1fr 1fr;gap:1rem}}figure{{margin:0}}img{{width:100%;max-height:440px;object-fit:contain;background:#0b1016;image-rendering:auto}}figcaption{{padding:.5rem 0;color:#b9c4cc}}
@media(max-width:700px){{.pair{{grid-template-columns:1fr}}}}</style></head>
<body><main><h1>{html.escape(title)}</h1><p>Only the chosen full-run output was prepared. The cached native 4x master remains reusable if the choice changes later.</p>{''.join(cards)}</main></body></html>"""


def prepare_selected_outputs(
    original_dir: Path,
    cleaned_4x_dir: Path,
    output_dir: Path,
    *,
    block_indices: list[int],
    selected_variant: str,
    pop_amount: float = 0.60,
    blur_radius: float | None = None,
) -> list[dict[str, object]]:
    """Prepare only the chosen treatment and format-required fallback scale."""

    if selected_variant not in _SELECTED_VARIANTS:
        raise ValueError(f"Unknown selected review variant: {selected_variant}")
    if not block_indices:
        raise ValueError("At least one texture block is required")
    if not 0.0 <= pop_amount <= 1.0:
        raise ValueError("Expected 0 <= color-pop amount <= 1")

    original_rows = _read_manifest(original_dir)
    enhanced, requested_scale, _, _, _ = _SELECTED_VARIANTS[selected_variant]
    output_dir.mkdir(parents=True, exist_ok=True)
    report_rows: list[dict[str, object]] = []
    for block_index in block_indices:
        original_row = original_rows.get(block_index)
        if original_row is None:
            raise ValueError(f"Block {block_index} is missing from the original manifest")
        original_path = original_dir / str(original_row["output_file"])
        cleaned_path = _find_block_png(cleaned_4x_dir, block_index)
        if not original_path.is_file():
            raise FileNotFoundError(f"Original image for block {block_index} is missing: {original_path}")

        width = int(original_row["width"])
        height = int(original_row["height"])
        texture_format = str(original_row["texture_format"])
        fitting_scales = [
            scale
            for scale in range(requested_scale, 0, -1)
            if _review_replacement_fits(width * scale, height * scale, texture_format)
        ]
        if not fitting_scales:
            raise RuntimeError(f"No selected review scale fits block {block_index}")
        actual_scale = fitting_scales[0]
        materialized_scale = max(2, actual_scale)
        selected_definition = _variant_for_scale(selected_variant, materialized_scale)
        _, _, source_folder, report_field, preview_field = selected_definition

        output_name = Path(str(original_row["output_file"])).name
        current_path = cleaned_path
        if materialized_scale != 4:
            current_path = output_dir / "selected-source" / f"{materialized_scale}x" / output_name
            with Image.open(cleaned_path) as cleaned_image:
                resized = _resize_rgba_preserving_hidden_rgb(
                    cleaned_image.convert("RGBA"),
                    (width * materialized_scale, height * materialized_scale),
                )
            current_path.parent.mkdir(parents=True, exist_ok=True)
            resized.save(current_path)

        output_path = output_dir / source_folder / output_name
        with Image.open(original_path) as original_image:
            original_rgba = original_image.convert("RGBA")
        selected_size = _write_selected_treatment(
            original_rgba,
            current_path,
            output_path,
            None,
            enhanced=enhanced,
            block_index=block_index,
            scale=materialized_scale,
            pop_amount=pop_amount,
            blur_radius=blur_radius,
        )
        expected_size = (width * materialized_scale, height * materialized_scale)
        if selected_size != expected_size:
            raise RuntimeError(
                f"Block {block_index} selected source is {selected_size}; expected {expected_size}"
            )
        row: dict[str, object] = {
            "block_index": block_index,
            "texture_name": str(original_row["texture_name"]).strip(),
            "texture_format": texture_format,
            "source_width": width,
            "source_height": height,
            "asset_class": str(original_row.get("asset_class", "")),
            "classification_source": str(original_row.get("classification_source", "")),
            "classification_confidence": str(original_row.get("classification_confidence", "")),
            "policy_id": str(original_row.get("policy_id", "")),
            "policy_version": original_row.get("policy_version"),
            "policy_label": str(original_row.get("policy_label", "")),
            "policy_action": str(original_row.get("policy_action", "")),
            "policy_reason": str(original_row.get("policy_reason", "")),
            "creative_enabled": bool(original_row.get("creative_enabled", False)),
            "selected_variant": selected_variant,
            "requested_scale": requested_scale,
            "actual_scale": actual_scale,
            "materialized_scale": materialized_scale,
            "four_x_supported": _review_replacement_fits(width * 4, height * 4, texture_format),
            "three_x_supported": _review_replacement_fits(width * 3, height * 3, texture_format),
            "original_preview": str(original_path.resolve()),
            report_field: str(output_path.resolve()),
            preview_field: str(output_path.resolve()),
            "selected_output": str(output_path.resolve()),
            "selected_output_sha256": _sha256_file(output_path),
            "selected_preview": str(output_path.resolve()),
        }
        report_rows.append(row)
    return report_rows


def generate_selected_review(
    original_dir: Path,
    cleaned_4x_dir: Path,
    output_dir: Path,
    *,
    block_indices: list[int],
    selected_variant: str,
    pop_amount: float = 0.60,
    blur_radius: float | None = None,
    title: str = "Selected enhancement review",
) -> Path:
    """Prepare a chosen treatment and its explicit/manual review report."""

    report_rows = prepare_selected_outputs(
        original_dir,
        cleaned_4x_dir,
        output_dir,
        block_indices=block_indices,
        selected_variant=selected_variant,
        pop_amount=pop_amount,
        blur_radius=blur_radius,
    )
    report_path = output_dir / "report.json"
    report_path.write_text(
        json.dumps(
            {
                "preview_only": True,
                "dat_built": False,
                "display_assets": "source and selected output; sampled review flattens RGB in memory",
                "selected_variant": selected_variant,
                "color_pop_amount": pop_amount,
                "textures": report_rows,
            },
            separators=(",", ":"),
        ) + "\n",
        encoding="utf-8",
    )
    return report_path


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Build a preview-only FFXI palette-lock and color-pop bake-off"
    )
    parser.add_argument("--original", required=True, type=Path)
    parser.add_argument("--current", required=True, type=Path)
    parser.add_argument("--current-3x", required=True, type=Path)
    parser.add_argument("--current-4x", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--blocks", required=True, type=int, nargs="+")
    parser.add_argument("--pop", type=float, default=0.60)
    parser.add_argument("--blur-radius", type=float)
    parser.add_argument("--title", default="Palette-lock and color-pop bake-off")
    args = parser.parse_args()
    output = generate_color_pop_bakeoff(
        args.original,
        args.current,
        args.current_4x,
        args.output,
        three_x_dir=args.current_3x,
        block_indices=args.blocks,
        pop_amount=args.pop,
        blur_radius=args.blur_radius,
        title=args.title,
    )
    print(f"Palette-lock bake-off written to {output.resolve()}")


if __name__ == "__main__":
    main()
