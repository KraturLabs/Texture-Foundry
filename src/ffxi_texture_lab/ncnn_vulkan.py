"""Strict native FP32 inference transport; no DAT, recipe, color or blend decisions."""
from __future__ import annotations

import atexit
import hashlib
import json
import msvcrt
from pathlib import Path
import queue
import subprocess
import tempfile
import threading

import numpy as np


def _hash(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def validate_artifacts(root: Path) -> tuple[dict, str]:
    manifest = json.loads((root / "config/ncnn_models.json").read_text())
    if manifest.get("schema_version") != 1 or set(manifest.get("models", {})) != {"pbrify", "hdcube3", "texturedat2"}:
        raise RuntimeError("Invalid official Vulkan model manifest.")
    executable = root / "tools/ncnn/tf-ncnn.exe"
    if not executable.is_file():
        raise FileNotFoundError(f"Vulkan runner missing: {executable}. Build native/ncnn; no fallback was performed.")
    runtime_hash = _hash(executable)
    runtime_manifest = root / "config/ncnn_runtime.json"
    if runtime_manifest.exists():
        runtime = json.loads(runtime_manifest.read_text(encoding="utf-8-sig"))
        if runtime.get("schema_version") != 1 or "tf-ncnn.exe" not in runtime.get("files", {}):
            raise RuntimeError("Invalid Default Model runtime manifest.")
        for name, pin in runtime["files"].items():
            if Path(name).name != name or "/" in name or "\\" in name:
                raise RuntimeError("Invalid runtime file name.")
            path = executable.parent / name
            if not path.is_file() or _hash(path) != pin:
                raise RuntimeError(f"Default Model runtime missing or hash mismatch: {path}")
    elif (root / "texturelab.runtime.json").exists():
        raise RuntimeError("Default Model runtime manifest is missing; reinstall Texture Foundry.")
    for key, model in manifest["models"].items():
        for name in ("model.native.param", "model.ncnn.bin"):
            path = root / "models/ncnn" / key / name
            pin = model[name]
            if not path.is_file() or path.stat().st_size != pin["bytes"] or _hash(path) != pin["sha256"]:
                raise RuntimeError(f"Official Vulkan artifact missing or hash mismatch: {path}")
    identity = hashlib.sha256(json.dumps(manifest, sort_keys=True).encode()).hexdigest()
    return manifest, f"ncnn-vulkan-fp32-v1-{runtime_hash}-{identity}"


def validate_source_weights(root: Path, paths: dict[str, Path]) -> None:
    manifest = json.loads((root / "config/ncnn_models.json").read_text())
    for key, path in paths.items():
        if _hash(path) != manifest["models"][key]["source_sha256"]:
            raise RuntimeError(f"Vulkan supports only the pinned official {key} source weights: {path}")


def _clean_abandoned() -> None:
    # Immediate Stop kills Python, so finally/atexit cannot run. Reap only our flat,
    # lock-marked temporary directories; never touch a live session or foreign files.
    temp = Path(tempfile.gettempdir()).resolve()
    allowed = {".owner", "stderr.log", "input.bin", "output.bin", "mask0.bin", "mask1.bin"}
    for path in temp.glob("tf-ncnn-*"):
        try:
            if path.is_symlink() or path.resolve().parent != temp or not path.is_dir():
                continue
            children = list(path.iterdir())
            if any(p.name not in allowed or p.is_symlink() or not p.is_file() for p in children):
                continue
            with (path / ".owner").open("r+b") as owner:
                msvcrt.locking(owner.fileno(), msvcrt.LK_NBLCK, 1)
                for child in children:
                    if child.name != ".owner":
                        child.unlink()
            (path / ".owner").unlink()
            path.rmdir()
        except OSError:
            continue


def probe(root: Path, device: int) -> dict:
    result = subprocess.run([str(root / "tools/ncnn/tf-ncnn.exe"), str(device), "--probe"],
                            capture_output=True, text=True, timeout=30,
                            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if result.returncode:
        raise RuntimeError(f"Selected Vulkan adapter {device} is unavailable; no backend fallback. {result.stderr.strip().splitlines()[-1] if result.stderr.strip() else result.returncode}")
    return json.loads(result.stdout)


def mask_labels(height: int, width: int, hs: int, ws: int, sy: int, sx: int) -> np.ndarray:
    labels = np.zeros((height, width), np.float32)
    value = 0
    for a in (slice(0, -hs), slice(-hs, -sy), slice(-sy, None)):
        for b in (slice(0, -ws), slice(-ws, -sx), slice(-sx, None)):
            labels[a, b] = value
            value += 1
    return labels.reshape(height // hs, hs, width // ws, ws).transpose(0, 2, 1, 3).reshape(-1, hs * ws).copy()


class NativeSession:
    """One owned child, one resident model, one request at a time for the Enhance run.

    C# immediate Stop kills the worker's entire process tree. Normal exit closes stdin;
    native EOF releases GPU resources. File intermediates belong to this private temp dir.
    """

    def __init__(self, root: Path, device: int) -> None:
        self.root, self.device = root, device
        self.process = None
        self.directory = None
        self.stderr = None
        self.owner = None
        self.responses = queue.Queue()
        self.last_receipt = None

    def _start(self) -> None:
        if self.process is not None:
            return
        _clean_abandoned()
        self.directory = tempfile.TemporaryDirectory(prefix="tf-ncnn-")
        # Close our locked owner before TemporaryDirectory's exit finalizer runs.
        atexit.register(self.close)
        self.owner = open(Path(self.directory.name) / ".owner", "w+b")
        self.owner.write(b"1")
        self.owner.flush()
        self.owner.seek(0)
        msvcrt.locking(self.owner.fileno(), msvcrt.LK_NBLCK, 1)
        self.stderr = open(Path(self.directory.name) / "stderr.log", "w+")
        self.responses = queue.Queue()
        self.process = subprocess.Popen(
            [str(self.root / "tools/ncnn/tf-ncnn.exe"), str(self.device), "--service"],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.stderr,
            text=True, encoding="utf-8", bufsize=1,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        stream, responses = self.process.stdout, self.responses
        def read_responses():
            try:
                for line in stream:
                    responses.put(line)
            finally:
                responses.put(None)
        self.reader = threading.Thread(target=read_responses, daemon=True)
        self.reader.start()

    def _exchange(self, line: str) -> dict:
        try:
            self.process.stdin.write(line + "\n")
            self.process.stdin.flush()
            response = self.responses.get(timeout=300)
            if response is None:
                raise RuntimeError("Native runner exited before completing inference.")
            return json.loads(response)
        except (OSError, ValueError, RuntimeError, queue.Empty) as error:
            self.stderr.flush()
            self.stderr.seek(0)
            detail = self.stderr.read()[-6000:]
            self.close()
            raise RuntimeError(f"NCNN/Vulkan inference failed; no backend fallback. {error} {detail}") from error

    def infer(self, key: str, batch: np.ndarray) -> np.ndarray:
        self._start()
        height, width = batch.shape[2:]
        folder = self.root / "models/ncnn" / key
        temp = Path(self.directory.name)
        source, output = temp / "input.bin", temp / "output.bin"
        masks = ["-", "-"]
        np.ascontiguousarray(batch[0], dtype=np.float32).tofile(source)
        if key != "hdcube3":
            hh, ww = (height + 31) // 32 * 32, (width + 31) // 32 * 32
            for i, args in enumerate(((8, 32, 4, 16), (32, 8, 16, 4))):
                path = temp / f"mask{i}.bin"
                mask_labels(hh, ww, *args).tofile(path)
                masks[i] = str(path)
        output.unlink(missing_ok=True)
        fields = [key, folder / "model.native.param", folder / "model.ncnn.bin", width, height,
                  source, *masks, output, 0 if key == "hdcube3" else 108]
        if any(any(c in str(value) for c in "\t\r\n") for value in fields):
            raise ValueError("Vulkan paths cannot contain tabs or newlines.")
        receipt = self._exchange("\t".join(map(str, fields)))
        if receipt.get("key") != key or receipt.get("gpu_attention_calls") != fields[-1]:
            self.close()
            raise RuntimeError("Vulkan inference receipt does not match the requested model.")
        self.last_receipt = {**receipt, "pid": self.process.pid, "device_id": self.device}
        # A silent protocol receipt proves execution without changing UI progress semantics.
        print(json.dumps({"type": "inference-receipt", "backend": "vulkan", **self.last_receipt}), flush=True)
        expected = (1, 3, height * 4, width * 4)
        try:
            result = np.fromfile(output, np.float32).reshape(expected)
            if not np.isfinite(result).all():
                raise ValueError("nonfinite output")
            return result
        except (OSError, ValueError) as error:
            self.close()
            raise RuntimeError(f"Invalid Vulkan output: {error}") from error

    def release_transient_memory(self) -> None:
        # Native per-image allocators already release activations. Keep only one model.
        pass

    def close(self) -> None:
        atexit.unregister(self.close)
        process, self.process = self.process, None
        if process is not None:
            if process.poll() is None:
                process.stdin.close()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            self.reader.join(timeout=1)
            process.stdout.close()
            if not process.stdin.closed:
                process.stdin.close()
        if self.stderr is not None:
            self.stderr.close()
            self.stderr = None
        if self.owner is not None:
            self.owner.close()
            self.owner = None
        if self.directory is not None:
            self.directory.cleanup()
            self.directory = None
