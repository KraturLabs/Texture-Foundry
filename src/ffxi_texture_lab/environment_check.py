from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import platform
import shutil
import subprocess
import sys
from importlib import metadata
from pathlib import Path
from typing import Callable, Sequence

if __name__ == "__main__" and not __package__:
    # setup.ps1 runs this file by path, which gives it no package for the lazy relative
    # imports below; adopt the package that contains this file (PEP 366).
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    __package__ = "ffxi_texture_lab"

MINIMUM_PYTHON = (3, 11)
EXPECTED_TORCH = "2.13.0+cu130"
EXPECTED_TORCHVISION = "0.28.0+cu130"
EXPECTED_TEXCONV_SHA256 = "dcfdec10244e02cf5037fba089c55fb7e1326b1c8181742d77d15fa5cb5eef06"
EXPECTED_PBRIFY_SIZE = 139_793_020
EXPECTED_PBRIFY_SHA256 = "a00fa50116895a9b766aeb012edad0a14d66f3afda65539efc0f6fc28c991ba2"
EXPECTED_HDCUBE3_SIZE = 67_020_101
EXPECTED_HDCUBE3_SHA256 = "fdffd8999df0f99d581888f78acb29e1c32f72f791691a29fcaa421319acc131"
EXPECTED_TEXTUREDAT2_SIZE = 139_792_588
EXPECTED_TEXTUREDAT2_SHA256 = "5851f91a4c95d803c919dd279a9353e32b212495cf54c5fbc868eed23b9f068b"
EXPECTED_DIRECTML_MODEL_SIZE = 51_800_539
EXPECTED_DIRECTML_MODEL_SHA256 = "54fba658bada75f40cd720d5ce685ab1e4b8978f804ac4396fbaa42af2461a2d"
EXPECTED_HDCUBE3_DIRECTML_MODEL_SIZE = 67_132_637
EXPECTED_HDCUBE3_DIRECTML_MODEL_SHA256 = "0ec2504757b67e30314a8dcfc0faef51870be319a7355ef310ec99702bcd7862"
EXPECTED_TEXTUREDAT2_DIRECTML_MODEL_SIZE = 49_320_261
EXPECTED_TEXTUREDAT2_DIRECTML_MODEL_SHA256 = "7a83e02f9439e6759dc09231a6d72f74df84d7d08acc22b960de7d59131e96d3"


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _required_packages(project_root: Path) -> dict[str, str]:
    required: dict[str, str] = {}
    for raw_line in (project_root / "requirements.txt").read_text(encoding="utf-8").splitlines():
        line = raw_line.split("#", 1)[0].strip()
        if not line:
            continue
        if "==" not in line:
            raise ValueError(f"The setup preflight requires an exact package pin: {line}")
        name, version = line.split("==", 1)
        required[name.strip()] = version.strip()
    # The CUDA stack is installed from PyTorch's own index, so it is pinned here rather than in
    # requirements.txt. Packaged and source environments both require it.
    required["torch"] = EXPECTED_TORCH
    required["torchvision"] = EXPECTED_TORCHVISION
    required["ffxi-texture-lab"] = "1.0.0"
    return required


def package_mismatches(
    project_root: Path,
    version_lookup: Callable[[str], str] = metadata.version,
) -> list[str]:
    mismatches: list[str] = []
    for name, expected in _required_packages(project_root).items():
        try:
            actual = version_lookup(name)
        except metadata.PackageNotFoundError:
            mismatches.append(f"{name} is not installed; expected {expected}")
            continue
        if actual != expected:
            mismatches.append(f"{name} is {actual}; expected {expected}")
    return mismatches


def _dotnet_version() -> tuple[str | None, str | None]:
    executable = shutil.which("dotnet")
    if executable is None:
        return None, ".NET SDK was not found on PATH"
    try:
        completed = subprocess.run(
            [executable, "--version"],
            check=True,
            capture_output=True,
            text=True,
            timeout=15,
        )
    except (OSError, subprocess.SubprocessError) as error:
        return None, f".NET SDK version check failed: {error}"
    version = completed.stdout.strip()
    if not version.startswith("10."):
        return version, f".NET SDK {version or 'unknown'} is installed; version 10 is required"
    return version, None


