from __future__ import annotations

import os
import json
import subprocess
import sys
from pathlib import Path

import pytest

from ffxi_texture_lab import custom_models


ROOT = Path(__file__).resolve().parents[1]
ESRGAN_MODEL = ROOT / "models/character-upscaler-detour/4xHDcube3_500k.pth"
DAT_MODEL = ROOT / "models/pbrify/4x-PBRify_UpscalerV4.safetensors"
SPAN_MODEL = ROOT / "models/pbrify/4x-PBRify_UpscalerSPANV4.pth"
UNSUPPORTED_MODEL = (
    ROOT
    / "models/research-upscalers/003_realSR_BSRGAN_DFOWMFC_s64w8_SwinIR-L_x4_GAN.pth"
)
NON_4X_MODEL = ROOT / "models/2xAoMR_mosr.pth"


def require(path: Path) -> Path:
    """Skip, rather than fail, when a model file this test loads has not been downloaded."""
    if not path.exists():
        pytest.skip(f"{path.relative_to(ROOT)} is not downloaded")
    return path


@pytest.mark.parametrize(
    ("path", "architecture", "family"),
    [
        (ESRGAN_MODEL, "ESRGAN", "ESRGAN-family"),
        (DAT_MODEL, "DAT", "DAT"),
        (SPAN_MODEL, "SPAN", "SPAN"),
    ],
)
def test_real_supported_families_pass_deterministic_4x_validation(
    path: Path, architecture: str, family: str
) -> None:
    result = custom_models.validate_candidate(require(path))

    assert result.compatible is True
    assert result.code == "compatible"
    assert result.architecture == architecture
    assert result.family == family
    assert result.scale == 4
    assert result.input_channels == result.output_channels == 3
    assert result.deterministic is True
    assert result.validation_input is not None
    assert result.validation_output == [
        1,
        3,
        result.validation_input[2] * 4,
        result.validation_input[3] * 4,
    ]
    assert result.validation_output_sha256 is not None
    assert result.torch_version == "2.13.0+cu130"
    assert result.spandrel_version == "0.4.2"


def test_rejects_spandrel_supported_architecture_outside_product_allowlist() -> None:
    result = custom_models.validate_candidate(require(UNSUPPORTED_MODEL))

    assert result.compatible is False
    assert result.code == "unsupported-architecture"
    assert result.architecture == "SwinIR"
    assert result.scale == 4


def test_rejects_non_4x_before_architecture_admission() -> None:
    result = custom_models.validate_candidate(require(NON_4X_MODEL))

    assert result.compatible is False
    assert result.code == "unsupported-scale"
    assert result.scale == 2


def test_rejects_unsupported_extension_and_corrupt_model(tmp_path: Path) -> None:
    unsupported = tmp_path / "model.ckpt"
    unsupported.write_bytes(b"not admitted")
    corrupt = tmp_path / "model.safetensors"
    corrupt.write_bytes(b"not a safetensors file")

    assert custom_models.validate_candidate(unsupported).code == "unsupported-extension"
    corrupt_result = custom_models.validate_candidate(corrupt)
    assert corrupt_result.compatible is False
    assert corrupt_result.code == "load-or-inference-failed"


def test_pth_weights_only_loader_blocks_pickle_payload(tmp_path: Path) -> None:
    import torch

    marker = tmp_path / "payload-ran.txt"

    class Payload:
        def __reduce__(self):  # type: ignore[no-untyped-def]
            return os.system, (f'echo unsafe>"{marker}"',)

    candidate = tmp_path / "community.pth"
    torch.save({"model": Payload()}, candidate)

    result = custom_models.validate_candidate(candidate)

    assert result.compatible is False
    assert result.code == "load-or-inference-failed"
    assert not marker.exists()


