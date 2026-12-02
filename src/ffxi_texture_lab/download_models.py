from __future__ import annotations

import argparse
import hashlib
import urllib.request
from dataclasses import dataclass
from pathlib import Path

PBRIFY_URL = (
    "https://github.com/Kim2091/Kim2091-Models/releases/download/"
    "4x-PBRify_UpscalerV4/4x-PBRify_UpscalerV4.safetensors"
)
PBRIFY_SIZE = 139_793_020
PBRIFY_SHA256 = "a00fa50116895a9b766aeb012edad0a14d66f3afda65539efc0f6fc28c991ba2"
PRODUCTION_BLEND_MODELS = (
    (
        "4xHDcube3_500k.pth",
        "https://raw.githubusercontent.com/Venomalia/HDcube/main/v3/4xHDcube3_500k.pth",
        67_020_101,
        "fdffd8999df0f99d581888f78acb29e1c32f72f791691a29fcaa421319acc131",
    ),
    (
        "4xTextureDAT2_otf.safetensors",
        "https://github.com/Phhofm/models/releases/download/4xTextureDAT2_otf/4xTextureDAT2_otf.safetensors",
        139_792_588,
        "5851f91a4c95d803c919dd279a9353e32b212495cf54c5fbc868eed23b9f068b",
    ),
)


@dataclass(frozen=True)
class DownloadSpec:
    filename: str
    url: str
    size: int
    sha256: str


RESEARCH_UPSCALERS = (
    DownloadSpec(
        filename="realesr-general-x4v3.pth",
        url=(
            "https://github.com/xinntao/Real-ESRGAN/releases/download/"
            "v0.2.5.0/realesr-general-x4v3.pth"
        ),
        size=4_885_111,
        sha256="8dc7edb9ac80ccdc30c3a5dca6616509367f05fbc184ad95b731f05bece96292",
    ),
    DownloadSpec(
        filename="realesr-general-wdn-x4v3.pth",
        url=(
            "https://github.com/xinntao/Real-ESRGAN/releases/download/"
            "v0.2.5.0/realesr-general-wdn-x4v3.pth"
        ),
        size=4_885_111,
        sha256="1641f8c4464b9f097c9fdda5589273713f67cf59f3d909e0bd688f0cee269dca",
    ),
    DownloadSpec(
        filename="003_realSR_BSRGAN_DFOWMFC_s64w8_SwinIR-L_x4_GAN.pth",
        url=(
            "https://github.com/JingyunLiang/SwinIR/releases/download/v0.0/"
            "003_realSR_BSRGAN_DFOWMFC_s64w8_SwinIR-L_x4_GAN.pth"
        ),
        size=142_473_939,
        sha256="99adfa91350a84c99e946c1eb3d8fce34bc28f57d807b09dc8fe40a316328c0a",
    ),
)

NORMAL_MAP_MODEL = DownloadSpec(
    filename="PBRFusion4.safetensors",
    url="https://huggingface.co/NightRaven109/PBRFusion4/resolve/main/PBRFusion4.safetensors",
    size=4_320_268_942,
    sha256="83c53a5566bc7c114f17fb15baac14cc6a1f7b40cd16f72a41da5aa43c065609",
)

# Cards that are not NVIDIA (DirectML) use PBRFusion 4 converted to one fp16 ONNX graph by
# scripts/export-normal-map-onnx.py (Apache-2.0 allows redistributing it with its notice), published on
# Texture Foundry's own GitHub release so low-end PCs need not convert the 4.3 GB original themselves.
NORMAL_MAP_RELEASE = "https://github.com/KraturLabs/Texture-Foundry/releases/download/models-1"
NORMAL_MAP_DIRECTML_FILES = (
    DownloadSpec(filename="pbrfusion4-depth-fp16.onnx", url=f"{NORMAL_MAP_RELEASE}/pbrfusion4-depth-fp16.onnx",
                 size=4_213_957,
                 sha256="e3d4a07cf81be8d900b5a59e32069c698d995e879a3fc456574ab4175000639a"),
    DownloadSpec(filename="pbrfusion4-depth-fp16.onnx.data",
                 url=f"{NORMAL_MAP_RELEASE}/pbrfusion4-depth-fp16.onnx.data", size=1_902_854_656,
                 sha256="5113423d1b5fb7acef5cf1434d2a67df6a48f17f8da1dba98792f4a3b085895f"),
)

