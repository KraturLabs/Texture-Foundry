"""How many of the game's textures a graphics card has too little video memory for, for the Enhance page's notice.

An estimate from the card's total memory, about 1 GB of it left to Windows and other programs, and the same planning
figures the runs use. The runs themselves check what is really free, and keep a texture original (Enhance) or
without a map (normal maps) when it does not fit.
"""
from __future__ import annotations

import subprocess
from collections.abc import Iterable

from .environment_check import BUILT_IN_WEIGHTS_BYTES
from .normal_maps import (
    DIRECTML_MODEL_BYTES, DIRECTML_PASS_BYTES_PER_PIXEL, MODEL_BYTES, PASS_BYTES_PER_PIXEL, SURFACE_CATEGORIES,
    map_size, pass_bytes,
)
from .upscale import (
    DIRECTML_BYTES_PER_PIXEL, DIRECTML_FIXED_BYTES, TYPICAL_RESERVED_BYTES_PER_PIXEL, allocator_limit_bytes,
)

OTHER_PROGRAMS_BYTES = 1024**3
WRAP_PADDING = 16   # Enhance's wrap padding on each side of the texture
SCALES = (2, 3, 4)


def card_bytes() -> int | None:
    """Memory the processing card can use; None when there is no answer.

    NVIDIA (CUDA): the card's total from the driver's nvidia-smi. Other cards (DirectML): Windows' memory budget
    for the card DirectML runs on, which for integrated graphics includes the shared system memory it can use.
    """
    from .inference_settings import installed_engine

    if installed_engine() == "directml":
        from .gpu_adapters import directml_adapter

        adapter = directml_adapter()
        return adapter.local_budget_bytes if adapter else None
    try:
        result = subprocess.run(
            ["nvidia-smi", "--query-gpu=memory.total", "--format=csv,noheader,nounits"],
            capture_output=True, text=True, timeout=15, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        sizes = [int(line) for line in result.stdout.split() if line.strip().isdigit()]
    except (OSError, subprocess.SubprocessError, ValueError):
        return None
    # shortcut: with several NVIDIA cards this reports the largest, while runs use CUDA device 0.
    return max(sizes) * 1024**2 if result.returncode == 0 and sizes else None


def capacity(total: int, textures: Iterable[dict], engine: str = "cuda") -> dict[str, object]:
    """Textures too large to enhance, and surface textures too large for a normal map at each Detail scale.

    For DirectML `total` is already Windows' budget for this process, and a pass needs DirectML's (larger)
    figure per pixel; the heavier DAT models set the limit for both routes.
    """
    budget = allocator_limit_bytes(max(0, total - OTHER_PROGRAMS_BYTES), total, 0)
    enhance_budget = budget - BUILT_IN_WEIGHTS_BYTES
    enhance_per_pixel, normal_per_pixel = TYPICAL_RESERVED_BYTES_PER_PIXEL, PASS_BYTES_PER_PIXEL
    if engine == "directml":
        enhance_budget = total - DIRECTML_FIXED_BYTES
        enhance_per_pixel = DIRECTML_BYTES_PER_PIXEL["DAT"]
        normal_budget, normal_per_pixel = total - DIRECTML_MODEL_BYTES, DIRECTML_PASS_BYTES_PER_PIXEL
    normal_budget = budget - MODEL_BYTES
    enhance = 0
    normal = {scale: 0 for scale in SCALES}
    count = 0
    for texture in textures:
        width, height = int(texture["width"]), int(texture["height"])
        count += 1
        padded = (width + 2 * WRAP_PADDING) * (height + 2 * WRAP_PADDING)
        if padded * enhance_per_pixel > enhance_budget:
            enhance += 1
        if (texture.get("texture_format") in ("DXT1", "DXT3") and not width % 4 and not height % 4
                and str(texture.get("texture_name", ""))[:8].strip() in SURFACE_CATEGORIES):
            for scale in SCALES:
                if pass_bytes(*map_size(width * scale, height * scale), normal_per_pixel) > normal_budget:
                    normal[scale] += 1
    return {"cardBytes": total, "textureCount": count, "enhanceTooLarge": enhance,
            "normalMapsTooLarge": {str(scale): n for scale, n in normal.items()}}
