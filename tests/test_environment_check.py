from __future__ import annotations

import hashlib
import os
import subprocess
import sys
from importlib import metadata
from pathlib import Path

import pytest

from ffxi_texture_lab import environment_check, inference_settings, onnx_export


@pytest.mark.parametrize("engine", ["cuda", "directml"])
def test_package_check_accepts_exact_pins_and_reports_drift(tmp_path: Path, monkeypatch, engine: str) -> None:
    monkeypatch.setattr(inference_settings, "installed_engine", lambda: engine)
    (tmp_path / "requirements.txt").write_text("Pillow==12.3.0\nnumpy==2.5.2\n", encoding="utf-8")
    versions = {
        "Pillow": "12.3.0",
        "numpy": "2.5.2",
        "torch": environment_check.EXPECTED_TORCH[engine],
        "torchvision": environment_check.EXPECTED_TORCHVISION[engine],
        "ffxi-texture-lab": "1.1.10",
    }

    assert environment_check.package_mismatches(tmp_path, versions.__getitem__) == []

    versions["numpy"] = "2.4.0"
    del versions["Pillow"]

    def lookup(name: str) -> str:
        try:
            return versions[name]
        except KeyError as error:
            raise metadata.PackageNotFoundError(name) from error

    issues = environment_check.package_mismatches(tmp_path, lookup)
    assert "Pillow is not installed; expected 12.3.0" in issues
    assert "numpy is 2.4.0; expected 2.5.2" in issues


def test_ci_requirements_are_an_exact_subset_of_full_requirements() -> None:
    project_root = Path(__file__).resolve().parents[1]
    full = environment_check._required_packages(project_root)
    for raw_line in (project_root / "requirements-ci.txt").read_text(encoding="utf-8").splitlines():
        line = raw_line.split("#", 1)[0].strip()
        if not line:
            continue
        name, version = line.split("==", 1)
        assert full[name] == version


def test_game_root_requires_a_numbered_rom_directory(tmp_path: Path) -> None:
    assert "does not look like" in (environment_check._game_root_issue(tmp_path) or "")
    (tmp_path / "ROM" / "1").mkdir(parents=True)
    assert environment_check._game_root_issue(tmp_path) is None