SDXL_REPO = "stabilityai/stable-diffusion-xl-base-1.0"
SDXL_REVISION = "462165984030d82259a11f4367a4eed129e94a7b"

CONTROLNET_REPO = "xinsir/controlnet-tile-sdxl-1.0"
CONTROLNET_REVISION = "1ae8d9529efe58f7362a987363ff86a7904dc84f"

SDXL_PATTERNS = [
    "LICENSE.md",
    "README.md",
    "model_index.json",
    "scheduler/*",
    "tokenizer/*",
    "tokenizer_2/*",
    "text_encoder/config.json",
    "text_encoder/model.fp16.safetensors",
    "text_encoder_2/config.json",
    "text_encoder_2/model.fp16.safetensors",
    "unet/config.json",
    "unet/diffusion_pytorch_model.fp16.safetensors",
    "vae/config.json",
    "vae/diffusion_pytorch_model.fp16.safetensors",
]


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def validate_file(path: Path, expected_size: int, expected_sha256: str) -> None:
    if path.stat().st_size != expected_size:
        raise RuntimeError(
            f"Size check failed for {path}: {path.stat().st_size} bytes; "
            f"expected {expected_size}"
        )
    actual_sha256 = sha256(path)
    if actual_sha256 != expected_sha256:
        raise RuntimeError(
            f"SHA-256 check failed for {path}: {actual_sha256}; "
            f"expected {expected_sha256}"
        )


def download_pbrify(project_root: Path) -> None:
    target = project_root / "models" / "pbrify" / "4x-PBRify_UpscalerV4.safetensors"
    target.parent.mkdir(parents=True, exist_ok=True)
    valid_existing = (
        target.is_file()
        and target.stat().st_size == PBRIFY_SIZE
        and sha256(target) == PBRIFY_SHA256
    )
    if not valid_existing:
        temporary = target.with_suffix(f"{target.suffix}.download")
        print(f"Downloading PBRify V4 to {target}")
        urllib.request.urlretrieve(PBRIFY_URL, temporary)
        validate_file(temporary, PBRIFY_SIZE, PBRIFY_SHA256)
        temporary.replace(target)
    validate_file(target, PBRIFY_SIZE, PBRIFY_SHA256)
    print(f"PBRify SHA-256: {PBRIFY_SHA256}")


def download_production_blend_models(project_root: Path) -> None:
    target_dir = project_root / "models" / "character-upscaler-detour"
    target_dir.mkdir(parents=True, exist_ok=True)
    for filename, url, size, expected_hash in PRODUCTION_BLEND_MODELS:
        target = target_dir / filename
        valid_existing = (
            target.is_file()
            and target.stat().st_size == size
            and sha256(target) == expected_hash
        )
        if not valid_existing:
            temporary = target.with_suffix(f"{target.suffix}.download")
            print(f"Downloading production blend model to {target}")
            urllib.request.urlretrieve(url, temporary)
            validate_file(temporary, size, expected_hash)
            temporary.replace(target)
        validate_file(target, size, expected_hash)
        print(f"{filename} SHA-256: {expected_hash}")


def download_research_upscalers(project_root: Path) -> None:
    target_dir = project_root / "models" / "research-upscalers"
    target_dir.mkdir(parents=True, exist_ok=True)
    for spec in RESEARCH_UPSCALERS:
        target = target_dir / spec.filename
        valid_existing = (
            target.is_file()
            and target.stat().st_size == spec.size
            and sha256(target) == spec.sha256
        )
        if not valid_existing:
            temporary = target.with_suffix(f"{target.suffix}.download")
            print(f"Downloading research upscaler to {target}")
            urllib.request.urlretrieve(spec.url, temporary)
            validate_file(temporary, spec.size, spec.sha256)
            temporary.replace(target)
        validate_file(target, spec.size, spec.sha256)
        print(f"{spec.filename} SHA-256: {spec.sha256}")


