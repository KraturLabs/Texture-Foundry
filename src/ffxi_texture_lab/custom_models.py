from __future__ import annotations

import argparse
import hashlib
import importlib.metadata
import json
import os
import shutil
import sys
import tempfile
import typing
import uuid
from collections import OrderedDict
from dataclasses import asdict, dataclass, replace
from datetime import datetime, timezone
from pathlib import Path
from typing import Any


REGISTRY_SCHEMA_VERSION = 1
VALIDATION_SCHEMA_VERSION = 1
SUPPORTED_EXTENSIONS = {".pth", ".safetensors"}
SUPPORTED_ARCHITECTURES = {
    "ESRGAN": "ESRGAN-family",
    "DAT": "DAT",
    "SPAN": "SPAN",
}
MAX_VALIDATION_EDGE = 256
# Which measured DirectML memory figure (upscale.DIRECTML_BYTES_PER_PIXEL) each family plans with.
# shortcut: SPAN was not measured; it is lighter than ESRGAN, so ESRGAN's figure only keeps more original.
DIRECTML_MEMORY_FAMILY = {"ESRGAN": "ESRGAN", "DAT": "DAT", "SPAN": "ESRGAN"}


class CustomModelError(RuntimeError):
    """Base error for custom-model admission, storage, and execution."""


class RegistryError(CustomModelError):
    pass


class ModelNotFoundError(CustomModelError):
    pass


class ModelCompatibilityError(CustomModelError):
    def __init__(self, result: "ValidationResult") -> None:
        super().__init__(result.message)
        self.result = result


@dataclass(frozen=True)
class ValidationResult:
    compatible: bool
    code: str
    message: str
    source_path: str
    original_filename: str
    file_format: str | None = None
    content_sha256: str | None = None
    size_bytes: int | None = None
    architecture: str | None = None
    family: str | None = None
    scale: int | None = None
    input_channels: int | None = None
    output_channels: int | None = None
    purpose: str | None = None
    minimum_input: int | None = None
    input_multiple: int | None = None
    square_input: bool | None = None
    deterministic: bool | None = None
    validation_input: list[int] | None = None
    validation_output: list[int] | None = None
    validation_output_sha256: str | None = None
    torch_version: str | None = None
    spandrel_version: str | None = None

    def to_dict(self) -> dict[str, Any]:
        return asdict(self)


def _utc_now() -> str:
    return datetime.now(timezone.utc).isoformat()


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def default_user_data_root() -> Path:
    override = os.environ.get("FFXI_TEXTURE_FOUNDRY_USER_DATA_ROOT", "").strip()
    if override:
        return Path(override).expanduser().resolve()
    local_app_data = os.environ.get("LOCALAPPDATA", "").strip()
    if not local_app_data:
        raise RegistryError(
            "LOCALAPPDATA is unavailable; cannot locate Texture Foundry's per-user storage."
        )
    return (Path(local_app_data) / "FFXI Texture Foundry").resolve()


def default_custom_model_root() -> Path:
    return default_user_data_root() / "custom-models"


def _load_descriptor(path: Path) -> Any:
    """Load tensors without permitting arbitrary pickle globals.

    Safetensors uses its non-pickle loader. PTH files use PyTorch's explicit
    weights-only unpickler, with only OrderedDict admitted for older community
    state dictionaries, before Spandrel sees the canonical tensor mapping.
    """

    import torch
    from spandrel import ModelLoader

    if path.suffix.lower() == ".safetensors":
        return ModelLoader(device="cpu").load_from_file(path)

    from spandrel.__helpers.canonicalize import canonicalize_state_dict

    with torch.serialization.safe_globals([typing.OrderedDict, OrderedDict]):
        raw = torch.load(path, map_location="cpu", weights_only=True)
    state_dict = canonicalize_state_dict(raw)
    if not isinstance(state_dict, dict) or not state_dict:
        raise ValueError("The checkpoint does not contain a non-empty tensor state dictionary.")
    invalid_keys = [key for key, value in state_dict.items() if not isinstance(key, str) or not torch.is_tensor(value)]
    if invalid_keys:
        raise ValueError("The checkpoint contains values other than named model tensors.")
    return ModelLoader(device="cpu").load_from_state_dict(state_dict)


