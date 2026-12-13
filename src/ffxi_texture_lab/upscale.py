from __future__ import annotations

import argparse
import hashlib
import os
import time
import weakref
from dataclasses import dataclass
from pathlib import Path

import numpy as np
from PIL import Image

from .inference_settings import read_settings
from .gpu_workload import FULL_SPEED_GPU_MODE, gpu_workload_policy


def _load_cuda() -> None:
    """Load the CUDA stack only at an explicit execution boundary so startup stays light."""
    global torch, functional, ModelLoader, pil_to_tensor, to_pil_image
    try:
        import torch
        import torch.nn.functional as functional
        from spandrel import ModelLoader
        from torchvision.transforms.functional import pil_to_tensor, to_pil_image
    except (ImportError, OSError) as error:
        raise RuntimeError("The PyTorch runtime is missing or damaged. Run the Texture Foundry installer again.") from error


# Measured peak VRAM per input pixel for one forward pass, across 64x64 to 512x512 inputs.
# 256x256 needed 1.185 GB per texture at batch 8, which is 65,536 px -> ~18 KB per input pixel.
VRAM_BYTES_PER_INPUT_PIXEL = 18_000

# Throughput plateaus around four images per forward pass, so a larger batch buys nothing
# while making an out-of-memory retry more expensive.
MAX_BATCH_IMAGES = 8

# Fraction of currently available VRAM a single forward pass may plan to use.
VRAM_BUDGET_FRACTION = 0.6

# Reclaim the allocator's cache only once free VRAM falls below this share of the card. On a
# large card this never fires; on a small card it restores the previous conservative behaviour.
VRAM_RECLAIM_BELOW = 0.25

# VRAM kept outside PyTorch's cache for the desktop, other apps and late CUDA runtime
# allocations: the larger of these two. Measured runtime growth after model load was ~12 MiB.
VRAM_HEADROOM_MIN_BYTES = 512 * 1024**2
VRAM_HEADROOM_FRACTION = 0.05

# Developer switch: "0" leaves PyTorch's allocator uncapped, for A/B comparisons; a number of
# GiB caps it lower than this card would, to rehearse a smaller card.
CUDA_ALLOCATOR_CAP_ENV = "FFXI_TEXTURE_FOUNDRY_CUDA_ALLOCATOR_CAP"

# What one DirectML pass needs per padded input pixel, measured on an RTX 5090 from 128 to 640 px squares
# (2026-12-01) and rounded up to the largest seen, since DirectML rounds allocations up to powers of two:
# DAT 33-47 KiB, ESRGAN 13-27 KiB, several times CUDA's figures. Plus a fixed allowance for weights and runtime.
DIRECTML_BYTES_PER_PIXEL = {"DAT": 48 * 1024, "ESRGAN": 28 * 1024}
DIRECTML_FIXED_BYTES = 512 * 1024**2
# A session fixed to one texture size runs 2-5x faster than the any-size session (byte-identical; RTX 5090 through
# DirectML, 96x96 to 288x544 padded, 2026-12-12), but takes about 3 s to open for a DAT model and holds up to 1.6x
# the figure above. So a size gets one once its textures have run DIRECTML_FIXED_SIZE_AFTER_PIXELS through the
# any-size session (ski rental: about what opening costs, so never much worse than the best choice), only in memory
# that is free beyond a quarter of the budget, and gives it back first when a texture needs room.
DIRECTML_FIXED_SIZE_AFTER_PIXELS = 400_000
DIRECTML_FIXED_SIZE_MEMORY_FACTOR = 1.6

# Developer switch: "1" runs every CUDA model at full precision, to measure how far production's
# reduced precision moves the output (scripts/compare-gpu-parity.py limits). Its cache stays separate.
FORCE_FP32_ENV = "FFXI_TEXTURE_FOUNDRY_FORCE_FP32"

# Lower bounds on live CUDA memory per padded input pixel for one built-in model pass,
# measured on an RTX 5080 from 300x200 to 1056x1056. A texture is refused before its pass only
# when even this cannot fit; a borderline one is tried and recovered on out-of-memory.
BOUNDED_LIVE_BYTES_PER_PIXEL = {"DAT": 4_500, "ESRGAN": 1_600}
UNBOUNDED_LIVE_BYTES_PER_PIXEL = {"DAT": 8_200, "ESRGAN": 8_100}
# What a bounded DAT pass really needs under a tight cap, allocator fragmentation included:
# TextureDAT2 at 1056x1056 completed with 5.68 GiB reserved (4.83 live) and failed at 5.5 GiB.
# Used for the setup check's promise, which must not overstate the card.
TYPICAL_RESERVED_BYTES_PER_PIXEL = 5_500