def _torch_details() -> tuple[dict[str, object], list[str]]:
    try:
        import torch
    except Exception as error:  # Import failures include missing CUDA runtime DLLs.
        return {
            "torch": None,
            "cuda_runtime": None,
            "cuda_available": False,
            "gpu": None,
            "gpu_capability": None,
        }, [f"PyTorch could not be loaded: {error}"]

    cuda_available = torch.cuda.is_available()
    details: dict[str, object] = {
        "torch": torch.__version__,
        "cuda_runtime": torch.version.cuda,
        "cuda_available": cuda_available,
        "gpu": torch.cuda.get_device_name(0) if cuda_available else None,
        "gpu_capability": list(torch.cuda.get_device_capability(0)) if cuda_available else None,
    }
    if cuda_available:
        free, total = torch.cuda.mem_get_info(0)
        details["gpu_memory_bytes"] = int(total)
        details["largest_texture_side"] = largest_texture_side(int(free), int(total))
    return details, []


# The three built-in models' weights stay resident during a run (about 180 MiB in BF16/FP16).
BUILT_IN_WEIGHTS_BYTES = 200 * 1024**2


def largest_texture_side(free: int, total: int) -> int:
    """Largest square texture the built-in models can enhance in one pass on this card now.

    Uses the same allocator limit as an Enhance run and what a DAT pass (the heavier
    architecture, used by both routes) really reserves per pixel, with the 16 px wrap padding
    on each side. Larger textures are kept original rather than failing their file.
    """
    from .upscale import TYPICAL_RESERVED_BYTES_PER_PIXEL, allocator_limit_bytes

    budget = allocator_limit_bytes(free, total, 0) - BUILT_IN_WEIGHTS_BYTES
    return max(0, math.isqrt(max(0, budget) // TYPICAL_RESERVED_BYTES_PER_PIXEL) - 2 * 16)


def _directml_available() -> tuple[bool, str | None, str | None]:
    try:
        import onnxruntime as ort
    except Exception as error:
        return False, None, str(error)
    providers = ort.get_available_providers()
    available = "DmlExecutionProvider" in providers
    return available, ort.__version__, None if available else f"providers={providers}"


def _game_root_issue(game_root: Path) -> str | None:
    root = game_root.resolve()
    if not root.is_dir():
        return f"The selected game root does not exist: {root}"
    rom = root / "ROM"
    if not rom.is_dir() or not any((rom / name).is_dir() for name in map(str, range(10))):
        return f"The selected folder does not look like an FFXI game root: {root}"
    return None


def _collect_vulkan(root: Path, game_root: Path | None, require_dotnet: bool, device: int) -> dict:
    from .ncnn_vulkan import probe, validate_artifacts, validate_source_weights
    issues = package_mismatches(root)
    package_issues = list(issues)
    python_ok = tuple(int(p) for p in platform.python_version_tuple()[:2]) >= MINIMUM_PYTHON
    if not python_ok:
        issues.append("Python 3.11 or newer is required.")
    dotnet, dotnet_issue = _dotnet_version() if require_dotnet else (None, None)
    if dotnet_issue:
        issues.append(dotnet_issue)
    adapter = None
    try:
        validate_artifacts(root)
        validate_source_weights(root, {
            "pbrify": root / "models/pbrify/4x-PBRify_UpscalerV4.safetensors",
            "hdcube3": root / "models/character-upscaler-detour/4xHDcube3_500k.pth",
            "texturedat2": root / "models/character-upscaler-detour/4xTextureDAT2_otf.safetensors",
        })
        adapter = probe(root, device)
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        issues.append(f"Default Model runtime is missing, damaged or unavailable: {error}")
    tool = root / "tools/texconv.exe"
    if not tool.is_file() or _sha256(tool) != EXPECTED_TEXCONV_SHA256:
        issues.append("The required texconv tool is missing or damaged; reinstall Texture Foundry.")
    if game_root is not None:
        issue = _game_root_issue(game_root)
        if issue:
            issues.append(issue)
    return dict(ready=not issues, issues=issues, python=platform.python_version(),
                python_supported=python_ok, project_root=str(root),
                game_root=str(game_root) if game_root else None,
                packages_ready=not package_issues, package_issues=package_issues,
                dotnet=dotnet, dotnet_required=require_dotnet,
                requested_gpu_backend="vulkan", selected_gpu_backend="vulkan" if adapter else None,
                adapter=adapter)


def collect_environment(
    project_root: Path,
    game_root: Path | None = None,
    *,
    require_dotnet: bool = True,
) -> dict[str, object]:
    project_root = project_root.resolve()
    from .inference_settings import read_settings
    requested, device = read_settings(project_root)
    if requested == "vulkan":
        return _collect_vulkan(project_root, game_root, require_dotnet, device)
    issues: list[str] = []

    python_ok = tuple(int(part) for part in platform.python_version_tuple()[:2]) >= MINIMUM_PYTHON
    if not python_ok:
        issues.append(f"Python {platform.python_version()} is installed; Python 3.11 or newer is required")

    package_issues = package_mismatches(project_root)
    issues.extend(package_issues)

    dotnet, dotnet_issue = _dotnet_version()
    if require_dotnet and dotnet_issue:
        issues.append(dotnet_issue)

    torch_details, torch_issues = _torch_details()
    issues.extend(torch_issues)

    pbrify = project_root / "models" / "pbrify" / "4x-PBRify_UpscalerV4.safetensors"
    pbrify_present = pbrify.is_file()
    pbrify_sha256 = _sha256(pbrify) if pbrify_present else None
    pbrify_valid = (
        pbrify_present
        and pbrify.stat().st_size == EXPECTED_PBRIFY_SIZE
        and pbrify_sha256 == EXPECTED_PBRIFY_SHA256
    )
    if not pbrify_valid:
        issues.append("PBRify V4 is missing or has the wrong hash; run setup with -Models current")

    hdcube3 = project_root / "models" / "character-upscaler-detour" / "4xHDcube3_500k.pth"
    hdcube3_present = hdcube3.is_file()
    hdcube3_sha256 = _sha256(hdcube3) if hdcube3_present else None
    hdcube3_valid = bool(
        hdcube3_present
        and hdcube3.stat().st_size == EXPECTED_HDCUBE3_SIZE
        and hdcube3_sha256 == EXPECTED_HDCUBE3_SHA256
    )

    texturedat2 = (
        project_root / "models" / "character-upscaler-detour" / "4xTextureDAT2_otf.safetensors"
    )
    texturedat2_present = texturedat2.is_file()
    texturedat2_sha256 = _sha256(texturedat2) if texturedat2_present else None
    texturedat2_valid = bool(
        texturedat2_present
        and texturedat2.stat().st_size == EXPECTED_TEXTUREDAT2_SIZE
        and texturedat2_sha256 == EXPECTED_TEXTUREDAT2_SHA256
    )

    directml_model = (
        project_root / "models" / "pbrify" / "4x-PBRify_UpscalerV4-directml-opset17.onnx"
    )
    directml_model_present = directml_model.is_file()
    directml_model_sha256 = _sha256(directml_model) if directml_model_present else None
    directml_model_valid = bool(
        directml_model_present
        and directml_model.stat().st_size == EXPECTED_DIRECTML_MODEL_SIZE
        and directml_model_sha256 == EXPECTED_DIRECTML_MODEL_SHA256
    )
    directml_model_root = project_root / "models" / "character-upscaler-detour"
    hdcube3_directml_model = directml_model_root / "4xHDcube3_500k-directml-opset17.onnx"
    hdcube3_directml_model_present = hdcube3_directml_model.is_file()
    hdcube3_directml_model_sha256 = (
        _sha256(hdcube3_directml_model) if hdcube3_directml_model_present else None
    )
    hdcube3_directml_model_valid = bool(
        hdcube3_directml_model_present
        and hdcube3_directml_model.stat().st_size == EXPECTED_HDCUBE3_DIRECTML_MODEL_SIZE
        and hdcube3_directml_model_sha256 == EXPECTED_HDCUBE3_DIRECTML_MODEL_SHA256
    )
    texturedat2_directml_model = directml_model_root / "4xTextureDAT2_otf-directml-opset17.onnx"
    texturedat2_directml_model_present = texturedat2_directml_model.is_file()
    texturedat2_directml_model_sha256 = (
        _sha256(texturedat2_directml_model) if texturedat2_directml_model_present else None
    )
    texturedat2_directml_model_valid = bool(
        texturedat2_directml_model_present
        and texturedat2_directml_model.stat().st_size == EXPECTED_TEXTUREDAT2_DIRECTML_MODEL_SIZE
        and texturedat2_directml_model_sha256 == EXPECTED_TEXTUREDAT2_DIRECTML_MODEL_SHA256
    )
    directml_available, directml_runtime, directml_error = _directml_available()
    from .inference_settings import read_settings
    try:
        requested_backend, vulkan_device = read_settings(project_root)
    except (OSError, ValueError) as error:
        issues.append(str(error))
        requested_backend, vulkan_device = "invalid", 0
    selected_backend = None
    if requested_backend == "vulkan":
        try:
            from .ncnn_vulkan import probe, validate_artifacts
            validate_artifacts(project_root)
            probe(project_root, vulkan_device)
            selected_backend = "vulkan"
        except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
            issues.append(f"Vulkan was selected but is unavailable: {error}")
    elif requested_backend not in {"auto", "cuda", "directml"}:
        issues.append(
            f"Unknown FFXI_TEXTURE_FOUNDRY_GPU_BACKEND value: {requested_backend!r}"
        )
    elif requested_backend in {"auto", "cuda"} and torch_details["cuda_available"]:
        selected_backend = "cuda"
    elif requested_backend == "cuda":
        issues.append("CUDA was selected, but no usable NVIDIA CUDA device is available.")
    elif (
        directml_available
        and directml_model_valid
        and hdcube3_directml_model_valid
        and texturedat2_directml_model_valid
    ):
        selected_backend = "directml"
    if selected_backend is None and requested_backend != "vulkan":
        issues.append(
            "No supported GPU backend is ready. Use NVIDIA CUDA or reinstall the packaged "
            "Windows DirectML runtime/model for AMD."
        )
    elif selected_backend in {"cuda", "vulkan"}:
        if not hdcube3_valid:
            issues.append("HDCube3 is missing or has the wrong hash in models/character-upscaler-detour")
        if not texturedat2_valid:
            issues.append("TextureDAT2 is missing or has the wrong hash in models/character-upscaler-detour")
    if requested_backend == "directml" or (
        requested_backend == "auto" and not torch_details["cuda_available"]
    ):
        if not directml_model_valid:
            issues.append("The PBRify DirectML model is missing or has the wrong hash")
        if not hdcube3_directml_model_valid:
            issues.append("The HDCube3 DirectML model is missing or has the wrong hash")
        if not texturedat2_directml_model_valid:
            issues.append("The TextureDAT2 DirectML model is missing or has the wrong hash")

    texconv = project_root / "tools" / "texconv.exe"
    texconv_sha256 = _sha256(texconv) if texconv.is_file() else None
    texconv_valid = texconv_sha256 == EXPECTED_TEXCONV_SHA256
    if not texconv_valid:
        issues.append("The pinned texconv.exe is missing or has the wrong hash; run setup with -DownloadTexconv")

    game_root_text = str(game_root.resolve()) if game_root is not None else None
    if game_root is not None:
        game_issue = _game_root_issue(game_root)
        if game_issue:
            issues.append(game_issue)

    return {
        "ready": not issues,
        "issues": issues,
        "python": platform.python_version(),
        "python_supported": python_ok,
        "project_root": str(project_root),
        "game_root": game_root_text,
        "packages_ready": not package_issues,
        "package_issues": package_issues,
        "dotnet": dotnet,
        "dotnet_required": require_dotnet,
        **torch_details,
        "selected_gpu_backend": selected_backend,
        "requested_gpu_backend": requested_backend,
        "directml_available": directml_available,
        "directml_runtime": directml_runtime,
        "directml_error": directml_error,
        "directml_model_present": directml_model_present,
        "directml_model_sha256": directml_model_sha256,
        "directml_model_valid": directml_model_valid,
        "hdcube3_directml_model_present": hdcube3_directml_model_present,
        "hdcube3_directml_model_sha256": hdcube3_directml_model_sha256,
        "hdcube3_directml_model_valid": hdcube3_directml_model_valid,
        "texturedat2_directml_model_present": texturedat2_directml_model_present,
        "texturedat2_directml_model_sha256": texturedat2_directml_model_sha256,
        "texturedat2_directml_model_valid": texturedat2_directml_model_valid,
        "pbrify_present": pbrify_present,
        "pbrify_sha256": pbrify_sha256,
        "pbrify_valid": pbrify_valid,
        "hdcube3_present": hdcube3_present,
        "hdcube3_sha256": hdcube3_sha256,
        "hdcube3_valid": hdcube3_valid,
        "texturedat2_present": texturedat2_present,
        "texturedat2_sha256": texturedat2_sha256,
        "texturedat2_valid": texturedat2_valid,
        "texconv_present": texconv.is_file(),
        "texconv_sha256": texconv_sha256,
        "texconv_valid": texconv_valid,
        "sdxl_present": (project_root / "models" / "sdxl-base-1.0" / "model_index.json").is_file(),
        "tile_controlnet_present": (
            project_root / "models" / "controlnet-tile-sdxl-1.0" / "config.json"
        ).is_file(),
    }


def _normal_maps_readiness() -> str:
    """The optional normal maps: their packages, and the model downloaded when someone first turns them on."""
    import importlib.util
    missing = [name for name in ("cv2", "diffusers", "transformers") if importlib.util.find_spec(name) is None]
    if missing:
        return f"needs packages {', '.join(missing)}"
    model = Path(__file__).resolve().parents[2] / "models" / "pbrfusion4" / "PBRFusion4.safetensors"
    return "ready" if model.is_file() else "packages ready; the 4.3 GB model downloads when first turned on"


def _print_summary(details: dict[str, object]) -> None:
    if details.get("selected_gpu_backend") == "vulkan" or details.get("requested_gpu_backend") == "vulkan":
        print("FFXI Texture Foundry preflight")
        print("Ready for Default Model processing." if details["ready"] else "Setup needs attention:")
        for issue in details["issues"]:
            print(f"  - {issue}")
        return
    checks = (
        ("Python", details["python_supported"], details["python"]),
        ("Pinned packages", details["packages_ready"], "ready" if details["packages_ready"] else "needs setup"),
        (
            ".NET 10 SDK" if details["dotnet_required"] else ".NET application runtime",
            bool(details["dotnet"] and str(details["dotnet"]).startswith("10."))
            if details["dotnet_required"] else True,
            details["dotnet"] or ("bundled with application" if not details["dotnet_required"] else "missing"),
        ),
        (
            "GPU backend",
            bool(details["selected_gpu_backend"]),
            details["selected_gpu_backend"] or "unavailable",
        ),
        *(
            [(
                "Largest texture",
                True,
                f"about {details['largest_texture_side']}x{details['largest_texture_side']} at once on this "
                f"{int(details.get('gpu_memory_bytes') or 0) / 1024**3:.0f} GB card; larger ones stay original",
            )]
            if details.get("largest_texture_side") is not None
            and details.get("selected_gpu_backend") == "cuda"
            else []
        ),
        (
            "PBRify DirectML model",
            details["directml_model_valid"],
            "ready" if details["directml_model_valid"] else "missing or invalid",
        ),
        (
            "HDCube3 DirectML model",
            details["hdcube3_directml_model_valid"],
            "ready" if details["hdcube3_directml_model_valid"] else "missing or invalid",
        ),
        (
            "TextureDAT2 DirectML model",
            details["texturedat2_directml_model_valid"],
            "ready" if details["texturedat2_directml_model_valid"] else "missing or invalid",
        ),
        ("PBRify V4", details["pbrify_valid"], "ready" if details["pbrify_valid"] else "missing or invalid"),
        ("HDCube3", details["hdcube3_valid"], "ready" if details["hdcube3_valid"] else "missing or invalid"),
        ("TextureDAT2", details["texturedat2_valid"], "ready" if details["texturedat2_valid"] else "missing or invalid"),
        ("texconv", details["texconv_valid"], "ready" if details["texconv_valid"] else "missing or invalid"),
    )
    print("FFXI Texture Foundry preflight")
    normal_maps = _normal_maps_readiness()
    for name, passed, value in checks:
        if "DirectML" in name and details["selected_gpu_backend"] != "directml":
            continue
        print(f"  {'OK' if passed else 'NEEDS ATTENTION':15} {name}: {value}")
    print(f"  {'OK' if normal_maps.startswith('ready') else 'OPTIONAL':15} Normal maps (experimental): {normal_maps}")
    if details["game_root"] is not None:
        game_ok = not any("game root" in issue.casefold() for issue in details["issues"])
        print(f"  {'OK' if game_ok else 'NEEDS ATTENTION':15} Game root: {details['game_root']}")
    if details["issues"]:
        print("\nWhat needs attention:")
        for issue in details["issues"]:
            print(f"  - {issue}")
    else:
        print("\nReady for the current Texture Foundry workflow.")


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Check the local Texture Foundry environment without changing it.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON instead of the summary.")
    parser.add_argument("--packages-only", action="store_true", help="Check exact Python package pins only.")
    parser.add_argument("--game-root", type=Path, help="Also validate an FFXI installation root.")
    parser.add_argument(
        "--self-contained-app",
        action="store_true",
        help="Do not require a separately installed .NET SDK.",
    )
    args = parser.parse_args(argv)
    project_root = Path(__file__).resolve().parents[2]

    if args.packages_only:
        issues = package_mismatches(project_root)
        result = {"ready": not issues, "issues": issues}
        if args.json:
            print(json.dumps(result, indent=2))
        elif issues:
            print("Python packages need setup:")
            for issue in issues:
                print(f"  - {issue}")
        else:
            print("Pinned Python packages are already installed.")
        return 0 if not issues else 1

    details = collect_environment(
        project_root,
        args.game_root,
        require_dotnet=not args.self_contained_app,
    )
    if args.json:
        print(json.dumps(details, indent=2))
    else:
        _print_summary(details)
    return 0 if details["ready"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
