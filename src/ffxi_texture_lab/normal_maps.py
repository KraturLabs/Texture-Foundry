"""Normal maps for finished textures: PBRFusion 4's depth with Texture Foundry's own post-processing.

The output folder is plain files any renderer or tool can use (see README_TEXT). The recipe is the one chosen
on 2026-11-29: PBRFusion 4 height of the texture wrapped 1/8 a side, blended across its own edges so a repeating
texture has no crease, as float (no 256 steps), slope matched to a 512 texture, the PBRFusion node's own smoothing
and strength, then a share of the picture's brightness at its own pixel slope: 20 % then, 10 % since 2026-12-05
(the 20 % cut the joints between stones too deep), with a 3-pixel median on the height since 2026-12-12
(it took a sawtooth off every crack). Also since 2026-12-12, for the game's own dim, low-contrast textures (Lower
Jeuno's floor showed only a few of its stones): the model sees a local-contrast copy of the picture, the thin light
lines between stones are carved into the height as grooves, and the normal map keeps only detail smaller than a
16th of the texture, as XIris's heights already did. PBRFusion 4: NightRaven109/PBRFusion4
(Apache-2.0); the model loading below follows its ComfyUI node (Night1099/COMFYUI-PBRFusion4, Apache-2.0).
"""
from __future__ import annotations

import contextlib
import errno
import json
import os
import re
import shutil
import struct
import tempfile
import time
from collections.abc import Callable, Iterable
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np

from .extract_dat import BLOCK_HEADER_SIZE, BLOCK_PADDING, decode_dxt, scan_texture_blocks

# A map type's recipe. A newer recipe for a type leaves maps made with an older one in place until someone asks
# for an update (make_normal_maps remake_older). Roughness will be another type, added without remaking these.
NORMAL_RECIPE = "pbrfusion4-local-grout0.15-detail16-median3-mix0.1-v1"
HEIGHT_RECIPE = "pbrfusion4-local-grout0.15-median3-height-v1"
MAP_TYPES = {"normal": NORMAL_RECIPE, "height": HEIGHT_RECIPE}
STORE_FOLDERS = {"normal": "normals", "height": "heights"}
MIX = 0.1
MAX_SIDE = 1024      # PBRFusion's own working size: a bigger map has no more depth detail
REF = 512            # the slope of a texture this many pixels across is unchanged by the size match
WRAP = 1 / 8         # wrap padding, as a share of each side
# How deep the light lines between stones are carved, as a share of the height's range. At 0.15 Lower Jeuno's floor
# kept nearly every stone of its painted pattern; 0.25 turned scratches into cuts (2026-12-12).
GROUT = 0.15
# Maps keep only detail smaller than a 16th of the texture (2026-12-12): the model's broad slopes slid whole walls in
# XIris and drew dark bands along ledges, and soaked up the strength while the stones stayed flat.
DETAIL = 1 / 16
# Surface textures (zone models, ships, character and gear). Effects, UI and the like get no map.
SURFACE_CATEGORIES = {"model", "ship", "ship_f", "tim", "timws"}
# GPU memory, measured on an RTX 5090: the model holds 1.82 GiB, and one pass adds 3,460 bytes live per working
# pixel (384x384 to 1024x1024). The per-pixel figure adds the allocator's slack, as Enhance's does
# (upscale.TYPICAL_RESERVED_BYTES_PER_PIXEL).
MODEL_BYTES = 1_950 * 1024**2
PASS_BYTES_PER_PIXEL = 4_200
# Cards that are not NVIDIA run PBRFusion 4 converted to one fp16 ONNX graph through DirectML
# (scripts/export-normal-map-onnx.py), published as a pinned download. Measured on an RTX 5090 through DirectML
# (2026-12-01): the model holds 1.88 GiB, and a pass adds 7,000-9,900 bytes per working pixel (384 to 1024), its
# attention computed in slices; the per-pixel figure is the largest seen, rounded up.
DIRECTML_GRAPH = "pbrfusion4-depth-fp16.onnx"
DIRECTML_MODEL_BYTES = 1_950 * 1024**2
DIRECTML_PASS_BYTES_PER_PIXEL = 10_240
XIRIS_ROUGHNESS = 107   # 0.42, XIris's median roughness: filler for XIris builds that don't read pack.ini (1.0.14)
# The pack's own word on what its maps hold (owner, 2026-12-12): roughness is left to XIris's own values (its material
# table and finish grids), since a pack's flat 0.42 replaced them for every texture it covers (wood's 0.84, metal's
# 0.13), and other packs may or may not carry real roughness. Metal too (owner, 2026-12-12): XIris labels it itself
# (scenery labels, finish grids, characters' gear) and reads no pack's metal yet; our metal chain is all zeros, so this
# keeps it from ever overriding those labels. Written beside index.bin; an XIris build that reads it keeps its own
# values for this pack, older ones ignore it and use the 0.42 as before.
XIRIS_PACK_INI = ("; What this pack's maps hold besides normals (Texture Foundry). none: XIris keeps its own.\n"
                  "roughness = none\nmetal = none\n")
# XIris's parallax heights keep only detail smaller than a 64th of the texture (2026-12-12): the model's broad slopes
# slid whole walls and drew dark bands along ledges in game, and at a 16th its mid-sized guesses (darker patches of
# colour) still made blobs across Jeuno's stone floors, while each stone keeps its depth at a 64th. That leaves about
# half the spread, so it is doubled (Jeuno's 322 heights average a 16th's spread again), softly limited at 0 and 1.
XIRIS_HEIGHT_BLUR = 1 / 64
XIRIS_HEIGHT_GAIN = 2.0
XIRIS_HEIGHT_RECIPE = "detail64-gain2-v1"   # written to xiris/heights-recipe.txt; another value remakes every .vhgt
XIRIS_MAX_FILE = 64 * 1024**2   # XIris reads a map file of at most this (material_read_file)

# Players' own maps (docs/architecture/BYO_MATERIAL_MAPS_PLAN.md): folders laid out like the browse folders below
# <game>/<source>/, "ROM/<folder>/<file>/<block> <texture> <word>.png", matched to textures by DAT path and texture
# name. The last word says what the file holds; a packed word spells its channels in red, green, blue, alpha order.
# Texture Foundry keeps its own copy, a picture per channel and texture (imports/<channel>/<key>.png), and never
# changes the player's files.
IMPORT_CHANNELS = ("normal", "height", "roughness", "metallic", "occlusion", "emissive")
IMPORT_WORDS = {"normal": {"normal": "rgb"}, "height": {"height": "grey"}, "roughness": {"roughness": "grey"},
                "smoothness": {"smoothness": "grey"}, "gloss": {"smoothness": "grey"},
                "metallic": {"metallic": "grey"}, "occlusion": {"occlusion": "grey"}, "emissive": {"emissive": "rgb"}}
PACKED_LETTERS = {"ao": "occlusion", "a": "occlusion", "o": "occlusion", "r": "roughness", "s": "smoothness",
                  "g": "smoothness", "m": "metallic", "e": "emissive", "x": None}
IMPORT_EXTENSIONS = {".png", ".tga", ".tif", ".tiff"}
NO_MATCH = "Skipped: No matching texture in your texture sources"
WRONG_FORMAT = "Skipped: Maps only work on textures saved as DXT1 or DXT3"
ROM_FOLDER = re.compile(r"ROM\d*", re.IGNORECASE)
MAX_IMPORT_SIDE = 16384   # a shared set is untrusted: nothing bigger is read
VIEW_TYPES = ("normal", "height", "roughness", "metallic", "occlusion", "emissive", "color")
VIEW_SUFFIXES = tuple(f" {view_type}.png" for view_type in VIEW_TYPES)

README_TEXT = r"""Normal and material maps — FFXI Texture Foundry (experimental)

These are the maps Texture Foundry has generated or imported for your FFXI textures.
AI-generated maps are not hand corrected, so some may not look right.

IMPORTANT: Do not edit these files in place. They link to Texture Foundry's saved
maps and this folder is rebuilt after each run. Copy any files you want to edit
into a separate folder of your own.

Using your own maps

1. Find a texture in this folder. Under the game and source names, its folder
   follows the ROM structure of the original DAT. For example:

   <game>\<source>\ROM\1\31\042 kabe_0 normal.png

2. Make a folder of your own outside the Texture Foundry folder, e.g.
   Documents\My Custom Maps, and copy the map into it, preserving the ROM
   structure and filename:

   Documents\My Custom Maps\ROM\1\31\042 kabe_0 normal.png

   042 and kabe_0 are examples; keep the actual block number and texture name.
   The 31 folder has no .DAT extension.

3. Edit the copied image. In Texture Foundry, open Enhance, then Settings next
   to Make normal maps. Under Texture Sources, click Add folder and select
   My Custom Maps. No DAT files are required there.

4. Wait for the import to finish. If a texture is not matched, include its
   original game texture or active XIPivot pack in Texture Sources. Make normal
   maps can remain off when you only want to import custom maps. If it is on,
   including the original game textures also generates maps for all of them,
   which can take many hours.

5. If XIris is connected, restart FFXI after the maps are ready.

After editing a map again, click Add folder and select the same folder once
more. Saving the file or restarting Texture Foundry does not import the changes.

Texture Foundry uses your imported maps instead of generated ones. If anything
is skipped, the Settings window says so; see work\storage\normal-maps\imports-report.txt for the reason.

File naming and formats

Use PNG, TGA or TIFF images, 8- or 16-bit. Match the proportions of the texture.
A filename must end with normal, height, roughness, smoothness (or gloss),
metallic, occlusion, emissive, or a packed-map channel word. Packed words spell
the red, green, blue, alpha channels in order: orm, arm, rma, mrao, meso
(o or ao = occlusion, r = roughness, s or g = smoothness, m = metallic,
e = emissive, x = unused).

normal: RGB normal map, DirectX convention. Flat is (128, 128, 255).
        If your editor uses OpenGL normals, flip the green channel.
height: Grayscale height map, white = high. A supplied height map without a
        normal map gets a normal map generated from it without AI.

Generated maps are at most 1024 pixels on each side.

XIris uses your normal maps. Versions up to 1.0.15 also use your roughness maps;
newer versions use their own roughness instead. Metallic and height data is
prepared for XIris, but current versions do not use it. Occlusion and emissive
maps are imported but not sent to XIris.

Color reference images

If you enable Save color reference images in Settings, files ending in
color.png appear beside the maps. They help you identify the corresponding
texture and make custom maps. Editing a color reference image does not change
the texture in FFXI. Texture Foundry does not import replacement color textures.
"""

M64 = (1 << 64) - 1
FNV_PRIME = 0x100000001B3


def content_key(width: int, height: int, tag: int, data: bytes) -> int:
    """FNV-1a over 64-bit words with a splitmix64 finish (tag 1 DXT1, 2 DXT3): the key XIris and Vana use."""
    x = ((0xCBF29CE484222325 ^ ((width << 32) | height)) * FNV_PRIME) & M64
    x = ((x ^ tag) * FNV_PRIME) & M64
    count = len(data) // 8
    for value in struct.unpack_from(f"<{count}Q", data):
        x = ((x ^ value) * FNV_PRIME) & M64
    for value in data[count * 8:]:
        x = ((x ^ value) * FNV_PRIME) & M64
    x = ((x ^ (x >> 30)) * 0xBF58476D1CE4E5B9) & M64
    x = ((x ^ (x >> 27)) * 0x94D049BB133111EB) & M64
    return x ^ (x >> 31)