AUTO_GPU_BACKEND = "auto"
CUDA_GPU_BACKEND = "cuda"
DIRECTML_GPU_BACKEND = "directml"
VULKAN_GPU_BACKEND = "vulkan"
GPU_BACKENDS = (AUTO_GPU_BACKEND, CUDA_GPU_BACKEND, DIRECTML_GPU_BACKEND, VULKAN_GPU_BACKEND)
DIRECTML_MODEL_NAME = "4x-PBRify_UpscalerV4-directml-opset17.onnx"


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def allocator_limit_bytes(free: int, total: int, reserved: int) -> int:
    """Largest cache PyTorch may hold on this card without spilling into system RAM.

    Under Windows the NVIDIA driver backs CUDA allocations past physical VRAM with system
    memory instead of failing them, so PyTorch's cache never learns the card is full: it grew
    to about twice the live peak (17.5 GiB reserved for 8.7 GiB live on a 16 GB card) and
    the pass slowed by roughly 25-80% while the overflow sat in system RAM. With a limit, the
    allocator frees cached blocks and retries first, and the output is unchanged. Memory this
    process already reserved stays usable, so every cleaner in one run computes the same limit.
    """
    headroom = max(VRAM_HEADROOM_MIN_BYTES, int(total * VRAM_HEADROOM_FRACTION))
    return max(0, min(total, free + reserved - headroom))


def planning_vram_bytes(free: int, reserved: int, allocated: int, limit: int) -> int:
    """VRAM the next forward pass may use: free memory plus reusable cache, within the cap."""
    return max(0, min(free + reserved - allocated, limit - allocated))


def _cap_cuda_allocator(device_id: int) -> None:
    setting = os.environ.get(CUDA_ALLOCATOR_CAP_ENV, "").strip().lower()
    if setting == "0":
        return
    free, total = torch.cuda.mem_get_info(device_id)
    limit = allocator_limit_bytes(int(free), int(total), int(torch.cuda.memory_reserved(device_id)))
    if setting not in ("", "auto"):
        try:
            rehearsed = int(float(setting) * 1024**3)
        except ValueError:
            raise ValueError(f"{CUDA_ALLOCATOR_CAP_ENV} must be 0, auto or a number of GiB.") from None
        limit = min(limit, max(0, rehearsed))
    torch.cuda.set_per_process_memory_fraction(limit / total, device_id)


def configured_cuda_device_id() -> int:
    return int(os.environ.get("FFXI_TEXTURE_FOUNDRY_CUDA_DEVICE_ID", "0"))


def _initialized_cuda() -> object | None:
    """torch.cuda once a cleaner has used the device; None keeps callers from importing torch."""
    module = globals().get("torch")
    if module is None or not module.cuda.is_initialized():
        return None
    return module.cuda


def reset_cuda_memory_peaks(device_id: int) -> None:
    """Start a new peak-measurement window, for example at the start of one DAT."""
    cuda = _initialized_cuda()
    if cuda is not None:
        cuda.reset_peak_memory_stats(device_id)


def cuda_memory_summary(device_id: int) -> dict[str, int] | None:
    """Card size, allocator cap and peaks since the last reset, or None before CUDA work."""
    cuda = _initialized_cuda()
    if cuda is None:
        return None
    _free, total = cuda.mem_get_info(device_id)
    return {
        "device_total_bytes": int(total),
        "allocator_limit_bytes": int(cuda.get_per_process_memory_fraction(device_id) * total),
        "peak_reserved_bytes": int(cuda.max_memory_reserved(device_id)),
        "peak_allocated_bytes": int(cuda.max_memory_allocated(device_id)),
    }


@dataclass(frozen=True)
class PbrifyBackend:
    name: str
    display_name: str
    cache_identity: str
    execution_model_path: Path
    device_id: int | None = None
    runtime: object | None = None