def _sample_dimensions(descriptor: Any) -> tuple[int, int]:
    requirements = descriptor.size_requirements
    minimum = max(1, int(getattr(requirements, "minimum", 0) or 0))
    multiple = max(1, int(getattr(requirements, "multiple_of", 1) or 1))
    base = max(16, minimum)
    base = ((base + multiple - 1) // multiple) * multiple
    if base > MAX_VALIDATION_EDGE:
        raise ValueError(
            f"The model requires a {base}-pixel validation edge, above the safe "
            f"{MAX_VALIDATION_EDGE}-pixel admission limit."
        )
    if bool(getattr(requirements, "square", False)):
        return base, base
    width = base + multiple
    if width > MAX_VALIDATION_EDGE:
        width = base
    return base, width


def _validation_tensor(height: int, width: int, channels: int) -> Any:
    import torch

    count = channels * height * width
    values = torch.arange(count, dtype=torch.float32).remainder(251).div_(250.0)
    return values.reshape(1, channels, height, width)


def validate_candidate(path: Path) -> ValidationResult:
    source = path.expanduser().resolve()
    base: dict[str, Any] = {
        "source_path": str(source),
        "original_filename": source.name,
    }
    extension = source.suffix.lower()
    if extension not in SUPPORTED_EXTENSIONS:
        return ValidationResult(
            False,
            "unsupported-extension",
            "Custom Models accepts only .safetensors and .pth files.",
            file_format=extension.removeprefix(".") or None,
            **base,
        )
    if not source.is_file():
        return ValidationResult(
            False,
            "missing-file",
            "The selected model file does not exist or is not a regular file.",
            file_format=extension[1:],
            **base,
        )

    try:
        content_hash = _sha256(source)
        size_bytes = source.stat().st_size
    except OSError as error:
        return ValidationResult(
            False,
            "unreadable-file",
            f"The selected model file could not be read: {error}",
            file_format=extension[1:],
            **base,
        )

    common = {
        **base,
        "file_format": extension[1:],
        "content_sha256": content_hash,
        "size_bytes": size_bytes,
    }
    descriptor = None
    try:
        descriptor = _load_descriptor(source)
        import torch

        architecture = str(descriptor.architecture.id)
        family = SUPPORTED_ARCHITECTURES.get(architecture)
        scale = int(descriptor.scale)
        input_channels = int(descriptor.input_channels)
        output_channels = int(descriptor.output_channels)
        purpose = str(descriptor.purpose)
        requirements = descriptor.size_requirements
        details = {
            **common,
            "architecture": architecture,
            "family": family,
            "scale": scale,
            "input_channels": input_channels,
            "output_channels": output_channels,
            "purpose": purpose,
            "minimum_input": int(getattr(requirements, "minimum", 0) or 0),
            "input_multiple": int(getattr(requirements, "multiple_of", 1) or 1),
            "square_input": bool(getattr(requirements, "square", False)),
            # The installed package's version, which freshness checks compare against: torch.__version__
            # can differ from it (PyPI's CPU build reports "2.13.0+cpu" for package 2.13.0).
            "torch_version": importlib.metadata.version("torch"),
            "spandrel_version": importlib.metadata.version("spandrel"),
        }
        if scale != 4:
            return ValidationResult(
                False,
                "unsupported-scale",
                f"The model reports {scale}x output; Texture Foundry accepts only 4x Custom Models.",
                **details,
            )
        if family is None:
            return ValidationResult(
                False,
                "unsupported-architecture",
                f"Spandrel identified {architecture}, which is outside Texture Foundry's ESRGAN/DAT/SPAN allowlist.",
                **details,
            )
        if input_channels != 3 or output_channels != 3 or purpose != "SR":
            return ValidationResult(
                False,
                "unsupported-image-contract",
                "The model is not a supported RGB-to-RGB image super-resolution model.",
                **details,
            )

        height, width = _sample_dimensions(descriptor)
        sample = _validation_tensor(height, width, input_channels)
        descriptor.to(device="cpu", dtype=torch.float32)
        descriptor.model.eval()
        with torch.inference_mode():
            first = descriptor(sample.clone()).detach().cpu()
            second = descriptor(sample.clone()).detach().cpu()
        expected = (1, output_channels, height * 4, width * 4)
        if tuple(first.shape) != expected or tuple(second.shape) != expected:
            return ValidationResult(
                False,
                "invalid-output-dimensions",
                f"The validation output was {tuple(first.shape)}; expected {expected}.",
                validation_input=list(sample.shape),
                validation_output=list(first.shape),
                **details,
            )
        if not bool(torch.isfinite(first).all()) or not bool(torch.isfinite(second).all()):
            return ValidationResult(
                False,
                "nonfinite-output",
                "The validation inference returned NaN or infinite values.",
                validation_input=list(sample.shape),
                validation_output=list(first.shape),
                **details,
            )
        deterministic = bool(torch.equal(first, second))
        if not deterministic:
            return ValidationResult(
                False,
                "nondeterministic-output",
                "Repeated deterministic validation inputs produced different outputs.",
                deterministic=False,
                validation_input=list(sample.shape),
                validation_output=list(first.shape),
                **details,
            )
        output_hash = hashlib.sha256(first.contiguous().numpy().tobytes()).hexdigest()
        return ValidationResult(
            True,
            "compatible",
            f"Compatible {family} 4x RGB image upscaler.",
            deterministic=True,
            validation_input=list(sample.shape),
            validation_output=list(first.shape),
            validation_output_sha256=output_hash,
            **details,
        )
    except Exception as error:
        return ValidationResult(
            False,
            "load-or-inference-failed",
            f"The model could not be safely identified and validated: {type(error).__name__}: {error}",
            **common,
        )
    finally:
        if descriptor is not None:
            del descriptor


class CustomModelRegistry:
    def __init__(self, root: Path | None = None) -> None:
        self.root = (root or default_custom_model_root()).expanduser().resolve()
        self.models_root = self.root / "models"
        self.registry_path = self.root / "registry.json"
        self.lock_path = self.root / "registry.lock"

    def _lock(self) -> Any:
        from filelock import FileLock

        self.root.mkdir(parents=True, exist_ok=True)
        return FileLock(str(self.lock_path), timeout=30)

    def _empty_document(self) -> dict[str, Any]:
        return {"schema_version": REGISTRY_SCHEMA_VERSION, "models": {}}

    def _read_document(self) -> dict[str, Any]:
        if not self.registry_path.exists():
            return self._empty_document()
        try:
            document = json.loads(self.registry_path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError) as error:
            raise RegistryError(f"The Custom Models registry is unreadable: {error}") from error
        if (
            not isinstance(document, dict)
            or document.get("schema_version") != REGISTRY_SCHEMA_VERSION
            or not isinstance(document.get("models"), dict)
        ):
            raise RegistryError("The Custom Models registry has an unsupported or corrupt schema.")
        return document

    def _write_document(self, document: dict[str, Any]) -> None:
        self.root.mkdir(parents=True, exist_ok=True)
        handle, temporary_name = tempfile.mkstemp(
            prefix="registry-", suffix=".json.tmp", dir=self.root
        )
        temporary = Path(temporary_name)
        try:
            with os.fdopen(handle, "w", encoding="utf-8", newline="\n") as stream:
                json.dump(document, stream, indent=2, sort_keys=True)
                stream.write("\n")
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, self.registry_path)
        finally:
            temporary.unlink(missing_ok=True)

    @staticmethod
    def _model_id(content_hash: str) -> str:
        return f"custom-{content_hash[:24]}"

    def _path_for_record(self, record: dict[str, Any]) -> Path:
        model_id = str(record.get("id") or "")
        extension = str(record.get("file_format") or "")
        expected = (self.models_root / f"{model_id}.{extension}").resolve()
        relative = str(record.get("managed_relative_path") or "").replace("/", os.sep)
        recorded = (self.root / relative).resolve()
        if not model_id.startswith("custom-") or recorded != expected:
            raise RegistryError(f"Custom model {model_id!r} has an unsafe managed path.")
        return expected

    def _health(self, record: dict[str, Any]) -> tuple[str, str | None, Path]:
        from .upscale import model_sha256

        path = self._path_for_record(record)
        if not path.is_file():
            return "missing", "The managed model file is missing.", path
        try:
            actual = model_sha256(path)
        except OSError as error:
            return "unreadable", str(error), path
        if actual != record.get("content_sha256"):
            return "corrupt", "The managed model file hash no longer matches the registry.", path
        return "validated", None, path

    def import_model(self, source: Path, display_name: str | None = None) -> dict[str, Any]:
        validation = validate_candidate(source)
        if not validation.compatible:
            raise ModelCompatibilityError(validation)
        assert validation.content_sha256 and validation.file_format
        model_id = self._model_id(validation.content_sha256)
        with self._lock():
            document = self._read_document()
            existing = document["models"].get(model_id)
            needs_copy = True
            if existing is not None:
                if existing.get("content_sha256") != validation.content_sha256:
                    raise RegistryError(
                        "A Custom Model ID collision was detected; no managed files were changed."
                    )
                health, _error, existing_path = self._health(existing)
                if health == "validated":
                    needs_copy = False
                target = existing_path
            else:
                target = self.models_root / f"{model_id}.{validation.file_format}"
            self.models_root.mkdir(parents=True, exist_ok=True)
            if needs_copy:
                temporary = self.models_root / f".{model_id}.{uuid.uuid4().hex}.tmp"
                try:
                    shutil.copyfile(Path(validation.source_path), temporary)
                    if _sha256(temporary) != validation.content_sha256:
                        raise RegistryError("The copied custom model did not preserve its content hash.")
                    os.replace(temporary, target)
                finally:
                    temporary.unlink(missing_ok=True)
            if active_engine() == "directml":
                try:
                    if (validation.input_multiple or 1) > 1 or validation.square_input:
                        raise CustomModelError("its input size rules are not supported by DirectML yet")
                    ensure_directml_graph(target)
                except Exception as error:
                    _remove_directml_graph(target)
                    if existing is None:
                        target.unlink(missing_ok=True)
                    raise ModelCompatibilityError(replace(
                        validation, compatible=False, code="unsupported-on-this-card",
                        message=f"This model can't run on this graphics card (DirectML): {error}")) from error
            now = _utc_now()
            fallback_name = Path(validation.original_filename).stem
            chosen_name = str(
                (existing.get("display_name") if existing else None)
                or display_name
                or fallback_name
            ).strip() or fallback_name
            record = {
                "id": model_id,
                "display_name": chosen_name,
                "original_filename": (
                    existing.get("original_filename", validation.original_filename)
                    if existing
                    else validation.original_filename
                ),
                "managed_relative_path": f"models/{target.name}",
                "content_sha256": validation.content_sha256,
                "size_bytes": validation.size_bytes,
                "file_format": validation.file_format,
                "architecture": validation.architecture,
                "family": validation.family,
                "scale": validation.scale,
                "input_channels": validation.input_channels,
                "output_channels": validation.output_channels,
                "purpose": validation.purpose,
                "minimum_input": validation.minimum_input,
                "input_multiple": validation.input_multiple,
                "square_input": validation.square_input,
                "torch_version": validation.torch_version,
                "spandrel_version": validation.spandrel_version,
                "validation_schema_version": VALIDATION_SCHEMA_VERSION,
                "validation": validation.to_dict(),
                "status": "validated",
                "imported_at_utc": existing.get("imported_at_utc", now) if existing else now,
                "validated_at_utc": now,
            }
            document["models"][model_id] = record
            self._write_document(document)
            return {**record, "duplicate": existing is not None, "health": "validated", "validation_fresh": True}

    def list_models(self) -> list[dict[str, Any]]:
        with self._lock():
            document = self._read_document()
            rows = []
            for model_id in sorted(document["models"]):
                record = document["models"][model_id]
                health, error, _path = self._health(record)
                rows.append({**record, "health": health, "health_error": error,
                             "validation_fresh": self._validation_fresh(record)})
            return rows

    def inspect(self, model_id: str) -> dict[str, Any]:
        with self._lock():
            document = self._read_document()
            record = document["models"].get(model_id)
            if record is None:
                raise ModelNotFoundError(f"Custom model {model_id!r} is not installed.")
            health, error, path = self._health(record)
            return {
                **record,
                "health": health,
                "health_error": error,
                "managed_path": str(path),
                "validation_fresh": self._validation_fresh(record),
            }

    @staticmethod
    def _validation_fresh(record: dict[str, Any]) -> bool:
        # Freshness is separate from managed-file integrity. Listing does not load weights.
        return (record.get("validation_schema_version") == VALIDATION_SCHEMA_VERSION
                and record.get("torch_version") == importlib.metadata.version("torch")
                and record.get("spandrel_version") == importlib.metadata.version("spandrel"))

    def require_executable(self, model_id: str) -> tuple[dict[str, Any], Path]:
        record = self.inspect(model_id)
        if record["health"] != "validated" or record.get("status") != "validated":
            raise CustomModelError(
                f"Custom model {model_id!r} is not executable: "
                f"{record.get('health_error') or record.get('health')}. Revalidate or import it again."
            )
        if not record["validation_fresh"]:
            raise CustomModelError("The model validation is stale. Revalidate it before use.")
        return record, Path(record["managed_path"])

    def remove(self, model_id: str) -> dict[str, Any]:
        if model_id.startswith("builtin:"):
            raise CustomModelError("Built-in models cannot be removed.")
        with self._lock():
            document = self._read_document()
            record = document["models"].get(model_id)
            if record is None:
                raise ModelNotFoundError(f"Custom model {model_id!r} is not installed.")
            path = self._path_for_record(record)
            path.unlink(missing_ok=True)
            _remove_directml_graph(path)
            del document["models"][model_id]
            self._write_document(document)
            return {"id": model_id, "removed": True, "managed_path": str(path)}

    def revalidate(self, model_id: str) -> dict[str, Any]:
        with self._lock():
            document = self._read_document()
            record = document["models"].get(model_id)
            if record is None:
                raise ModelNotFoundError(f"Custom model {model_id!r} is not installed.")
            _health, _error, path = self._health(record)
            validation = validate_candidate(path)
            if validation.content_sha256 != record.get("content_sha256"):
                validation = ValidationResult(
                    False,
                    "managed-hash-mismatch",
                    "The managed model content no longer matches its installed identity.",
                    **{
                        key: value
                        for key, value in validation.to_dict().items()
                        if key not in {"compatible", "code", "message"}
                    },
                )
            record["validation"] = validation.to_dict()
            record["validation_schema_version"] = VALIDATION_SCHEMA_VERSION
            record["validated_at_utc"] = _utc_now()
            record["status"] = "validated" if validation.compatible else "invalid"
            if validation.compatible:
                for key in (
                    "architecture",
                    "family",
                    "scale",
                    "input_channels",
                    "output_channels",
                    "purpose",
                    "minimum_input",
                    "input_multiple",
                    "square_input",
                    "torch_version",
                    "spandrel_version",
                ):
                    record[key] = getattr(validation, key)
            document["models"][model_id] = record
            self._write_document(document)
            return {**record, "health": "validated" if validation.compatible else "invalid", "validation_fresh": self._validation_fresh(record)}