def test_collect_environment_reports_a_ready_current_runtime(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("FFXI_TEXTURE_FOUNDRY_GPU_BACKEND", "cuda")
    (tmp_path / "requirements.txt").write_text("Pillow==12.3.0\n", encoding="utf-8")
    pbrify = tmp_path / "models" / "pbrify" / "4x-PBRify_UpscalerV4.safetensors"
    pbrify.parent.mkdir(parents=True)
    pbrify.write_bytes(b"model")
    detour = tmp_path / "models" / "character-upscaler-detour"
    detour.mkdir(parents=True)
    (detour / "4xHDcube3_500k.pth").write_bytes(b"hdcube")
    (detour / "4xTextureDAT2_otf.safetensors").write_bytes(b"texturedat")
    texconv = tmp_path / "tools" / "texconv.exe"
    texconv.parent.mkdir(parents=True)
    texconv.write_bytes(b"texconv")
    game_root = tmp_path / "game"
    (game_root / "ROM" / "1").mkdir(parents=True)

    monkeypatch.setattr(environment_check, "EXPECTED_PBRIFY_SIZE", len(b"model"))
    monkeypatch.setattr(
        environment_check,
        "EXPECTED_PBRIFY_SHA256",
        hashlib.sha256(b"model").hexdigest(),
    )
    monkeypatch.setattr(environment_check, "EXPECTED_HDCUBE3_SIZE", len(b"hdcube"))
    monkeypatch.setattr(
        environment_check,
        "EXPECTED_HDCUBE3_SHA256",
        hashlib.sha256(b"hdcube").hexdigest(),
    )
    monkeypatch.setattr(environment_check, "EXPECTED_TEXTUREDAT2_SIZE", len(b"texturedat"))
    monkeypatch.setattr(
        environment_check,
        "EXPECTED_TEXTUREDAT2_SHA256",
        hashlib.sha256(b"texturedat").hexdigest(),
    )
    monkeypatch.setattr(
        environment_check,
        "EXPECTED_TEXCONV_SHA256",
        hashlib.sha256(b"texconv").hexdigest(),
    )
    monkeypatch.setattr(environment_check, "package_mismatches", lambda _root: [])
    monkeypatch.setattr(environment_check, "_dotnet_version", lambda: ("10.0.302", None))
    monkeypatch.setattr(
        environment_check,
        "_torch_details",
        lambda: (
            {
                "torch": environment_check.EXPECTED_TORCH["cuda"],
                "cuda_runtime": "13.0",
                "cuda_available": True,
                "gpu": "Test GPU",
                "gpu_capability": [12, 0],
            },
            [],
        ),
    )

    result = environment_check.collect_environment(tmp_path, game_root)

    assert result["ready"] is True
    assert result["issues"] == []
    assert result["texconv_valid"] is True
    assert result["game_root"] == str(game_root.resolve())

    monkeypatch.setattr(environment_check, "_dotnet_version", lambda: (None, ".NET SDK was not found"))
    bundled_result = environment_check.collect_environment(
        tmp_path,
        game_root,
        require_dotnet=False,
    )
    assert bundled_result["ready"] is True
    assert bundled_result["dotnet_required"] is False


def test_collect_environment_accepts_complete_directml_routed_model_set(
    tmp_path: Path, monkeypatch
) -> None:
    (tmp_path / "requirements.txt").write_text("Pillow==12.3.0\n", encoding="utf-8")
    pbrify = tmp_path / "models" / "pbrify" / "4x-PBRify_UpscalerV4.safetensors"
    pbrify.parent.mkdir(parents=True)
    pbrify.write_bytes(b"pbrify-cuda")
    pbrify_dml = pbrify.with_name("4x-PBRify_UpscalerV4-directml-opset17.onnx")
    pbrify_dml.write_bytes(b"pbrify-dml")
    detour = tmp_path / "models" / "character-upscaler-detour"
    detour.mkdir(parents=True)
    (detour / "4xHDcube3_500k-directml-opset17.onnx").write_bytes(b"hdcube-dml")
    (detour / "4xTextureDAT2_otf-directml-opset17.onnx").write_bytes(b"texturedat-dml")
    texconv = tmp_path / "tools" / "texconv.exe"
    texconv.parent.mkdir(parents=True)
    texconv.write_bytes(b"texconv")

    monkeypatch.setattr(environment_check, "EXPECTED_PBRIFY_SIZE", len(b"pbrify-cuda"))
    monkeypatch.setattr(environment_check, "EXPECTED_PBRIFY_SHA256", hashlib.sha256(b"pbrify-cuda").hexdigest())
    # The graphs are converted on the PC; their conversion record decides, not a fixed hash.
    monkeypatch.setattr(onnx_export, "graph_ready", lambda _source, graph: graph.is_file())
    monkeypatch.setattr(
        environment_check,
        "EXPECTED_TEXCONV_SHA256",
        hashlib.sha256(b"texconv").hexdigest(),
    )
    monkeypatch.setattr(environment_check, "package_mismatches", lambda _root: [])
    monkeypatch.setattr(environment_check, "_dotnet_version", lambda: ("10.0.302", None))
    monkeypatch.setattr(
        environment_check,
        "_torch_details",
        lambda: (
            {
                "torch": environment_check.EXPECTED_TORCH["directml"],
                "cuda_runtime": None,
                "cuda_available": False,
                "gpu": None,
                "gpu_capability": None,
            },
            [],
        ),
    )
    monkeypatch.setattr(
        environment_check, "_directml_available", lambda: (True, "test", None)
    )
    monkeypatch.setenv("FFXI_TEXTURE_FOUNDRY_GPU_BACKEND", "directml")

    result = environment_check.collect_environment(tmp_path)

    assert result["ready"] is True
    assert result["selected_gpu_backend"] == "directml"
    assert result["hdcube3_valid"] is False
    assert result["texturedat2_valid"] is False
    assert result["hdcube3_directml_model_valid"] is True
    assert result["texturedat2_directml_model_valid"] is True


def test_full_check_resolves_package_imports_when_run_by_path() -> None:
    # setup.ps1 runs the file by path. -I -S hide the installed package, so only the
    # module's own package bootstrap can satisfy its relative imports. An invalid
    # backend stops the check in read_settings, before any GPU or model probing.
    script = Path(environment_check.__file__).resolve()
    completed = subprocess.run(
        [sys.executable, "-I", "-S", str(script), "--json"],
        capture_output=True,
        text=True,
        env={**os.environ, "FFXI_TEXTURE_FOUNDRY_GPU_BACKEND": "not-a-backend"},
        timeout=60,
    )

    assert "relative import" not in completed.stderr
    assert "Unknown GPU backend 'not-a-backend'" in completed.stderr


def test_largest_texture_side_reflects_the_card_classes_we_measured() -> None:
    gib = 1024**3
    # 1024x1024 (the largest genuine texture seen) fits a typical 8 GB card with the desktop
    # running, but not a 6 GB card; a 16 GB card goes well past it.
    assert environment_check.largest_texture_side(int(6.8 * gib), 8 * gib) >= 1024
    assert environment_check.largest_texture_side(5 * gib, 6 * gib) < 1024
    assert environment_check.largest_texture_side(int(14.5 * gib), 16 * gib) > 1500
    assert environment_check.largest_texture_side(0, 8 * gib) == 0


@pytest.mark.parametrize("damaged", ['{"backend": "cu', "[]", ""])
def test_damaged_settings_are_set_aside_and_defaults_used(tmp_path: Path, monkeypatch, damaged: str) -> None:
    monkeypatch.delenv("FFXI_TEXTURE_FOUNDRY_GPU_BACKEND", raising=False)
    monkeypatch.setattr(inference_settings, "installed_engine", lambda: "cuda")
    path = tmp_path / "config" / "inference.local.json"
    path.parent.mkdir()
    path.write_text(damaged, encoding="utf-8")

    assert inference_settings.read_settings(tmp_path) == ("cuda", 0)
    assert not path.exists()
    assert path.with_name("inference.local.json.broken").read_text(encoding="utf-8") == damaged


def test_locked_settings_are_left_alone(tmp_path: Path, monkeypatch) -> None:
    path = tmp_path / "config" / "inference.local.json"
    path.parent.mkdir()
    path.write_text("{}", encoding="utf-8")

    def locked(*_args, **_kwargs):
        raise PermissionError("in use")

    monkeypatch.setattr(Path, "read_text", locked)
    with pytest.raises(PermissionError):
        inference_settings.read_settings(tmp_path)
    assert path.exists()