def resolve_pbrify_backend(
    model_path: Path,
    *,
    backend: str = AUTO_GPU_BACKEND,
    directml_model_path: Path | None = None,
    directml_device_id: int | None = None,
) -> PbrifyBackend:
    """Choose one supported GPU backend without silently falling back to CPU model work."""
    root = Path(__file__).resolve().parents[2]
    requested, vulkan_device = read_settings(root, backend)
    if requested == VULKAN_GPU_BACKEND:
        from .ncnn_vulkan import NativeSession, probe, validate_artifacts, validate_source_weights
        _manifest, identity = validate_artifacts(root)
        validate_source_weights(root, {"pbrify": model_path})
        adapter = probe(root, vulkan_device)
        return PbrifyBackend(
            name=VULKAN_GPU_BACKEND,
            display_name=f"NCNN/Vulkan device {vulkan_device}: {adapter['name']}",
            cache_identity=f"{identity}-device-{vulkan_device}",
            execution_model_path=root / "models/ncnn/pbrify/model.native.param",
            device_id=vulkan_device,
            runtime=NativeSession(root, vulkan_device),
        )
    if requested == CUDA_GPU_BACKEND:
        _load_cuda()
    if requested == CUDA_GPU_BACKEND and torch.cuda.is_available():
        device_id = configured_cuda_device_id()
        device_name = torch.cuda.get_device_name(device_id)
        return PbrifyBackend(
            name=CUDA_GPU_BACKEND,
            display_name=f"CUDA device {device_id}: {device_name}",
            cache_identity=f"cuda-pytorch-{torch.__version__}"
            + ("-fp32" if os.environ.get(FORCE_FP32_ENV) == "1" else ""),
            execution_model_path=model_path.resolve(),
            device_id=device_id,
        )
    if requested == CUDA_GPU_BACKEND:
        raise RuntimeError("This installation was set up for an NVIDIA graphics card, but none is usable. "
                           "If the card changed, run the Texture Foundry installer again.")

    dml_model = Path(
        os.environ.get(
            "FFXI_TEXTURE_FOUNDRY_DIRECTML_MODEL",
            str(directml_model_path or model_path.with_name(DIRECTML_MODEL_NAME)),
        )
    ).resolve()
    if not dml_model.is_file():
        raise FileNotFoundError(
            "The DirectML model is missing. Reinstall Texture Foundry or run setup again: "
            f"{dml_model}"
        )
    try:
        import onnxruntime as ort
    except ImportError as error:
        raise RuntimeError(
            "The DirectML runtime is missing. Reinstall Texture Foundry or run setup again."
        ) from error
    if "DmlExecutionProvider" not in ort.get_available_providers():
        raise RuntimeError(
            "DirectML is unavailable in this Python environment; reinstall Texture Foundry "
            "with the Windows DirectML runtime."
        )
    from .gpu_adapters import directml_adapter, list_adapters

    adapters = list_adapters()
    if directml_device_id is None:
        chosen = directml_adapter(adapters)
        if chosen is None:
            raise RuntimeError("No graphics card that can run DirectML was found.")
        directml_device_id = chosen.index
    adapter_name = os.environ.get("FFXI_TEXTURE_FOUNDRY_DIRECTML_ADAPTER_NAME", "").strip() or next(
        (adapter.name for adapter in adapters if adapter.index == directml_device_id), "")
    display = f"DirectML adapter {directml_device_id}"
    if adapter_name:
        display += f": {adapter_name}"
    return PbrifyBackend(
        name=DIRECTML_GPU_BACKEND,
        display_name=display,
        cache_identity=(
            f"directml-onnxruntime-{ort.__version__}-opset17-{_sha256(dml_model)}"
        ),
        execution_model_path=dml_model,
        device_id=directml_device_id,
    )