def resume_download(url: str, temporary: Path, size: int, progress=None) -> None:
    """Fetch url into temporary, carrying on from whatever an earlier, interrupted attempt left there."""
    done = temporary.stat().st_size if temporary.is_file() else 0
    if done > size:
        temporary.unlink()
        done = 0
    if done == size:
        return
    request = urllib.request.Request(url, headers={"Range": f"bytes={done}-"} if done else {})
    with urllib.request.urlopen(request, timeout=60) as response:
        if done and response.status != 206:   # the server ignored the range and is sending it all again
            done = 0
        with temporary.open("ab" if done else "wb") as stream:
            while chunk := response.read(1024 * 1024):
                stream.write(chunk)
                done += len(chunk)
                if progress is not None:
                    progress(min(done, size), size)


def download_normal_map_model(project_root: Path, progress=None, engine: str | None = None) -> Path:
    """The normal-map model into models/pbrfusion4, checked against its pinned size and SHA-256: PBRFusion 4
    itself for CUDA, or its DirectML graph (two files) for other cards. An interrupted download resumes where it
    stopped. progress(done, total) is called as bytes arrive, over all files."""
    if engine is None:
        from .inference_settings import read_settings
        engine = read_settings(project_root)[0]
    specs = NORMAL_MAP_DIRECTML_FILES if engine == "directml" else (NORMAL_MAP_MODEL,)
    total, before = sum(spec.size for spec in specs), 0
    for spec in specs:
        target = project_root / "models" / "pbrfusion4" / spec.filename
        target.parent.mkdir(parents=True, exist_ok=True)
        if not (target.is_file() and target.stat().st_size == spec.size and sha256(target) == spec.sha256):
            temporary = target.with_name(f"{target.name}.download")
            print(f"Downloading {spec.filename} ({spec.size / 1e9:.1f} GB, Apache-2.0) to {target}")
            resume_download(spec.url, temporary, spec.size,
                            None if progress is None else lambda done, _size, before=before: progress(before + done, total))
            try:
                validate_file(temporary, spec.size, spec.sha256)
            except RuntimeError:
                temporary.unlink()   # (a damaged download starts over next time rather than resuming)
                raise
            temporary.replace(target)
        validate_file(target, spec.size, spec.sha256)
        print(f"{spec.filename} SHA-256: {spec.sha256}")
        before += spec.size
    return project_root / "models" / "pbrfusion4" / specs[0].filename


def download_sdxl(project_root: Path) -> None:
    from huggingface_hub import snapshot_download

    target = project_root / "models" / "sdxl-base-1.0"
    print(f"Downloading the fp16 SDXL components to {target}")
    snapshot_download(
        repo_id=SDXL_REPO,
        revision=SDXL_REVISION,
        local_dir=target,
        allow_patterns=SDXL_PATTERNS,
    )
    print(f"SDXL revision: {SDXL_REVISION}")


def download_controlnet(project_root: Path) -> None:
    from huggingface_hub import snapshot_download

    target = project_root / "models" / "controlnet-tile-sdxl-1.0"
    print(f"Downloading SDXL Tile ControlNet to {target}")
    snapshot_download(
        repo_id=CONTROLNET_REPO,
        revision=CONTROLNET_REVISION,
        local_dir=target,
        allow_patterns=["README.md", "config.json", "diffusion_pytorch_model.safetensors"],
    )
    print(f"ControlNet revision: {CONTROLNET_REVISION}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Download the Texture Lab's recorded model set.")
    parser.add_argument(
        "--only",
        choices=["all", "production", "pbrify", "upscalers", "sdxl", "controlnet", "normal-maps"],
        default="all",
        help="Download only one part of the model set.",
    )
    args = parser.parse_args()
    project_root = Path(__file__).resolve().parents[2]
    if args.only in {"all", "production", "pbrify"}:
        download_pbrify(project_root)
    if args.only in {"all", "production"}:
        download_production_blend_models(project_root)
    if args.only in {"all", "upscalers"}:
        download_research_upscalers(project_root)
    if args.only in {"all", "sdxl"}:
        download_sdxl(project_root)
    if args.only in {"all", "controlnet"}:
        download_controlnet(project_root)
    if args.only in {"all", "normal-maps"}:
        download_normal_map_model(project_root)


if __name__ == "__main__":
    main()
