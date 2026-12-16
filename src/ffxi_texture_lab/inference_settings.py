"""The processing engine. "auto" (the normal setting) is the build setup installed: CUDA when this
installation's PyTorch is a CUDA build (NVIDIA cards), DirectML otherwise (every other card). An explicit
cuda/directml/vulkan is a developer override and never falls back."""
from __future__ import annotations

import argparse
import json
import os
from importlib import metadata
from pathlib import Path

BACKENDS = ("auto", "cuda", "directml", "vulkan")


def installed_engine() -> str:
    """CUDA when the installed PyTorch is a CUDA build, otherwise DirectML; read from package metadata,
    so nothing heavy is imported."""
    try:
        return "cuda" if "+cu" in metadata.version("torch") else "directml"
    except metadata.PackageNotFoundError:
        return "directml"


def read_settings(root: Path, backend: str = "auto") -> tuple[str, int]:
    path = root / "config" / "inference.local.json"
    try:
        settings = json.loads(path.read_text(encoding="utf-8-sig")) if path.exists() else {}
    except ValueError:   # (a locked file raises OSError instead, and is left alone)
        settings = None
    if not isinstance(settings, dict):
        try:   # Same as ProcessingEngineSettings.Read: keep the damaged file aside and use the defaults.
            path.replace(path.with_name(f"{path.name}.broken"))
        except OSError:
            pass
        settings = {}
    requested = os.environ.get(
        "FFXI_TEXTURE_FOUNDRY_GPU_BACKEND",
        settings.get("backend", "auto") if backend == "auto" else backend,
    )
    if not isinstance(requested, str) or requested.strip().lower() not in BACKENDS:
        raise ValueError(f"Unknown GPU backend {requested!r}; choose {', '.join(BACKENDS)}.")
    device = int(os.environ.get("FFXI_TEXTURE_FOUNDRY_VULKAN_DEVICE_ID", settings.get("vulkan_device_id", 0)))
    if device < 0:
        raise ValueError("Vulkan device ID must be nonnegative.")
    requested = requested.strip().lower()
    return (installed_engine() if requested == "auto" else requested), device


def main() -> None:
    parser = argparse.ArgumentParser(description="Persist a development inference backend; restart the app after changing it.")
    parser.add_argument("backend", choices=BACKENDS)
    parser.add_argument("--vulkan-device-id", type=int, default=0)
    args = parser.parse_args()
    if args.vulkan_device_id < 0:
        parser.error("device ID must be nonnegative")
    root = Path(__file__).resolve().parents[2]
    path = root / "config" / "inference.local.json"
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps({"backend": args.backend, "vulkan_device_id": args.vulkan_device_id}, indent=2) + "\n")
    temporary.replace(path)
    print(f"Selected {args.backend}; restart Texture Foundry. Settings: {path}")


if __name__ == "__main__":
    main()
