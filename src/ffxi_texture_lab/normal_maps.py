"""Normal maps for finished textures: PBRFusion 4's depth with Texture Foundry's own post-processing.

The output folder is plain files any renderer or tool can use (see README_TEXT). The recipe is the one chosen
on 2026-11-29: PBRFusion 4 height of the texture wrapped 1/8 a side, blended across its own edges so a repeating
texture has no crease, as float (no 256 steps), slope matched to a 512 texture, the PBRFusion node's own smoothing
and strength, then 20 % of the picture's brightness at its own pixel slope. PBRFusion 4: NightRaven109/PBRFusion4
(Apache-2.0); the model loading below follows its ComfyUI node (Night1099/COMFYUI-PBRFusion4, Apache-2.0).
"""
from __future__ import annotations

import json
import os
import struct
import tempfile
import time
from collections.abc import Callable, Iterable
from pathlib import Path

import numpy as np

from .extract_dat import BLOCK_HEADER_SIZE, BLOCK_PADDING, decode_dxt, scan_texture_blocks

# A map type's recipe. A newer recipe for a type leaves maps made with an older one in place until someone asks
# for an update (make_normal_maps remake_older). Roughness will be another type, added without remaking these.
NORMAL_RECIPE = "pbrfusion4-fixed-mix0.2-v1"
HEIGHT_RECIPE = "pbrfusion4-seamless-height-v1"
MAP_TYPES = {"normal": NORMAL_RECIPE, "height": HEIGHT_RECIPE}
STORE_FOLDERS = {"normal": "normals", "height": "heights"}
MIX = 0.2
MAX_SIDE = 1024      # PBRFusion's own working size: a bigger map has no more depth detail
REF = 512            # the slope of a texture this many pixels across is unchanged by the size match
WRAP = 1 / 8         # wrap padding, as a share of each side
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
VIEW_SUFFIXES = (" normal.png", " height.png")
XIRIS_ROUGHNESS = 107   # 0.42, XIris's median roughness, which its shader treats as no change