class PbrifyCleaner:
    """Load one Spandrel-compatible 4x model and reuse it across a zone-sized batch."""

    def __init__(
        self,
        model_path: Path,
        gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
        *,
        device_id: int = 0,
        descriptor: object | None = None,
    ) -> None:
        _load_cuda()
        if not torch.cuda.is_available():
            raise RuntimeError("This installation was set up for an NVIDIA graphics card, but none is usable.")
        self.workload_policy = gpu_workload_policy(gpu_workload_mode)
        self.device_id = device_id
        _cap_cuda_allocator(device_id)
        # Default Models retain their established loader. Custom Models supply a descriptor
        # already admitted through the explicit weights-only compatibility service.
        self.descriptor = (
            descriptor if descriptor is not None else ModelLoader().load_from_file(model_path)
        )
        if os.environ.get(FORCE_FP32_ENV) == "1":
            self.dtype = torch.float32
        elif self.descriptor.supports_half:
            self.dtype = torch.float16
        elif self.descriptor.supports_bfloat16 and torch.cuda.is_bf16_supported():
            self.dtype = torch.bfloat16
        else:
            self.dtype = torch.float32
        self.descriptor.to(device=f"cuda:{device_id}", dtype=self.dtype)
        self.descriptor.model.eval()
        # Custom Models keep Spandrel's own forwards and have no measured memory estimate.
        self.live_bytes_per_pixel: int | None = None
        if descriptor is None:
            # Built-in models only: their bounded forwards were verified on their own outputs.
            from .memory_bounded import bound_model_memory

            bounded = bound_model_memory(self.descriptor.model) > 0
            estimates = BOUNDED_LIVE_BYTES_PER_PIXEL if bounded else UNBOUNDED_LIVE_BYTES_PER_PIXEL
            self.live_bytes_per_pixel = estimates.get(self.descriptor.architecture.name)
        self.total_vram = int(torch.cuda.get_device_properties(device_id).total_memory)

    def set_gpu_workload_mode(self, mode: str) -> None:
        """Apply a new scheduling policy between DAT files without reloading the model."""
        self.workload_policy = gpu_workload_policy(mode)

    def release_transient_memory(self) -> None:
        """Release cached activations between DAT batches while retaining model weights."""
        if getattr(self, "live_bytes_per_pixel", None) is not None:
            from .memory_bounded import clear_mask_cache

            clear_mask_cache()
        torch.cuda.empty_cache()

    def _available_vram(self) -> int:
        """VRAM this process can still use, counting the allocator's reusable cache as free."""
        free, total = torch.cuda.mem_get_info(self.device_id)
        limit = torch.cuda.get_per_process_memory_fraction(self.device_id) * total
        return planning_vram_bytes(
            int(free),
            int(torch.cuda.memory_reserved(self.device_id)),
            int(torch.cuda.memory_allocated(self.device_id)),
            int(limit),
        )

    def texture_memory_fit(
        self, width: int, height: int, wrap_padding: int
    ) -> tuple[bool, int, int] | None:
        """Whether one texture can fit now: (fits, estimated bytes, available bytes)."""
        if self.live_bytes_per_pixel is None:
            return None
        padding = min(wrap_padding, width // 4, height // 4)
        needed = (width + 2 * padding) * (height + 2 * padding) * self.live_bytes_per_pixel
        available = self._available_vram()
        return needed <= available, needed, available

    def plan_batch_size(self, source_pixels: int) -> int:
        """Choose how many same-size images fit in one forward pass on this particular GPU.

        A large card batches up to the point where throughput stops improving; a small card is
        driven down to one image, which is exactly how this worker behaved before batching.
        """
        if source_pixels <= 0:
            return 1
        budget = self._available_vram() * VRAM_BUDGET_FRACTION
        affordable = int(budget // (source_pixels * VRAM_BYTES_PER_INPUT_PIXEL))
        return max(1, min(MAX_BATCH_IMAGES, self.workload_policy.max_batch_images, affordable))

    def _reclaim_if_tight(self) -> None:
        free, _total = torch.cuda.mem_get_info(self.device_id)
        if free < self.total_vram * VRAM_RECLAIM_BELOW:
            torch.cuda.empty_cache()

    def _yield_after_pass(self, active_seconds: float) -> None:
        if self.workload_policy.release_cached_memory:
            torch.cuda.empty_cache()
        pause = self.workload_policy.pause_seconds(active_seconds)
        if pause > 0:
            time.sleep(pause)

    def _forward(self, batch: torch.Tensor) -> torch.Tensor:
        with torch.inference_mode():
            return self.descriptor(batch).clamp_(0.0, 1.0)

    def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
        return self.upscale_images([source], wrap_padding=wrap_padding)[0]

    def upscale_images(
        self,
        sources: list[Image.Image],
        wrap_padding: int = 0,
    ) -> list[Image.Image]:
        """Upscale images, grouping equal-sized ones into shared forward passes.

        Results are returned in the order they were given. Batching changes only the order in
        which the GPU accumulates its arithmetic, so results differ from one-at-a-time runs by
        well under one 8-bit level; it does not change the model, the scale, or the alpha path.
        """
        outputs: list[Image.Image | None] = [None] * len(sources)
        by_size: dict[tuple[int, int], list[int]] = {}
        for index, image in enumerate(sources):
            by_size.setdefault(image.size, []).append(index)

        for size, indexes in by_size.items():
            planned = self.plan_batch_size(size[0] * size[1])
            position = 0
            while position < len(indexes):
                chunk = indexes[position : position + planned]
                try:
                    for offset, result in zip(chunk, self._upscale_group(chunk, sources, wrap_padding)):
                        outputs[offset] = result
                except torch.cuda.OutOfMemoryError:
                    torch.cuda.empty_cache()
                    if planned == 1:
                        raise
                    # Re-plan smaller and retry this same chunk rather than failing the run.
                    planned = max(1, planned // 2)
                    continue
                position += len(chunk)
                if not self.workload_policy.release_cached_memory:
                    self._reclaim_if_tight()
        if any(image is None for image in outputs):
            raise RuntimeError("The cleaner did not return an image for every source texture.")
        return [image for image in outputs if image is not None]

    def _upscale_group(
        self,
        indexes: list[int],
        sources: list[Image.Image],
        wrap_padding: int,
    ) -> list[Image.Image]:
        prepared = [sources[index].convert("RGBA") for index in indexes]
        first = prepared[0]
        padding = min(wrap_padding, first.width // 4, first.height // 4)
        gpu_started_at = time.perf_counter()
        batch = None
        gpu_result = None
        try:
            tensors = [
                pil_to_tensor(image.convert("RGB"))
                .to(device=f"cuda:{self.device_id}", dtype=self.dtype)
                .div_(255.0)
                for image in prepared
            ]
            batch = torch.stack(tensors)
            del tensors
            if padding:
                batch = functional.pad(batch, (padding, padding, padding, padding), mode="circular")
            gpu_result = self._forward(batch)
            result = gpu_result.cpu()
        finally:
            del gpu_result
            del batch
            self._yield_after_pass(time.perf_counter() - gpu_started_at)

        outputs: list[Image.Image] = []
        for offset, source in enumerate(prepared):
            output = to_pil_image(result[offset].float())
            if padding:
                crop = padding * 4
                output = output.crop((crop, crop, output.width - crop, output.height - crop))
            if source.getchannel("A").getextrema() != (255, 255):
                alpha = source.getchannel("A").resize(output.size, Image.Resampling.LANCZOS)
                output = output.convert("RGBA")
                output.putalpha(alpha)
            outputs.append(output)
        return outputs


class Blend50Cleaner:
    """Run two independent 4x RGB models and average their RGB results exactly 50/50."""

    def __init__(self, hdcube3: object, texturedat2: object) -> None:
        self.hdcube3 = hdcube3
        self.texturedat2 = texturedat2

    def set_gpu_workload_mode(self, mode: str) -> None:
        for cleaner in (self.hdcube3, self.texturedat2):
            setter = getattr(cleaner, "set_gpu_workload_mode", None)
            if callable(setter):
                setter(mode)

    def release_transient_memory(self) -> None:
        for cleaner in (self.hdcube3, self.texturedat2):
            release = getattr(cleaner, "release_transient_memory", None)
            if callable(release):
                release()

    def release_between_batches(self) -> None:
        for cleaner in (self.hdcube3, self.texturedat2):
            release = getattr(cleaner, "release_between_batches", None) or getattr(cleaner, "release_transient_memory", None)
            if callable(release):
                release()

    def texture_memory_fit(
        self, width: int, height: int, wrap_padding: int
    ) -> tuple[bool, int, int] | None:
        """Both models run one after the other, so the texture must fit each of them."""
        fits = [
            fit(width, height, wrap_padding)
            for cleaner in (self.hdcube3, self.texturedat2)
            if callable(fit := getattr(cleaner, "texture_memory_fit", None))
        ]
        fits = [fit for fit in fits if fit is not None]
        if not fits:
            return None
        return (
            all(fit[0] for fit in fits),
            max(fit[1] for fit in fits),
            min(fit[2] for fit in fits),
        )

    def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
        return self.upscale_images([source], wrap_padding=wrap_padding)[0]

    def upscale_images(
        self,
        sources: list[Image.Image],
        wrap_padding: int = 0,
    ) -> list[Image.Image]:
        hdcube_outputs = self.hdcube3.upscale_images(sources, wrap_padding=wrap_padding)
        texturedat_outputs = self.texturedat2.upscale_images(sources, wrap_padding=wrap_padding)
        if len(hdcube_outputs) != len(sources) or len(texturedat_outputs) != len(sources):
            raise RuntimeError("The 50/50 treatment did not return one output per source texture.")
        results: list[Image.Image] = []
        for source, hdcube, texturedat in zip(sources, hdcube_outputs, texturedat_outputs):
            if hdcube.size != texturedat.size:
                raise RuntimeError("The 50/50 model outputs have different dimensions.")
            # PIL's integer blend is the established deterministic 8-bit midpoint operation.
            rgb = Image.blend(hdcube.convert("RGB"), texturedat.convert("RGB"), 0.5)
            alpha = source.convert("RGBA").getchannel("A").resize(
                rgb.size, Image.Resampling.LANCZOS
            )
            output = rgb.convert("RGBA")
            output.putalpha(alpha)
            results.append(output)
        return results


def create_blend50_cleaner(
    hdcube3_model_path: Path,
    texturedat2_model_path: Path,
    *,
    gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
    device_id: int = 0,
) -> Blend50Cleaner:
    _load_cuda()
    if not torch.cuda.is_available():
        raise RuntimeError(
            "This installation was set up for an NVIDIA graphics card, but none is usable."
        )
    return Blend50Cleaner(
        PbrifyCleaner(hdcube3_model_path, gpu_workload_mode, device_id=device_id),
        PbrifyCleaner(texturedat2_model_path, gpu_workload_mode, device_id=device_id),
    )


def create_directml_blend50_cleaner(
    hdcube3_model_path: Path,
    texturedat2_model_path: Path,
    *,
    gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
    device_id: int = 0,
) -> Blend50Cleaner:
    """Reuse the established DirectML runner for two independently exported 4x graphs."""
    return Blend50Cleaner(
        DirectMlPbrifyCleaner(
            hdcube3_model_path,
            device_id=device_id,
            gpu_workload_mode=gpu_workload_mode,
            minimum_input_size=2,
            bytes_per_pixel=DIRECTML_BYTES_PER_PIXEL["ESRGAN"],
        ),
        DirectMlPbrifyCleaner(
            texturedat2_model_path,
            device_id=device_id,
            gpu_workload_mode=gpu_workload_mode,
            minimum_input_size=16,
            bytes_per_pixel=DIRECTML_BYTES_PER_PIXEL["DAT"],
        ),
    )


class ArrayInferenceCleaner:
    """Shared RGB preparation, uint8 conversion, crop and source-alpha contract."""

    def _infer(self, batch: np.ndarray) -> np.ndarray:
        raise NotImplementedError

    def set_gpu_workload_mode(self, mode: str) -> None:
        self.workload_policy = gpu_workload_policy(mode)

    def upscale_image(self, source: Image.Image, wrap_padding: int = 0) -> Image.Image:
        rgba = source.convert("RGBA")
        padding = min(wrap_padding, rgba.width // 4, rgba.height // 4)
        rgb = np.asarray(rgba.convert("RGB"), dtype=np.float32) / 255.0
        if padding:
            rgb = np.pad(rgb, ((padding, padding), (padding, padding), (0, 0)), mode="wrap")
        model_pad_right = 0
        model_pad_bottom = 0
        if self.minimum_input_size is not None:
            model_pad_right = max(0, self.minimum_input_size - rgb.shape[1])
            model_pad_bottom = max(0, self.minimum_input_size - rgb.shape[0])
            if model_pad_right or model_pad_bottom:
                reflect_right = min(model_pad_right, rgb.shape[1] - 1)
                reflect_bottom = min(model_pad_bottom, rgb.shape[0] - 1)
                if reflect_right or reflect_bottom:
                    rgb = np.pad(
                        rgb,
                        ((0, reflect_bottom), (0, reflect_right), (0, 0)),
                        mode="reflect",
                    )
                replicate_right = model_pad_right - reflect_right
                replicate_bottom = model_pad_bottom - reflect_bottom
                if replicate_right or replicate_bottom:
                    rgb = np.pad(
                        rgb,
                        ((0, replicate_bottom), (0, replicate_right), (0, 0)),
                        mode="edge",
                    )
        batch = np.transpose(rgb, (2, 0, 1))[None].copy()
        started = time.perf_counter()
        result = self._infer(batch)
        pause = self.workload_policy.pause_seconds(time.perf_counter() - started)
        if pause > 0:
            time.sleep(pause)
        expected = (1, 3, rgb.shape[0] * 4, rgb.shape[1] * 4)
        if result.shape != expected:
            raise RuntimeError(f"Inference backend returned {result.shape}; expected {expected}.")
        if not np.isfinite(result).all():
            raise RuntimeError("Inference backend returned NaN or infinite pixels.")
        pixels = np.transpose(np.clip(result[0], 0.0, 1.0), (1, 2, 0))
        output = Image.fromarray((pixels * 255.0).astype(np.uint8), mode="RGB")
        if model_pad_right or model_pad_bottom:
            output = output.crop(
                (
                    0,
                    0,
                    output.width - model_pad_right * 4,
                    output.height - model_pad_bottom * 4,
                )
            )
        if padding:
            crop = padding * 4
            output = output.crop((crop, crop, output.width - crop, output.height - crop))
        alpha = rgba.getchannel("A")
        if alpha.getextrema() != (255, 255):
            output = output.convert("RGBA")
            output.putalpha(alpha.resize(output.size, Image.Resampling.LANCZOS))
        return output

    def upscale_images(
        self,
        sources: list[Image.Image],
        wrap_padding: int = 0,
    ) -> list[Image.Image]:
        # One inference at a time is the safe cross-vendor baseline and gives Gaming mode a
        # clean yield boundary after every texture.
        return [self.upscale_image(source, wrap_padding=wrap_padding) for source in sources]


# Every DirectML session alive in this process. A session keeps what its passes allocated, so one model's pool
# can crowd out another's next texture; a texture that does not fit first asks the others to give theirs back.
_DIRECTML_SESSIONS: "weakref.WeakSet[DirectMlPbrifyCleaner]" = weakref.WeakSet()


class DirectMlPbrifyCleaner(ArrayInferenceCleaner):
    """Run the proven dynamic PBRify ONNX graph through Windows DirectML."""

    bytes_per_pixel: int | None = None
    pooled_bytes = 0

    def __init__(
        self,
        model_path: Path,
        *,
        device_id: int,
        gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
        minimum_input_size: int | None = None,
        bytes_per_pixel: int | None = None,
    ) -> None:
        if minimum_input_size is not None and minimum_input_size < 1:
            raise ValueError("minimum_input_size must be positive when configured.")
        self.workload_policy = gpu_workload_policy(gpu_workload_mode)
        self.model_path = model_path
        self.device_id = device_id
        self.minimum_input_size = minimum_input_size
        # Memory one pass needs per padded input pixel (DIRECTML_BYTES_PER_PIXEL); None: no pre-check.
        self.bytes_per_pixel = bytes_per_pixel
        self.fixed_sessions: dict[tuple[int, int], tuple[object, int]] = {}  # (height, width) -> (session, bytes)
        self.size_pixels_run: dict[tuple[int, int], int] = {}
        self.session = self._open_session()
        self.input_name = self.session.get_inputs()[0].name
        self.output_name = self.session.get_outputs()[0].name
        _DIRECTML_SESSIONS.add(self)

    def _open_session(self, size: tuple[int, int] | None = None) -> object:
        import onnxruntime as ort

        options = ort.SessionOptions()
        options.enable_mem_pattern = False
        options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
        if size is not None:  # the names onnx_export gives the graph's free dimensions
            for name, value in (("batch", 1), ("height", size[0]), ("width", size[1])):
                options.add_free_dimension_override_by_name(name, value)
        session = ort.InferenceSession(
            self.model_path,
            sess_options=options,
            providers=[("DmlExecutionProvider", {"device_id": self.device_id})],
        )
        if not session.get_providers() or session.get_providers()[0] != "DmlExecutionProvider":
            raise RuntimeError(
                f"DirectML adapter {self.device_id} was not selected: {session.get_providers()}"
            )
        return session

    def release_transient_memory(self) -> None:
        """Give back the memory DirectML kept from earlier passes (a texture that needs it, or out of memory)."""
        self.drop_fixed_sessions()
        if self.pooled_bytes:
            # DirectML keeps what a pass allocated for the next one; a new session gives it back.
            self.session = self._open_session()
            self.pooled_bytes = 0

    def drop_fixed_sessions(self, keep: tuple[int, int] | None = None) -> bool:
        """Close the fixed-size sessions (but keep's); their sizes start counting again. True if any closed."""
        dropped = [size for size in self.fixed_sessions if size != keep]
        for size in dropped:
            del self.fixed_sessions[size]
            self.size_pixels_run[size] = 0
        return bool(dropped)

    def release_between_batches(self) -> None:
        """Keep the pool: reopening costs seconds with the card idle (about 7 s for a DAT model on an RTX 5090),
        and a texture that needs the memory takes pools back first (texture_memory_fit)."""

    def _needed_bytes(self, pixels: int) -> int:
        return pixels * int(self.bytes_per_pixel or 0) + DIRECTML_FIXED_BYTES

    def texture_memory_fit(
        self, width: int, height: int, wrap_padding: int
    ) -> tuple[bool, int, int] | None:
        """Whether one texture can fit now: (fits, estimated bytes, available bytes).

        DirectML over a card's memory spills into shared memory so slowly that Windows can reset the GPU,
        so a texture that won't fit is kept original before it runs, never tried.
        """
        if self.bytes_per_pixel is None:
            return None
        padding = min(wrap_padding, width // 4, height // 4)
        minimum = self.minimum_input_size or 1
        size = (max(height + 2 * padding, minimum), max(width + 2 * padding, minimum))
        needed = self._needed_bytes(size[0] * size[1])
        available = self._available_bytes(size)
        if available is not None and needed > available:
            # Fixed-size sessions go first (they only speed things up), then the other models' pools.
            dropped = [cleaner.drop_fixed_sessions(size if cleaner is self else None) for cleaner in list(_DIRECTML_SESSIONS)]
            if any(dropped):
                available = self._available_bytes(size)
        if available is not None and needed > available:
            others = [session for session in list(_DIRECTML_SESSIONS) if session is not self and session.pooled_bytes]
            for session in others:
                session.release_transient_memory()
            if others:
                available = self._available_bytes(size)
        return None if available is None else (needed <= available, needed, available)

    def _memory(self) -> tuple[int, int] | None:
        """(budget, usage): what Windows lets this process use on the card now, and what it uses."""
        from .gpu_adapters import list_adapters

        adapter = next((item for item in list_adapters() if item.index == self.device_id), None)
        if adapter is None or adapter.local_budget_bytes is None:
            return None
        return adapter.local_budget_bytes, int(adapter.local_usage_bytes or 0)

    def _available_bytes(self, size: tuple[int, int] | None = None) -> int | None:
        """What this process may use on the card, less what it uses now, plus what the session that will run this
        size already holds and can reuse."""
        memory = self._memory()
        if memory is None:
            return None
        fixed = self.fixed_sessions.get(size) if size is not None else None
        return memory[0] - memory[1] + (fixed[1] if fixed else self.pooled_bytes)

    def _session_for(self, size: tuple[int, int]) -> object:
        """The fixed-size session for this size, opening one when it has earned it, or the any-size session."""
        if self.bytes_per_pixel is None:  # no memory figure, no fixed sessions
            return self.session
        if size in self.fixed_sessions:
            self.fixed_sessions[size] = self.fixed_sessions.pop(size)  # most recently used last
            return self.fixed_sessions[size][0]
        self.size_pixels_run[size] = self.size_pixels_run.get(size, 0) + size[0] * size[1]
        if self.size_pixels_run[size] < DIRECTML_FIXED_SIZE_AFTER_PIXELS:
            return self.session
        needed = int(self._needed_bytes(size[0] * size[1]) * DIRECTML_FIXED_SIZE_MEMORY_FACTOR)
        memory = self._memory()
        held = sum(bytes_ for _session, bytes_ in self.fixed_sessions.values())
        if memory is None or needed > memory[0] * 3 // 4 - memory[1] + held:
            return self.session  # would not fit even after closing this model's other fixed sessions
        while self.fixed_sessions and needed > memory[0] * 3 // 4 - memory[1]:
            oldest = next(iter(self.fixed_sessions))  # least recently used
            del self.fixed_sessions[oldest]
            self.size_pixels_run[oldest] = 0
            memory = self._memory() or memory
        self.fixed_sessions[size] = (self._open_session(size), needed)
        return self.fixed_sessions[size][0]

    def _infer(self, batch: np.ndarray) -> np.ndarray:
        size = (batch.shape[2], batch.shape[3])
        session = self._session_for(size)
        result = session.run([self.output_name], {self.input_name: batch})[0]
        if session is self.session:
            self.pooled_bytes = max(self.pooled_bytes, self._needed_bytes(size[0] * size[1]))
        return result


class VulkanCleaner(ArrayInferenceCleaner):
    def __init__(self, session: object, model: str, mode: str = FULL_SPEED_GPU_MODE) -> None:
        self.session = session
        self.model = model
        self.minimum_input_size = 2 if model == "hdcube3" else 16
        self.workload_policy = gpu_workload_policy(mode)

    def _infer(self, batch: np.ndarray) -> np.ndarray:
        return self.session.infer(self.model, batch)

    def release_transient_memory(self) -> None:
        self.session.release_transient_memory()


def create_vulkan_blend50_cleaner(backend: PbrifyBackend, gpu_workload_mode: str = FULL_SPEED_GPU_MODE) -> Blend50Cleaner:
    return Blend50Cleaner(
        VulkanCleaner(backend.runtime, "hdcube3", gpu_workload_mode),
        VulkanCleaner(backend.runtime, "texturedat2", gpu_workload_mode),
    )


def create_pbrify_cleaner(
    backend: PbrifyBackend,
    *,
    gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
) -> PbrifyCleaner | DirectMlPbrifyCleaner | VulkanCleaner:
    if backend.name == VULKAN_GPU_BACKEND:
        return VulkanCleaner(backend.runtime, "pbrify", gpu_workload_mode)
    if backend.name == CUDA_GPU_BACKEND:
        return PbrifyCleaner(
            backend.execution_model_path,
            gpu_workload_mode=gpu_workload_mode,
            device_id=backend.device_id or 0,
        )
    if backend.name == DIRECTML_GPU_BACKEND:
        return DirectMlPbrifyCleaner(
            backend.execution_model_path,
            device_id=backend.device_id or 0,
            gpu_workload_mode=gpu_workload_mode,
            minimum_input_size=16,  # PBRify is DAT: pad small textures as Spandrel does on CUDA
            bytes_per_pixel=DIRECTML_BYTES_PER_PIXEL["DAT"],
        )
    raise RuntimeError(f"Unsupported resolved GPU backend: {backend.name}")


def upscale(
    input_path: Path, output_path: Path, model_path: Path, wrap_padding: int = 0
) -> None:
    cleaner = PbrifyCleaner(model_path)
    source = Image.open(input_path).convert("RGBA")
    output = cleaner.upscale_image(source, wrap_padding=wrap_padding)

    output_path.parent.mkdir(parents=True, exist_ok=True)
    output.save(output_path)
    print(f"Saved 4x cleanup: {output_path.resolve()}")


def main() -> None:
    project_root = Path(__file__).resolve().parents[2]
    parser = argparse.ArgumentParser(description="Upscale one texture with PBRify V4.")
    parser.add_argument("input", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument(
        "--model",
        type=Path,
        default=project_root / "models" / "pbrify" / "4x-PBRify_UpscalerV4.safetensors",
    )
    parser.add_argument(
        "--wrap-padding",
        type=int,
        default=0,
        help="Circular source-pixel padding applied before cleanup and cropped afterward",
    )
    args = parser.parse_args()
    upscale(args.input, args.output, args.model, wrap_padding=args.wrap_padding)


if __name__ == "__main__":
    main()
