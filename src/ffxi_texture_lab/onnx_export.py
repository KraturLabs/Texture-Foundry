"""Convert Spandrel 4x models to the ONNX graphs DirectML runs, on this PC.

Setup converts the built-in models from the original files the package ships, and a Custom Model is converted
when it is imported. Converted graphs are never shipped: HDCube3's licence allows adapting your own copy but
not redistributing a modified one. A graph is kept only when it matches the original model run by PyTorch on
the CPU; a record beside it says so, and `graph_ready` checks that record.

    python -m ffxi_texture_lab.onnx_export --built-ins
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[2]
BUILT_IN_GRAPHS = {  # key -> (original model, converted graph), relative to the installation
    "pbrify": ("models/pbrify/4x-PBRify_UpscalerV4.safetensors",
               "models/pbrify/4x-PBRify_UpscalerV4-directml-opset17.onnx"),
    "hdcube3": ("models/character-upscaler-detour/4xHDcube3_500k.pth",
                "models/character-upscaler-detour/4xHDcube3_500k-directml-opset17.onnx"),
    "texturedat2": ("models/character-upscaler-detour/4xTextureDAT2_otf.safetensors",
                    "models/character-upscaler-detour/4xTextureDAT2_otf-directml-opset17.onnx"),
}
CHECK_SIZE = 24  # the check picture, at least DAT's 16-pixel minimum
MATCH_TOLERANCE = 1e-3  # fp32 ONNX Runtime vs fp32 PyTorch on the CPU, on outputs in 0..1 (measured ~1e-6)

EXPORT_OPTIONS = {
    "dynamo": False,
    "export_params": True,
    "opset_version": 17,
    "do_constant_folding": True,
    "external_data": False,
    "input_names": ["input"],
    "output_names": ["output"],
    "dynamic_axes": {
        "input": {0: "batch", 2: "height", 3: "width"},
        "output": {0: "batch", 2: "height4", 3: "width4"},
    },
}


def install_dat_export_compatibility(model: Any) -> str | None:
    """Keep DAT's window merge batch dimension symbolic during legacy ONNX tracing.

    Spandrel 0.4.2's otherwise equivalent helper calls ``int`` on a shape-derived
    value. Legacy tracing then freezes that value from the example input, which
    produces a graph whose metadata is dynamic but whose irregular-size execution
    is wrong. Replacing only that helper avoids the Python conversion without
    changing model arithmetic, weights, or the exported interface.
    """
    if type(model).__name__ != "DAT":
        return None
    import importlib

    dat_module = importlib.import_module("spandrel.architectures.DAT.__arch.DAT")

    def symbolic_windows2img(img_splits_hw: Any, h_sp: int, w_sp: int, height: Any, width: Any):
        windows_per_image = (height // h_sp) * (width // w_sp)
        batch = img_splits_hw.shape[0] // windows_per_image
        image = img_splits_hw.view(
            batch, height // h_sp, width // w_sp, h_sp, w_sp, -1
        )
        return image.permute(0, 1, 3, 2, 4, 5).contiguous().view(
            batch, height, width, -1
        )

    dat_module.windows2img = symbolic_windows2img

    def symbolic_calculate_mask(self: Any, height: Any, width: Any, dtype: Any = None):
        def labels(length: Any, split: int, shift: int):
            coordinates = dat_module.torch.arange(length)
            return dat_module.torch.where(
                coordinates < length - split,
                0,
                dat_module.torch.where(coordinates < length - shift, 1, 2),
            )

        def window_mask(
            height_split: int, width_split: int, height_shift: int, width_shift: int
        ):
            height_labels = labels(height, height_split, height_shift).view(1, height, 1, 1)
            width_labels = labels(width, width_split, width_shift).view(1, 1, width, 1)
            image_mask = (height_labels * 3 + width_labels).to(dtype=dtype)
            windows = (
                image_mask.view(
                    1,
                    height // height_split,
                    height_split,
                    width // width_split,
                    width_split,
                    1,
                )
                .permute(0, 1, 3, 2, 4, 5)
                .contiguous()
                .view(-1, height_split * width_split)
            )
            attention = windows.unsqueeze(1) - windows.unsqueeze(2)
            return attention.masked_fill(attention != 0, -100.0).masked_fill(
                attention == 0, 0.0
            )

        split0, split1 = self.split_size
        shift0, shift1 = self.shift_size
        return (
            window_mask(split0, split1, shift0, shift1),
            window_mask(split1, split0, shift1, shift0),
        )

    dat_module.Adaptive_Spatial_Attention.calculate_mask = symbolic_calculate_mask

    return (
        "Spandrel DAT window merge batch and shifted-window masks kept symbolic "
        "during legacy tracing"
    )


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def record_path(graph: Path) -> Path:
    return graph.with_name(graph.name + ".json")


def graph_ready(source: Path, graph: Path) -> bool:
    """Whether `graph` was converted from this exact `source` here and passed its check."""
    try:
        record = json.loads(record_path(graph).read_text(encoding="utf-8"))
        return bool(record.get("passed") and graph.is_file() and record.get("sha256") == sha256(graph)
                    and record.get("source_sha256") == sha256(source))
    except (OSError, ValueError):
        return False


def trace_to_onnx(descriptor: Any, target: Path) -> str | None:
    """Trace a loaded Spandrel model (moved to the CPU in fp32) into `target`; returns any export fix applied."""
    import torch

    compatibility = install_dat_export_compatibility(descriptor.model)
    descriptor.to(device="cpu", dtype=torch.float32)
    descriptor.model.eval()
    size = 1 if type(descriptor.model).__name__ == "DAT" else 16
    with torch.inference_mode():
        torch.onnx.export(descriptor.model, (torch.zeros((1, 3, size, size)),), target, **EXPORT_OPTIONS)
    return compatibility


def check_picture() -> Any:
    import numpy as np

    yy, xx = np.mgrid[0:CHECK_SIZE, 0:CHECK_SIZE]
    rgb = np.stack(((xx * 17 + yy * 3) % 256, (xx * 5 + yy * 19) % 256, (xx * 11 + yy * 7) % 256))
    return (rgb[None] / 255.0).astype(np.float32)


def export_graph(source: Path, graph: Path, descriptor: Any | None = None) -> dict:
    """Convert `source` into `graph`, keeping it only when ONNX Runtime and PyTorch agree on the CPU."""
    import numpy as np
    import onnxruntime as ort
    import torch
    from spandrel import ModelLoader

    descriptor = descriptor or ModelLoader().load_from_file(source)
    temporary = graph.with_name(f".{graph.name}.{os.getpid()}.tmp")
    try:
        compatibility = trace_to_onnx(descriptor, temporary)
        picture = check_picture()
        with torch.inference_mode():
            expected = descriptor.model(torch.from_numpy(picture)).numpy()
        session = ort.InferenceSession(str(temporary), providers=["CPUExecutionProvider"])
        actual = session.run(None, {session.get_inputs()[0].name: picture})[0]
        difference = float(np.abs(actual - expected).max()) if actual.shape == expected.shape else float("inf")
        record = {"source": source.name, "source_sha256": sha256(source), "sha256": sha256(temporary),
                  "bytes": temporary.stat().st_size, "max_difference_vs_pytorch": difference,
                  "tolerance": MATCH_TOLERANCE, "passed": difference <= MATCH_TOLERANCE,
                  "export_fix": compatibility, "torch": torch.__version__, "onnxruntime": ort.__version__}
        if not record["passed"]:
            raise RuntimeError(f"{source.name} converted to a graph that differs from the model by {difference}")
        del session
        os.replace(temporary, graph)
        record_path(graph).write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8")
        return record
    finally:
        temporary.unlink(missing_ok=True)


def convert_built_ins(root: Path = ROOT) -> list[dict]:
    """Convert every built-in model whose graph is missing or stale. Raises on the first failure."""
    done = []
    for key, (source, graph) in BUILT_IN_GRAPHS.items():
        source_path, graph_path = root / source, root / graph
        if graph_ready(source_path, graph_path):
            done.append({"model": key, "status": "ready"})
            continue
        print(f"Converting {source_path.name} for DirectML...", flush=True)
        done.append({"model": key, "status": "converted", **export_graph(source_path, graph_path)})
    return done


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Convert the built-in models to DirectML graphs on this PC.")
    parser.add_argument("--built-ins", action="store_true", required=True)
    parser.add_argument("--root", type=Path, default=ROOT)
    args = parser.parse_args(argv)
    try:
        results = convert_built_ins(args.root.resolve())
    except Exception as error:
        print(f"Could not convert the models for DirectML: {error}", file=sys.stderr)
        return 1
    for row in results:
        print(f"{row['model']}: {row['status']}" + (f" (differs from PyTorch by {row['max_difference_vs_pytorch']:.1e})"
                                                     if row["status"] == "converted" else ""))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