README_TEXT = r"""Normal and height maps made by FFXI Texture Foundry (experimental).

These are AI-made maps for FFXI's surface textures: zone models, ships, characters and gear. They are not
hand corrected, so some will look off. Use them with any renderer or tool you like.

Folders: <game>\<source>\ROM\<folder>\<file>\ for each game, where <source> is "Texture Foundry"
(your enhanced textures), another XIPivot pack such as NextHD, or "Original" (the game's own textures). A
folder you added has its own <name>\ROM\... tree. Files are named "<block> <texture> normal.png" and
"<block> <texture> height.png", after the texture's block number and name inside that DAT.

normal.png  RGB normal map, DirectX convention: red is +u (right), green is +v (down the texture), blue is
            up out of the surface; flat is (128, 128, 255). Programs that use the OpenGL convention
            (Blender, Godot, most OpenGL engines) expect green the other way round: invert the green
            channel, or tick the "flip Y/green" option some programs have, or the bumps look inside out.
height.png  16-bit grayscale height the normal map was made from, white = high. For parallax or
            displacement effects.

Maps are at most 1024 pixels a side, in the texture's proportions. Everything here is a hard link to
Texture Foundry's own copy, so it takes no extra space; Texture Foundry rebuilds these folders after each
run, so keep your own files elsewhere.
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

        from .upscale import allocator_limit_bytes

        if not torch.cuda.is_available():
            raise RuntimeError("This installation was set up for an NVIDIA graphics card, but none is usable.")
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
        with torch.no_grad(), torch.autocast("cuda"):
            # The posterior's mean rather than a random sample, so the same texture always gives the same map.
            latents = self.vae.encode(x).latent_dist.mode() * self.scaling
            prediction = self.unet(latents, self.timestep, encoder_hidden_states=self.prompt,
                                   class_labels=self.task, return_dict=False)[0]
            image = self.vae.decode(prediction / self.scaling, return_dict=False)[0]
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
    low, high = np.percentile(height, [0.5, 99.5])
    t = np.clip((height - low) / max(high - low, 1e-6), 0, 1).astype(np.float32)
    t = cv2.bilateralFilter(np.pad(t, p, mode="wrap"), 10, 50 / 255, 50)

    def sobel(a: np.ndarray) -> tuple[np.ndarray, np.ndarray]:   # 8 x the slope a pixel, along u and v
        du, dv = np.roll(a, -1, 1) - np.roll(a, 1, 1), np.roll(a, -1, 0) - np.roll(a, 1, 0)
        return 2 * du + np.roll(du, 1, 0) + np.roll(du, -1, 0), 2 * dv + np.roll(dv, 1, 1) + np.roll(dv, -1, 1)

    k = max(rows, columns) / REF
    gu, gv = sobel(t)
    gu, gv = gu * k * (1 - mix), gv * k * (1 - mix)
    if mix:   # the brightness is fine grain: its slope stays a pixel's, whatever the texture's size
        value = cv2.cvtColor(rgb, cv2.COLOR_RGB2HSV)[..., 2].astype(np.float32) / 255
        bu, bv = sobel(np.pad(value, p, mode="wrap"))
        gu, gv = gu + bu * mix, gv + bv * mix
    n = np.stack([-gu * 2, -gv * 2, np.ones_like(t)], -1)[p:-p, p:-p]   # DirectX: y toward +v
    n /= np.linalg.norm(n, axis=-1, keepdims=True)
    normal = ((n + 1) * 127.5 + 0.5).astype(np.uint8)
    return normal, (np.clip(t[p:-p, p:-p], 0, 1) * 65535 + 0.5).astype(np.uint16)


def normal_and_height(rgb: np.ndarray, depth: Callable[[np.ndarray], np.ndarray],
                      mix: float = MIX) -> tuple[np.ndarray, np.ndarray]:
    rows, columns = rgb.shape[:2]
    pad_rows, pad_columns = round(rows * WRAP), round(columns * WRAP)
    wrapped = np.pad(rgb, ((pad_rows, pad_rows), (pad_columns, pad_columns), (0, 0)), mode="wrap")
    return maps_from(seamless(depth(wrapped), pad_rows, pad_columns), rgb, mix)


def _read_lines(path: Path) -> list[dict]:
    rows = []
    if path.is_file():
        for line in path.read_text(encoding="utf-8").splitlines():
            try:
                rows.append(json.loads(line))
            except json.JSONDecodeError:   # a line cut short when a run was stopped
                continue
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
        self.maps_log, self.dats_log = root / "maps.jsonl", root / "dats.jsonl"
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

    def path(self, key: str, map_type: str) -> Path:
        return self.root / STORE_FOLDERS[map_type] / f"{key}.png"

    def has(self, key: str, map_type: str, *, current: bool = False) -> bool:
        row = self.maps.get((key, map_type))
        return row is not None and (not current or row.get("recipe") == MAP_TYPES[map_type])

    def record_map(self, row: dict) -> None:
        self.maps[(row["key"], row["type"])] = row
        with self.maps_log.open("a", encoding="utf-8") as lines:
            lines.write(json.dumps(row) + "\n")

    def record_dat(self, row: dict) -> None:
        self.dats[row["id"]] = row
        with self.dats_log.open("a", encoding="utf-8") as lines:
            lines.write(json.dumps(row) + "\n")

    def dat_done(self, identity: str, *, current: bool = False) -> bool:
        done = (self.dats.get(identity) or {}).get("done") or {}
        return all(map_type in done and (not current or done[map_type] == recipe)
                   for map_type, recipe in MAP_TYPES.items())

    def compact(self, keep_keys: set[str], keep_dats: set[str]) -> None:
        """Rewrite both logs with only the latest line for what is kept (after a clean-up)."""
        self.maps = {k: row for k, row in self.maps.items() if k[0] in keep_keys}
        self.dats = {k: row for k, row in self.dats.items() if k in keep_dats}
        for path, rows in ((self.maps_log, self.maps.values()), (self.dats_log, self.dats.values())):
            temporary = path.with_name(path.name + ".tmp")
            temporary.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
            os.replace(temporary, path)


def _save_png(image: np.ndarray, target: Path) -> None:
    from PIL import Image
    temporary = target.with_name(f".{target.stem}.{os.getpid()}.tmp.png")
    Image.fromarray(image).save(temporary, compress_level=1)
    os.replace(temporary, target)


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
) -> dict[str, object]:
    """Make the missing normal and height maps for every surface texture in `sources` ({path, relativePath,
    sha256 (optional), view (optional)}), then refresh the link folders under `views_root` and, with `texconv`,
    the XIris pack.

    Maps already in the store are kept; with remake_older, maps made with an older recipe are made again. A DAT
    whose textures all have every map type is not read again. A texture that fails or doesn't fit the card gets
    no line, so a later run tries it again. Stopping (killing the process) loses at most the texture being made."""
    import importlib.util

    engine = engine or active_engine()
    needed = ("cv2", "onnxruntime") if engine == "directml" else ("cv2", "diffusers", "transformers")
    missing = [name for name in needed if importlib.util.find_spec(name) is None]
    if missing:
        raise RuntimeError(f"Normal maps need Python packages this installation doesn't have: {', '.join(missing)}. "
                           "Run the Texture Foundry installer again.")
    import cv2

    store = Store(root)
    counts = {"made": 0, "none": 0, "too_large": 0, "failed": 0, "existing_dats": 0, "dats": len(sources)}
    started = time.perf_counter()
    seen: set[str] = set()
    for position, source in enumerate(sources, start=1):
        relative = str(source.get("relativePath") or Path(source["path"]).name)
        event(f"Normal maps: file {position:,} of {len(sources):,}, {counts['made']:,} maps made",
              phase="normal-maps", current=position - 1, total=len(sources))
        try:
            identity = source_identity(source)
            if identity in seen or store.dat_done(identity, current=remake_older):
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
            listed.append([block, name, key])
            if all(store.has(key, map_type, current=remake_older) for map_type in MAP_TYPES):
                continue
            info = {"key": key, "name": name, "w": width, "h": height, "file": relative}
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
                    counts["too_large"] += 1   # no line: more memory, or more of it free, makes it later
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
                    _save_png(normal, store.path(key, "normal"))
                    _save_png(heights, store.path(key, "height"))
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
        # A type is done once every texture has that map; "older" when some were made with an older recipe.
        done = {map_type: recipe if all(store.has(key, map_type, current=True) for _, _, key in listed) else "older"
                for map_type, recipe in MAP_TYPES.items()} if complete else {}
        store.record_dat({"id": identity, "file": relative, "textures": listed, "done": done})
    if views_root is not None:
        event("Normal maps: updating the folders…", phase="normal-maps")
        counts["links"] = sync_views(store, sources, views_root)
    if texconv is not None:
        event("Normal maps: updating the XIris pack…", phase="normal-maps")
        counts["xiris_maps"] = write_xiris_pack(root, texconv)
    counts["seconds"] = round(time.perf_counter() - started, 1)
    summary = f"Normal maps: {counts['made']:,} made"
    if counts["too_large"]:
        summary += f", {counts['too_large']:,} too large for this graphics card's memory"
    event(f"{summary}, {counts['failed']:,} failed.", phase="normal-maps", current=len(sources), total=len(sources))
    return {**counts, "root": str(root)}


def _view_name(block: int, name: str, map_type: str) -> str:
    label = (name[8:].strip() or name.strip() or "texture")
    label = "".join("_" if c in '<>:"/\\|?*' or ord(c) < 32 else c for c in label)
    return f"{block:03d} {label} {map_type}.png"


def sync_views(store: Store, sources: list[dict], views_root: Path) -> int:
    """Make <views_root>/<view>/<DAT folder>/<block> <texture> <type>.png hard links to the store for every
    source with a view, and remove the ones no longer wanted. Only files named like ours are ever removed."""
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
        for block, name, key in row["textures"]:
            for map_type in MAP_TYPES:
                target = store.path(key, map_type)
                if store.has(key, map_type) and target.is_file():
                    wanted[folder / _view_name(int(block), name, map_type)] = target
    views_root.mkdir(parents=True, exist_ok=True)
    (views_root / "README.txt").write_text(README_TEXT, encoding="utf-8")
    for directory, _, files in os.walk(views_root, topdown=False):
        for file in files:
            path = Path(directory) / file
            if file.endswith(VIEW_SUFFIXES):
                target = wanted.get(path)
                if target is None or not os.path.samefile(path, target):
                    path.unlink()
        if Path(directory) != views_root and not os.listdir(directory):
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


def _level_bytes(width: int, height: int) -> int:
    return ((width + 3) // 4) * ((height + 3) // 4) * 16


def write_xiris_pack(root: Path, texconv: Path) -> int:
    """<root>/xiris in XIris's material-pack format (XIris src/native/material_maps.hpp): maps/<2 hex>/<key>.vmat,
    each the normal map's BC5 mip chain down to 4 texels a side plus a flat 0.42 roughness chain, and index.bin
    ("VMIX", count, sorted (content key, map key) pairs). A .vmat older than its normal map is made again; index.bin
    is replaced in one step, and XIris reads it when the game starts."""
    import subprocess
    pack = root / "xiris"
    store = Store(root)
    keys = sorted(key for (key, map_type), row in store.maps.items()
                  if map_type == "normal" and "s" in row and store.path(key, "normal").is_file())
    vmat = lambda key: pack / "maps" / key[:2] / f"{key}.vmat"   # noqa: E731
    todo = [key for key in keys
            if not vmat(key).is_file() or vmat(key).stat().st_mtime_ns < store.path(key, "normal").stat().st_mtime_ns]
    with tempfile.TemporaryDirectory(prefix="tf-xiris-") as scratch:
        for start in range(0, len(todo), 100):   # (a hundred files a texconv run, inside the command line's limit)
            batch = todo[start:start + 100]
            subprocess.run([str(texconv), "-nologo", "-y", "-f", "BC5_UNORM", "-o", scratch] +
                           [str(store.path(key, "normal")) for key in batch], check=True, capture_output=True,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            for key in batch:
                dds = Path(scratch, f"{key}.dds").read_bytes()
                height, width = struct.unpack_from("<II", dds, 12)
                if dds[:4] != b"DDS " or dds[84:88] != b"BC5U":
                    raise RuntimeError(f"texconv did not write a BC5 normal map for {key}.")
                levels = 1
                while levels < 16 and (width >> levels) >= 4 and (height >> levels) >= 4:
                    levels += 1
                chain = sum(_level_bytes(width >> level, height >> level) for level in range(levels))
                normal = dds[128:128 + chain]
                if len(normal) != chain:
                    raise RuntimeError(f"texconv's normal map for {key} is shorter than its mip chain.")
                flat = bytes([XIRIS_ROUGHNESS, XIRIS_ROUGHNESS] + [0] * 6 + [0] * 8) * (chain // 16)
                target = vmat(key)
                target.parent.mkdir(parents=True, exist_ok=True)
                temporary = target.with_name(target.name + ".tmp")
                temporary.write_bytes(b"VMAT" + struct.pack("<IIII", 1, width, height, levels) + normal + flat)
                os.replace(temporary, target)
    present = [int(key, 16) for key in keys if vmat(key).is_file()]
    pack.mkdir(parents=True, exist_ok=True)
    index = pack / "index.bin"
    temporary = index.with_name("index.bin.tmp")
    temporary.write_bytes(b"VMIX" + struct.pack("<I", len(present)) +
                          b"".join(struct.pack("<QQ", key, key) for key in present))
    os.replace(temporary, index)
    return len(present)


def prune(sources: list[dict], root: Path, *, views_root: Path | None = None, texconv: Path | None = None) -> dict:
    """Remove the maps no current source uses. Refuses while a source hasn't been read yet, since its textures
    aren't known; a normal run first fixes that."""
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
    used = {key for identity in identities for _, _, key in store.dats[identity]["textures"]}
    removed = freed = 0
    for (key, map_type) in list(store.maps):
        if key in used:
            continue
        for path in (store.path(key, map_type), root / "xiris" / "maps" / key[:2] / f"{key}.vmat"):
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


def status(root: Path) -> dict:
    """What the store holds: maps per type, those made with an older recipe, and the bytes on disk."""
    store = Store(root)
    made = {map_type: 0 for map_type in MAP_TYPES}
    older = 0
    for (key, map_type), row in store.maps.items():
        if "s" in row:
            made[map_type] += 1
            older += row.get("recipe") != MAP_TYPES[map_type]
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