def test_rejects_nonfinite_validation_output(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    import torch

    class Architecture:
        id = "SPAN"

    class Requirements:
        minimum = 0
        multiple_of = 1
        square = False

    class Model:
        def eval(self) -> None:
            pass

    class Descriptor:
        architecture = Architecture()
        size_requirements = Requirements()
        scale = 4
        input_channels = 3
        output_channels = 3
        purpose = "SR"
        model = Model()

        def to(self, **_kwargs):  # type: ignore[no-untyped-def]
            return self

        def __call__(self, source):  # type: ignore[no-untyped-def]
            return torch.full(
                (1, 3, source.shape[2] * 4, source.shape[3] * 4),
                float("nan"),
            )

    candidate = tmp_path / "nan.safetensors"
    candidate.write_bytes(b"fixture")
    monkeypatch.setattr(custom_models, "_load_descriptor", lambda _path: Descriptor())

    result = custom_models.validate_candidate(candidate)

    assert result.compatible is False
    assert result.code == "nonfinite-output"


def test_registry_import_duplicate_health_repair_and_removal(tmp_path: Path) -> None:
    registry = custom_models.CustomModelRegistry(tmp_path / "custom-models")

    imported = registry.import_model(require(SPAN_MODEL), "SPAN fixture")
    duplicate = registry.import_model(SPAN_MODEL, "Ignored duplicate name")
    inspected = registry.inspect(imported["id"])

    assert imported["duplicate"] is False
    assert duplicate["duplicate"] is True
    assert duplicate["id"] == imported["id"]
    assert duplicate["display_name"] == "SPAN fixture"
    assert inspected["health"] == "validated"
    assert len(registry.list_models()) == 1

    managed_path = Path(inspected["managed_path"])
    managed_path.write_bytes(b"corrupt")
    assert registry.inspect(imported["id"])["health"] == "corrupt"
    invalid = registry.revalidate(imported["id"])
    assert invalid["status"] == "invalid"
    assert invalid["validation"]["code"] == "managed-hash-mismatch"

    repaired = registry.import_model(SPAN_MODEL)
    assert repaired["health"] == "validated"
    assert registry.inspect(imported["id"])["health"] == "validated"

    removed = registry.remove(imported["id"])
    assert removed["removed"] is True
    assert not managed_path.exists()
    assert registry.list_models() == []
    with pytest.raises(custom_models.ModelNotFoundError):
        registry.inspect(imported["id"])


def test_duplicate_import_refreshes_stale_runtime_validation_metadata(tmp_path: Path) -> None:
    registry = custom_models.CustomModelRegistry(tmp_path / "custom-models")
    imported = registry.import_model(require(SPAN_MODEL))
    document = json.loads(registry.registry_path.read_text(encoding="utf-8"))
    document["models"][imported["id"]]["torch_version"] = "older-stack"
    registry.registry_path.write_text(json.dumps(document), encoding="utf-8")

    duplicate = registry.import_model(SPAN_MODEL)

    assert duplicate["duplicate"] is True
    assert duplicate["torch_version"] == "2.13.0+cu130"
    assert duplicate["spandrel_version"] == "0.4.2"


def test_execution_rejects_managed_model_changed_during_load(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path
) -> None:
    registry = custom_models.CustomModelRegistry(tmp_path / "custom-models")
    imported = registry.import_model(require(SPAN_MODEL))
    original_loader = custom_models._load_descriptor

    def load_then_change(path: Path):  # type: ignore[no-untyped-def]
        descriptor = original_loader(path)
        path.write_bytes(b"changed after health check")
        return descriptor

    monkeypatch.setattr(custom_models, "_load_descriptor", load_then_change)

    with pytest.raises(custom_models.CustomModelError, match="changed while it was being loaded"):
        custom_models.load_installed_descriptor(imported["id"], registry.root)


def test_registry_detects_missing_managed_file(tmp_path: Path) -> None:
    registry = custom_models.CustomModelRegistry(tmp_path / "custom-models")
    imported = registry.import_model(require(SPAN_MODEL))
    managed_path = Path(registry.inspect(imported["id"])["managed_path"])
    managed_path.unlink()

    missing = registry.inspect(imported["id"])

    assert missing["health"] == "missing"
    with pytest.raises(custom_models.CustomModelError, match="not executable"):
        registry.require_executable(imported["id"])


def test_custom_processing_selection_does_not_resolve_or_fallback_to_default_backend(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path
) -> None:
    from ffxi_texture_lab import app_worker, upscale

    managed = tmp_path / "managed.pth"
    managed.write_bytes(b"managed")
    record = {
        "id": "custom-abc",
        "display_name": "Fixture",
        "content_sha256": app_worker._sha256(managed),
        "architecture": "SPAN",
        "torch_version": "2.13.0+cu130",
        "spandrel_version": "0.4.2",
    }
    monkeypatch.setattr(
        custom_models.CustomModelRegistry,
        "require_executable",
        lambda _self, _model_id: (record, managed),
    )
    monkeypatch.setattr(
        upscale,
        "resolve_pbrify_backend",
        lambda *_args, **_kwargs: pytest.fail("Default backend fallback was attempted"),
    )

    assert app_worker.process_jobs(
        [],
        model_path=DAT_MODEL,
        custom_model_id="custom-abc",
        custom_model_root=tmp_path,
    ) == []


def test_standard_runtime_import_path_does_not_require_advanced_dependencies() -> None:
    runtime_requirements = (ROOT / "requirements-runtime.txt").read_text(encoding="utf-8").lower()
    assert "torch" not in runtime_requirements
    assert "spandrel" not in runtime_requirements
    assert "safetensors" not in runtime_requirements

    code = """
import builtins
original = builtins.__import__
def blocked(name, *args, **kwargs):
    if name.split('.', 1)[0] in {'torch', 'torchvision', 'spandrel', 'safetensors', 'filelock'}:
        raise AssertionError(f'optional dependency imported during standard startup: {name}')
    return original(name, *args, **kwargs)
builtins.__import__ = blocked
import ffxi_texture_lab.app_worker
import ffxi_texture_lab.custom_models
"""
    result = subprocess.run(
        [sys.executable, "-c", code],
        cwd=ROOT,
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stderr