def custom_model_cache_identity(record: dict[str, Any], engine: str = "cuda") -> str:
    return (
        f"custom-model-v1-{record['id']}-{record['content_sha256']}-"
        f"{record['architecture']}-4x-torch-{record['torch_version']}-"
        f"spandrel-{record['spandrel_version']}-validation-{VALIDATION_SCHEMA_VERSION}"
        + ("-directml" if engine == "directml" else "")
    )


def active_engine() -> str:
    """The engine this installation runs (CUDA or DirectML), honouring a developer override."""
    from .inference_settings import read_settings

    return read_settings(Path(__file__).resolve().parents[2])[0]


def directml_graph_path(path: Path) -> Path:
    return path.with_name(f"{path.stem}-directml-opset17.onnx")


def ensure_directml_graph(path: Path, descriptor: Any | None = None) -> Path:
    """The model's DirectML graph, converted and checked on this PC the first time it is needed."""
    from .onnx_export import export_graph, graph_ready

    graph = directml_graph_path(path)
    if not graph_ready(path, graph):
        export_graph(path, graph, descriptor)
    return graph


def _remove_directml_graph(path: Path) -> None:
    from .onnx_export import record_path

    graph = directml_graph_path(path)
    graph.unlink(missing_ok=True)
    record_path(graph).unlink(missing_ok=True)