def dxt_key(width: int, height: int, dxt3: bool, payload: bytes) -> str | None:
    blocks = ((width + 3) // 4) * ((height + 3) // 4)
    size = blocks * (16 if dxt3 else 8)
    if len(payload) < size:
        return None
    data = payload[:size]
    if dxt3:
        array = np.frombuffer(data, np.uint8).reshape(-1, 16).copy()
        alpha = array[:, :8]
        array[:, :8] = np.minimum((alpha & 15) * 2, 15) | (np.minimum((alpha >> 4) * 2, 15) << 4)
        data = array.tobytes()
    return f"{content_key(width, height, 2 if dxt3 else 1, data):016x}"


def working_size(width: int, height: int) -> tuple[int, int]:
    """The node's working size for a picture: the longer side at most 1024, the shorter at least 384, multiples of 8."""
    scale = (1024 / max(height, width) if max(height, width) > 1024
             else 384 / min(height, width) if min(height, width) < 384 else 1.0)
    return max(8, round(width * scale / 8) * 8), max(8, round(height * scale / 8) * 8)


def map_size(width: int, height: int, max_side: int = MAX_SIDE) -> tuple[int, int]:
    """The normal map's size for a texture of this size."""
    if max(width, height) <= max_side:
        return width, height
    s = max_side / max(width, height)
    return max(4, round(width * s)), max(4, round(height * s))


def pass_bytes(width: int, height: int, bytes_per_pixel: int = PASS_BYTES_PER_PIXEL) -> int:
    """GPU memory one map of this size needs on top of the model: its wrapped picture at the working size."""
    columns, rows = working_size(width + 2 * round(width * WRAP), height + 2 * round(height * WRAP))
    return columns * rows * bytes_per_pixel


class PBRFusion4Depth:
    """PBRFusion 4 (Lotus-D, one step) as a height estimator: rgb HxWx3 uint8 -> HxW float32 height."""

    def __init__(self, model_path: Path) -> None:
        import torch
        from diffusers import AutoencoderKL, UNet2DConditionModel
        from safetensors import safe_open
        from safetensors.torch import load_file
        from transformers import CLIPTextConfig, CLIPTextModel, CLIPTokenizer

        from .upscale import NO_USABLE_NVIDIA, allocator_limit_bytes

        if not torch.cuda.is_available():
            raise RuntimeError(NO_USABLE_NVIDIA)
        self.torch = torch
        device = torch.device("cuda")
        # Enhance's cap: past it Windows backs CUDA memory with system RAM instead of failing, and the run crawls.
        free, total = torch.cuda.mem_get_info()
        self.limit = allocator_limit_bytes(int(free), int(total), int(torch.cuda.memory_reserved()))
        torch.cuda.set_per_process_memory_fraction(self.limit / total)
        with safe_open(str(model_path), framework="pt") as stream:
            metadata = stream.metadata()
        weights = load_file(str(model_path), device="cpu")

        def part(prefix: str) -> dict:
            return {key[len(prefix):]: value for key, value in weights.items() if key.startswith(prefix)}

        def config(name: str) -> dict:
            return {key: value for key, value in json.loads(metadata[name]).items() if not key.startswith("_")}

        unet = UNet2DConditionModel(**config("unet/config.json"))
        unet.load_state_dict(part("unet."))
        vae = AutoencoderKL(**config("vae/config.json"))
        vae.load_state_dict(part("vae."))
        text = CLIPTextModel(CLIPTextConfig(**json.loads(metadata["text_encoder/config.json"])))
        text_weights = part("text_encoder.")
        if not any(key.startswith("text_model.") for key in text.state_dict()):
            text_weights = {key.removeprefix("text_model."): value for key, value in text_weights.items()}
        text.load_state_dict(text_weights)
        del weights, text_weights
        with tempfile.TemporaryDirectory(prefix="tf-pbrfusion4-tokenizer-") as folder:
            for key, content in metadata.items():
                if key.startswith("tokenizer/"):
                    Path(folder, key.split("/", 1)[1]).write_text(content, encoding="utf-8")
            tokenizer = CLIPTokenizer.from_pretrained(folder)
        # The pipeline's empty prompt, unpadded (encode_prompt's "do_not_pad").
        ids = tokenizer("", padding="do_not_pad", truncation=True, max_length=tokenizer.model_max_length,
                        return_tensors="pt").input_ids
        text.to(device, torch.float16)
        with torch.no_grad():
            self.prompt = text(ids.to(device))[0]
        del text
        self.unet = unet.to(device, torch.float16).eval()
        self.vae = vae.to(device, torch.float16).eval()
        self.scaling = self.vae.config.scaling_factor
        self.timestep = torch.tensor(999, device=device).long()
        task = torch.tensor([[1.0, 0.0]], device=device)   # the depth task
        self.task = torch.cat([torch.sin(task), torch.cos(task)], -1).half()
        self.device = device

    def __call__(self, rgb: np.ndarray) -> np.ndarray:
        import cv2
        torch = self.torch
        height, width = rgb.shape[:2]
        size = working_size(width, height)
        picture = cv2.resize(rgb.astype(np.float32), size).astype(np.float16)
        x = torch.tensor(picture).permute(2, 0, 1)[None].to(self.device) / 127.5 - 1

        def run(dtype: object) -> object:
            with torch.no_grad(), torch.autocast("cuda", enabled=dtype == torch.float16):
                # The posterior's mean rather than a random sample, so the same texture always gives the same map.
                latents = self.vae.encode(x.to(dtype)).latent_dist.mode() * self.scaling
                prediction = self.unet(latents, self.timestep, encoder_hidden_states=self.prompt.to(dtype),
                                       class_labels=self.task.to(dtype), return_dict=False)[0]
                return self.vae.decode(prediction / self.scaling, return_dict=False)[0]

        image = run(torch.float16)
        if not torch.isfinite(image).all():   # fp16 can overflow; the weights convert back exactly
            del image
            try:
                self.vae.float(), self.unet.float()
                image = run(torch.float32)
            finally:
                self.vae.half(), self.unet.half()
            if not torch.isfinite(image).all():
                raise RuntimeError("The normal-map model returned an invalid result on this graphics card.")
        depth = (image[0].float() / 2 + 0.5).clamp(0, 1).mean(0).cpu().numpy()
        return cv2.resize(depth, (width, height), interpolation=cv2.INTER_CUBIC)

    def fits(self, width: int, height: int) -> bool:
        """Whether a map of this size fits in what the card has left beside the model."""
        return self.torch.cuda.memory_allocated() + pass_bytes(width, height) <= self.limit

    def release(self) -> None:
        self.torch.cuda.empty_cache()


class DirectMlDepth:
    """PBRFusion 4 as one fp16 ONNX graph through DirectML, for cards that are not NVIDIA: the same
    rgb HxWx3 uint8 -> HxW float32 height as PBRFusion4Depth, from the same working size."""

    def __init__(self, graph: Path, device_id: int | None = None) -> None:
        from .gpu_adapters import directml_adapter

        if device_id is None:
            adapter = directml_adapter()
            if adapter is None:
                raise RuntimeError("No graphics card that can run DirectML was found.")
            device_id = adapter.index
        self.graph, self.device_id = graph, device_id
        self.session = self._open()

    def _open(self) -> object:
        import onnxruntime as ort

        options = ort.SessionOptions()
        options.enable_mem_pattern = False
        options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
        session = ort.InferenceSession(str(self.graph), sess_options=options,
                                       providers=[("DmlExecutionProvider", {"device_id": self.device_id})])
        if session.get_providers()[0] != "DmlExecutionProvider":
            raise RuntimeError(f"DirectML adapter {self.device_id} was not selected: {session.get_providers()}")
        self.pooled = 0   # what DirectML kept from earlier passes, reusable by the next one
        return session

    def __call__(self, rgb: np.ndarray) -> np.ndarray:
        import cv2
        height, width = rgb.shape[:2]
        size = working_size(width, height)
        picture = cv2.resize(rgb.astype(np.float32), size).astype(np.float16)
        x = np.ascontiguousarray(np.transpose(picture, (2, 0, 1))[None]) / 127.5 - 1  # stays fp16, as on CUDA
        depth = self.session.run(None, {"image": x.astype(np.float16)})[0][0].astype(np.float32)
        self.pooled = max(self.pooled, size[0] * size[1] * DIRECTML_PASS_BYTES_PER_PIXEL)
        if not np.isfinite(depth).all():   # fp16 can overflow on some drivers; never write such a map
            raise RuntimeError("The normal-map model returned an invalid result on this graphics card.")
        return cv2.resize(depth, (width, height), interpolation=cv2.INTER_CUBIC)

    def fits(self, width: int, height: int) -> bool:
        """Whether a map of this size fits in what Windows lets this process use, beside the model."""
        from .gpu_adapters import list_adapters

        adapter = next((item for item in list_adapters() if item.index == self.device_id), None)
        if adapter is None or adapter.local_budget_bytes is None:
            return True
        available = adapter.local_budget_bytes - int(adapter.local_usage_bytes or 0) + self.pooled
        return pass_bytes(width, height, DIRECTML_PASS_BYTES_PER_PIXEL) <= available

    def release(self) -> None:
        self.session = self._open()


def directml_graph_path(project_root: Path | None = None) -> Path:
    return (project_root or Path(__file__).resolve().parents[2]) / "models" / "pbrfusion4" / DIRECTML_GRAPH


def seamless(full: np.ndarray, pad_rows: int, pad_columns: int) -> np.ndarray:
    """The tile from the height of the wrapped picture: near each edge, blend the tile with the copy beyond the
    opposite edge (half and half at the edge, all the tile's own `p` pixels in), so the edges meet without a step."""
    def fold(values: np.ndarray, p: int, n: int) -> np.ndarray:
        out = values[p:p + n].copy()
        for r in range(p):
            k = 0.5 + 0.5 * r / p
            out[r] = k * values[p + r] + (1 - k) * values[p + n + r]
            out[n - 1 - r] = k * values[p + n - 1 - r] + (1 - k) * values[p - 1 - r]
        return out
    height, width = full.shape[0] - 2 * pad_rows, full.shape[1] - 2 * pad_columns
    return fold(fold(full, pad_rows, height).T, pad_columns, width).T


def maps_from(height: np.ndarray, rgb: np.ndarray, mix: float = MIX) -> tuple[np.ndarray, np.ndarray]:
    """Height (any range) and the picture -> (HxWx3 uint8 DirectX normal map, HxW uint16 height, white high)."""
    import cv2
    rows, columns = height.shape
    p = 16

    def stretch(a: np.ndarray) -> np.ndarray:
        low, high = np.percentile(a, [0.5, 99.5])
        return np.clip((a - low) / max(high - low, 1e-6), 0, 1).astype(np.float32)

    # Thin lines lighter than what is around them (the grout between stones) become grooves.
    light = cv2.cvtColor(local_contrast(rgb), cv2.COLOR_RGB2LAB)[..., 0].astype(np.float32) / 255
    grout = cv2.morphologyEx(np.pad(light, 8, mode="wrap"), cv2.MORPH_TOPHAT,
                             cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (9, 9)))
    grout = cv2.GaussianBlur(grout, (0, 0), 0.8)[8:-8, 8:-8]
    grout /= max(float(np.percentile(grout, 99.5)), 1e-6)
    t = stretch(stretch(height) - GROUT * grout)
    t = cv2.bilateralFilter(np.pad(t, p, mode="wrap"), 10, 50 / 255, 50)
    # The model leaves a crack's edge as a ragged fringe of single pixels, which lights as a sawtooth along every crack
    # (2026-12-12, Lower Jeuno's cobbles); a 3-pixel median takes the fringe and keeps the stones and the cracks' depth.
    t = cv2.medianBlur(t, 3)

    k = max(rows, columns) / REF
    gu, gv = _sobel(np.pad(less_broad(t[p:-p, p:-p]), p, mode="wrap"))
    gu, gv = gu * k * (1 - mix), gv * k * (1 - mix)
    if mix:   # the brightness is fine grain: its slope stays a pixel's, whatever the texture's size
        value = cv2.cvtColor(rgb, cv2.COLOR_RGB2HSV)[..., 2].astype(np.float32) / 255
        bu, bv = _sobel(np.pad(value, p, mode="wrap"))
        gu, gv = gu + bu * mix, gv + bv * mix
    n = np.stack([-gu * 2, -gv * 2, np.ones_like(t)], -1)[p:-p, p:-p]   # DirectX: y toward +v
    n /= np.linalg.norm(n, axis=-1, keepdims=True)
    normal = ((n + 1) * 127.5 + 0.5).astype(np.uint8)
    return normal, (np.clip(t[p:-p, p:-p], 0, 1) * 65535 + 0.5).astype(np.uint16)


