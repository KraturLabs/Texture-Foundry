from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest


PROJECT_ROOT = Path(__file__).resolve().parents[1]
SETUP_SCRIPT = PROJECT_ROOT / "scripts" / "setup.ps1"
REAL_PYTHON = Path(sys.base_prefix) / "python.exe"
POWERSHELL = shutil.which("pwsh") or shutil.which("powershell")
POWERSHELL_HOSTS = list(dict.fromkeys(filter(None, [shutil.which("powershell"), shutil.which("pwsh")])))


@pytest.fixture(autouse=True, params=POWERSHELL_HOSTS)
def bootstrap_host(request, monkeypatch):
    monkeypatch.setattr(sys.modules[__name__], "POWERSHELL", request.param)


pytestmark = pytest.mark.skipif(
    os.name != "nt"
    or POWERSHELL is None
    or sys.version_info[:2] != (3, 13)
    or not REAL_PYTHON.is_file(),
    reason="The worktree bootstrap contract is Windows-specific.",
)


def _make_fake_launcher(
    root: Path,
    candidate: Path,
    *,
    ambient_python_marker: Path | None = None,
    ambient_python_target: Path | None = None,
) -> dict[str, str]:
    fake_bin = root / "fake-bin"
    fake_bin.mkdir()
    helper = fake_bin / "fake-launcher.py"
    helper.write_text(
        "import subprocess\n"
        "import sys\n"
        f"candidate = {str(candidate)!r}\n"
        "args = sys.argv[1:]\n"
        "if args[:1] == ['-3.13']:\n"
        "    args = args[1:]\n"
        "elif args[:1] == ['-0p']:\n"
        "    print('-V:3.13 * ' + candidate)\n"
        "    raise SystemExit(0)\n"
        "else:\n"
        "    raise SystemExit(2)\n"
        "completed = subprocess.run([candidate, *args])\n"
        "raise SystemExit(completed.returncode)\n",
        encoding="utf-8",
    )
    launcher = fake_bin / "py.cmd"
    launcher.write_text(
        "@echo off\r\n"
        f'"{REAL_PYTHON}" "{helper}" %*\r\n'
        "exit /b %errorlevel%\r\n",
        encoding="ascii",
    )
    if ambient_python_marker is not None:
        ambient = fake_bin / "python.cmd"
        ambient_target = ambient_python_target or candidate
        ambient.write_text(
            "@echo off\r\n"
            f'echo used>{ambient_python_marker}\r\n'
            f'"{ambient_target}" %*\r\n'
            "exit /b 42\r\n",
            encoding="ascii",
        )
    return {"PATH": str(fake_bin) + os.pathsep + os.environ.get("PATH", "")}


def _copy_setup_script(tmp_path: Path) -> Path:
    worktree = tmp_path / "unrelated worktree with spaces"
    scripts = worktree / "scripts"
    scripts.mkdir(parents=True)
    shutil.copy2(SETUP_SCRIPT, scripts / SETUP_SCRIPT.name)
    return worktree


def _run_bootstrap(worktree: Path, env: dict[str, str]) -> subprocess.CompletedProcess[str]:
    assert POWERSHELL is not None
    return subprocess.run(
        [
            POWERSHELL,
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            str(worktree / "scripts" / SETUP_SCRIPT.name),
            "-BootstrapOnly",
        ],
        cwd=worktree,
        env=env,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )


def test_bootstrap_uses_py313_and_ignores_ambient_virtual_environment(tmp_path: Path) -> None:
    worktree = _copy_setup_script(tmp_path)
    marker = tmp_path / "ambient-python-used.txt"
    env = os.environ.copy()
    env.update(
        _make_fake_launcher(
            tmp_path,
            REAL_PYTHON,
            ambient_python_marker=marker,
            ambient_python_target=PROJECT_ROOT / ".venv" / "Scripts" / "python.exe",
        )
    )
    env["VIRTUAL_ENV"] = str(PROJECT_ROOT / ".venv")

    result = _run_bootstrap(worktree, env)

    assert result.returncode == 0, result.stdout + result.stderr
    assert "Using real Python 3.13." in result.stdout
    assert not marker.exists()
    venv_python = worktree / ".venv" / "Scripts" / "python.exe"
    assert venv_python.is_file()
    probe = subprocess.run(
        [
            str(venv_python),
            "-c",
            (
                "import json, sys; print(json.dumps({"
                "'prefix': sys.prefix, 'base_prefix': sys.base_prefix, "
                "'version': list(sys.version_info[:2])}))"
            ),
        ],
        capture_output=True,
        text=True,
        check=True,
    )
    details = json.loads(probe.stdout)
    assert details["version"] == [3, 13]
    assert Path(details["prefix"]).resolve() == worktree.resolve() / ".venv"
    assert details["prefix"] != details["base_prefix"]


def test_bootstrap_rejects_a_virtual_environment_as_the_base(tmp_path: Path) -> None:
    worktree = _copy_setup_script(tmp_path)
    fake_bin = tmp_path / "fake-bin"
    fake_bin.mkdir()
    fake_launcher = fake_bin / "py.cmd"
    fake_probe = json.dumps(
        {
            "executable": "C:\\fake\\venv\\Scripts\\python.exe",
            "prefix": "C:\\fake\\venv",
            "base_prefix": "C:\\Python313",
            "version_major": 3,
            "version_minor": 13,
            "version_micro": 0,
            "bits": 64,
        }
    )
    fake_launcher.write_text(
        "@echo off\r\n"
        f'if "%~1"=="-3.13" echo {fake_probe}\r\n'
        'if "%~1"=="-0p" echo -V:3.13 * C:\\fake\\venv\\Scripts\\python.exe\r\n'
        "exit /b 0\r\n",
        encoding="ascii",
    )
    env = os.environ.copy()
    env["PATH"] = str(fake_bin)
    env["PYTHONHOME"] = str(tmp_path / "missing-python-home")

    result = _run_bootstrap(worktree, env)

    assert result.returncode != 0
    combined = result.stdout + result.stderr
    assert "virtual environment" in combined
    assert not (worktree / ".venv").exists()


def test_bootstrap_falls_back_to_installed_python_when_path_hides_launcher(
    tmp_path: Path,
) -> None:
    worktree = _copy_setup_script(tmp_path)
    hidden_path = tmp_path / "no-python-bin"
    hidden_path.mkdir()
    env = os.environ.copy()
    env["PATH"] = str(hidden_path)
    env.pop("VIRTUAL_ENV", None)

    result = _run_bootstrap(worktree, env)

    assert result.returncode == 0, result.stdout + result.stderr
    assert "Using real Python 3.13." in result.stdout
    assert (worktree / ".venv" / "Scripts" / "python.exe").is_file()


def test_bootstrap_fails_before_creating_venv_when_python_is_missing(tmp_path: Path) -> None:
    worktree = _copy_setup_script(tmp_path)
    fake_bin = tmp_path / "no-python-bin"
    fake_bin.mkdir()
    env = os.environ.copy()
    env["PATH"] = str(fake_bin)
    env.pop("VIRTUAL_ENV", None)
    env["PYTHONHOME"] = str(tmp_path / "missing-python-home")

    result = _run_bootstrap(worktree, env)

    assert result.returncode != 0
    combined = result.stdout + result.stderr
    assert "real 64-bit Python 3.13" in combined
    assert "py -3.13" in combined
    assert not (worktree / ".venv").exists()