def load_installed_descriptor(
    model_id: str, root: Path | None = None
) -> tuple[dict[str, Any], Path, Any]:
    registry = CustomModelRegistry(root)
    record, path = registry.require_executable(model_id)
    descriptor = _load_descriptor(path)
    if _sha256(path) != record.get("content_sha256"):
        del descriptor
        raise CustomModelError(
            "The managed model changed while it was being loaded. Revalidate or import it again."
        )
    current_versions = {
        "torch_version": importlib.metadata.version("torch"),
        "spandrel_version": importlib.metadata.version("spandrel"),
    }
    if any(record.get(key) != value for key, value in current_versions.items()):
        raise CustomModelError(
            "The installed model was validated by a different Texture Foundry runtime version. "
            "Recheck it before use."
        )
    actual = {
        "architecture": str(descriptor.architecture.id),
        "scale": int(descriptor.scale),
        "input_channels": int(descriptor.input_channels),
        "output_channels": int(descriptor.output_channels),
        "purpose": str(descriptor.purpose),
    }
    expected = {key: record.get(key) for key in actual}
    if actual != expected or actual["architecture"] not in SUPPORTED_ARCHITECTURES:
        raise CustomModelError(
            "The installed model no longer matches its validated architecture metadata. Revalidate it before use."
        )
    return record, path, descriptor