def _sobel(a: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """8 x the slope a pixel, along u and v, wrapping round the edges."""
    du, dv = np.roll(a, -1, 1) - np.roll(a, 1, 1), np.roll(a, -1, 0) - np.roll(a, 1, 0)
    return 2 * du + np.roll(du, 1, 0) + np.roll(du, -1, 0), 2 * dv + np.roll(dv, 1, 1) + np.roll(dv, -1, 1)


def normal_from_height(height: np.ndarray) -> np.ndarray:
    """A player's height (0 to 1, white high) -> DirectX normal map, its slope matched to the texture's size as
    maps_from's, with nothing taken away or added (no grout, smoothing, detail filter or colour)."""
    gu, gv = _sobel(height.astype(np.float32))
    k = max(height.shape) / REF
    n = np.stack([-gu * 2 * k, -gv * 2 * k, np.ones_like(gu)], -1)
    n /= np.linalg.norm(n, axis=-1, keepdims=True)
    return ((n + 1) * 127.5 + 0.5).astype(np.uint8)


def normal_and_height(rgb: np.ndarray, depth: Callable[[np.ndarray], np.ndarray],
                      mix: float = MIX) -> tuple[np.ndarray, np.ndarray]:
    rows, columns = rgb.shape[:2]
    pad_rows, pad_columns = round(rows * WRAP), round(columns * WRAP)
    wrapped = np.pad(rgb, ((pad_rows, pad_rows), (pad_columns, pad_columns), (0, 0)), mode="wrap")
    return maps_from(seamless(depth(local_contrast(wrapped)), pad_rows, pad_columns), rgb, mix)


def local_contrast(rgb: np.ndarray) -> np.ndarray:
    """The picture with its lightness stretched region by region (CLAHE), so the model and the grout carving see
    stones a dim texture paints in a few shades. Only the maps use it; the texture itself is unchanged."""
    import cv2
    lab = cv2.cvtColor(np.ascontiguousarray(rgb, dtype=np.uint8), cv2.COLOR_RGB2LAB)
    lab[..., 0] = cv2.createCLAHE(2.0, (8, 8)).apply(lab[..., 0])
    return cv2.cvtColor(lab, cv2.COLOR_LAB2RGB)


def _read_lines(path: Path) -> list[dict]:
    rows = []
    if path.is_file():
        for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
            try:
                row = json.loads(line)
            except json.JSONDecodeError:   # a line cut short when a run was stopped, or damaged on the disk
                continue
            if isinstance(row, dict):
                rows.append(row)
    return rows


def surface_textures(data: bytes) -> Iterable[tuple[int, str, int, int, bool, bytes]]:
    """(block index, name, width, height, dxt3, payload) for each DXT surface texture of a DAT."""
    for block in scan_texture_blocks(data):
        if block.texture_format not in ("DXT1", "DXT3") or block.width % 4 or block.height % 4:
            continue
        start = block.block_offset + BLOCK_HEADER_SIZE + BLOCK_PADDING
        name = data[start + 1:start + 17].decode("latin-1")
        if name[:8].strip() not in SURFACE_CATEGORIES:
            continue
        payload = data[block.payload_offset:block.payload_offset + block.payload_size]
        yield block.block_index, name, block.width, block.height, block.texture_format == "DXT3", payload


def source_identity(source: dict) -> str:
    """A DAT's identity for the store: its SHA-256 when known (stored and installed files), otherwise its path,
    size and modification time (folders such as NextHD, so a rerun needn't hash thousands of files)."""
    sha = str(source.get("sha256") or "").lower()
    if sha:
        return sha
    path = Path(source["path"])
    stat = path.stat()
    return f"file:{stat.st_size}:{stat.st_mtime_ns}:{os.path.normcase(str(path.resolve()))}"


class Store:
    """<root>/normals and heights/<key>.png; maps.jsonl, a line per (texture, map type): key, type, recipe, then
    the texture's name and size and either s (seconds) or none (why there is no map); dats.jsonl, a line per DAT
    read: its identity, its surface textures [block, name, key] and the map types done for all of them. Later
    lines win. A store from the first version (normals.jsonl) is carried forward as normal maps."""

    def __init__(self, root: Path) -> None:
        self.root = root
        for folder in STORE_FOLDERS.values():
            (root / folder).mkdir(parents=True, exist_ok=True)
        self.maps_log, self.dats_log, self.imports_log = root / "maps.jsonl", root / "dats.jsonl", root / "imports.jsonl"
        self.maps: dict[tuple[str, str], dict] = {}
        self.dats: dict[str, dict] = {}
        old = root / "normals.jsonl"
        if old.is_file() and not self.maps_log.exists():
            with self.maps_log.open("w", encoding="utf-8") as lines:
                for row in _read_lines(old):
                    if "key" in row:
                        lines.write(json.dumps({**row, "type": "normal", "recipe": row.get("recipe", NORMAL_RECIPE)})
                                    + "\n")
            old.replace(root / "normals.jsonl.v1")
        for row in _read_lines(self.maps_log):
            if "key" in row and row.get("type") in STORE_FOLDERS:
                self.maps[(row["key"], row["type"])] = row
        for row in _read_lines(self.dats_log):
            if "id" in row and "textures" in row:   # (first-version rows had no texture list: read again)
                self.dats[row["id"]] = row
        # A DAT whose map lines were damaged is read again, so those maps are made again.
        for row in self.dats.values():
            if any(not self.has(texture[2], map_type) for map_type in row.get("done") or {} if map_type in MAP_TYPES
                   for texture in row["textures"]):
                row["done"] = {}
        # The player's maps in use, (key, channel) -> the file and channel it came from (rewritten whole each run).
        self.imports: dict[tuple[str, str], dict] = {
            (row["key"], row["channel"]): row for row in _read_lines(self.imports_log) if "key" in row and "channel" in row}

    def path(self, key: str, map_type: str) -> Path:
        return self.root / STORE_FOLDERS[map_type] / f"{key}.png"

    def imported(self, key: str, channel: str) -> Path:
        return self.root / "imports" / channel / f"{key}.png"

    def color(self, key: str) -> Path:
        return self.root / "colors" / f"{key}.png"

    def resolved(self, key: str, map_type: str) -> Path | None:
        """The map in use for a texture: the player's, else Texture Foundry's (normal and height), else none."""
        mine = self.imported(key, map_type)
        if (key, map_type) in self.imports and mine.is_file():
            return mine
        made = self.path(key, map_type) if map_type in MAP_TYPES else None
        return made if made is not None and self.has(key, map_type) and made.is_file() else None

    def save_imports(self, rows: dict[tuple[str, str], dict]) -> None:
        self.imports = rows
        temporary = self.imports_log.with_name(self.imports_log.name + ".tmp")
        temporary.write_text("".join(json.dumps(row) + "\n" for row in rows.values()), encoding="utf-8")
        os.replace(temporary, self.imports_log)

    def has(self, key: str, map_type: str, *, current: bool = False) -> bool:
        row = self.maps.get((key, map_type))
        return row is not None and (not current or row.get("recipe") == MAP_TYPES[map_type])

    def record_map(self, row: dict) -> None:
        self.maps[(row["key"], row["type"])] = row
        _append_line(self.maps_log, row)

    def record_dat(self, row: dict) -> None:
        self.dats[row["id"]] = row
        _append_line(self.dats_log, row)

    def dat_done(self, identity: str, *, current: bool = False) -> bool:
        done = (self.dats.get(identity) or {}).get("done") or {}
        return all(map_type in done and (not current or done[map_type] == recipe)
                   for map_type, recipe in MAP_TYPES.items())

    def compact(self, keep_keys: set[str], keep_dats: set[str]) -> None:
        """Rewrite both logs with only the latest line for what is kept (after a clean-up)."""
        self.maps = {k: row for k, row in self.maps.items() if k[0] in keep_keys}
        self.dats = {k: row for k, row in self.dats.items() if k in keep_dats}
        # (DATs first: stopped in between, forget() leaves a map listed and its DAT unfinished, which heals itself)
        for path, rows in ((self.dats_log, self.dats.values()), (self.maps_log, self.maps.values())):
            temporary = path.with_name(path.name + ".tmp")
            temporary.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
            os.replace(temporary, path)

    def forget(self, damaged: set[Path]) -> None:
        """Remove unreadable maps, so the next run makes them (or the copy of a player's map) again."""
        slots = [slot for slot in self.maps if self.path(*slot) in damaged]
        if slots:
            for slot in slots:
                del self.maps[slot]
            keys = {key for key, _ in slots}
            for row in self.dats.values():
                if any(texture[2] in keys for texture in row["textures"]):
                    row["done"] = {}
            self.compact({key for key, _ in self.maps}, set(self.dats))
        for path in damaged:
            path.unlink(missing_ok=True)


def _append_line(path: Path, row: dict) -> None:
    with path.open("ab+") as lines:
        if lines.seek(0, os.SEEK_END):
            lines.seek(-1, os.SEEK_END)
            if lines.read(1) != b"\n":   # a line cut short when the PC stopped must not swallow this one
                lines.write(b"\n")
        lines.write(json.dumps(row).encode("utf-8") + b"\n")


PNG_END = b"\0\0\0\0IEND\xaeB`\x82"


def _unreadable(path: Path) -> bool:
    """Whether one of our PNGs is damaged (empty, zeros, cut short), as after a power cut; not one merely locked."""
    from PIL import Image
    try:
        if path.read_bytes()[-12:] != PNG_END:
            return True
        with Image.open(path) as image:
            image.load()
    except PermissionError:
        return False
    except (OSError, ValueError, SyntaxError):
        return True
    return False


def _save_png(image: np.ndarray, target: Path, *, flush: bool = True) -> None:
    from PIL import Image
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_name(f".{target.stem}.{os.getpid()}.tmp.png")
    try:
        with temporary.open("wb") as stream:
            Image.fromarray(image).save(stream, format="PNG", compress_level=1)
            if flush:   # (about 2 ms: without it a power cut leaves a file of zeros under the final name)
                stream.flush()
                os.fsync(stream.fileno())
        os.replace(temporary, target)
    except OSError:
        temporary.unlink(missing_ok=True)
        raise


SHA256_NAME = re.compile(r"[0-9a-f]{64}")


class OlderBuilds:
    """The maps of an older build of the same file whose texture differs only in its transparency (GitHub #13: the
    transparency fix gives every key it touches a new key, never a new colour, and the maps are made from colour).

    An older build counts only while the Library still stores it beside this one (objects/<ab>/<sha>) and every
    colour block of the texture is byte for byte the same, so a map is never reused on a guess."""

    def __init__(self, store: Store) -> None:
        self.store = store
        self.by_file: dict[str, list[dict]] = {}
        for row in store.dats.values():
            if SHA256_NAME.fullmatch(str(row.get("id", ""))) and row.get("file"):
                self.by_file.setdefault(os.path.normcase(str(row["file"])), []).append(row)
        self.payloads: dict[str, dict[int, bytes]] = {}

    def maps_for(self, source: dict, identity: str, relative: str, block: int, width: int, height: int,
                 payload: bytes, *, current: bool) -> str | None:
        """The older key whose maps fit this DXT3 texture, or None."""
        path = Path(source["path"])
        if path.name.lower() != identity or path.parent.name.lower() != identity[:2]:
            return None   # (not in the Library's object store, so there are no older builds beside it)
        size = ((width + 3) // 4) * ((height + 3) // 4) * 16
        colour = np.frombuffer(payload[:size], np.uint8).reshape(-1, 16)[:, 8:]
        for row in self.by_file.get(os.path.normcase(relative), ()):
            if row["id"] == identity:
                continue
            for texture in row["textures"]:
                if texture[0] != block:
                    continue
                key = texture[2]
                # Lists written before 1.1.1 have no sizes; the map's own line does.
                known = self.store.maps.get((key, "normal")) or {}
                if list(texture[3:5] or (known.get("w"), known.get("h"))) != [width, height]:
                    continue
                if not all(self.store.has(key, map_type, current=current) and
                           ("s" not in self.store.maps[(key, map_type)] or self.store.path(key, map_type).is_file())
                           for map_type in MAP_TYPES):
                    continue
                older = self._payload(path.parent.parent / row["id"][:2] / row["id"], row["id"], block)
                if older is not None and len(older) >= size and np.array_equal(
                        np.frombuffer(older[:size], np.uint8).reshape(-1, 16)[:, 8:], colour):
                    return key
        return None

    def _payload(self, path: Path, identity: str, block: int) -> bytes | None:
        if identity not in self.payloads:
            try:
                self.payloads.clear()   # (one older DAT at a time: the next texture is nearly always in it too)
                self.payloads[identity] = {index: payload for index, _, _, _, dxt3, payload
                                           in surface_textures(path.read_bytes()) if dxt3}
            except (OSError, ValueError):
                self.payloads[identity] = {}
        return self.payloads[identity].get(block)

    def reuse(self, older: str, key: str, info: dict) -> None:
        """Record the older key's maps for this key: the same files, linked where the disk allows, else copied."""
        for map_type in MAP_TYPES:
            row = self.store.maps[(older, map_type)]
            if "s" in row:
                self._link(self.store.path(older, map_type), self.store.path(key, map_type))
            self.store.record_map({**row, **info, "from": older})
        # The same maps make the same XIris files, which take far longer to encode than to link. Not with a player's
        # maps on either texture: those are matched, and encoded, for each texture.
        if any(map_key in (older, key) for map_key, _ in self.store.imports):
            return
        for suffix in ("vmat", "vhgt"):
            made, target = (self.store.root / "xiris" / "maps" / name[:2] / f"{name}.{suffix}" for name in (older, key))
            if made.is_file() and not target.exists():
                try:
                    target.parent.mkdir(parents=True, exist_ok=True)
                    self._link(made, target)
                except OSError:   # (the pack makes its own)
                    pass

    @staticmethod
    def _link(source: Path, target: Path) -> None:
        """The same file under another name: files here are only ever replaced, never written into. A copy keeps the
        time too, which the XIris pack compares."""
        temporary = target.with_name(f".{target.stem}.{os.getpid()}.tmp{target.suffix}")
        temporary.unlink(missing_ok=True)
        try:
            os.link(source, temporary)
        except OSError:
            shutil.copy2(source, temporary)
        os.replace(temporary, target)


def carry_over_maps(pairs: list[dict], root: Path, *, texconv: Path | None = None,
                    event: Callable[..., None] = lambda message, **details: None) -> dict[str, int]:
    """Give rebuilt DATs the maps of the builds they replace, before those builds are deleted (GitHub #13).

    pairs: {path, sha256, olderSha256}, all in the Library's object store. Afterwards OlderBuilds has nothing left to
    read, so this is the last chance to keep the maps without the model. With `texconv` the XIris pack gets them too:
    it finds a map by the texture's content, which the new transparency changed."""
    counts = {"carried": 0, "dats": 0, "failed": 0}
    if not any((root / name).is_file() for name in ("maps.jsonl", "normals.jsonl")):
        return counts   # (no maps were ever made)
    store = Store(root)
    older_builds = OlderBuilds(store)
    for position, pair in enumerate(pairs, start=1):
        identity = str(pair["sha256"]).lower()
        older_row = store.dats.get(str(pair["olderSha256"]).lower())
        if older_row is None or store.dat_done(identity):
            continue
        try:
            listed = []
            for block, name, width, height, dxt3, payload in surface_textures(Path(pair["path"]).read_bytes()):
                key = dxt_key(width, height, dxt3, payload)
                if key is None:
                    continue
                listed.append([block, name, key, width, height])
                if not dxt3 or all(store.has(key, map_type) for map_type in MAP_TYPES):
                    continue
                older = older_builds.maps_for({"path": pair["path"]}, identity, str(older_row["file"]), block, width,
                                              height, payload, current=False)
                if older is not None:
                    older_builds.reuse(older, key, {"key": key, "name": name, "w": width, "h": height,
                                                    "file": older_row["file"]})
                    counts["carried"] += 1
        except (OSError, ValueError) as error:   # (costs only this DAT's maps, which the next run makes)
            counts["failed"] += 1
            event(f"Normal maps: could not keep the maps of {older_row.get('file')}: {error}", phase="normal-maps")
            continue
        done = {map_type: recipe if all(store.has(key, map_type, current=True) for _, _, key, *_ in listed) else "older"
                for map_type, recipe in MAP_TYPES.items() if all(store.has(key, map_type) for _, _, key, *_ in listed)}
        store.record_dat({"id": identity, "file": older_row["file"], "textures": listed, "done": done})
        counts["dats"] += 1
        event(f"Keeping normal maps: {position:,} of {len(pairs):,}", phase="normal-maps", current=position,
              total=len(pairs))
    if texconv is not None and counts["carried"] and (root / "xiris" / "index.bin").is_file():
        write_xiris_pack(root, texconv, event)
    return counts


def make_normal_maps(
    sources: list[dict],
    root: Path,
    *,
    views_root: Path | None = None,
    texconv: Path | None = None,
    remake_older: bool = False,
    depth: Callable[[np.ndarray], np.ndarray] | None = None,
    model_path: Path | None = None,
    engine: str | None = None,
    event: Callable[..., None] = lambda message, **details: None,
    pause_after: Callable[[float], float] = lambda seconds: 0.0,
    max_side: int = MAX_SIDE,
    sets: Iterable[str] = (),
    missing: Iterable[str] = (),
    generate: bool = True,
    colors: bool = False,
) -> dict[str, object]:
    """Make the missing normal and height maps for every surface texture in `sources` ({path, relativePath,
    sha256 (optional), view (optional)}), take in the players' maps from `sets` (folders, top first), then refresh
    the link folders under `views_root` and, with `texconv`, the XIris pack.

    Maps already in the store are kept; with remake_older, maps made with an older recipe are made again. A DXT3
    texture whose older build is still in the Library with the same colour takes that build's maps (OlderBuilds). A DAT
    whose textures all have every map type is not read again. A texture that fails or doesn't fit the card gets
    no line, so a later run tries it again. Stopping (killing the process) loses at most the texture being made.
    Without `generate` no map is made by the model (and no model is loaded); a texture with a player's height gets
    none either, since its normal map is made from that height. `colors` keeps each texture's colour picture. The
    player's maps are taken in, linked and packed before the model runs, so a run stopped later has them. `missing`
    are the person's folders that can't be found now (an unplugged drive): the maps taken from them are kept."""
    import importlib.util

    engine = engine or active_engine()
    needed = (("cv2", "onnxruntime") if engine == "directml" else ("cv2", "diffusers", "transformers")) if generate \
        else ("cv2",)
    packages = [name for name in needed if importlib.util.find_spec(name) is None]
    if packages:
        raise RuntimeError(f"Normal maps need Python packages this installation doesn't have: {', '.join(packages)}. "
                           "Run the Texture Foundry installer again.")
    import cv2

    store = Store(root)
    if texconv is not None and (store.maps or store.imports) and not (root / "xiris" / "index.bin").is_file():
        # A newly connected XIris gets the maps already made now, not after a run that can take hours.
        event("Normal maps: preparing the maps you have for XIris…", phase="normal-maps")
        write_xiris_pack(root, texconv, event)
        store = Store(root)   # (the pack may have dropped damaged maps, which this run then makes again)
    counts = {"made": 0, "reused": 0, "none": 0, "too_large": 0, "failed": 0, "existing_dats": 0,
              "dats": len(sources)}
    started = time.perf_counter()
    seen: set[str] = set()
    if not colors and (root / "colors").is_dir():
        shutil.rmtree(root / "colors", ignore_errors=True)   # (one open in another program goes next time)
    own = [Path(root).resolve()] + ([Path(views_root).resolve()] if views_root is not None else [])
    sets = [folder for folder in sets   # (Texture Foundry's own maps are never read back as the player's)
            if not any(Path(folder).resolve().is_relative_to(path) or path.is_relative_to(Path(folder).resolve())
                       for path in own)]
    entries, notes = read_sets(sets)
    published = False

    def publish() -> None:
        # (XIris first: a browse folder that can't be updated must not keep the maps from the game)
        if texconv is not None:
            event("Normal maps: updating the XIris pack…", phase="normal-maps")
            counts["xiris_maps"] = write_xiris_pack(root, texconv, event)
        if views_root is not None:
            event("Normal maps: updating the folders…", phase="normal-maps")
            counts["links"] = sync_views(store, sources, views_root)

    custom = bool(entries or notes or store.imports)
    used_in: list[str] = []
    if entries or store.imports:
        event("Importing custom maps…", phase="normal-maps")
        _read_dats(store, sources, {entry["dat"] for entry in entries})
        chosen, sizes, lines = match_imports(entries, store, sources)
        lines += wrong_formats(entries, store, sources)
        counts["your_maps"], refused = apply_imports(store, chosen, sizes, _kept_imports(store, entries, missing))
        notes = list(dict.fromkeys(notes + lines + refused))
        counts["unmatched"] = sum(line.startswith(NO_MATCH) for line in lines)
        used_in = _used_in(entries, store, sources)
        if generate:
            try:
                publish()
                published = True
            except (OSError, RuntimeError) as error:   # (tried again, and raised, once the model's maps are made)
                event("Your custom maps aren't ready yet. Texture Foundry will try again at the end of this run: "
                      f"{error}", phase="normal-maps")
            store = Store(root)   # (the pack may have dropped damaged maps, which this run then makes again)
    older_builds = OlderBuilds(store)
    for position, source in enumerate(sources, start=1):
        relative = str(source.get("relativePath") or Path(source["path"]).name)
        event(f"Normal maps: file {position:,} of {len(sources):,}, {counts['made']:,} maps made",
              phase="normal-maps", current=position - 1, total=len(sources))
        try:
            identity = source_identity(source)
            row = store.dats.get(identity)
            no_color = colors and row is not None and any(not store.color(key).is_file() for _, _, key, *_ in row["textures"])
            if identity in seen or (row is not None and (not generate or store.dat_done(identity, current=remake_older))
                                    and not no_color):
                counts["existing_dats"] += 1
                continue
            seen.add(identity)
            textures = list(surface_textures(Path(source["path"]).read_bytes()))
        except (OSError, ValueError) as error:
            counts["failed"] += 1
            event(f"Normal maps: could not read {relative}: {error}", phase="normal-maps")
            continue
        listed, complete = [], True
        for block, name, width, height, dxt3, payload in textures:
            key = dxt_key(width, height, dxt3, payload)
            if key is None:
                continue
            listed.append([block, name, key, width, height])
            rgb = None
            if colors and not store.color(key).is_file():
                rgb = np.asarray(decode_dxt(payload, width, height, dxt3).convert("RGB"))
                _save_png(rgb, store.color(key))
            if (not generate or (key, "height") in store.imports or
                    all(store.has(key, map_type, current=remake_older) for map_type in MAP_TYPES)):
                continue
            info = {"key": key, "name": name, "w": width, "h": height, "file": relative}
            if dxt3:
                try:
                    older = older_builds.maps_for(source, identity, relative, block, width, height, payload,
                                                  current=remake_older)
                    if older is not None:
                        older_builds.reuse(older, key, info)
                        counts["reused"] += 1
                        continue
                except PermissionError:   # (an older map open in another program: this one is made instead)
                    pass
            if rgb is None:
                rgb = np.asarray(decode_dxt(payload, width, height, dxt3).convert("RGB"))
            none = None
            if (rgb == rgb[0, 0]).all():
                none = "one colour"   # (its depth would divide by zero; a flat picture needs no map)
            else:
                size = map_size(width, height, max_side)
                if size != (width, height):
                    rgb = cv2.resize(rgb, size, interpolation=cv2.INTER_AREA)
                if depth is None:   # (a missing model or GPU stops the whole run here)
                    event("Loading the normal-map model (about a minute)…", phase="normal-maps")
                    depth = (DirectMlDepth(model_path or default_directml_graph()) if engine == "directml"
                             else PBRFusion4Depth(model_path or default_model_path()))
                if not getattr(depth, "fits", lambda w, h: True)(*size):
                    counts["too_large"] += 1   # no new map: more memory, or more of it free, makes it later
                    for map_type, recipe in MAP_TYPES.items():
                        if remake_older and store.has(key, map_type):   # (its older map stays; see status)
                            store.record_map({**store.maps[(key, map_type)], "too_large_for": recipe})
                    complete = False
                    continue
                began = time.perf_counter()
                try:
                    normal, heights = normal_and_height(rgb, depth)
                except Exception as error:   # one texture's failure costs only its maps, until the next run
                    if any(kind.__name__ == "OutOfMemoryError" for kind in type(error).__mro__):
                        getattr(depth, "release", lambda: None)()
                    counts["failed"] += 1
                    complete = False
                    event(f"Normal maps: {name.strip()} in {relative} failed: {error}", phase="normal-maps")
                    continue
                mean = normal.reshape(-1, 3).mean(0) / 255
                if abs(mean[0] - 0.5) < 0.15 and abs(mean[1] - 0.5) < 0.15 and mean[2] > 0.7:
                    try:
                        _save_png(normal, store.path(key, "normal"))
                        _save_png(heights, store.path(key, "height"))
                    except PermissionError as error:   # (its older map is open in another program)
                        counts["failed"] += 1
                        complete = False
                        event(f"Normal maps: {name.strip()} in {relative} failed: {error}", phase="normal-maps")
                        continue
                    seconds = time.perf_counter() - began
                    info["s"] = round(seconds, 3)
                    counts["made"] += 1
                    time.sleep(pause_after(seconds))
                else:
                    none = f"odd map, mean {mean.round(3).tolist()}"
            if none:
                info["none"] = none
                counts["none"] += 1
            for map_type, recipe in MAP_TYPES.items():
                store.record_map({**info, "type": map_type, "recipe": recipe})
        # A type is done once every texture has that map; "older" when some were made with an older recipe. Textures
        # left without one (a run without the model, a player's height) leave it out, so a later run reads it again.
        done = {}
        for map_type, recipe in MAP_TYPES.items():
            if complete and all(store.has(key, map_type) for _, _, key, *_ in listed):
                done[map_type] = recipe if all(store.has(key, map_type, current=True) for _, _, key, *_ in listed) \
                    else "older"
        store.record_dat({"id": identity, "file": relative, "textures": listed, "done": done})
    report = root / "imports-report.txt"
    with contextlib.suppress(PermissionError):
        if notes:
            report.write_text("Custom maps that were not used or updated, and why:\n\n" + "\n".join(notes) + "\n",
                              encoding="utf-8")
        else:
            report.unlink(missing_ok=True)
    counts["notes"] = len(notes)
    if not published or counts["existing_dats"] < len(sources):
        publish()
    counts["seconds"] = round(time.perf_counter() - started, 1)
    used = f"{counts.get('your_maps', 0):,} {'texture' if counts.get('your_maps') == 1 else 'textures'}"
    summary = f"Normal maps: {counts['made']:,} made"
    if counts["reused"]:
        summary += f", {counts['reused']:,} kept from an earlier build of the same texture"
    if counts["too_large"]:
        summary += f", {counts['too_large']:,} too large for this graphics card's memory"
    summary += f", {counts['failed']:,} failed"
    if counts.get("your_maps"):
        summary += f", custom maps used on {used}"
    if not generate and custom:   # (nothing was to be made, so "0 made" would only puzzle people)
        summary = f"Custom maps used on {used}"
    summary += "."
    if counts.get("your_maps") and used_in:   # (which pack's version got them: an edited DAT is a texture of its own)
        more = len(used_in) - 4
        summary += f" Matched: {'; '.join(used_in[:4])}{f'; and {more:,} more' if more > 0 else ''}."
    wrong = sum(line.startswith(WRONG_FORMAT) for line in notes)
    if wrong:
        summary += (f" {wrong:,} custom {'map was' if wrong == 1 else 'maps were'} not used because the edited texture "
                    "isn't saved as DXT1 or DXT3.")
    if notes:
        summary += (f" Some custom maps were not used or updated. See the report for details ({len(notes):,} "
                    f"{'entry' if len(notes) == 1 else 'entries'}): {report}")
    event(summary, phase="normal-maps", current=len(sources), total=len(sources))
    return {**counts, "root": str(root)}


def _view_label(name: str) -> str:
    label = (name[8:].strip() or name.strip() or "texture")
    return "".join("_" if c in '<>:"/\\|?*' or ord(c) < 32 else c for c in label)


def _view_name(block: int, name: str, map_type: str) -> str:
    return f"{block:03d} {_view_label(name)} {map_type}.png"


def channel_word(word: str) -> dict[str, str | int] | None:
    """A file name's last word -> {channel: "rgb", "grey" or the picture's channel index}, or None when it says
    nothing known. A packed word spells its channels in red, green, blue, alpha order (orm, arm, rma, mrao, meso)."""
    word = word.lower()
    if word in IMPORT_WORDS:
        return dict(IMPORT_WORDS[word])
    channels: dict[str, str | int] = {}
    at = index = 0
    while at < len(word):
        letters = "ao" if word.startswith("ao", at) else word[at]
        if letters not in PACKED_LETTERS or index > 3:
            return None
        channel = PACKED_LETTERS[letters]
        if channel is not None:
            if channel in channels:
                return None
            channels[channel] = index
        at, index = at + len(letters), index + 1
    return channels or None


def read_sets(sets: Iterable[str]) -> tuple[list[dict], list[str]]:
    """Every map file in the players' sets, top set first: its DAT path (from the first folder named ROM, ROM2...), block,
    texture label and channels. Only names are read here; links and junctions inside a set are not followed."""
    entries, problems = [], []
    for order, folder in enumerate(sets):
        root = Path(folder)
        before, stray = len(entries), []
        for directory, folders, files in os.walk(
                root, onerror=lambda error: problems.append(f"Skipped: Folder could not be read: {error.filename}")):
            folders[:] = [name for name in folders if not (os.path.islink(os.path.join(directory, name)) or
                                                           os.path.isjunction(os.path.join(directory, name)))]
            parts = Path(directory).relative_to(root).parts
            at = next((i for i, part in enumerate(parts) if ROM_FOLDER.fullmatch(part)), None)
            if at is None and ROM_FOLDER.fullmatch(root.name):   # (the ROM folder itself was chosen)
                parts, at = (root.name, *parts), 0
            dat = "/".join(parts[at:]).lower() + ".dat" if at is not None else None
            for file in files:
                path = Path(directory, file)
                if path.suffix.lower() not in IMPORT_EXTENSIONS:
                    continue
                words = path.stem.split(" ")
                if words[-1].lower() == "color":   # (a copied browse folder's colour picture: a colour belongs in a DAT)
                    continue
                if dat is None:
                    stray.append(path)
                    continue
                channels = channel_word(words[-1]) if len(words) >= 3 and words[0].isdigit() else None
                if channels is None:
                    problems.append("Skipped: File name is not '<block> <texture> <map type>' with a known map type: "
                                    f"{path}")
                    continue
                stat = path.stat()
                entries.append({"path": str(path), "dat": dat, "block": int(words[0]), "label": " ".join(words[1:-1]),
                                "set": order, "packed": words[-1].lower() not in IMPORT_WORDS, "channels": channels,
                                "sig": [stat.st_size, stat.st_mtime_ns]})
        # (a screenshot beside a working set is not worth a word; a map is, and so is a folder with nothing usable)
        problems += [f"Skipped: File is outside the ROM folder structure: {path}" for path in stray
                     if len(entries) == before or channel_word(path.stem.split(" ")[-1])]
    return entries, problems


def _dat_path(source: dict) -> str:
    """A DAT's path from its ROM folder on, as read_sets spells it (an added pack may hold its ROM folder deeper)."""
    parts = str(source.get("relativePath") or Path(source["path"]).name).replace("\\", "/").lower().split("/")
    return "/".join(parts[next((i for i, part in enumerate(parts) if ROM_FOLDER.fullmatch(part)), 0):])


def _read_dats(store: Store, sources: list[dict], wanted: set[str]) -> None:
    """Note the textures of the DATs the player's maps name, where no run has read them yet. Nothing counts as done,
    so the run itself still makes their maps; it also reports a DAT that can't be read."""
    for source in sources:
        if _dat_path(source) not in wanted:
            continue
        try:
            identity = source_identity(source)
            if identity in store.dats:
                continue
            listed = [[block, name, key, width, height]
                      for block, name, width, height, dxt3, payload in surface_textures(Path(source["path"]).read_bytes())
                      if (key := dxt_key(width, height, dxt3, payload)) is not None]
        except (OSError, ValueError):
            continue
        store.record_dat({"id": identity, "file": _dat_path(source), "textures": listed, "done": {}})


def _kept_imports(store: Store, entries: list[dict], missing: Iterable[str]) -> set[tuple[str, str]]:
    """The maps in use to keep while one of the person's folders can't be found: those that came from it, and those
    still in a set (the folder may hold the DATs they belong to)."""
    folders, listed = [Path(folder) for folder in missing], {entry["path"] for entry in entries}
    return {slot for slot, row in store.imports.items() if folders and
            (row["path"] in listed or any(Path(row["path"]).is_relative_to(folder) for folder in folders))}


def match_imports(entries: list[dict], store: Store, sources: list[dict]
                  ) -> tuple[dict[tuple[str, str], dict], dict[str, tuple[int, int]], list[str]]:
    """Each set file -> the texture in that slot in every source that has it (by DAT path and texture name; the block
    number only decides between repeats of a name in one DAT). Returns {(key, channel): winner}, the textures' sizes
    and the report's lines. The top set wins, and in one set a single-channel file wins over a packed one."""
    slots: dict[tuple[str, str], list[list[tuple[int, str]]]] = {}
    sizes: dict[str, tuple[int, int]] = {}
    for source in sources:
        try:
            row = store.dats.get(source_identity(source))
        except OSError:
            continue
        if not row:
            continue
        dat = _dat_path(source)
        here: dict[str, list[tuple[int, str]]] = {}
        for block, name, key, *size in row["textures"]:
            here.setdefault(_view_label(name).lower(), []).append((int(block), key))
            made = store.maps.get((key, "normal")) or {}
            if size or "w" in made:
                sizes[key] = tuple(size) if size else (made["w"], made["h"])
        for label, found in here.items():
            slots.setdefault((dat, label), []).append(found)
    chosen: dict[tuple[str, str], tuple[tuple[int, bool], dict]] = {}
    lines: list[str] = []
    for entry in entries:
        keys = {found[0][1] if len(found) == 1 else
                next((key for block, key in found if block == entry["block"]), found[0][1])
                for found in slots.get((entry["dat"], entry["label"].lower()), [])}
        if not keys:
            lines.append(f"{NO_MATCH}: {entry['path']}")
            continue
        rank = (entry["set"], entry["packed"])
        for key in keys:
            for channel, take in entry["channels"].items():
                stored = "roughness" if channel == "smoothness" else channel
                mine = {"path": entry["path"], "take": take, "invert": channel == "smoothness", "sig": entry["sig"]}
                won = chosen.get((key, stored))
                if won is not None and won[1]["path"] != entry["path"]:
                    lower, upper = (won[1], mine) if rank < won[0] else (mine, won[1])
                    lines.append(f"Not used for {stored}: {lower['path']} (comes from {upper['path']})")
                if won is None or rank < won[0]:
                    chosen[(key, stored)] = (rank, mine)
    return {slot: mine for slot, (_, mine) in chosen.items()}, sizes, list(dict.fromkeys(lines))


def _used_in(entries: list[dict], store: Store, sources: list[dict]) -> list[str]:
    """Where the player's maps are in use, as "texture (DAT) in pack"."""
    wanted, keys, found = {(entry["dat"], entry["label"].lower()) for entry in entries}, {key for key, _ in store.imports}, []
    for source in sources:
        dat = _dat_path(source)
        if not any(dat == name for name, _ in wanted):
            continue
        try:
            row = store.dats.get(source_identity(source))
        except OSError:
            continue
        pack = str(source.get("view") or "").replace("\\", "/").rsplit("/", 1)[-1]
        found += [f"{_view_label(name)} ({dat.upper()})" + (f" in {pack}" if pack else "")
                  for _, name, key, *_ in (row or {}).get("textures", [])
                  if key in keys and (dat, _view_label(name).lower()) in wanted]
    return list(dict.fromkeys(found))


def wrong_formats(entries: list[dict], store: Store, sources: list[dict]) -> list[str]:
    """A line for each map whose texture is in a DAT but saved in a format that can't have maps, such as an edited
    texture saved with a palette. Said even when another pack's version of the texture took the map: that success
    would hide why the edited one has none. The game's own textures are left out then, as a pack replaces them."""
    wanted: dict[str, dict[str, list[dict]]] = {}
    for entry in entries:
        wanted.setdefault(entry["dat"], {}).setdefault(entry["label"].lower(), []).append(entry)
    usable: dict[int, set[str]] = {}
    for index, source in enumerate(sources):
        if _dat_path(source) in wanted:
            with contextlib.suppress(OSError):
                row = store.dats.get(source_identity(source))
                usable[index] = {_view_label(name).lower() for _, name, *_ in (row or {}).get("textures", [])}
    lines = []
    for index, labels in usable.items():
        source, dat = sources[index], _dat_path(sources[index])
        original = str(source.get("view") or "").endswith("/Original")
        missing = {label for label in wanted[dat].keys() - labels
                   if not (original and any(label in other for at, other in usable.items()
                                            if at != index and _dat_path(sources[at]) == dat))}
        if not missing:
            continue
        try:
            blocks = scan_texture_blocks(Path(source["path"]).read_bytes())
        except (OSError, ValueError):
            continue
        for block in blocks:
            label = _view_label(block.texture_name).lower()
            if label in missing and block.texture_format not in ("DXT1", "DXT3"):
                missing.discard(label)
                lines += [f"{WRONG_FORMAT}, and {_view_label(block.texture_name)} in {source['path']} is not: "
                          f"{entry['path']}" for entry in wanted[dat][label]]
    return lines


def _read_picture(path: Path) -> np.ndarray:
    """A player's picture as floats 0 to 1, rows x columns x channels (8- or 16-bit)."""
    from PIL import Image
    with Image.open(path) as image:
        if max(image.size) > MAX_IMPORT_SIDE:
            raise ValueError(f"larger than {MAX_IMPORT_SIDE} pixels a side")
        if image.mode in ("I", "I;16", "I;16L", "I;16B"):
            return np.clip(np.asarray(image, dtype=np.float32) / 65535, 0, 1)[..., None]
        if image.mode == "F":
            return np.clip(np.asarray(image, dtype=np.float32), 0, 1)[..., None]
        if image.mode not in ("L", "LA", "RGB", "RGBA"):
            image = image.convert("RGBA")
        picture = np.asarray(image, dtype=np.float32) / 255
    return picture if picture.ndim == 3 else picture[..., None]


def _channel(picture: np.ndarray, take: str | int, channel: str, invert: bool) -> np.ndarray:
    """One channel of a player's picture as Texture Foundry keeps it: RGB for normal and colour emissive, 16-bit for
    height, 8-bit grey for the rest (smoothness turned into roughness)."""
    if take == "rgb":
        rgb = picture[..., :3] if picture.shape[2] >= 3 else np.repeat(picture[..., :1], 3, -1)
        return (rgb * 255 + 0.5).astype(np.uint8)
    index = 0 if take == "grey" else int(take)
    if index >= picture.shape[2]:
        raise ValueError(f"it has no channel {index + 1} for {channel}")
    value = 1 - picture[..., index] if invert else picture[..., index]
    return (value * 65535 + 0.5).astype(np.uint16) if channel == "height" else (value * 255 + 0.5).astype(np.uint8)


def _forget_pack(root: Path, key: str) -> None:
    """Drop a texture's XIris files so the next pack write makes them again from what it now uses. PermissionError
    when the game or another program has one open."""
    for suffix in ("vmat", "vhgt"):
        (root / "xiris" / "maps" / key[:2] / f"{key}.{suffix}").unlink(missing_ok=True)


def _disk_full(error: BaseException) -> bool:
    return isinstance(error, OSError) and (error.errno == errno.ENOSPC or getattr(error, "winerror", None) in (39, 112))


def apply_imports(store: Store, chosen: dict[tuple[str, str], dict], sizes: dict[str, tuple[int, int]],
                  keep: set[tuple[str, str]] = frozenset()) -> tuple[int, list[str]]:
    """Texture Foundry's own copy of each chosen map, remade when its file changes and removed when it goes, and a
    normal map made from a player's height where they bring no normal. A file that can't be read just now (open
    elsewhere, a lost network folder) keeps its earlier copy, as do the slots in `keep`; a full disk stops the run.
    Returns how many textures use the player's maps and the report's lines."""
    from PIL import Image
    old, rows, lines = store.imports, {}, []
    last: tuple[str, np.ndarray | Exception] | None = None   # (only the latest picture: a set can be many GB)
    copies: dict[tuple[str, str, bool], Path] = {}   # (the same file and channel for several textures: one picture)
    saved = time.monotonic()
    for (key, channel), mine in sorted(chosen.items(), key=lambda item: (item[1]["path"], item[0])):
        row = {"key": key, "channel": channel, **mine}
        target = store.imported(key, channel)
        if old.get((key, channel)) == row and target.is_file():
            rows[(key, channel)] = row
            continue
        path = mine["path"]
        try:
            if last is None or last[0] != path:
                picture = last = None   # (freed before the next one is read)
                try:
                    last = (path, _read_picture(Path(path)))
                except (OSError, ValueError, SyntaxError, Image.DecompressionBombError) as error:
                    last = (path, error)
            picture = last[1]
            if isinstance(picture, Exception):
                raise picture
            width, height = sizes.get(key, (picture.shape[1], picture.shape[0]))
            if abs(picture.shape[0] - picture.shape[1] * height / width) > 1:
                raise ValueError(f"{picture.shape[1]}x{picture.shape[0]} is not in the texture's proportions "
                                 f"({width}x{height})")
            copy = (path, str(mine["take"]), mine["invert"])
            if copy in copies:
                target.parent.mkdir(parents=True, exist_ok=True)
                target.unlink(missing_ok=True)
                os.link(copies[copy], target)
            else:
                _save_png(_channel(picture, mine["take"], channel, mine["invert"]), target)
                copies[copy] = target
        except (OSError, ValueError, SyntaxError, Image.DecompressionBombError) as error:
            if _disk_full(error):
                raise
            # (Windows reports a file it can't open with an error number; a damaged picture has none)
            if getattr(error, "errno", None) is not None and (key, channel) in old and target.is_file():
                rows[(key, channel)] = old[(key, channel)]
                lines.append(f"Could not update this map. The previous version is still in use: {path}: {error}")
            else:
                lines.append(f"Skipped: {path}: {error}")
            continue
        with contextlib.suppress(PermissionError):   # (the new copy is newer than the pack's file, so it is remade)
            _forget_pack(store.root, key)
        rows[(key, channel)] = row
        if time.monotonic() - saved > 30:   # (a run stopped here goes on from this point)
            store.save_imports({**old, **rows})
            saved = time.monotonic()
    for slot in keep - rows.keys():
        if store.imported(*slot).is_file():
            rows[slot] = old[slot]
    for (key, channel), row in list(rows.items()):
        if channel != "height" or (key, "normal") in rows:
            continue
        made = {"key": key, "channel": "normal", "from": "height", "path": row["path"], "sig": row["sig"]}
        target = store.imported(key, "normal")
        if old.get((key, "normal")) != made or not target.is_file():
            if _unreadable(store.imported(key, "height")):   # our copy is damaged: left out, the next run copies it again
                del rows[(key, "height")]
                lines.append("Skipped this time: The imported copy of this map was damaged. The next run imports it "
                             f"again: {row['path']}")
                continue
            with Image.open(store.imported(key, "height")) as image:
                _save_png(normal_from_height(np.asarray(image, dtype=np.float32) / 65535), target)
            with contextlib.suppress(PermissionError):
                _forget_pack(store.root, key)
        rows[(key, "normal")] = made
    for key, channel in old.keys() - rows.keys():
        try:
            _forget_pack(store.root, key)
            store.imported(key, channel).unlink(missing_ok=True)
        except PermissionError:   # (open in another program: still used, and removed by the next run)
            rows[(key, channel)] = old[(key, channel)]
            lines.append("Could not remove the imported copy of this map because another program is using it. The "
                         f"next run will try again: {old[(key, channel)]['path']}")
    store.save_imports(rows)
    return len({key for key, _ in rows}), lines


def sync_views(store: Store, sources: list[dict], views_root: Path) -> int:
    """Make <views_root>/<view>/<DAT folder>/<block> <texture> <type>.png hard links to the store for every
    source with a view (the maps in use, the player's or Texture Foundry's, and the colour pictures), and remove the
    ones no longer wanted. Only files named like ours are ever removed. A file or folder open in another program stays
    as it is until the next run."""
    wanted: dict[Path, Path] = {}
    for source in sources:
        view = source.get("view")
        if not view:
            continue
        try:
            row = store.dats.get(source_identity(source))
        except OSError:
            continue
        if not row:
            continue
        folder = views_root / view / Path(str(source.get("relativePath") or Path(source["path"]).name)).with_suffix("")
        for block, name, key, *_ in row["textures"]:
            for view_type in VIEW_TYPES:
                target = (store.color(key) if view_type == "color" else store.resolved(key, view_type))
                if target is not None and target.is_file():
                    wanted[folder / _view_name(int(block), name, view_type)] = target
    views_root.mkdir(parents=True, exist_ok=True)
    with contextlib.suppress(PermissionError):
        (views_root / "README.txt").write_text(README_TEXT, encoding="utf-8")
    for directory, _, files in os.walk(views_root, topdown=False):
        for file in files:
            path = Path(directory) / file
            if file.endswith(VIEW_SUFFIXES):
                target = wanted.get(path)
                if target is None or not os.path.samefile(path, target):
                    with contextlib.suppress(PermissionError):
                        path.unlink()
        if Path(directory) != views_root and not os.listdir(directory):
            with contextlib.suppress(PermissionError):
                os.rmdir(directory)
    made = 0
    for path, target in wanted.items():
        if path.exists():
            continue
        path.parent.mkdir(parents=True, exist_ok=True)
        try:
            os.link(target, path)
        except OSError as error:
            raise RuntimeError(f"Could not link {path} to Texture Foundry's copy ({error}). The normal-map folders "
                               "must be on the same drive as the Texture Foundry library.") from error
        made += 1
    return len(wanted)


def _level_bytes(width: int, height: int, block_bytes: int = 16) -> int:
    return ((width + 3) // 4) * ((height + 3) // 4) * block_bytes


def _mip_chain(dds: bytes, fourcc: bytes, block_bytes: int, key: str) -> tuple[int, int, int, bytes]:
    """texconv's DDS -> (width, height, levels down to 4 texels a side, those levels' bytes)."""
    height, width = struct.unpack_from("<II", dds, 12)
    if dds[:4] != b"DDS " or dds[84:88] != fourcc:
        raise RuntimeError(f"texconv did not write a {fourcc.decode()} map for {key}.")
    levels = 1
    while levels < 16 and (width >> levels) >= 4 and (height >> levels) >= 4:
        levels += 1
    chain = sum(_level_bytes(width >> level, height >> level, block_bytes) for level in range(levels))
    data = dds[128:128 + chain]
    if len(data) != chain:
        raise RuntimeError(f"texconv's {fourcc.decode()} map for {key} is shorter than its mip chain.")
    return width, height, levels, data


def less_broad(height: np.ndarray, share: float = DETAIL) -> np.ndarray:
    """The height less its own wrapped blur at `share` of the longer side: only the detail smaller than that."""
    import cv2
    sigma = max(height.shape) * share
    p = int(3 * sigma) + 1
    return height - cv2.GaussianBlur(np.pad(height, p, mode="wrap"), (0, 0), sigma)[p:-p, p:-p]


def xiris_height(height: np.ndarray) -> np.ndarray:
    """A store height (0 to 1) -> XIris's parallax height: less its own wrapped blur at XIRIS_HEIGHT_BLUR of the
    longer side, times XIRIS_HEIGHT_GAIN around 0.5, eased into 0 to 1 (tanh: the few highest and lowest texels
    keep their order instead of flattening)."""
    return 0.5 + 0.5 * np.tanh(2 * XIRIS_HEIGHT_GAIN * less_broad(height, XIRIS_HEIGHT_BLUR))


def _xiris_height_png(source: Path, target: Path) -> Path:
    from PIL import Image
    with Image.open(source) as image:
        height = np.asarray(image, dtype=np.float32) / 65535
    _save_png((xiris_height(height) * 65535 + 0.5).astype(np.uint16), target, flush=False)
    return target


def _xiris_size(sizes: list[tuple[int, int]]) -> tuple[int, int]:
    """One .vmat holds its maps at one size: the largest given, sides a multiple of 4, halved until the file is
    within XIris's limit."""
    width, height = max(sizes, key=lambda size: size[0] * size[1])
    width, height = max(4, width // 4 * 4), max(4, height // 4 * 4)

    def chain(w: int, h: int) -> int:
        levels = 1
        while levels < 16 and (w >> levels) >= 4 and (h >> levels) >= 4:
            levels += 1
        return sum(_level_bytes(w >> level, h >> level) for level in range(levels))
    while 20 + 2 * chain(width, height) > XIRIS_MAX_FILE:
        width, height = max(4, width // 8 * 4), max(4, height // 8 * 4)
    return width, height


def _sized(path: Path, size: tuple[int, int], mode: str | None = None) -> np.ndarray:
    import cv2
    from PIL import Image
    with Image.open(path) as image:
        picture = np.asarray(image.convert(mode) if mode else image, dtype=np.float32)
    if (picture.shape[1], picture.shape[0]) != size:
        picture = cv2.resize(picture, size, interpolation=cv2.INTER_AREA if picture.shape[1] > size[0] else cv2.INTER_CUBIC)
    return picture


def _texconv(texconv: Path, texture_format: str, pictures: dict[str, Path], out: Path) -> dict[str, Path]:
    """Encode a group's PNGs -> {key: DDS}. Keys whose PNG is damaged are left out; any other failure raises."""
    import subprocess
    out.mkdir(parents=True)
    made = {key: out / f"{picture.stem}.dds" for key, picture in pictures.items()}

    def run(keys: Iterable[str]) -> str:
        done = subprocess.run([str(texconv), "-nologo", "-y", "-f", texture_format, "-o", str(out)] +
                              [str(pictures[key]) for key in keys], capture_output=True,
                              creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        return "" if done.returncode == 0 else (done.stdout + done.stderr).decode(errors="replace").strip()[-400:]
    if pictures and run(pictures):
        for key in pictures:
            if made[key].is_file():
                continue
            if _unreadable(pictures[key]):
                del made[key]
            elif (problem := run([key])) or not made[key].is_file():
                raise RuntimeError(f"texconv could not encode the map for {key}: {problem}")
    return made


def write_xiris_pack(root: Path, texconv: Path, event: Callable[..., None] = lambda message, **details: None) -> int:
    """<root>/xiris in XIris's material-pack format (XIris src/native/material_maps.hpp): maps/<2 hex>/<key>.vmat,
    each the normal map's BC5 mip chain down to 4 texels a side plus a roughness / metal chain (red, green) of the
    same size, and index.bin ("VMIX", count, sorted (content key, map key) pairs). Beside each .vmat, <key>.vhgt holds
    the height map for parallax: "VHGT", u32 version 1, width, height, levels (the .vmat's), then the BC4_UNORM mip
    chain (8 bytes a 4x4 block) of xiris_height, white high. XIris 1.0 reads only .vmat files.

    A texture with only Texture Foundry's maps gets a flat 0.42 roughness and no metal; one with a player's maps
    gets theirs, at the size of the largest map it has (a flat normal where none is given). A file older than what
    it is made from, or a .vhgt made by another XIRIS_HEIGHT_RECIPE, is made again; index.bin is replaced in one
    step, and XIris reads it when the game starts. pack.ini says XIris keeps its own roughness and metal
    (XIRIS_PACK_INI), so a player's roughness shows only in XIris builds that don't read pack.ini (1.0.15 and older).

    A hundred textures are made at a time (inside the command line's limit, and little memory or temp space), and an
    interrupted build goes on where it stopped. A damaged map costs only its own texture: it is dropped from the
    store, so the next run makes it again."""
    from PIL import Image
    pack = root / "xiris"
    store = Store(root)
    theirs = {key for key, _ in store.imports}
    keys = sorted(theirs | {key for (key, map_type), row in store.maps.items()
                            if map_type == "normal" and "s" in row and store.path(key, "normal").is_file()})
    vmat = lambda key: pack / "maps" / key[:2] / f"{key}.vmat"   # noqa: E731
    vhgt = lambda key: pack / "maps" / key[:2] / f"{key}.vhgt"   # noqa: E731
    stale = lambda target, *sources: (  # noqa: E731
        any(source is not None and source.is_file() for source in sources) and
        (not target.is_file() or
         any(source is not None and source.is_file() and target.stat().st_mtime_ns < source.stat().st_mtime_ns
             for source in sources)))
    pack.mkdir(parents=True, exist_ok=True)
    recipe = pack / "heights-recipe.txt"
    if not recipe.is_file() or recipe.read_text(encoding="utf-8").strip() != XIRIS_HEIGHT_RECIPE:
        # Every older height goes before the recipe is written, so a build stopped later never passes one as current.
        for path in (pack / "maps").glob("*/*.vhgt"):
            path.unlink()
        recipe.write_text(XIRIS_HEIGHT_RECIPE + "\n", encoding="utf-8")
    for old in Path(tempfile.gettempdir()).glob("tf-xiris-*"):   # left by builds that were stopped
        try:
            if time.time() - old.stat().st_mtime > 86400:
                shutil.rmtree(old, ignore_errors=True)
        except OSError:
            pass

    def make(group: list[str]) -> set[Path]:
        damaged: set[Path] = set()
        with tempfile.TemporaryDirectory(prefix="tf-xiris-", ignore_cleanup_errors=True) as scratch:
            # What to encode, by kind: Texture Foundry's own PNGs as they are, a player's resized to one size.
            todo: dict[str, dict[str, Path]] = {"normal": {}, "rm": {}, "height": {}}
            own = Path(scratch, "theirs")
            for key in group:
                normal, height = store.resolved(key, "normal"), store.resolved(key, "height")
                if key not in theirs:
                    if stale(vmat(key), normal):
                        if normal.read_bytes()[-12:] == PNG_END:
                            todo["normal"][key] = normal
                        else:   # (texconv encodes a PNG cut short without complaint)
                            damaged.add(normal)
                    if stale(vhgt(key), height):
                        try:
                            todo["height"][key] = _xiris_height_png(height, Path(scratch, "detail", height.name))
                        except (OSError, ValueError, SyntaxError):
                            if not _unreadable(height):
                                raise
                            damaged.add(height)
                    continue
                rough, metal = (path if (key, channel) in store.imports and path.is_file() else None
                                for channel in ("roughness", "metallic") for path in [store.imported(key, channel)])
                remake_vmat = stale(vmat(key), normal, rough, metal) or not vmat(key).is_file()
                remake_vhgt = height is not None and stale(vhgt(key), height)
                if not (remake_vmat or remake_vhgt):
                    continue
                given = [path for path in (normal, height, rough, metal) if path is not None]
                if not given:
                    continue   # (only occlusion or emissive, which XIris has no place for yet)
                ready: dict[str, Path] = {}
                try:
                    sizes = []
                    for path in given:
                        with Image.open(path) as image:
                            sizes.append(image.size)
                    size = _xiris_size(sizes)
                    if remake_vmat:
                        flat = np.zeros((size[1], size[0], 3), np.uint8) + np.array([128, 128, 255], np.uint8)
                        ready["normal"] = own / "normal" / f"{key}.png"
                        _save_png(np.clip(_sized(normal, size, "RGB"), 0, 255).astype(np.uint8) if normal else flat,
                                  ready["normal"], flush=False)
                        if rough or metal:
                            rm = np.zeros((size[1], size[0], 3), np.float32)
                            rm[..., 0] = _sized(rough, size, "L") if rough else XIRIS_ROUGHNESS
                            rm[..., 1] = _sized(metal, size, "L") if metal else 0
                            ready["rm"] = own / "rm" / f"{key}.png"
                            _save_png(np.clip(rm, 0, 255).astype(np.uint8), ready["rm"], flush=False)
                    if remake_vhgt:
                        detail = xiris_height(_sized(height, size) / 65535)
                        ready["height"] = own / "height" / f"{key}.png"
                        _save_png((detail * 65535 + 0.5).astype(np.uint16), ready["height"], flush=False)
                except (OSError, ValueError, SyntaxError):
                    bad = {path for path in given if _unreadable(path)}
                    if not bad:
                        raise
                    damaged |= bad
                    continue
                for kind, path in ready.items():
                    todo[kind][key] = path
            # (each kind's PNGs share their key's name, and so would their DDS)
            dds = {kind: _texconv(texconv, texture_format, todo[kind], Path(scratch, "dds", kind))
                   for kind, texture_format in (("normal", "BC5_UNORM"), ("rm", "BC5_UNORM"), ("height", "BC4_UNORM"))}
            damaged |= {todo[kind][key] for kind in todo for key in todo[kind].keys() - dds[kind].keys()}
            for kind, target_of, magic, fourcc, block_bytes in (("normal", vmat, b"VMAT", b"BC5U", 16),
                                                                ("height", vhgt, b"VHGT", b"BC4U", 8)):
                for key, path in dds[kind].items():
                    width, height, levels, body = _mip_chain(path.read_bytes(), fourcc, block_bytes, key)
                    if kind == "normal":
                        body += (_mip_chain(dds["rm"][key].read_bytes(), fourcc, block_bytes, key)[3]
                                 if key in dds["rm"] else
                                 bytes([XIRIS_ROUGHNESS, XIRIS_ROUGHNESS] + [0] * 6 + [0] * 8) * (len(body) // 16))
                    target = target_of(key)
                    target.parent.mkdir(parents=True, exist_ok=True)
                    temporary = target.with_name(target.name + ".tmp")
                    temporary.write_bytes(magic + struct.pack("<IIII", 1, width, height, levels) + body)
                    try:
                        os.replace(temporary, target)
                    except PermissionError:   # (open in the game: the next run writes it)
                        temporary.unlink(missing_ok=True)
        return damaged

    damaged: set[Path] = set()
    # (a few groups at once: texconv and the PNG work each leave most of the processor idle)
    with ThreadPoolExecutor(max(1, min(4, (os.cpu_count() or 2) // 2))) as pool:
        groups = [keys[start:start + 100] for start in range(0, len(keys), 100)]
        for done, found in enumerate(pool.map(make, groups), start=1):
            damaged |= found
            event(f"Normal maps: preparing maps for XIris, {min(done * 100, len(keys)):,} of {len(keys):,}",
                  phase="normal-maps", current=done, total=len(groups))
    if damaged:
        store.forget(damaged)
        event(f"Normal maps: {len(damaged):,} damaged maps were removed and will be made again.",
              phase="normal-maps")
    present = [int(key, 16) for key in keys if vmat(key).is_file()]
    (pack / "pack.ini").write_text(XIRIS_PACK_INI, encoding="utf-8")
    index = pack / "index.bin"
    temporary = index.with_name("index.bin.tmp")
    temporary.write_bytes(b"VMIX" + struct.pack("<I", len(present)) +
                          b"".join(struct.pack("<QQ", key, key) for key in present))
    os.replace(temporary, index)
    return len(present)


def prune(sources: list[dict], root: Path, *, views_root: Path | None = None, texconv: Path | None = None,
          missing: Iterable[str] = ()) -> dict:
    """Remove the maps (Texture Foundry's, its copies of the player's, and colour pictures) no current source uses.
    Refuses while a source hasn't been read yet, since its textures aren't known (a normal run first fixes that), or
    while one of the person's folders can't be found (an unplugged drive), since its maps would look unused."""
    if missing := list(missing):
        raise RuntimeError("No maps were removed. Reconnect the missing folder or remove it from the list, then try "
                           f"again: {missing[0]}")
    store = Store(root)
    identities = set()
    for source in sources:
        try:
            identity = source_identity(source)
        except OSError as error:   # (a source that vanished mid-way must not cost the maps it uses)
            raise RuntimeError(f"Could not read {source['path']}: {error}") from error
        if identity not in store.dats:
            raise RuntimeError("Some of your sources haven't been read yet. Let normal maps finish a run first.")
        identities.add(identity)
    used = {key for identity in identities for _, _, key, *_ in store.dats[identity]["textures"]}
    removed = freed = 0
    for path in [store.imported(key, channel) for key, channel in store.imports if key not in used] + \
            [path for path in (root / "colors").glob("*.png") if path.stem not in used]:
        if path.is_file():
            freed += path.stat().st_size
            path.unlink()
    store.save_imports({slot: row for slot, row in store.imports.items() if slot[0] in used})
    for (key, map_type) in list(store.maps):
        if key in used:
            continue
        for path in (store.path(key, map_type), *(root / "xiris" / "maps" / key[:2] / f"{key}.{suffix}"
                                                 for suffix in ("vmat", "vhgt"))):
            if path.is_file():
                freed += path.stat().st_size
                path.unlink()
        removed += map_type == "normal"
    store.compact(used, identities)
    if views_root is not None:
        sync_views(store, sources, views_root)
    if texconv is not None and (root / "xiris").is_dir():
        write_xiris_pack(root, texconv)
    return {"removed": removed, "freed_bytes": freed}


def status(root: Path, sources: list[dict]) -> dict:
    """What the store holds: maps per type, the bytes on disk, and how many maps an update (make_normal_maps
    remake_older) would make again: those of an older recipe that a current source uses, without the ones a player's
    map stands in for and the ones already found too large for this card."""
    store = Store(root)
    used = set()
    for source in sources:
        try:
            used.update(texture[2] for texture in store.dats.get(source_identity(source), {}).get("textures", ()))
        except OSError:
            continue
    made = {map_type: 0 for map_type in MAP_TYPES}
    older = 0
    for (key, map_type), row in store.maps.items():
        if "s" in row:
            made[map_type] += 1
            older += (key in used and MAP_TYPES[map_type] not in (row.get("recipe"), row.get("too_large_for"))
                      and (key, map_type) not in store.imports)
    size = sum(path.stat().st_size for path in root.rglob("*") if path.is_file())
    return {"maps": made, "older": older, "bytes": size}


def active_engine() -> str:
    """CUDA or DirectML: the build this installation was set up for, unless a developer override says otherwise."""
    from .inference_settings import read_settings

    return read_settings(Path(__file__).resolve().parents[2])[0]


def default_directml_graph() -> Path:
    path = directml_graph_path()
    if not path.is_file() or not path.with_name(path.name + ".data").is_file():
        raise FileNotFoundError(
            "The normal-map model isn't downloaded yet. Tick Make normal maps again to download it, or run: "
            ".venv\\Scripts\\python.exe -m ffxi_texture_lab.download_models --only normal-maps")
    return path


def default_model_path() -> Path:
    path = Path(__file__).resolve().parents[2] / "models" / "pbrfusion4" / "PBRFusion4.safetensors"
    if not path.is_file():
        raise FileNotFoundError(
            "The normal-map model isn't downloaded yet. Tick Make normal maps again to download it, or run: "
            ".venv\\Scripts\\python.exe -m ffxi_texture_lab.download_models --only normal-maps")
    return path
