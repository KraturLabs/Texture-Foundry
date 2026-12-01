"""Bootstrap compatibility under the actual packaged host and development host."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

import pytest

ROOT = Path(__file__).resolve().parents[1]
BASE = Path(sys.base_prefix) / "python.exe"
SHELLS = list(dict.fromkeys(filter(None, [shutil.which("powershell"), shutil.which("pwsh")])))
pytestmark = pytest.mark.skipif(os.name != "nt" or not BASE.is_file(), reason="Windows Python required")


def run(shell, folder, base, env=None):
    return subprocess.run(
        [shell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
         str(folder / "scripts/setup.ps1"), "-BasePython", str(base), "-BootstrapOnly"],
        capture_output=True, text=True, env=env, check=False,
    )


def fixture(tmp_path):
    folder = tmp_path / "private installation with spaces"
    (folder / "scripts").mkdir(parents=True)
    shutil.copy2(ROOT / "scripts/setup.ps1", folder / "scripts/setup.ps1")
    return folder


@pytest.mark.parametrize("shell", SHELLS)
def test_explicit_base_ignores_ambient_python_settings(tmp_path, shell):
    folder = fixture(tmp_path)
    env = os.environ.copy()
    env.update(PYTHONHOME=str(tmp_path / "missing"), PYTHONPATH=str(ROOT / "src"),
               PYTHONUSERBASE=str(tmp_path / "foreign"))
    completed = run(shell, folder, BASE, env)
    assert completed.returncode == 0, completed.stdout + completed.stderr
    probe = subprocess.check_output(
        [str(folder / ".venv/Scripts/python.exe"), "-I", "-c",
         "import sys; print(sys.base_prefix)"], text=True,
    )
    assert Path(probe.strip()).resolve() == BASE.parent.resolve()


@pytest.mark.parametrize("shell", SHELLS)
@pytest.mark.parametrize("kind", ["missing", "corrupt", "version", "architecture", "venv", "free-threaded", "implementation"])
def test_explicit_invalid_base_never_falls_back(tmp_path, shell, kind):
    folder = fixture(tmp_path)
    candidate = folder / ("bad.exe" if kind in ("missing", "corrupt") else "probe.cmd")
    if kind == "corrupt":
        candidate.write_bytes(b"not an executable")
    elif kind != "missing":
        data = dict(executable=str(candidate), prefix=str(BASE.parent), base_prefix=str(BASE.parent),
                    version_major=3, version_minor=13, version_micro=14, bits=64,
                    implementation="cpython", free_threaded=False)
        if kind == "version": data["version_minor"] = 12
        if kind == "architecture": data["bits"] = 32
        if kind == "venv": data["prefix"] = str(folder / "foreign-venv")
        if kind == "free-threaded": data["free_threaded"] = True
        if kind == "implementation": data["implementation"] = "pypy"
        candidate.write_text("@echo off\necho " + json.dumps(data) + "\nexit /b 0\n")
    completed = run(shell, folder, candidate)
    assert completed.returncode != 0
    assert "System Python fallback is disabled" in completed.stdout + completed.stderr
    assert not (folder / ".venv").exists()


@pytest.mark.parametrize("shell", SHELLS)
def test_existing_foreign_venv_is_rejected(tmp_path, shell):
    folder = fixture(tmp_path)
    completed = run(shell, folder, BASE)
    assert completed.returncode == 0, completed.stdout + completed.stderr
    # A simulated second base interpreter, rather than editing the venv's config.
    private = tmp_path / "other base"
    private.mkdir()
    candidate = private / "probe.cmd"
    (private / "python.exe").write_bytes(b"fixture base marker")
    data = dict(executable=str(candidate), prefix=str(private), base_prefix=str(private),
                version_major=3, version_minor=13, version_micro=14, bits=64,
                implementation="cpython", free_threaded=False)
    candidate.write_text("@echo off\necho " + json.dumps(data) + "\nexit /b 0\n")
    completed = run(shell, folder, candidate)
    assert completed.returncode != 0
    assert "not based on the supplied private runtime" in completed.stdout + completed.stderr