def create_custom_model_cleaner(
    model_id: str,
    *,
    root: Path | None = None,
    gpu_workload_mode: str,
    device_id: int | None = None,
    engine: str | None = None,
) -> Any:
    """CUDA runs the model through PyTorch; DirectML runs its graph converted (and checked) on this PC."""
    record, path, descriptor = load_installed_descriptor(model_id, root)
    if (engine or active_engine()) == "directml":
        from .gpu_adapters import directml_adapter
        from .upscale import DIRECTML_BYTES_PER_PIXEL, DirectMlPbrifyCleaner

        if device_id is None:
            adapter = directml_adapter()
            if adapter is None:
                raise CustomModelError("No graphics card that can run DirectML was found.")
            device_id = adapter.index
        family = DIRECTML_MEMORY_FAMILY.get(str(record["architecture"]), "DAT")
        cleaner = DirectMlPbrifyCleaner(
            ensure_directml_graph(path, descriptor),
            device_id=device_id,
            gpu_workload_mode=gpu_workload_mode,
            minimum_input_size=int(record.get("minimum_input") or 0) or None,
            bytes_per_pixel=DIRECTML_BYTES_PER_PIXEL[family],
        )
        cleaner.custom_model_record = record
        return cleaner
    from .upscale import PbrifyCleaner

    if device_id is None:
        device_id = int(os.environ.get("FFXI_TEXTURE_FOUNDRY_CUDA_DEVICE_ID", "0"))
    cleaner = PbrifyCleaner(
        path,
        gpu_workload_mode=gpu_workload_mode,
        device_id=device_id,
        descriptor=descriptor,
    )
    cleaner.custom_model_record = record
    return cleaner


def _json_print(value: Any) -> None:
    print(json.dumps(value, indent=2, sort_keys=True), flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(description="Texture Foundry Custom Models developer service")
    parser.add_argument("--root", type=Path, help="Override the per-user Custom Models root")
    subparsers = parser.add_subparsers(dest="command", required=True)
    validate_parser = subparsers.add_parser("validate")
    validate_parser.add_argument("path", type=Path)
    import_parser = subparsers.add_parser("import")
    import_parser.add_argument("path", type=Path)
    import_parser.add_argument("--name")
    list_parser = subparsers.add_parser("list")
    list_parser.add_argument("--include-built-ins", action="store_true")
    inspect_parser = subparsers.add_parser("inspect")
    inspect_parser.add_argument("model_id")
    remove_parser = subparsers.add_parser("remove")
    remove_parser.add_argument("model_id")
    revalidate_parser = subparsers.add_parser("revalidate")
    revalidate_parser.add_argument("model_id")
    infer_parser = subparsers.add_parser("infer")
    infer_parser.add_argument("model_id")
    infer_parser.add_argument("--input", required=True, type=Path)
    infer_parser.add_argument("--output", required=True, type=Path)
    infer_parser.add_argument("--wrap-padding", type=int, default=16)
    infer_parser.add_argument("--gpu-mode", choices=("full-speed", "reduce-usage"), default="full-speed")
    infer_parser.add_argument("--device-id", type=int, default=0)
    args = parser.parse_args()

    try:
        registry = CustomModelRegistry(args.root)
        if args.command == "validate":
            result = validate_candidate(args.path)
            _json_print(result.to_dict())
            if not result.compatible:
                raise SystemExit(2)
        elif args.command == "import":
            _json_print(registry.import_model(args.path, args.name))
        elif args.command == "list":
            models = registry.list_models()
            if args.include_built_ins:
                from .model_recipes import built_in_models
                models = built_in_models(Path(__file__).resolve().parents[2]) + models
            _json_print({"models": models})
        elif args.command == "inspect":
            _json_print(registry.inspect(args.model_id))
        elif args.command == "remove":
            _json_print(registry.remove(args.model_id))
        elif args.command == "revalidate":
            result = registry.revalidate(args.model_id)
            _json_print(result)
            if result.get("status") != "validated":
                raise SystemExit(2)
        elif args.command == "infer":
            from PIL import Image

            cleaner = create_custom_model_cleaner(
                args.model_id,
                root=args.root,
                gpu_workload_mode=args.gpu_mode,
                device_id=args.device_id,
            )
            with Image.open(args.input) as source:
                output = cleaner.upscale_image(source.convert("RGBA"), wrap_padding=args.wrap_padding)
            args.output.parent.mkdir(parents=True, exist_ok=True)
            output.save(args.output, format="PNG")
            _json_print(
                {
                    "id": args.model_id,
                    "input": str(args.input.resolve()),
                    "output": str(args.output.resolve()),
                    "dimensions": list(output.size),
                }
            )
    except ModelCompatibilityError as error:
        _json_print({"error": error.result.to_dict()})
        raise SystemExit(2) from None
    except (CustomModelError, OSError, ValueError) as error:
        _json_print({"error": {"code": "custom-model-error", "message": str(error)}})
        raise SystemExit(2) from None


if __name__ == "__main__":
    main()
