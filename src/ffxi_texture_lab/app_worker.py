from __future__ import annotations

import argparse
import errno
import hashlib
import json
import os
import shutil
import sys
import threading
import time
import traceback
import uuid
from collections import Counter, deque
from collections.abc import Callable, Generator
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path

from PIL import Image

from .dat_writer import DatFile, round_trip_bytes
from .extract_dat import extract, scan_texture_blocks
from .gpu_workload import FULL_SPEED_GPU_MODE, GPU_WORKLOAD_MODES, gpu_workload_policy
from .inference_settings import read_settings
from .policy_routing import (
    DEFAULT_SELECTION_POLICY,
    FAITHFUL_PROFILE_ID,
    PolicySet,
    TexturePolicyRoute,
    effective_policy_sha256,
    load_policy_set,
    require_selection_policy,
    route_texture,
    summarize_policy_routes,
)
from .treatment_routing import (
    BLEND50_TREATMENT,
    PBRIFY_V4_TREATMENT,
    ROUTED_RESTORATION_RECIPE,
    route_texture_treatment,
)

# Kept as a plain constant so the standard runtime never imports the Advanced-only recipe module.
DEFAULT_RECIPE_IDENTITY = "environment=builtin:pbrify-v4;everything-else=builtin:hdcube3+builtin:texturedat2"


HDCUBE3_DIRECTML_MODEL_NAME = "4xHDcube3_500k-directml-opset17.onnx"
TEXTUREDAT2_DIRECTML_MODEL_NAME = "4xTextureDAT2_otf-directml-opset17.onnx"


def _directml_blend_model_paths(project_root: Path) -> tuple[Path, Path]:
    model_root = project_root / "models" / "character-upscaler-detour"
    return (
        Path(
            os.environ.get(
                "FFXI_TEXTURE_FOUNDRY_HDCUBE3_DIRECTML_MODEL",
                model_root / HDCUBE3_DIRECTML_MODEL_NAME,
            )
        ),
        Path(
            os.environ.get(
                "FFXI_TEXTURE_FOUNDRY_TEXTUREDAT2_DIRECTML_MODEL",
                model_root / TEXTUREDAT2_DIRECTML_MODEL_NAME,
            )
        ),
    )


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _source_stamp(path: Path) -> tuple[int, int]:
    info = path.stat()
    return info.st_size, info.st_mtime_ns


def _read_authoritative_source(path: Path) -> tuple[bytes, str, int, int]:
    before_size, before_mtime = _source_stamp(path)
    data = path.read_bytes()
    source_hash = hashlib.sha256(data).hexdigest()
    after_size, after_mtime = _source_stamp(path)
    if len(data) != before_size or (before_size, before_mtime) != (after_size, after_mtime):
        raise RuntimeError("The source DAT changed while analysis was running; results were discarded.")
    return data, source_hash, before_size, before_mtime


def _verify_source_snapshot(
    path: Path,
    expected_hash: str,
    expected_size: int,
    expected_mtime: int,
    message: str,
) -> tuple[int, int]:
    try:
        current_size, current_mtime = _source_stamp(path)
    except OSError as error:
        raise RuntimeError(message) from error
    if (current_size, current_mtime) == (expected_size, expected_mtime):
        return expected_size, expected_mtime
    try:
        actual_hash = _sha256(path)
        verified_size, verified_mtime = _source_stamp(path)
    except OSError as error:
        raise RuntimeError(message) from error
    if (current_size, current_mtime) != (verified_size, verified_mtime) or actual_hash != expected_hash:
        raise RuntimeError(message)
    return verified_size, verified_mtime


_EVENT_LOCK = threading.Lock()
_EVENT_THREAD = threading.local()

# Developer switch: "0" finishes every DAT inline instead of overlapping it with the next
# DAT's GPU passes, for A/B comparisons.
OVERLAP_FINISHING_ENV = "FFXI_TEXTURE_FOUNDRY_OVERLAP_FINISHING"

# How many DATs may wait for their finishing while the GPU moves on. A waiting DAT holds only
# metadata (its images are already on disk); allowing a few keeps the GPU busy when one large
# DAT finishes more slowly than the next small DATs' GPU passes.
MAX_PENDING_FINISHES = 4


def _event(message: str, *, kind: str = "progress", **details: object) -> None:
    # A DAT finishing in the background stays quiet: its per-texture lines would interleave
    # with the next DAT's, and the batch events from the main thread carry its outcome.
    if getattr(_EVENT_THREAD, "quiet", False):
        return
    line = json.dumps({"type": kind, "message": message, **details}) + "\n"
    with _EVENT_LOCK:  # one write per line, so lines from two threads never interleave
        sys.stdout.write(line)
        sys.stdout.flush()


def _is_gpu_out_of_memory(error: BaseException) -> bool:
    # torch.OutOfMemoryError / torch.cuda.OutOfMemoryError, recognised without importing torch; DirectML
    # (ONNX Runtime) reports Windows' E_OUTOFMEMORY, 8007000E, and its session stays usable afterwards.
    return (any(kind.__name__ == "OutOfMemoryError" for kind in type(error).__mro__)
            or (type(error).__name__ == "RuntimeException" and "8007000E" in str(error)))


# A driver that reset fails every later DAT in moments; a new process gets the card back.
MAX_GPU_FAILURES_IN_A_ROW = 3


def _is_gpu_failure(error: BaseException) -> bool:
    """The graphics card or its runtime failed: not out of memory, and not a fault in this DAT's own files."""
    return not _is_gpu_out_of_memory(error) and any(
        frame.f_code is _run_cleaner.__code__ or Path(frame.f_code.co_filename).name == "upscale.py"
        for frame, _line in traceback.walk_tb(error.__traceback__))


def _raise_if_disk_full(error: BaseException) -> None:
    """A full disk fails every DAT, so it stops the batch instead of marking the whole queue failed."""
    cause: BaseException | None = error
    while cause is not None:
        if isinstance(cause, OSError) and (
                cause.errno == errno.ENOSPC or getattr(cause, "winerror", None) in (39, 112)):
            raise RuntimeError(f"No space left on device: {error}") from error
        cause = cause.__cause__ or cause.__context__


def _run_cleaner(cleaner: object, sources: list[Image.Image], wrap_padding: int) -> list[Image.Image]:
    if hasattr(cleaner, "upscale_images"):
        return list(cleaner.upscale_images(sources, wrap_padding=wrap_padding))  # type: ignore[union-attr]
    return [
        cleaner.upscale_image(item, wrap_padding=wrap_padding)  # type: ignore[union-attr]
        for item in sources
    ]


def _release_cleaner_memory(cleaner: object) -> None:
    release = getattr(cleaner, "release_transient_memory", None)
    if callable(release):
        release()


def _clean_keeping_oversized_original(
    cleaner: object, sources: list[Image.Image], wrap_padding: int
) -> list[Image.Image | None]:
    """Clean a group; None marks a texture that alone exhausts GPU memory.

    One such texture used to fail its whole DAT on every retry. The group is rerun one texture
    at a time so every other texture is still cleaned, and the oversized one gets one retry
    with cached memory released before it is given up and kept original.
    """
    try:
        return list(_run_cleaner(cleaner, sources, wrap_padding))
    except Exception as error:
        if not _is_gpu_out_of_memory(error):
            raise
    _release_cleaner_memory(cleaner)
    attempts = 1 if len(sources) == 1 else 2
    outputs: list[Image.Image | None] = []
    for source in sources:
        cleaned = None
        for _attempt in range(attempts):
            try:
                cleaned = _run_cleaner(cleaner, [source], wrap_padding)[0]
                break
            except Exception as error:
                if not _is_gpu_out_of_memory(error):
                    raise
                _release_cleaner_memory(cleaner)
        outputs.append(cleaned)
    return outputs


def _format_gib(value: object) -> str:
    return f"{int(value) / 1024**3:.1f} GB" if isinstance(value, int) else "unknown"


def _atomic_temporary_path(path: Path) -> Path:
    return path.with_name(f".{uuid.uuid4().hex}.tmp")


def _write_report(path: Path, report: dict[str, object]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = _atomic_temporary_path(path)
    try:
        temporary.write_text(
            json.dumps(report, separators=(",", ":")) + "\n",
            encoding="utf-8",
        )
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def _save_png_atomic(image: Image.Image, path: Path) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = _atomic_temporary_path(path)
    try:
        image.save(temporary, format="PNG", compress_level=1)
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def _copy_atomic(source: Path, destination: Path) -> None:
    destination.parent.mkdir(parents=True, exist_ok=True)
    temporary = _atomic_temporary_path(destination)
    try:
        shutil.copy2(source, temporary)
        temporary.replace(destination)
    finally:
        temporary.unlink(missing_ok=True)


def _materialize_cached_file(source: Path, destination: Path) -> None:
    """Use one on-disk payload when cache and workspace share a volume, with a copy fallback."""
    destination.parent.mkdir(parents=True, exist_ok=True)
    temporary = _atomic_temporary_path(destination)
    try:
        try:
            os.link(source, temporary)
        except OSError:
            shutil.copy2(source, temporary)
        temporary.replace(destination)
    finally:
        temporary.unlink(missing_ok=True)


def _contained_workspace_path(workspace: Path, path: Path) -> str:
    resolved = path.resolve()
    root = workspace.resolve()
    if not resolved.is_relative_to(root):
        raise RuntimeError(f"Path escapes the job workspace: {resolved}")
    return str(resolved)


def _valid_png(path: Path, size: tuple[int, int], *, verify_bytes: bool = True) -> bool:
    """Check a cached PNG is present and the expected size.

    ``verify_bytes`` runs PIL's CRC check, which reads the whole file. Callers that go on to
    compare a recorded sha256 of the same file should pass ``False``: the hash comparison is a
    strictly stronger integrity check, so running both means reading the file twice to learn
    less than the second read already tells us.
    """
    if not path.is_file():
        return False
    try:
        with Image.open(path) as image:
            if image.size != size:
                return False
            if verify_bytes:
                image.verify()
        return True
    except (OSError, SyntaxError):
        return False


def _should_checkpoint_process_report(
    position: int,
    total: int,
    elapsed_seconds: float,
    *,
    texture_interval: int = 10,
    time_interval_seconds: float = 30.0,
) -> bool:
    """Keep resumability durable without rewriting a growing report after every texture."""
    return (
        position % texture_interval == 0
        or elapsed_seconds >= time_interval_seconds
        or position == total
    )


def _normalized_sha256(value: object) -> str | None:
    if not isinstance(value, str):
        return None
    text = value.strip().lower()
    if len(text) != 64 or any(character not in "0123456789abcdef" for character in text):
        return None
    return text


def _reuse_prepared_3x(
    prior_row: dict[str, object] | None,
    *,
    source_png_hash: str,
    cleaned_hash: str,
    prepared_3x_png: Path,
    expected_3x: tuple[int, int],
) -> bool:
    if prior_row is None:
        return False
    recorded = _normalized_sha256(prior_row.get("prepared_3x_sha256"))
    return bool(
        prior_row.get("source_png_sha256") == source_png_hash
        and prior_row.get("cleaned_4x_sha256") == cleaned_hash
        and recorded is not None
        and _valid_png(prepared_3x_png, expected_3x, verify_bytes=False)
        and recorded == _sha256(prepared_3x_png)
    )


def _enhance_recipes(value: object) -> "EnhanceRecipes":
    """Accept the CLI JSON, a parsed EnhanceRecipes, or None (the Default configuration)."""
    from .model_recipes import EnhanceRecipes

    if value is None:
        return EnhanceRecipes()
    if isinstance(value, EnhanceRecipes):
        return value
    return EnhanceRecipes.from_json(str(value))


def _resolve_recipe_treatments(
    recipes: "EnhanceRecipes",
    resolved_backend: object,
    *,
    project_root: Path,
    source_paths: dict[str, Path],
    directml_paths: dict[str, Path],
    custom_model_root: Path | None,
    gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
) -> tuple["ResolvedTreatment", "ResolvedTreatment"]:
    """Map the persistent recipes onto the two existing treatment groups.

    The Default recipes never reach here: the established PBRify and HDCube3 + TextureDAT2
    cleaners, identities and reports stay byte-for-byte as before. Any other assignment
    resolves both recipes up front so a missing or unhealthy model blocks before GPU work.
    """
    from .model_recipes import CUSTOM_MODEL_ENGINE_MESSAGE, resolve_enhance_treatment

    if recipes.uses_custom_models and getattr(resolved_backend, "name", None) not in ("cuda", "directml"):
        raise RuntimeError(CUSTOM_MODEL_ENGINE_MESSAGE)
    environment, everything_else = (
        resolve_enhance_treatment(
            recipe,
            resolved_backend,
            project_root=project_root,
            source_paths=source_paths,
            directml_paths=directml_paths,
            gpu_workload_mode=gpu_workload_mode,
            custom_model_root=custom_model_root,
        )
        for recipe in (recipes.environment, recipes.everything_else)
    )
    return environment, everything_else


def _cleaner_cache_key(
    source_sha256: str,
    model_sha256: str,
    wrap_padding: int,
    *,
    backend_identity: str = "cuda-legacy-v1",
    policy_id: str = FAITHFUL_PROFILE_ID,
    policy_version: int = 1,
    treatment: str = PBRIFY_V4_TREATMENT,
) -> str:
    identity = (
        f"routed-cleaner-v1\ntreatment={treatment}\nsource={source_sha256}\nmodel={model_sha256}"
        f"\nbackend={backend_identity}\nwrap-padding={wrap_padding}"
        f"\npolicy={policy_id}\npolicy-version={policy_version}\n"
    )
    return hashlib.sha256(identity.encode("utf-8")).hexdigest()


REFINED_FOUR_X_RECIPE = ROUTED_RESTORATION_RECIPE

# How many textures are held in host memory at once while cleaning. The GPU batch inside the
# cleaner is chosen separately from available VRAM; this bound is about RAM, not VRAM.
CLEANER_GROUP_IMAGES = 16


@dataclass(frozen=True)
class _CleanerPlan:
    """What the pre-pass decided about one texture before any GPU work started."""

    decision: str
    source_png_sha256: str
    cache_png: Path
    workspace_png: Path
    expected_4x: tuple[int, int]
    policy_id: str
    policy_version: int
    treatment: str
    treatment_reason: str
    model_identity: str


@dataclass(frozen=True)
class _RefinePlan:
    """What the refine pre-pass decided about one texture."""

    decision: str
    cleaned_4x_sha256: str
    refined_png: Path
    refined_cache_png: Path
    resumed_hash: str | None

    def expected_4x_size(self, clean: "_CleanerPlan") -> tuple[int, int]:
        return clean.expected_4x


def _refined_4x_cache_key(
    source_sha256: str,
    cleaned_4x_sha256: str,
    model_sha256: str,
    wrap_padding: int,
    *,
    backend_identity: str = "cuda-legacy-v1",
    treatment: str = PBRIFY_V4_TREATMENT,
) -> str:
    identity = (
        f"{REFINED_FOUR_X_RECIPE}\ntreatment={treatment}\nsource={source_sha256}"
        f"\ncleaned-4x={cleaned_4x_sha256}\nmodel={model_sha256}"
        f"\nbackend={backend_identity}\nwrap-padding={wrap_padding}\n"
    )
    return hashlib.sha256(identity.encode("utf-8")).hexdigest()


def _texture_row(texture: object, route: TexturePolicyRoute) -> dict[str, object]:
    row = asdict(texture)  # type: ignore[arg-type]
    row["flag"] = f"0x{row['flag']:02X}"
    row["category"] = route.category
    row["reason"] = route.eligibility_reason
    row.update(route.to_dict())
    return row


def analyze_job(job_path: Path) -> dict[str, object]:
    job_path = job_path.resolve()
    job = json.loads(job_path.read_text(encoding="utf-8"))
    source = Path(job["sourceDatPath"]).resolve()
    workspace = Path(job["workspacePath"]).resolve()
    report_path = workspace / "artifacts" / "analysis-report.json"
    expected_hash = str(job["sourceSha256"]).lower()
    selection_policy = require_selection_policy(job.get("enhancementPolicy"))

    _event("Reading and verifying the original DAT…")
    try:
        data, actual_hash, source_size, source_mtime_ns = _read_authoritative_source(source)
    except RuntimeError:
        raise
    if actual_hash != expected_hash:
        report = {
            "schema_version": 1,
            "analyzed_at_utc": datetime.now(timezone.utc).isoformat(),
            "source_dat": str(source),
            "source_sha256_expected": expected_hash,
            "source_sha256_actual": actual_hash,
            "source_hash_matches": False,
            "analysis_succeeded": False,
            "process_allowed": False,
            "counts": {
                "recognized_textures": 0,
                "eligible": 0,
                "protected": 0,
                "ignored_original": 0,
                "unsupported_processing": 0,
                "opaque_files": 0,
                "standalone_png_files": 0,
                "failures": 1,
            },
            "failures": ["The source DAT changed after this job was created."],
        }
        _write_report(report_path, report)
        raise RuntimeError("The source DAT changed after this job was created; analysis refused.")

    document = DatFile.from_bytes(data)
    base: dict[str, object] = {
        "schema_version": 1,
        "analyzed_at_utc": datetime.now(timezone.utc).isoformat(),
        "source_dat": str(source),
        "source_relative_path": job["sourceRelativePath"],
        "source_bytes": len(data),
        "source_size": source_size,
        "source_mtime_ns": source_mtime_ns,
        "source_sha256_expected": expected_hash,
        "source_sha256_actual": actual_hash,
        "source_hash_matches": True,
        "layout": document.layout,
        "layout_reason": document.sniff_failure,
    }

    if document.layout == "opaque":
        _event("Classified the DAT as opaque; it will remain copy-only.")
        report = {
            **base,
            "analysis_succeeded": True,
            "process_allowed": False,
            "status_summary": "Opaque layout: safely copyable, not processable.",
            "counts": {
                "recognized_textures": 0,
                "eligible": 0,
                "protected": 0,
                "ignored_original": 0,
                "unsupported_processing": 0,
                "opaque_files": 1,
                "standalone_png_files": 0,
                "failures": 0,
            },
            "categories": {"eligible": [], "protected": [], "ignored_original": [], "unsupported_processing": []},
            "failures": [],
        }
        _write_report(report_path, report)
        return report

    if document.layout == "standalone-png":
        _event("Classified the DAT as a supported standalone PNG.")
        report = {
            **base,
            "analysis_succeeded": True,
            "process_allowed": False,
            "status_summary": "Standalone PNG: recognized, protected by current policy.",
            "counts": {
                "recognized_textures": 1,
                "eligible": 0,
                "protected": 1,
                "ignored_original": 0,
                "unsupported_processing": 0,
                "opaque_files": 0,
                "standalone_png_files": 1,
                "failures": 0,
            },
            "categories": {"eligible": [], "protected": [], "ignored_original": [], "unsupported_processing": []},
            "failures": [],
        }
        _write_report(report_path, report)
        return report

    _event("Cross-checking block offsets with the independent texture scanner…")
    scanned = scan_texture_blocks(data)
    round_trip_result = round_trip_bytes(
        data, str(source), document=document, extractor_textures=scanned,
    )
    if round_trip_result.passed is not True or round_trip_result.gate_0b_passed is not True:
        report = {
            **base,
            "analysis_succeeded": False,
            "process_allowed": False,
            "gate_zero_b": asdict(round_trip_result),
            "counts": {
                "recognized_textures": round_trip_result.extractor_texture_count or 0,
                "eligible": 0,
                "protected": 0,
                "ignored_original": 0,
                "unsupported_processing": 0,
                "opaque_files": 0,
                "standalone_png_files": 0,
                "failures": 1,
            },
            "failures": ["Independent writer/extractor offset agreement failed."],
        }
        _write_report(report_path, report)
        raise RuntimeError("Gate 0b failed; the DAT will not be processed.")

    _event(
        f"Classifying {len(scanned)} recognized textures; preview decoding is deferred until needed…"
    )

    policy_set = load_policy_set()
    categories: dict[str, list[dict[str, object]]] = {
        "eligible": [],
        "protected": [],
        "ignored_original": [],
        "unsupported_processing": [],
    }
    routes = []
    for texture in scanned:
        route = route_texture(
            texture,
            policy_set,
            source_data=data,
            selection_policy=selection_policy,
        )
        routes.append(route)
        categories[route.category.replace("-", "_")].append(_texture_row(texture, route))

    eligible_count = len(categories["eligible"])
    eligible_noun = "texture" if eligible_count == 1 else "textures"
    report = {
        **base,
        "source_sha256_after_analysis": actual_hash,
        "analysis_succeeded": True,
        "process_allowed": eligible_count > 0,
        "status_summary": (
            f"{eligible_count} {eligible_noun} {'is' if eligible_count == 1 else 'are'} ready for broad empirical enhancement."
            if eligible_count
            else "No textures have an implemented dimension-changing enhancement codec."
        ),
        "block_count": len(document.blocks),
        "gate_zero_b": asdict(round_trip_result),
        "counts": {
            "recognized_textures": len(scanned),
            "eligible": eligible_count,
            "protected": len(categories["protected"]),
            "ignored_original": len(categories["ignored_original"]),
            "unsupported_processing": len(categories["unsupported_processing"]),
            "opaque_files": 0,
            "standalone_png_files": 0,
            "failures": 0,
        },
        "format_counts": dict(sorted(Counter(row.texture_format for row in scanned).items())),
        "policy_routing": summarize_policy_routes(routes, policy_set, selection_policy),
        "categories": categories,
        "extraction_status": "deferred-until-enhance-or-preview",
        "failures": [],
    }
    _write_report(report_path, report)
    _event(report["status_summary"], kind="complete")
    return report


def analyze_jobs(job_paths: list[Path]) -> list[dict[str, object]]:
    """Analyze independent DAT jobs in one persistent worker process."""
    results: list[dict[str, object]] = []
    for position, job_path in enumerate(job_paths, start=1):
        source_label = job_path.name
        report_path: Path | None = None
        workflow_checkpoint = False
        try:
            job = json.loads(job_path.read_text(encoding="utf-8"))
            workflow_checkpoint = isinstance(job.get("stages"), list)
            source_label = str(job.get("sourceRelativePath", job_path.name))
            report_path = (
                Path(job["workspacePath"]) / "artifacts" / "analysis-report.json"
            ).resolve()
            _event(
                f"Scanning DAT {position}/{len(job_paths)}: {source_label}",
                kind="batch-progress",
                phase="dat-start",
                current=position - 1,
                total=len(job_paths),
                source_path=source_label,
            )
            if workflow_checkpoint:
                _checkpoint_analysis(job_path, status="Running")
            report = analyze_job(job_path)
            if workflow_checkpoint:
                _checkpoint_analysis(job_path, status="Completed", report=report)
            results.append(
                {
                    "job_path": str(job_path.resolve()),
                    "status": "completed",
                    "report_path": str(report_path),
                    "status_summary": str(report["status_summary"]),
                    "process_allowed": bool(report["process_allowed"]),
                    "error": None,
                }
            )
            _event(
                f"Scanned DAT {position}/{len(job_paths)}: {source_label}",
                kind="batch-progress",
                phase="dat-complete",
                current=position,
                total=len(job_paths),
                source_path=source_label,
            )
        except Exception as error:  # Keep unrelated DATs independently resumable.
            _raise_if_disk_full(error)
            if workflow_checkpoint:
                _checkpoint_analysis(job_path, status="Failed", error=str(error))
            results.append(
                {
                    "job_path": str(job_path.resolve()),
                    "status": "failed",
                    "report_path": str(report_path) if report_path is not None else None,
                    "status_summary": None,
                    "process_allowed": False,
                    "error": str(error),
                }
            )
            _event(
                f"Scan failed for {source_label}: {error}",
                kind="batch-progress",
                phase="dat-failed",
                current=position,
                total=len(job_paths),
                source_path=source_label,
            )
    return results


def _job_paths(job_paths: list[Path] | None, job_list: Path | None) -> list[Path]:
    paths = list(job_paths or [])
    if job_list is not None:
        payload = json.loads(job_list.read_text(encoding="utf-8"))
        if not isinstance(payload, list) or not all(isinstance(value, str) for value in payload):
            raise ValueError("The batch job list must be a JSON array of paths.")
        paths.extend(Path(value) for value in payload)
    if not paths:
        raise ValueError("At least one batch job is required.")
    return paths


def _stage(job: dict[str, object], name: str) -> dict[str, object]:
    stages = job.get("stages")
    if not isinstance(stages, list):
        raise ValueError("The job manifest has no workflow stages.")
    for value in stages:
        if isinstance(value, dict) and value.get("name") == name:
            return value
    raise ValueError(f"The job manifest has no {name} stage.")


def _reset_stage(job: dict[str, object], name: str) -> None:
    stage = _stage(job, name)
    stage.update(status="NotStarted", summary="", completedAtUtc=None)


def _checkpoint_analysis(
    job_path: Path,
    *,
    status: str,
    report: dict[str, object] | None = None,
    error: str | None = None,
) -> None:
    job = json.loads(job_path.read_text(encoding="utf-8"))
    now = datetime.now(timezone.utc).isoformat()
    analyze = _stage(job, "Analyze")
    if status == "Running":
        analyze.update(
            status="Running",
            summary="Checking DAT structure and enhancement routing.",
            completedAtUtc=None,
        )
        for name in ("Process", "Review", "Build"):
            _reset_stage(job, name)
        job.update(
            currentStage="Analyze",
            processReportPath=None,
            reviewGalleryPath=None,
            reviewDecisionsPath=None,
            buildReportPath=None,
            builtPackRoot=None,
            builtVariant=None,
            lastError=None,
        )
    elif status == "Completed" and report is not None:
        allowed = bool(report["process_allowed"])
        analyze.update(
            status="Completed",
            summary=str(report["status_summary"]),
            completedAtUtc=now,
        )
        process = _stage(job, "Process")
        process.update(
            status="Ready" if allowed else "Blocked",
            summary=(
                "Analysis passed; processing can begin."
                if allowed
                else "No textures are eligible for the current proven processing path."
            ),
            completedAtUtc=None,
        )
        workspace = Path(str(job["workspacePath"]))
        job.update(
            currentStage="Process" if allowed else "Analyze",
            analysisReportPath=str((workspace / "artifacts" / "analysis-report.json").resolve()),
            lastError=None,
        )
    else:
        message = error or "Scan failed."
        analyze.update(status="Failed", summary=message, completedAtUtc=None)
        _stage(job, "Process").update(status="Blocked", summary=message, completedAtUtc=None)
        job.update(currentStage="Analyze", lastError=message)
    job["updatedAtUtc"] = now
    _write_report(job_path, job)


def _checkpoint_process(
    job_path: Path,
    *,
    status: str,
    report: dict[str, object] | None = None,
    error: str | None = None,
) -> None:
    job = json.loads(job_path.read_text(encoding="utf-8"))
    now = datetime.now(timezone.utc).isoformat()
    process = _stage(job, "Process")
    review = _stage(job, "Review")
    preserve_review = review.get("status") == "Completed"
    if status == "Running":
        process.update(
            status="Running",
            summary="Cleaning eligible textures and preparing review variants.",
            completedAtUtc=None,
        )
        if not preserve_review:
            for name in ("Review", "Build"):
                _reset_stage(job, name)
            job.update(
                reviewDecisionsPath=None,
                buildReportPath=None,
                builtPackRoot=None,
                builtVariant=None,
            )
        job.update(currentStage="Process", lastError=None)
    elif status == "Completed" and report is not None:
        process.update(
            status="Completed",
            summary=str(report["status_summary"]),
            completedAtUtc=now,
        )
        if not preserve_review:
            review.update(
                status="Ready",
                summary="Processed textures are ready for visual review.",
                completedAtUtc=None,
            )
        next_stage = (
            "Build"
            if preserve_review and _stage(job, "Build").get("status") == "Completed"
            else "Review"
        )
        job.update(
            currentStage=next_stage,
            processReportPath=str(
                (Path(str(job["workspacePath"])) / "artifacts" / "process" / "process-report.json").resolve()
            ),
            reviewGalleryPath=str(report["gallery"]),
            lastError=None,
        )
    else:
        message = error or "Enhancement failed."
        if preserve_review:
            process.update(
                status="Completed",
                summary="Finished work remains reusable. Current review update failed.",
                completedAtUtc=now,
            )
            job.update(
                currentStage=(
                    "Build" if _stage(job, "Build").get("status") == "Completed" else "Review"
                ),
                lastError=message,
            )
        else:
            process.update(status="Failed", summary=message, completedAtUtc=None)
            review.update(status="Blocked", summary=message, completedAtUtc=None)
            job.update(currentStage="Process", lastError=message)
    job["updatedAtUtc"] = now
    _write_report(job_path, job)


def _checkpoint_build(
    job_path: Path,
    *,
    status: str,
    report: dict[str, object] | None = None,
    error: str | None = None,
) -> None:
    job = json.loads(job_path.read_text(encoding="utf-8"))
    now = datetime.now(timezone.utc).isoformat()
    build = _stage(job, "Build")
    if status == "Running":
        build.update(
            status="Running",
            summary="Encoding approved textures and running validation.",
            completedAtUtc=None,
        )
        job.update(
            currentStage="Build",
            buildReportPath=None,
            builtPackRoot=None,
            builtVariant=None,
            lastError=None,
        )
    elif status == "Completed" and report is not None:
        build.update(
            status="Completed",
            summary=str(report["status_summary"]),
            completedAtUtc=now,
        )
        workspace = Path(str(job["workspacePath"]))
        job.update(
            currentStage="Build",
            buildReportPath=str(
                (workspace / "artifacts" / "build" / "build-report.json").resolve()
            ),
            builtPackRoot=str(report["pack_root"]),
            builtVariant=str(report["variant"]),
            lastError=None,
        )
    else:
        message = error or "Build failed."
        build.update(status="Failed", summary=message, completedAtUtc=None)
        job.update(
            currentStage="Build",
            buildReportPath=None,
            builtPackRoot=None,
            builtVariant=None,
            lastError=message,
        )
    job["updatedAtUtc"] = now
    _write_report(job_path, job)


def _ensure_extracted_textures(
    source: Path,
    extracted_root: Path,
    eligible: list[dict[str, object]],
    source_hash: str,
    source_size: int,
    source_mtime_ns: int,
) -> dict[str, object]:
    """Materialize only source PNGs needed by enhancement or sampled review.

    Older completed scans already contain a full extraction manifest; those assets are
    reused. New structural scans decode lazily, avoiding all protected textures and the
    per-DAT contact sheet.
    """

    required = {int(row["block_index"]): row for row in eligible}
    if len(required) != len(eligible):
        raise RuntimeError("The analysis report contains duplicate eligible texture blocks.")
    manifest_path = extracted_root / "manifest.json"
    if manifest_path.is_file():
        try:
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
            recorded_hash = _normalized_sha256(manifest.get("source_sha256"))
            same_source = (
                (recorded_hash is None or recorded_hash == source_hash)
                and Path(str(manifest.get("source_dat", ""))).resolve() == source.resolve()
                and int(manifest.get("source_size", -1)) == source_size
                and int(manifest.get("source_mtime_ns", -1)) == source_mtime_ns
            )
            rows = {
                int(row["block_index"]): row
                for row in manifest.get("textures", [])
                if isinstance(row, dict) and "block_index" in row
            }
            complete = same_source
            for block_index, expected in required.items():
                actual = rows.get(block_index)
                if actual is None:
                    complete = False
                    break
                for key in ("texture_name", "texture_format", "width", "height"):
                    if str(actual.get(key)) != str(expected.get(key)):
                        complete = False
                        break
                output_file = actual.get("output_file")
                if not isinstance(output_file, str) or not (extracted_root / output_file).is_file():
                    complete = False
                if not complete:
                    break
            if complete:
                return manifest
        except (OSError, ValueError, TypeError, json.JSONDecodeError):
            pass

    _event(f"Decoding {len(required)} enhancement textures from this DAT…")
    extracted = extract(
        source,
        extracted_root,
        block_indices=required,
        write_contact_sheet=False,
        source_sha256=source_hash,
        source_mtime_ns=source_mtime_ns,
    )
    if {row.block_index for row in extracted} != set(required):
        raise RuntimeError("Eligible analysis rows do not match lazy decoded extraction.")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    if (_normalized_sha256(manifest.get("source_sha256")) != source_hash or
            int(manifest.get("source_size", -1)) != source_size or
            int(manifest.get("source_mtime_ns", -1)) != source_mtime_ns):
        raise RuntimeError("The source DAT changed during lazy texture extraction.")
    return manifest


def _process_job_phases(
    job_path: Path,
    *,
    model_path: Path,
    hdcube3_model_path: Path | None = None,
    texturedat2_model_path: Path | None = None,
    wrap_padding: int = 16,
    pop_amount: float = 0.60,
    cleaner_factory: object | None = None,
    blend_cleaner_factory: object | None = None,
    cache_root: Path | None = None,
    model_sha256: str | None = None,
    hdcube3_model_sha256: str | None = None,
    texturedat2_model_sha256: str | None = None,
    policy_set: PolicySet | None = None,
    selected_variant: str | None = None,
    gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
    gpu_backend: str = "auto",
    directml_model_path: Path | None = None,
    hdcube3_directml_model_path: Path | None = None,
    texturedat2_directml_model_path: Path | None = None,
    directml_device_id: int | None = None,
    enhancement_backend_identity: str | None = None,
    resolved_backend_name: str | None = None,
    resolved_gpu_adapter: str | None = None,
    resolved_execution_model_path: Path | None = None,
    direct_build: bool = False,
    custom_model_id: str | None = None,
    custom_model_root: Path | None = None,
    custom_model_display_name: str | None = None,
    custom_model_execution_id: str | None = None,
    enhance_recipes: object | None = None,
    blend_model_identity: str | None = None,
    treatment_labels: dict[str, str] | None = None,
) -> Generator[None, None, dict[str, object]]:
    """Process one DAT in two steps; ``process_job`` drives it.

    The generator pauses once, after the last GPU pass. Everything after the pause is
    CPU-only finishing, so the batch driver can resume it on another thread while the GPU
    starts the next DAT. The returned value is the completed report.
    """
    if wrap_padding < 0:
        raise ValueError("Wrap padding cannot be negative")
    if not 0.0 <= pop_amount <= 1.0:
        raise ValueError("Color-pop amount must be between 0 and 1")
    if direct_build and selected_variant is None:
        raise ValueError("Direct build requires one selected appearance")
    gpu_workload_policy(gpu_workload_mode)
    if selected_variant is not None:
        from .approved_pack import VARIANTS, requested_scale

        if selected_variant not in VARIANTS:
            raise ValueError(f"Unknown selected process variant: {selected_variant}")
        use_refined_4x = (
            requested_scale(selected_variant) == 4
            and not selected_variant.endswith("-4x-single")
        )
    else:
        use_refined_4x = True

    job_path = job_path.resolve()
    job = json.loads(job_path.read_text(encoding="utf-8"))
    selection_policy = require_selection_policy(job.get("enhancementPolicy"))
    source = Path(job["sourceDatPath"]).resolve()
    workspace = Path(job["workspacePath"]).resolve()
    project_root = Path(__file__).resolve().parents[2]
    recipes = _enhance_recipes(enhance_recipes)
    if custom_model_id is not None:
        if cleaner_factory is not None or blend_cleaner_factory is not None:
            raise ValueError("A Custom Model cannot be combined with an injected cleaner.")
        if not recipes.is_default:
            raise ValueError("A developer Custom Model selection cannot be combined with Enhance recipes.")
        from .custom_models import (
            CustomModelRegistry,
            create_custom_model_cleaner,
            custom_model_cache_identity,
        )

        custom_record, custom_path = CustomModelRegistry(custom_model_root).require_executable(
            custom_model_id
        )
        model_path = custom_path
        hdcube3_model_path = custom_path
        texturedat2_model_path = custom_path
        custom_engine = read_settings(project_root, gpu_backend)[0]
        enhancement_backend_identity = custom_model_cache_identity(custom_record, custom_engine)
        resolved_backend_name = f"{custom_engine}-custom"
        resolved_gpu_adapter = f"{'DirectML' if custom_engine == 'directml' else 'CUDA'} Custom Model: {custom_record['display_name']}"
        resolved_execution_model_path = custom_path
        custom_model_display_name = str(custom_record["display_name"])
        custom_model_execution_id = custom_model_id
        custom_cleaner: object | None = None

        def cleaner_factory(_path: Path) -> object:
            nonlocal custom_cleaner
            if custom_cleaner is None:
                custom_cleaner = create_custom_model_cleaner(
                    custom_model_id,
                    root=custom_model_root,
                    gpu_workload_mode=gpu_workload_mode,
                    device_id=directml_device_id if custom_engine == "directml" else None,
                    engine=custom_engine,
                )
            return custom_cleaner

        blend_cleaner_factory = cleaner_factory
    hdcube3_model_path = hdcube3_model_path or (
        model_path if cleaner_factory is not None else
        project_root / "models" / "character-upscaler-detour" / "4xHDcube3_500k.pth"
    )
    texturedat2_model_path = texturedat2_model_path or (
        model_path if cleaner_factory is not None else
        project_root / "models" / "character-upscaler-detour" / "4xTextureDAT2_otf.safetensors"
    )
    source_model_paths = {
        "pbrify": model_path, "hdcube3": hdcube3_model_path, "texturedat2": texturedat2_model_path,
    }
    process_root = workspace / "artifacts" / "process"
    report_path = process_root / "process-report.json"
    analysis_path = Path(
        job.get("analysisReportPath")
        or workspace / "artifacts" / "analysis-report.json"
    ).resolve()

    if not analysis_path.is_file():
        raise RuntimeError("Run Analyze successfully before Process.")
    analysis = json.loads(analysis_path.read_text(encoding="utf-8"))
    source_hash = str(analysis.get("source_sha256_actual", "")).lower()
    source_size = int(analysis.get("source_size", -1))
    source_mtime_ns = int(analysis.get("source_mtime_ns", -1))
    if (source_hash != str(job["sourceSha256"]).lower() or len(source_hash) != 64 or
            source_size < 0 or source_mtime_ns < 0):
        raise RuntimeError("The saved analysis does not contain an authoritative source snapshot.")
    _event("Checking the original DAT metadata before processing…")
    source_size, source_mtime_ns = _verify_source_snapshot(
        source, source_hash, source_size, source_mtime_ns,
        "The source DAT changed after analysis; processing refused.",
    )
    if not analysis.get("analysis_succeeded") or not analysis.get("process_allowed"):
        raise RuntimeError("The saved analysis does not allow processing.")
    policy_set = policy_set or load_policy_set()
    analyzed_policy = analysis.get("policy_routing")
    if (
        not isinstance(analyzed_policy, dict)
        or analyzed_policy.get("selection_policy") != selection_policy
        or analyzed_policy.get("profile_set_sha256")
        != effective_policy_sha256(policy_set, selection_policy)
    ):
        raise RuntimeError(
            "The saved analysis uses an older texture policy. Run Analyze again before Process."
        )
    eligible = list(analysis.get("categories", {}).get("eligible", []))
    if not eligible:
        raise RuntimeError("The analysis report contains no eligible textures.")
    _event(
        f"Preparing {len(eligible)} textures in this file",
        kind="item-progress",
        phase="prepare",
        current=2,
        total=100,
    )
    invalid_routes = [
        row
        for row in eligible
        if row.get("policy_action") not in (None, "enhance")
    ]
    if invalid_routes:
        raise RuntimeError("The analysis report routes an eligible texture away from enhancement.")
    if not model_path.is_file():
        raise FileNotFoundError(f"PBRify model is missing: {model_path}")
    resolved_backend = None
    if cleaner_factory is None:
        from .upscale import create_pbrify_cleaner, resolve_pbrify_backend

        resolved_backend = resolve_pbrify_backend(
            model_path,
            backend=gpu_backend,
            directml_model_path=directml_model_path,
            directml_device_id=directml_device_id,
        )
        enhancement_backend_identity = resolved_backend.cache_identity
        resolved_backend_name = resolved_backend.name
        resolved_gpu_adapter = resolved_backend.display_name
        resolved_execution_model_path = resolved_backend.execution_model_path

        if not recipes.is_default:
            # The recipe decides which cleaner each existing treatment group uses; nothing else forks.
            directml_hd, directml_td = _directml_blend_model_paths(project_root)
            environment, everything_else = _resolve_recipe_treatments(
                recipes,
                resolved_backend,
                project_root=project_root,
                source_paths=source_model_paths,
                directml_paths={
                    "pbrify": resolved_backend.execution_model_path,
                    "hdcube3": hdcube3_directml_model_path or directml_hd,
                    "texturedat2": texturedat2_directml_model_path or directml_td,
                },
                gpu_workload_mode=gpu_workload_mode,
                custom_model_root=custom_model_root,
            )
            cleaner_factory, blend_cleaner_factory = environment.factory, everything_else.factory
            model_sha256 = environment.model_identity
            blend_model_identity = everything_else.model_identity
            treatment_labels = {
                PBRIFY_V4_TREATMENT: environment.label, BLEND50_TREATMENT: everything_else.label,
            }
        else:
            def cleaner_factory(_path: Path) -> object:
                return create_pbrify_cleaner(
                    resolved_backend,
                    gpu_workload_mode=gpu_workload_mode,
                )
            if resolved_backend.name == "vulkan":
                from .upscale import create_vulkan_blend50_cleaner
                from .ncnn_vulkan import validate_source_weights
                validate_source_weights(project_root, {"hdcube3": hdcube3_model_path, "texturedat2": texturedat2_model_path})

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_vulkan_blend50_cleaner(resolved_backend, gpu_workload_mode)
            elif resolved_backend.name == "directml":
                default_hd_dml, default_td_dml = _directml_blend_model_paths(project_root)
                hdcube3_model_path = hdcube3_directml_model_path or default_hd_dml
                texturedat2_model_path = texturedat2_directml_model_path or default_td_dml
                from .upscale import create_directml_blend50_cleaner

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_directml_blend50_cleaner(
                        hdcube3_model_path,
                        texturedat2_model_path,
                        gpu_workload_mode=gpu_workload_mode,
                        device_id=resolved_backend.device_id or 0,
                    )
            else:
                from .upscale import create_blend50_cleaner

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_blend50_cleaner(
                        hdcube3_model_path,
                        texturedat2_model_path,
                        gpu_workload_mode=gpu_workload_mode,
                        device_id=resolved_backend.device_id or 0,
                    )
    elif blend_cleaner_factory is None:
        blend_cleaner_factory = cleaner_factory
    enhancement_backend_identity = enhancement_backend_identity or "injected-test-v1"
    if not recipes.is_default and blend_model_identity is None:
        raise ValueError("Enhance recipes need their resolved treatment identities.")

    if not hdcube3_model_path.is_file():
        raise FileNotFoundError(f"HDCube3 model is missing: {hdcube3_model_path}")
    if not texturedat2_model_path.is_file():
        raise FileNotFoundError(f"TextureDAT2 model is missing: {texturedat2_model_path}")

    extracted_root = workspace / "artifacts" / "extracted"
    extracted_manifest = _ensure_extracted_textures(
        source,
        extracted_root,
        eligible,
        source_hash,
        source_size,
        source_mtime_ns,
    )
    extracted_rows = {
        int(row["block_index"]): row for row in extracted_manifest["textures"]
    }
    eligible_indices = [int(row["block_index"]) for row in eligible]
    analysis_eligible_count = len(eligible_indices)
    eligible_by_index = {int(row["block_index"]): row for row in eligible}
    if len(eligible_by_index) != len(eligible_indices):
        raise RuntimeError("The analysis report contains duplicate eligible texture blocks.")
    if any(block_index not in extracted_rows for block_index in eligible_indices):
        raise RuntimeError("Eligible analysis rows do not match the extracted manifest.")
    _event(
        f"Prepared {len(eligible_indices)} textures for enhancement",
        kind="item-progress",
        phase="prepare",
        current=8,
        total=100,
    )

    model_hash = model_sha256 or _sha256(model_path)
    hdcube3_model_hash = hdcube3_model_sha256 or (
        model_hash if hdcube3_model_path.resolve() == model_path.resolve() else _sha256(hdcube3_model_path)
    )
    texturedat2_model_hash = texturedat2_model_sha256 or (
        model_hash if texturedat2_model_path.resolve() == model_path.resolve() else _sha256(texturedat2_model_path)
    )
    blend_model_identity = blend_model_identity or hashlib.sha256(
        (
            f"hdcube3={hdcube3_model_hash}\ntexturedat2={texturedat2_model_hash}"
            "\nblend-rgb=0.5,0.5\nalpha=source-lanczos"
        ).encode("utf-8")
    ).hexdigest()
    model_set_hash = hashlib.sha256(
        f"pbrify={model_hash}\nblend={blend_model_identity}\n".encode("utf-8")
    ).hexdigest()
    policy_summary = analysis.get("policy_routing") or {
        "profile_set_id": policy_set.id,
        "profile_set_version": policy_set.version,
        "profile_set_sha256": effective_policy_sha256(policy_set, selection_policy),
        "selection_policy": selection_policy,
        "action_counts": {"enhance": len(eligible)},
        "asset_class_counts": {"zone-material": len(eligible)},
        "profile_counts": {FAITHFUL_PROFILE_ID: len(eligible)},
        "profile_labels": {
            FAITHFUL_PROFILE_ID: policy_set.profiles[FAITHFUL_PROFILE_ID].label,
        },
        "creative_enabled": False,
        "legacy_analysis_inferred": True,
    }
    cache_root = (
        cache_root.resolve()
        if cache_root is not None
        else project_root / "work" / "cache" / "cleaner-v1"
    )
    cleaned_root = process_root / "cleaned-4x"
    refined_root = process_root / "refined-4x"
    prepared_root = process_root / "prepared-2x"
    prepared_3x_root = process_root / "prepared-3x"
    prior: dict[str, object] = {}
    if report_path.is_file():
        try:
            candidate = json.loads(report_path.read_text(encoding="utf-8"))
            if (
                candidate.get("source_sha256") == source_hash
                and candidate.get("model_set_sha256") == model_set_hash
                and candidate.get("restoration_recipe") == REFINED_FOUR_X_RECIPE
                and candidate.get("wrap_padding_source_pixels") == wrap_padding
                and candidate.get("enhancement_backend_identity")
                == enhancement_backend_identity
                and (
                    candidate.get("policy_routing") is None
                    or candidate.get("policy_routing", {}).get("profile_set_sha256")
                    == policy_summary.get("profile_set_sha256")
                )
            ):
                prior = candidate
        except (OSError, json.JSONDecodeError):
            prior = {}
    prior_rows = {
        int(row["block_index"]): row for row in prior.get("textures", [])  # type: ignore[union-attr]
    }

    from .color_pop import generate_color_pop_bakeoff
    from .m2_pack import _resize_rgba_preserving_hidden_rgb
    from .upscale import configured_cuda_device_id, cuda_memory_summary, reset_cuda_memory_peaks

    cleaners: dict[str, object] = {}
    cuda_device_id = configured_cuda_device_id()
    reset_cuda_memory_peaks(cuda_device_id)

    def cleaner_for(treatment: str) -> object:
        if treatment not in cleaners:
            factory = cleaner_factory if treatment == PBRIFY_V4_TREATMENT else blend_cleaner_factory
            label = (treatment_labels or {}).get(treatment) or custom_model_display_name or (
                "PBRify"
                if treatment == PBRIFY_V4_TREATMENT
                else "HDCube3 + TextureDAT2 50/50"
            )
            _event(f"Loading {label} on the GPU…")
            cleaners[treatment] = factory(model_path)  # type: ignore[operator]
        return cleaners[treatment]
    rows: list[dict[str, object]] = []
    new_count = 0
    cache_hit_count = 0
    resume_count = 0
    new_refine_count = 0
    refine_cache_hit_count = 0
    refine_resume_count = 0
    process_root.mkdir(parents=True, exist_ok=True)
    _checkpoint_clock = time.monotonic()

    def running_report() -> dict[str, object]:
        report: dict[str, object] = {
            "schema_version": 1,
            "status": "running",
            "source_dat": str(source),
            "source_sha256": source_hash,
            "source_size": source_size,
            "source_mtime_ns": source_mtime_ns,
            "model_path": str(model_path.resolve()),
            "model_sha256": model_hash,
            "hdcube3_model_path": str(hdcube3_model_path.resolve()),
            "hdcube3_model_sha256": hdcube3_model_hash,
            "texturedat2_model_path": str(texturedat2_model_path.resolve()),
            "texturedat2_model_sha256": texturedat2_model_hash,
            "model_set_sha256": model_set_hash,
            "wrap_padding_source_pixels": wrap_padding,
            "color_pop_amount": pop_amount,
            "selected_variant": selected_variant,
            "gpu_workload_mode": gpu_workload_mode,
            "gpu_backend": resolved_backend_name or "injected",
            "gpu_adapter": resolved_gpu_adapter or "test cleaner",
            "enhancement_backend_identity": enhancement_backend_identity,
            "execution_model_path": (
                str((resolved_execution_model_path or model_path).resolve())
            ),
            "restoration_recipe": REFINED_FOUR_X_RECIPE,
            "model_recipe_id": recipes.identity,
            "model_recipes": recipes.to_dict(),
            "policy_routing": policy_summary,
            "eligible_texture_count": len(eligible_indices),
            "completed_texture_count": len(rows),
            "new_clean_count": new_count,
            "cache_hit_count": cache_hit_count,
            "resume_count": resume_count,
            "new_refine_count": new_refine_count,
            "refine_cache_hit_count": refine_cache_hit_count,
            "refine_resume_count": refine_resume_count,
            "textures": rows,
        }
        if custom_model_execution_id is not None:
            report["custom_model_id"] = custom_model_execution_id
            report["custom_model_name"] = custom_model_display_name
        return report

    # Work out which textures actually need the GPU before touching it. One forward pass per
    # texture leaves most of a GPU idle, so equal-sized textures are cleaned together; anything
    # resumable or already in the content-addressed cache never reaches the GPU at all.
    cleaner_plans: dict[int, _CleanerPlan] = {}
    needs_cleaning: list[int] = []
    scheduled_cache_pngs: set[Path] = set()
    is_world_area = bool(job.get("isWorldArea"))
    is_furniture = bool(job.get("isFurnitureOrWorldObject"))
    for block_index in eligible_indices:
        metadata = extracted_rows[block_index]
        relative_source = Path(str(metadata["output_file"]))
        plan_source_png = extracted_root / relative_source
        plan_cleaned_png = cleaned_root / relative_source.name
        plan_expected_4x = (int(metadata["width"]) * 4, int(metadata["height"]) * 4)
        plan_source_hash = _sha256(plan_source_png)
        plan_row = eligible_by_index[block_index]
        plan_policy_id = str(plan_row.get("policy_id") or FAITHFUL_PROFILE_ID)
        plan_policy_version = int(plan_row.get("policy_version") or 1)
        treatment_route = route_texture_treatment(
            metadata.get("texture_name"),
            is_world_area=is_world_area,
            is_furniture_or_world_object=is_furniture,
        )
        plan_model_identity = (
            model_hash
            if treatment_route.treatment == PBRIFY_V4_TREATMENT
            else blend_model_identity
        )
        plan_cache_key = _cleaner_cache_key(
            plan_source_hash,
            plan_model_identity,
            wrap_padding,
            backend_identity=enhancement_backend_identity,
            policy_id=plan_policy_id,
            policy_version=plan_policy_version,
            treatment=treatment_route.treatment,
        )
        plan_cache_png = cache_root / plan_cache_key[:2] / f"{plan_cache_key}.png"
        plan_prior = prior_rows.get(block_index)
        if (
            plan_prior
            and plan_prior.get("source_png_sha256") == plan_source_hash
            and _valid_png(plan_cleaned_png, plan_expected_4x)
        ):
            decision = "resume"
        elif _valid_png(plan_cache_png, plan_expected_4x):
            decision = "cache"
        elif plan_cache_png in scheduled_cache_pngs:
            # A duplicate of a texture already queued for this DAT. It shares one cache entry,
            # so it must not be cleaned a second time.
            decision = "cache"
        else:
            decision = "new"
            needs_cleaning.append(block_index)
            scheduled_cache_pngs.add(plan_cache_png)
        cleaner_plans[block_index] = _CleanerPlan(
            decision=decision,
            source_png_sha256=plan_source_hash,
            cache_png=plan_cache_png,
            workspace_png=plan_cleaned_png,
            expected_4x=plan_expected_4x,
            policy_id=plan_policy_id,
            policy_version=plan_policy_version,
            treatment=treatment_route.treatment,
            treatment_reason=treatment_route.reason,
            model_identity=plan_model_identity,
        )

    cleaning_group_total = max(
        1, (len(needs_cleaning) + CLEANER_GROUP_IMAGES - 1) // CLEANER_GROUP_IMAGES
    )
    if not needs_cleaning:
        _event(
            "Using saved enhancement work",
            kind="item-progress",
            phase="restore",
            current=40,
            total=100,
        )
    cleaning_groups = [
        indexes[group_start : group_start + CLEANER_GROUP_IMAGES]
        for treatment in (PBRIFY_V4_TREATMENT, BLEND50_TREATMENT)
        for indexes in [[
            block_index for block_index in needs_cleaning
            if cleaner_plans[block_index].treatment == treatment
        ]]
        for group_start in range(0, len(indexes), CLEANER_GROUP_IMAGES)
    ]
    cleaning_group_total = max(1, len(cleaning_groups))
    # Textures this graphics card cannot hold. Their blocks stay original (untouched and
    # byte-exact in the build) and the rest of the DAT is still enhanced.
    kept_original: dict[int, dict[str, object]] = {}
    for group_number, group in enumerate(cleaning_groups, start=1):
        _event(
            f"Enhancing texture group {group_number} of {cleaning_group_total}",
            kind="item-progress",
            phase="restore",
            current=8 + round(32 * (group_number - 1) / cleaning_group_total),
            total=100,
        )
        treatment = cleaner_plans[group[0]].treatment
        cleaner = cleaner_for(treatment)
        group_sources: list[Image.Image] = []
        for block_index in group:
            with Image.open(
                extracted_root / Path(str(extracted_rows[block_index]["output_file"]))
            ) as source_image:
                group_sources.append(source_image.convert("RGBA"))
        memory_fit = getattr(cleaner, "texture_memory_fit", None)

        def keep_for_memory(block_index: int, image: Image.Image, reason: str) -> None:
            fit = memory_fit(image.width, image.height, wrap_padding) if callable(memory_fit) else None
            kept_original[block_index] = {
                "block_index": block_index,
                "texture_name": extracted_rows[block_index].get("texture_name"),
                "width": image.width,
                "height": image.height,
                "treatment": treatment,
                "reason": reason,
                "estimated_bytes": fit[1] if fit else None,
                "available_bytes": fit[2] if fit else None,
            }

        runnable: list[int] = []
        for position_in_group, (block_index, image) in enumerate(zip(group, group_sources)):
            fit = memory_fit(image.width, image.height, wrap_padding) if callable(memory_fit) else None
            if fit is not None and not fit[0]:
                keep_for_memory(block_index, image, "estimated-too-large")
            else:
                runnable.append(position_in_group)
        cleaned_images = (
            _clean_keeping_oversized_original(
                cleaner, [group_sources[position] for position in runnable], wrap_padding
            )
            if runnable
            else []
        )
        for position_in_group, cleaned in zip(runnable, cleaned_images):
            block_index = group[position_in_group]
            if cleaned is None:
                keep_for_memory(block_index, group_sources[position_in_group], "out-of-memory")
                continue
            expected = cleaner_plans[block_index].expected_4x
            if cleaned.size != expected:
                raise RuntimeError(
                    f"Cleaner returned {cleaned.size} for block {block_index}; expected {expected}"
                )
            _save_png_atomic(cleaned, cleaner_plans[block_index].cache_png)
        del group_sources, cleaned_images
        _event(
            f"Enhanced texture group {group_number} of {cleaning_group_total}",
            kind="item-progress",
            phase="restore",
            current=8 + round(32 * group_number / cleaning_group_total),
            total=100,
        )

    if kept_original:
        # Duplicates share the kept texture's cache entry, which was never written.
        kept_pngs = {cleaner_plans[index].cache_png: index for index in kept_original}
        for block_index in eligible_indices:
            plan = cleaner_plans[block_index]
            if (
                block_index not in kept_original
                and plan.decision == "cache"
                and plan.cache_png in kept_pngs
                and not plan.cache_png.is_file()
            ):
                kept_original[block_index] = {
                    **kept_original[kept_pngs[plan.cache_png]],
                    "block_index": block_index,
                    "texture_name": extracted_rows[block_index].get("texture_name"),
                    "reason": "duplicate-of-kept-original",
                }
        eligible_indices = [index for index in eligible_indices if index not in kept_original]
        largest = max(
            kept_original.values(), key=lambda row: int(row["width"]) * int(row["height"])
        )
        # Plain wording: the desktop app shows this text as-is unless it says "out of memory".
        memory_note = f"the largest ({largest['width']}x{largest['height']}) " + (
            f"needs about {_format_gib(largest['estimated_bytes'])} and "
            f"{_format_gib(largest['available_bytes'])} is available"
            if largest["reason"] == "estimated-too-large"
            else f"did not fit in the {_format_gib(largest['available_bytes'])} available"
            if largest["available_bytes"] is not None
            else "did not fit in this graphics card's memory"
        )
        if not eligible_indices:
            raise RuntimeError(
                "Every texture in this file is too large for this graphics card's memory, so "
                f"its original textures were kept: {memory_note}."
            )
        _event(
            f"Kept {len(kept_original)} texture{'s' if len(kept_original) != 1 else ''} original "
            f"because they are too large for this graphics card's memory: {memory_note}."
        )

    # Refine 4x pre-pass. On the Refined 4x recipe this second GPU call runs at 2x the source
    # dimensions and is the dominant GPU cost; batching same-sized second calls buys more here
    # than batching the first cleaner pass.
    refine_plans: dict[int, _RefinePlan] = {}
    needs_refining: list[int] = []
    if use_refined_4x:
        scheduled_refine_cache: set[Path] = set()
        for block_index in eligible_indices:
            metadata = extracted_rows[block_index]
            plan = cleaner_plans[block_index]
            relative = Path(str(metadata["output_file"])).name
            refined_png_ = refined_root / relative
            cleaned_png_ = cleaned_root / relative
            # A resumed workspace remains authoritative even if the disposable cache was cleared
            # between runs. Cache hits and new work still refine directly from the cache entry.
            cleaned_master_ = plan.workspace_png if plan.decision == "resume" else plan.cache_png
            cleaned_hash_ = _sha256(cleaned_master_)
            refined_key_ = _refined_4x_cache_key(
                plan.source_png_sha256,
                cleaned_hash_,
                plan.model_identity,
                wrap_padding,
                backend_identity=enhancement_backend_identity,
                treatment=plan.treatment,
            )
            refined_cache_png_ = (
                cache_root / REFINED_FOUR_X_RECIPE / refined_key_[:2] / f"{refined_key_}.png"
            )
            prior_ = prior_rows.get(block_index)
            prior_refined_hash_ = (
                _normalized_sha256(prior_.get("refined_4x_sha256"))
                if prior_ is not None
                else None
            )
            resumed_hash: str | None = None
            if (
                prior_ is not None
                and prior_.get("source_png_sha256") == plan.source_png_sha256
                and prior_.get("cleaned_4x_sha256") == cleaned_hash_
                and prior_refined_hash_ is not None
                and _valid_png(refined_png_, plan.expected_4x, verify_bytes=False)
            ):
                actual = _sha256(refined_png_)
                if actual == prior_refined_hash_:
                    resumed_hash = actual
            if resumed_hash is not None:
                decision = "resume"
            elif _valid_png(refined_cache_png_, plan.expected_4x):
                decision = "cache"
            elif refined_cache_png_ in scheduled_refine_cache:
                decision = "cache"
            else:
                decision = "new"
                needs_refining.append(block_index)
                scheduled_refine_cache.add(refined_cache_png_)
            refine_plans[block_index] = _RefinePlan(
                decision=decision,
                cleaned_4x_sha256=cleaned_hash_,
                refined_png=refined_png_,
                refined_cache_png=refined_cache_png_,
                resumed_hash=resumed_hash,
            )

        from .m2_pack import refine_4x_masters  # local import: heavy PIL/torch chain

        refining_group_total = max(
            1, (len(needs_refining) + CLEANER_GROUP_IMAGES - 1) // CLEANER_GROUP_IMAGES
        )
        if not needs_refining:
            _event(
                "Using saved 4x Double work",
                kind="item-progress",
                phase="refine",
                current=78,
                total=100,
            )
        refining_groups = [
            indexes[group_start : group_start + CLEANER_GROUP_IMAGES]
            for treatment in (PBRIFY_V4_TREATMENT, BLEND50_TREATMENT)
            for indexes in [[
                block_index for block_index in needs_refining
                if cleaner_plans[block_index].treatment == treatment
            ]]
            for group_start in range(0, len(indexes), CLEANER_GROUP_IMAGES)
        ]
        refining_group_total = max(1, len(refining_groups))
        for group_number, group in enumerate(refining_groups, start=1):
            _event(
                f"Refining texture group {group_number} of {refining_group_total} (4x Double)",
                kind="item-progress",
                phase="refine",
                current=40 + round(38 * (group_number - 1) / refining_group_total),
                total=100,
            )
            treatment = cleaner_plans[group[0]].treatment
            cleaner = cleaner_for(treatment)
            pairs: list[tuple[Image.Image, Image.Image]] = []
            opened: list[Image.Image] = []
            for block_index in group:
                metadata = extracted_rows[block_index]
                source_img = Image.open(
                    extracted_root / Path(str(metadata["output_file"]))
                ).convert("RGBA")
                clean_plan = cleaner_plans[block_index]
                cleaned_master = (
                    clean_plan.workspace_png
                    if clean_plan.decision == "resume"
                    else clean_plan.cache_png
                )
                cleaned_img = Image.open(cleaned_master).convert("RGBA")
                opened.extend([source_img, cleaned_img])
                pairs.append((source_img, cleaned_img))
            try:
                refined_images = refine_4x_masters(
                    pairs, cleaner, wrap_padding=wrap_padding
                )
            finally:
                for image in opened:
                    image.close()
            for block_index, refined in zip(group, refined_images):
                expected = refine_plans[block_index].expected_4x_size(cleaner_plans[block_index])
                if refined.size != expected:
                    raise RuntimeError(
                        f"Refine returned {refined.size} for block {block_index}; expected {expected}"
                    )
                _save_png_atomic(refined, refine_plans[block_index].refined_cache_png)
            del pairs, refined_images
            _event(
                f"Refined texture group {group_number} of {refining_group_total} (4x Double)",
                kind="item-progress",
                phase="refine",
                current=40 + round(38 * group_number / refining_group_total),
                total=100,
            )
    else:
        _event(
            "Enhancement pass complete",
            kind="item-progress",
            phase="restore",
            current=78,
            total=100,
        )

    # Every GPU pass for this DAT is done. Record its GPU memory now, because the next DAT
    # resets the peaks, then pause: process_jobs can finish the CPU-only rest in the
    # background while the GPU starts the next DAT.
    gpu_memory = (
        cuda_memory_summary(cuda_device_id)
        if (resolved_backend_name or "").startswith("cuda")
        else None
    )
    yield

    for position, block_index in enumerate(eligible_indices, start=1):
        metadata = extracted_rows[block_index]
        relative_source = Path(str(metadata["output_file"]))
        source_png = extracted_root / relative_source
        output_name = relative_source.name
        cleaned_png = cleaned_root / output_name
        prepared_png = prepared_root / output_name
        prepared_3x_png = prepared_3x_root / output_name
        expected_4x = (int(metadata["width"]) * 4, int(metadata["height"]) * 4)
        expected_2x = (int(metadata["width"]) * 2, int(metadata["height"]) * 2)
        expected_3x = (int(metadata["width"]) * 3, int(metadata["height"]) * 3)
        plan = cleaner_plans[block_index]
        source_png_hash = plan.source_png_sha256
        eligible_row = eligible_by_index[block_index]
        policy_id = plan.policy_id
        policy_version = plan.policy_version
        cache_png = plan.cache_png

        prior_row = prior_rows.get(block_index)
        if plan.decision == "resume":
            reused_from = "resume"
            resume_count += 1
        else:
            # Both the cache hit and the freshly cleaned texture now sit in the
            # content-addressed cache, so each is linked into the workspace the same way.
            cleaned_png.parent.mkdir(parents=True, exist_ok=True)
            _materialize_cached_file(cache_png, cleaned_png)
            if plan.decision == "cache":
                reused_from = "cache"
                cache_hit_count += 1
            else:
                reused_from = "new"
                new_count += 1

        cleaned_hash = _sha256(cleaned_png)
        four_x_master_png = cleaned_png
        four_x_master_hash = cleaned_hash
        refined_reused_from: str | None = None
        if use_refined_4x:
            rplan = refine_plans[block_index]
            refined_png = rplan.refined_png
            if rplan.decision == "resume":
                refined_reused_from = "resume"
                refine_resume_count += 1
                four_x_master_hash = rplan.resumed_hash or _sha256(refined_png)
            else:
                _materialize_cached_file(rplan.refined_cache_png, refined_png)
                if rplan.decision == "cache":
                    refined_reused_from = "cache"
                    refine_cache_hit_count += 1
                else:
                    refined_reused_from = "new"
                    new_refine_count += 1
                four_x_master_hash = _sha256(refined_png)
            four_x_master_png = refined_png
        if selected_variant is None:
            with Image.open(cleaned_png) as cleaned_image:
                prepared = _resize_rgba_preserving_hidden_rgb(cleaned_image, expected_2x)
            _save_png_atomic(prepared, prepared_png)
            reuse_prepared_3x = _reuse_prepared_3x(
                prior_row,
                source_png_hash=source_png_hash,
                cleaned_hash=cleaned_hash,
                prepared_3x_png=prepared_3x_png,
                expected_3x=expected_3x,
            )
            if not reuse_prepared_3x:
                with Image.open(cleaned_png) as cleaned_image:
                    prepared_3x = _resize_rgba_preserving_hidden_rgb(
                        cleaned_image, expected_3x
                    )
                _save_png_atomic(prepared_3x, prepared_3x_png)
        row = {
            "block_index": block_index,
            "texture_name": str(metadata["texture_name"]).strip(),
            "output_file": output_name,
            "source_png": _contained_workspace_path(workspace, source_png),
            "source_png_sha256": source_png_hash,
            "cleaned_4x": _contained_workspace_path(workspace, cleaned_png),
            "cleaned_4x_sha256": cleaned_hash,
            "four_x_master": _contained_workspace_path(workspace, four_x_master_png),
            "four_x_master_sha256": four_x_master_hash,
            "restoration_recipe": REFINED_FOUR_X_RECIPE,
            "texture_treatment": plan.treatment,
            "texture_treatment_reason": plan.treatment_reason,
            "reused_from": reused_from,
            "asset_class": str(eligible_row.get("asset_class") or "zone-material"),
            "classification_source": str(
                eligible_row.get("classification_source")
                or "legacy-eligible-analysis-inference"
            ),
            "classification_confidence": str(
                eligible_row.get("classification_confidence") or "contract"
            ),
            "policy_id": policy_id,
            "policy_version": policy_version,
            "policy_label": str(
                eligible_row.get("policy_label")
                or policy_set.profiles[FAITHFUL_PROFILE_ID].label
            ),
            "policy_action": "enhance",
            "policy_reason": str(
                eligible_row.get("policy_reason")
                or "Legacy eligible analysis mapped to the faithful restoration policy."
            ),
            "creative_enabled": False,
        }
        if use_refined_4x:
            row.update(
                {
                    "refined_4x": _contained_workspace_path(workspace, four_x_master_png),
                    "refined_4x_sha256": four_x_master_hash,
                    "refined_reused_from": refined_reused_from,
                }
            )
        if selected_variant is None:
            row.update(
                {
                    "prepared_2x": _contained_workspace_path(workspace, prepared_png),
                    "prepared_2x_sha256": _sha256(prepared_png),
                    "prepared_3x": _contained_workspace_path(workspace, prepared_3x_png),
                    "prepared_3x_sha256": _sha256(prepared_3x_png),
                }
            )
        rows.append(row)
        now = time.monotonic()
        if _should_checkpoint_process_report(
            position,
            len(eligible_indices),
            now - _checkpoint_clock,
        ):
            _write_report(report_path, running_report())
            _checkpoint_clock = now
        _event(
            f"Texture {position}/{len(eligible_indices)}: {row['texture_name']} "
            f"({'reused' if reused_from != 'new' else 'cleaned'})"
        )
        _event(
            f"Finishing texture {position} of {len(eligible_indices)}",
            kind="item-progress",
            phase="finish",
            current=78 + round(12 * position / len(eligible_indices)),
            total=100,
        )

    policy_by_index = {int(row["block_index"]): row for row in rows}
    filtered_rows = [
        {
            **extracted_rows[index],
            **{
                key: policy_by_index[index][key]
                for key in (
                    "asset_class",
                    "classification_source",
                    "classification_confidence",
                    "policy_id",
                    "policy_version",
                    "policy_label",
                    "policy_action",
                    "policy_reason",
                    "creative_enabled",
                )
            },
        }
        for index in eligible_indices
    ]
    prepared_manifest = {
        **{key: value for key, value in extracted_manifest.items() if key != "textures"},
        "texture_count": len(filtered_rows),
        "textures": [
            {**row, "output_file": Path(str(row["output_file"])).name}
            for row in filtered_rows
        ],
    }
    review_root = process_root / "review"
    gallery: Path | None
    review_report: Path | None
    if selected_variant is None:
        _write_report(prepared_root / "manifest.json", prepared_manifest)
        _write_report(prepared_3x_root / "manifest.json", prepared_manifest)
        _event("Preparing Standard color and Enhanced color review images…")
        gallery = generate_color_pop_bakeoff(
            extracted_root,
            prepared_root,
            refined_root,
            review_root,
            three_x_dir=prepared_3x_root,
            single_four_x_dir=cleaned_root,
            block_indices=eligible_indices,
            pop_amount=pop_amount,
            title=f"{job['name']} — original, 2x, 3x, and 4x review",
        )
        review_report = review_root / "report.json"
    elif direct_build:
        from .color_pop import prepare_selected_outputs

        _event(
            "Applying the chosen scale and color option",
            kind="item-progress",
            phase="finish",
            current=92,
            total=100,
        )
        selected_rows = prepare_selected_outputs(
            extracted_root,
            refined_root if use_refined_4x else cleaned_root,
            process_root / "selected",
            block_indices=eligible_indices,
            selected_variant=selected_variant,
            pop_amount=pop_amount,
        )
        selected_by_index = {int(row["block_index"]): row for row in selected_rows}
        for row in rows:
            selected = selected_by_index[int(row["block_index"])]
            row.update(
                {
                    "selected_variant": selected_variant,
                    "selected_output": selected["selected_output"],
                    "selected_output_sha256": selected["selected_output_sha256"],
                    "selected_actual_scale": selected["actual_scale"],
                    "selected_materialized_scale": selected["materialized_scale"],
                }
            )
        gallery = None
        review_report = None
    else:
        from .color_pop import generate_selected_review

        _event(
            "Applying the chosen scale and color option",
            kind="item-progress",
            phase="finish",
            current=92,
            total=100,
        )
        _event(f"Preparing only the selected {selected_variant} review output…")
        gallery = generate_selected_review(
            extracted_root,
            refined_root if use_refined_4x else cleaned_root,
            review_root,
            block_indices=eligible_indices,
            selected_variant=selected_variant,
            pop_amount=pop_amount,
            title=f"{job['name']} — selected appearance review",
        )
        selected_review = json.loads(
            (review_root / "report.json").read_text(encoding="utf-8")
        )
        selected_by_index = {
            int(row["block_index"]): row for row in selected_review["textures"]
        }
        for row in rows:
            selected = selected_by_index[int(row["block_index"])]
            row.update(
                {
                    "selected_output": selected["selected_output"],
                    "selected_output_sha256": selected["selected_output_sha256"],
                    "selected_actual_scale": selected["actual_scale"],
                }
            )
        review_report = review_root / "report.json"
        _event(
            "Scale and color applied",
            kind="item-progress",
            phase="finish",
            current=98,
            total=100,
        )
    report = {
        **running_report(),
        "status": "completed",
        "completed_at_utc": datetime.now(timezone.utc).isoformat(),
        "source_sha256_after_processing": source_hash,
        "source_size": source_size,
        "source_mtime_ns": source_mtime_ns,
        "completed_texture_count": len(rows),
        # Peak GPU memory for this DAT, so results from other cards come back as data.
        "gpu_memory": gpu_memory,
        # eligible_texture_count is the set this run prepared; textures the card could not hold
        # are listed here and stay original. Enhancing again on a larger card retries them.
        "analysis_eligible_texture_count": analysis_eligible_count,
        "kept_original_for_gpu_memory": list(kept_original.values()),
        "gallery": str(gallery.resolve()) if gallery is not None else None,
        "review_report": str(review_report.resolve()) if review_report is not None else None,
        "status_summary": (
            f"Prepared {len(rows)} textures: {new_count} cleaned, "
            f"{cache_hit_count} cache hits, {resume_count} resumed; "
            f"{new_refine_count} refined 4x, {refine_cache_hit_count} refined cache hits, "
            f"{refine_resume_count} refined resumes."
            + (
                f" Kept {len(kept_original)} original: too large for this graphics card's memory."
                if kept_original
                else ""
            )
        ),
    }
    _write_report(report_path, report)
    _event(
        "This file is enhanced and verified",
        kind="item-progress",
        phase="complete",
        current=100,
        total=100,
    )
    _event(report["status_summary"], kind="complete")
    return report


def process_job(
    job_path: Path, *, defer_finish: bool = False, **options: object
) -> dict[str, object] | Callable[[], dict[str, object]]:
    """Run or resume the proven cleaner and deterministic treatment workflow.

    Accepts the keyword options of ``_process_job_phases``. With ``defer_finish`` the GPU
    passes run now and a callable is returned that runs the CPU-only finishing (per-texture
    rows, the selected appearance and the report) and returns the report; nothing in that
    callable touches the GPU, so it may run on another thread.
    """
    phases = _process_job_phases(job_path, **options)

    def finish() -> dict[str, object]:
        try:
            next(phases)
        except StopIteration as done:
            return done.value
        raise RuntimeError("process_job paused more than once")

    try:
        next(phases)
    except StopIteration as done:  # finished without reaching the pause
        report = done.value
        return (lambda: report) if defer_finish else report
    return finish if defer_finish else finish()


class _SharedCleanerFactory:
    """Create one cleaner lazily and reuse it across sequential DAT jobs."""

    def __init__(self, factory: object) -> None:
        self._factory = factory
        self._cleaner: object | None = None
        self._initialization_error: Exception | None = None
        self._gpu_workload_mode: str | None = None

    @property
    def initialization_error(self) -> Exception | None:
        return self._initialization_error

    def __call__(self, model_path: Path) -> object:
        if self._initialization_error is not None:
            raise RuntimeError("The shared GPU cleaner failed to initialize.") from self._initialization_error
        if self._cleaner is None:
            try:
                self._cleaner = self._factory(model_path)  # type: ignore[operator]
                if self._gpu_workload_mode is not None:
                    setter = getattr(self._cleaner, "set_gpu_workload_mode", None)
                    if not callable(setter):
                        raise RuntimeError(
                            "The shared GPU cleaner cannot apply its pending workload mode."
                        )
                    setter(self._gpu_workload_mode)
            except Exception as error:
                self._initialization_error = error
                raise
        return self._cleaner

    def set_gpu_workload_mode(self, mode: str) -> None:
        self._gpu_workload_mode = mode
        if self._cleaner is None:
            return
        setter = getattr(self._cleaner, "set_gpu_workload_mode", None)
        if not callable(setter):
            raise RuntimeError("The shared GPU cleaner cannot change workload mode between DATs.")
        setter(mode)

    def release_transient_memory(self) -> None:
        """Between DAT batches; a cleaner may keep what is costly to rebuild (DirectML sessions)."""
        if self._cleaner is None:
            return
        release = getattr(self._cleaner, "release_between_batches", None) or getattr(
            self._cleaner, "release_transient_memory", None)
        if callable(release):
            release()


@dataclass
class _PersistentProcessingState:
    """GPU cleaners retained only for one explicitly owned Enhance run."""

    configuration: tuple[str, ...] | None = None
    cleaner_factory: _SharedCleanerFactory | None = None
    blend_cleaner_factory: _SharedCleanerFactory | None = None
    gpu_workload_mode: str | None = None
    gpu_failures_in_a_row: int = 0

    def release_transient_memory(self) -> None:
        for factory in (self.cleaner_factory, self.blend_cleaner_factory):
            if factory is not None:
                factory.release_transient_memory()


def _requested_gpu_workload_mode(control_path: Path | None, fallback: str) -> str:
    if control_path is None:
        return fallback
    try:
        requested = control_path.read_text(encoding="utf-8").strip()
    except OSError:
        return fallback
    return requested if requested in GPU_WORKLOAD_MODES else fallback


def _stop_after_current_dat_requested(control_path: Path | None) -> bool:
    return control_path is not None and control_path.is_file()


def _deferred_process_result(job_path: Path) -> dict[str, object]:
    return {
        "job_path": str(job_path.resolve()),
        "status": "deferred",
        "report_path": None,
        "status_summary": None,
        "gallery": None,
        "error": None,
    }


@dataclass
class _PendingFinish:
    """One DAT whose GPU passes are done, waiting for (or running) its CPU-only finishing."""

    position: int
    job_path: Path
    job: dict[str, object]
    source_label: str
    workflow_checkpoint: bool
    finish: Callable[[], dict[str, object]]
    ready: Callable[[], bool] = lambda: True


def _finish_quietly(finish: Callable[[], dict[str, object]]) -> dict[str, object]:
    _EVENT_THREAD.quiet = True
    try:
        return finish()
    finally:
        _EVENT_THREAD.quiet = False


def process_jobs(
    job_paths: list[Path],
    *,
    model_path: Path,
    hdcube3_model_path: Path | None = None,
    texturedat2_model_path: Path | None = None,
    wrap_padding: int = 16,
    pop_amount: float = 0.60,
    cleaner_factory: object | None = None,
    blend_cleaner_factory: object | None = None,
    cache_root: Path | None = None,
    selected_variant: str | None = None,
    gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
    gpu_workload_control_path: Path | None = None,
    stop_after_current_dat_control_path: Path | None = None,
    gpu_backend: str = "auto",
    directml_model_path: Path | None = None,
    hdcube3_directml_model_path: Path | None = None,
    texturedat2_directml_model_path: Path | None = None,
    directml_device_id: int | None = None,
    direct_build: bool = False,
    persistent_state: _PersistentProcessingState | None = None,
    custom_model_id: str | None = None,
    custom_model_root: Path | None = None,
    enhance_recipes: object | None = None,
) -> list[dict[str, object]]:
    """Process DAT jobs in order while retaining one GPU cleaner instance."""
    gpu_workload_policy(gpu_workload_mode)
    active_gpu_workload_mode = gpu_workload_mode
    project_root = Path(__file__).resolve().parents[2]
    recipes = _enhance_recipes(enhance_recipes)
    custom_backend_name: str | None = None
    custom_backend_adapter: str | None = None
    custom_execution_path: Path | None = None
    backend_identity = "injected-test-v1"
    if custom_model_id is not None:
        if cleaner_factory is not None or blend_cleaner_factory is not None:
            raise ValueError("A Custom Model cannot be combined with an injected cleaner.")
        if not recipes.is_default:
            raise ValueError("A developer Custom Model selection cannot be combined with Enhance recipes.")
        from .custom_models import (
            CustomModelRegistry,
            create_custom_model_cleaner,
            custom_model_cache_identity,
        )

        custom_record, custom_path = CustomModelRegistry(custom_model_root).require_executable(
            custom_model_id
        )
        model_path = custom_path
        hdcube3_model_path = custom_path
        texturedat2_model_path = custom_path
        custom_engine = read_settings(project_root, gpu_backend)[0]
        backend_identity = custom_model_cache_identity(custom_record, custom_engine)
        custom_backend_name = f"{custom_engine}-custom"
        custom_backend_adapter = (
            f"{'DirectML' if custom_engine == 'directml' else 'CUDA'} Custom Model: {custom_record['display_name']}"
        )
        custom_execution_path = custom_path
        custom_cleaner: object | None = None

        def cleaner_factory(_path: Path) -> object:
            nonlocal custom_cleaner
            if custom_cleaner is None:
                custom_cleaner = create_custom_model_cleaner(
                    custom_model_id,
                    root=custom_model_root,
                    gpu_workload_mode=active_gpu_workload_mode,
                    device_id=directml_device_id if custom_engine == "directml" else None,
                    engine=custom_engine,
                )
            return custom_cleaner

        blend_cleaner_factory = cleaner_factory
    hdcube3_model_path = hdcube3_model_path or (
        model_path if cleaner_factory is not None else
        project_root / "models" / "character-upscaler-detour" / "4xHDcube3_500k.pth"
    )
    texturedat2_model_path = texturedat2_model_path or (
        model_path if cleaner_factory is not None else
        project_root / "models" / "character-upscaler-detour" / "4xTextureDAT2_otf.safetensors"
    )
    source_model_paths = {
        "pbrify": model_path, "hdcube3": hdcube3_model_path, "texturedat2": texturedat2_model_path,
    }
    resolved_backend = None
    blend_identity: str | None = None
    treatment_labels: dict[str, str] | None = None
    if cleaner_factory is None:
        from .upscale import create_pbrify_cleaner, resolve_pbrify_backend

        resolved_backend = resolve_pbrify_backend(
            model_path,
            backend=gpu_backend,
            directml_model_path=directml_model_path,
            directml_device_id=directml_device_id,
        )
        backend_identity = resolved_backend.cache_identity

        if not recipes.is_default:
            # The recipe decides which cleaner each existing treatment group uses; nothing else forks.
            directml_hd, directml_td = _directml_blend_model_paths(project_root)
            environment, everything_else = _resolve_recipe_treatments(
                recipes,
                resolved_backend,
                project_root=project_root,
                source_paths=source_model_paths,
                directml_paths={
                    "pbrify": resolved_backend.execution_model_path,
                    "hdcube3": hdcube3_directml_model_path or directml_hd,
                    "texturedat2": texturedat2_directml_model_path or directml_td,
                },
                gpu_workload_mode=active_gpu_workload_mode,
                custom_model_root=custom_model_root,
            )
            cleaner_factory, blend_cleaner_factory = environment.factory, everything_else.factory
            blend_identity = everything_else.model_identity
            treatment_labels = {
                PBRIFY_V4_TREATMENT: environment.label, BLEND50_TREATMENT: everything_else.label,
            }
        else:
            def cleaner_factory(_path: Path) -> object:
                return create_pbrify_cleaner(
                    resolved_backend,
                    gpu_workload_mode=active_gpu_workload_mode,
                )
            if resolved_backend.name == "vulkan":
                from .upscale import create_vulkan_blend50_cleaner
                from .ncnn_vulkan import validate_source_weights
                validate_source_weights(project_root, {"hdcube3": hdcube3_model_path, "texturedat2": texturedat2_model_path})

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_vulkan_blend50_cleaner(resolved_backend, active_gpu_workload_mode)
            elif resolved_backend.name == "directml":
                default_hd_dml, default_td_dml = _directml_blend_model_paths(project_root)
                hdcube3_model_path = hdcube3_directml_model_path or default_hd_dml
                texturedat2_model_path = texturedat2_directml_model_path or default_td_dml
                from .upscale import create_directml_blend50_cleaner

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_directml_blend50_cleaner(
                        hdcube3_model_path,
                        texturedat2_model_path,
                        gpu_workload_mode=active_gpu_workload_mode,
                        device_id=resolved_backend.device_id or 0,
                    )
            else:
                from .upscale import create_blend50_cleaner

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_blend50_cleaner(
                        hdcube3_model_path,
                        texturedat2_model_path,
                        gpu_workload_mode=active_gpu_workload_mode,
                        device_id=resolved_backend.device_id or 0,
                    )
    elif not recipes.is_default:
        raise ValueError("Enhance recipes require the production GPU backend, not an injected cleaner.")
    elif blend_cleaner_factory is None:
        blend_cleaner_factory = cleaner_factory
    from .upscale import model_sha256

    model_hash = model_sha256(model_path)
    hdcube3_model_hash = model_sha256(hdcube3_model_path)
    texturedat2_model_hash = model_sha256(texturedat2_model_path)
    if not recipes.is_default:
        model_hash = environment.model_identity
    persistent_configuration = (
        str(model_path.resolve()),
        model_hash,
        str(hdcube3_model_path.resolve()),
        hdcube3_model_hash,
        str(texturedat2_model_path.resolve()),
        texturedat2_model_hash,
        backend_identity,
        recipes.identity,
    )
    run_state = persistent_state or _PersistentProcessingState()
    if persistent_state is None:
        shared_factory = _SharedCleanerFactory(cleaner_factory)
        shared_blend_factory = _SharedCleanerFactory(blend_cleaner_factory)
    elif persistent_state.configuration is None:
        shared_factory = _SharedCleanerFactory(cleaner_factory)
        shared_blend_factory = _SharedCleanerFactory(blend_cleaner_factory)
        persistent_state.configuration = persistent_configuration
        persistent_state.cleaner_factory = shared_factory
        persistent_state.blend_cleaner_factory = shared_blend_factory
    else:
        if persistent_state.configuration != persistent_configuration:
            raise RuntimeError(
                "The persistent processing worker configuration changed during the Enhance run."
            )
        shared_factory = persistent_state.cleaner_factory
        shared_blend_factory = persistent_state.blend_cleaner_factory
        if shared_factory is None or shared_blend_factory is None:
            raise RuntimeError("The persistent processing worker state is incomplete.")
        if persistent_state.gpu_workload_mode is not None:
            active_gpu_workload_mode = persistent_state.gpu_workload_mode
    policy_set = load_policy_set()
    results: list[dict[str, object]] = []
    if resolved_backend is not None:
        _event(
            f"Using {resolved_backend.display_name} for texture enhancement.",
            kind="gpu-backend-active",
            phase="gpu-backend-active",
            current=0,
            total=len(job_paths),
            gpu_backend=resolved_backend.name,
            gpu_adapter=resolved_backend.display_name,
        )
    elif custom_backend_name is not None:
        _event(
            f"Using {custom_backend_adapter} for texture enhancement.",
            kind="gpu-backend-active",
            phase="gpu-backend-active",
            current=0,
            total=len(job_paths),
            gpu_backend=custom_backend_name,
            gpu_adapter=custom_backend_adapter,
        )
    # Each DAT runs its GPU passes on this thread. In Full speed mode its CPU-only finishing
    # (per-texture rows, the chosen appearance and the report, about 40% of a cold DAT on an
    # RTX 5080) then runs on one background thread while the GPU starts the next DAT.
    # Outcomes are still recorded here in job order, so results, checkpoints and batch events
    # read exactly as before; Keep games responsive mode finishes each DAT inline as before.
    finisher = ThreadPoolExecutor(max_workers=1, thread_name_prefix="dat-finish")
    pending: deque[_PendingFinish] = deque()
    overlap_finishing = os.environ.get(OVERLAP_FINISHING_ENV, "").strip() != "0"

    def record_success(entry: _PendingFinish, report: dict[str, object]) -> None:
        if entry.workflow_checkpoint:
            _checkpoint_process(entry.job_path, status="Completed", report=report)
        results.append(
            {
                "job_path": str(entry.job_path.resolve()),
                "status": "completed",
                "report_path": str(
                    (
                        Path(entry.job["workspacePath"])
                        / "artifacts"
                        / "process"
                        / "process-report.json"
                    ).resolve()
                ),
                "status_summary": str(report["status_summary"]),
                "gallery": report["gallery"],
                "error": None,
            }
        )
        _event(
            f"Enhanced DAT {entry.position}/{len(job_paths)}: {entry.source_label}",
            kind="batch-progress",
            phase="dat-complete",
            current=entry.position,
            total=len(job_paths),
            source_path=entry.source_label,
        )
        run_state.gpu_failures_in_a_row = 0

    def record_failure(
        position: int,
        job_path: Path,
        source_label: str,
        workflow_checkpoint: bool,
        error: Exception,
    ) -> None:
        if workflow_checkpoint:
            _checkpoint_process(job_path, status="Failed", error=str(error))
        _event(
            f"DAT {position}/{len(job_paths)} failed: {error}",
            kind="batch-progress",
            phase="dat-failed",
            current=position,
            total=len(job_paths),
            source_path=source_label,
        )
        results.append(
            {
                "job_path": str(job_path.resolve()),
                "status": "failed",
                "report_path": None,
                "status_summary": None,
                "gallery": None,
                "error": str(error),
            }
        )
        if _is_gpu_failure(error):
            run_state.gpu_failures_in_a_row += 1
            if run_state.gpu_failures_in_a_row >= MAX_GPU_FAILURES_IN_A_ROW:
                raise RuntimeError(
                    f"The graphics card failed on {MAX_GPU_FAILURES_IN_A_ROW} files in a row: {error}"
                ) from error

    def settle(entry: _PendingFinish) -> None:
        # As before the overlap, a failure while recording success (the Completed checkpoint
        # is written before the result row) marks this DAT failed and the batch continues.
        try:
            record_success(entry, entry.finish())
        except Exception as error:
            _raise_if_disk_full(error)
            record_failure(
                entry.position, entry.job_path, entry.source_label, entry.workflow_checkpoint, error
            )

    def settle_all() -> None:
        while pending:
            settle(pending.popleft())

    def stop_requested_after(position: int) -> bool:
        if not _stop_after_current_dat_requested(stop_after_current_dat_control_path):
            return False
        settle_all()  # the DATs already started are finished, not abandoned
        results.extend(_deferred_process_result(path) for path in job_paths[position:])
        _event(
            "The current DAT is finished. Finalizing processed DATs before stopping.",
            kind="stop-after-dat",
            phase="stop-after-dat",
            current=position,
            total=len(job_paths),
        )
        return True

    try:
        for position, job_path in enumerate(job_paths, start=1):
            if position > 1 and stop_requested_after(position - 1):
                break
            requested_gpu_workload_mode = _requested_gpu_workload_mode(
                gpu_workload_control_path,
                gpu_workload_mode if position == 1 else active_gpu_workload_mode,
            )
            if requested_gpu_workload_mode != active_gpu_workload_mode:
                shared_factory.set_gpu_workload_mode(requested_gpu_workload_mode)
                shared_blend_factory.set_gpu_workload_mode(requested_gpu_workload_mode)
                active_gpu_workload_mode = requested_gpu_workload_mode
            if persistent_state is not None:
                persistent_state.gpu_workload_mode = active_gpu_workload_mode
            _event(
                "Full speed is active."
                if active_gpu_workload_mode == FULL_SPEED_GPU_MODE
                else "Keep games responsive is active.",
                kind="gpu-mode-active",
                phase="gpu-mode-active",
                current=position - 1,
                total=len(job_paths),
                gpu_mode=active_gpu_workload_mode,
            )
            source_label = job_path.name
            workflow_checkpoint = False
            try:
                job = json.loads(job_path.read_text(encoding="utf-8"))
                workflow_checkpoint = isinstance(job.get("stages"), list)
                source_label = str(job.get("sourceRelativePath", job_path.name))
                _event(
                    f"Enhancing DAT {position}/{len(job_paths)}: {source_label}",
                    kind="batch-progress",
                    phase="dat-start",
                    current=position - 1,
                    total=len(job_paths),
                    source_path=source_label,
                )
                if workflow_checkpoint:
                    _checkpoint_process(job_path, status="Running")
                outcome = process_job(
                    job_path,
                    defer_finish=True,
                    model_path=model_path,
                    hdcube3_model_path=hdcube3_model_path,
                    texturedat2_model_path=texturedat2_model_path,
                    wrap_padding=wrap_padding,
                    pop_amount=pop_amount,
                    cleaner_factory=shared_factory,
                    blend_cleaner_factory=shared_blend_factory,
                    cache_root=cache_root,
                    model_sha256=model_hash,
                    hdcube3_model_sha256=hdcube3_model_hash,
                    texturedat2_model_sha256=texturedat2_model_hash,
                    policy_set=policy_set,
                    selected_variant=selected_variant,
                    gpu_workload_mode=active_gpu_workload_mode,
                    enhancement_backend_identity=backend_identity,
                    resolved_backend_name=(
                        resolved_backend.name if resolved_backend else custom_backend_name
                    ),
                    resolved_gpu_adapter=(
                        resolved_backend.display_name
                        if resolved_backend
                        else custom_backend_adapter
                    ),
                    resolved_execution_model_path=(
                        resolved_backend.execution_model_path
                        if resolved_backend
                        else custom_execution_path
                    ),
                    direct_build=direct_build,
                    custom_model_display_name=(
                        str(custom_record["display_name"])
                        if custom_model_id is not None
                        else None
                    ),
                    custom_model_execution_id=custom_model_id,
                    enhance_recipes=recipes,
                    blend_model_identity=blend_identity,
                    treatment_labels=treatment_labels,
                )
            except Exception as error:
                _raise_if_disk_full(error)
                settle_all()  # earlier DATs' outcomes come first
                record_failure(position, job_path, source_label, workflow_checkpoint, error)
                if shared_factory.initialization_error is not None:
                    raise RuntimeError(
                        "The shared GPU cleaner could not start; the remaining DATs were left ready to retry."
                    ) from shared_factory.initialization_error
                if shared_blend_factory.initialization_error is not None:
                    raise RuntimeError(
                        "The shared 50/50 GPU treatment could not start; the remaining DATs were left ready to retry."
                    ) from shared_blend_factory.initialization_error
            else:
                finish = outcome if callable(outcome) else (lambda report=outcome: report)
                # The last DAT has nothing to overlap with, so it finishes inline and visibly.
                if overlap_finishing and active_gpu_workload_mode == FULL_SPEED_GPU_MODE and position < len(job_paths):
                    future = finisher.submit(_finish_quietly, finish)
                    pending.append(
                        _PendingFinish(
                            position, job_path, job, source_label, workflow_checkpoint,
                            future.result, future.done,
                        )
                    )
                    # Record finished DATs promptly, and wait only once too many are queued.
                    while pending and (len(pending) > MAX_PENDING_FINISHES or pending[0].ready()):
                        settle(pending.popleft())
                else:
                    settle_all()
                    settle(_PendingFinish(position, job_path, job, source_label, workflow_checkpoint, finish))
            if stop_requested_after(position):
                break
        settle_all()
    finally:
        finisher.shutdown(wait=True)
    return results


def _write_process_batch_report(
    result_path: Path,
    results: list[dict[str, object]],
) -> None:
    _write_report(
        result_path,
        {
            "schema_version": 1,
            "completed_at_utc": datetime.now(timezone.utc).isoformat(),
            "results": [
                {key: value for key, value in row.items() if key != "report"}
                for row in results
            ],
        },
    )


def process_service(
    *,
    model_path: Path,
    hdcube3_model_path: Path,
    texturedat2_model_path: Path,
    wrap_padding: int = 16,
    pop_amount: float = 0.60,
    custom_model_id: str | None = None,
    custom_model_root: Path | None = None,
    enhance_recipes: object | None = None,
) -> None:
    """Serve sequential process requests for one caller-owned Enhance run."""
    # The recipes are fixed for the whole run at service start; later Models changes never apply.
    recipes = _enhance_recipes(enhance_recipes)
    persistent_state = _PersistentProcessingState()
    for line in sys.stdin:
        request = json.loads(line)
        if not isinstance(request, dict):
            raise RuntimeError("The persistent processing request must be a JSON object.")
        request_id = str(request.get("request_id") or "")
        if not request_id:
            raise RuntimeError("The persistent processing request omitted its request ID.")
        command = request.get("command")
        if command == "shutdown":
            _event(
                "Persistent processing worker stopped.",
                kind="service-stopped",
                request_id=request_id,
            )
            return
        if command != "process-many":
            raise RuntimeError(f"Unknown persistent processing command: {command!r}")
        result_path = Path(str(request["result"]))
        job_list = Path(str(request["job_list"]))
        results = process_jobs(
            _job_paths(None, job_list),
            model_path=model_path,
            hdcube3_model_path=hdcube3_model_path,
            texturedat2_model_path=texturedat2_model_path,
            wrap_padding=wrap_padding,
            pop_amount=pop_amount,
            selected_variant=str(request["variant"]),
            gpu_workload_mode=str(request["gpu_mode"]),
            gpu_workload_control_path=(
                Path(str(request["gpu_mode_control"]))
                if request.get("gpu_mode_control")
                else None
            ),
            stop_after_current_dat_control_path=(
                Path(str(request["stop_after_current_dat_control"]))
                if request.get("stop_after_current_dat_control")
                else None
            ),
            direct_build=bool(request.get("direct_build", False)),
            persistent_state=persistent_state,
            custom_model_id=custom_model_id,
            custom_model_root=custom_model_root,
            enhance_recipes=recipes,
        )
        persistent_state.release_transient_memory()
        _write_process_batch_report(result_path, results)
        _event(
            "Process batch request finished.",
            kind="request-complete",
            request_id=request_id,
        )


def _representative_preview_candidates(
    candidates: list[dict[str, object]], limit: int
) -> list[dict[str, object]]:
    """Choose exact researched blocks first, then useful and source-diverse textures."""
    selected: list[dict[str, object]] = []
    selected_keys: set[tuple[str, int]] = set()

    def add(candidate: dict[str, object]) -> None:
        key = (str(candidate["job_path"]), int(candidate["block_index"]))
        if key not in selected_keys and len(selected) < limit:
            selected.append(candidate)
            selected_keys.add(key)

    def usefulness(candidate: dict[str, object]) -> int:
        metadata = candidate["metadata"]  # type: ignore[assignment]
        width = int(metadata.get("width", 0))  # type: ignore[union-attr]
        height = int(metadata.get("height", 0))  # type: ignore[union-attr]
        minimum = min(width, height)
        maximum = max(width, height)
        score = 500 if minimum >= 256 else 420 if minimum >= 128 else 300 if minimum >= 64 else 120 if minimum >= 32 else -400
        if minimum > 0 and maximum / minimum > 8:
            score -= 250
        name = str(metadata.get("texture_name", "")).strip().lower()  # type: ignore[union-attr]
        if len(name) >= 5:
            score += 80
        if len(name) < 3 or name in {"none", "null", "blank", "dummy", "texture"} or "dummy" in name or "placeholder" in name:
            score -= 700
        return score

    def add_round_robin(pool: list[dict[str, object]]) -> None:
        grouped: dict[str, list[dict[str, object]]] = {}
        for candidate in pool:
            grouped.setdefault(str(candidate["job_path"]), []).append(candidate)
        groups = sorted(
            grouped.values(),
            key=lambda group: (
                min(int(row.get("preview_priority", 1000)) for row in group),
                str(group[0]["job_path"]).lower(),
            ),
        )
        for group in groups:
            group.sort(
                key=lambda row: (
                    int(row["preferred_order"])
                    if row.get("preferred_order") is not None
                    else 1_000_000,
                    -usefulness(row),
                    int(row["block_index"]),
                )
            )
        position = 0
        while len(selected) < limit:
            advanced = False
            for group in groups:
                if position < len(group):
                    add(group[position])
                    advanced = True
                if len(selected) >= limit:
                    break
            if not advanced:
                break
            position += 1

    preferred = [candidate for candidate in candidates if candidate.get("preferred_order") is not None]
    add_round_robin(preferred)
    represented_jobs = {str(candidate["job_path"]) for candidate in selected}
    remaining = [
        candidate for candidate in candidates
        if (str(candidate["job_path"]), int(candidate["block_index"])) not in selected_keys
    ]
    add_round_robin(
        [candidate for candidate in remaining if str(candidate["job_path"]) not in represented_jobs]
    )
    add_round_robin(remaining)
    return selected


def _group_candidates_by_job(
    candidates: list[dict[str, object]],
) -> list[list[dict[str, object]]]:
    grouped: dict[str, list[dict[str, object]]] = {}
    for candidate in candidates:
        grouped.setdefault(str(candidate["job_path"]), []).append(candidate)
    return list(grouped.values())


def preview_appearances(
    job_paths: list[Path],
    output_root: Path,
    *,
    model_path: Path,
    hdcube3_model_path: Path | None = None,
    texturedat2_model_path: Path | None = None,
    limit: int = 10,
    wrap_padding: int = 16,
    pop_amount: float = 0.60,
    cleaner_factory: object | None = None,
    blend_cleaner_factory: object | None = None,
    cache_root: Path | None = None,
    gpu_backend: str = "auto",
    directml_model_path: Path | None = None,
    hdcube3_directml_model_path: Path | None = None,
    texturedat2_directml_model_path: Path | None = None,
    directml_device_id: int | None = None,
    custom_model_id: str | None = None,
    custom_model_root: Path | None = None,
    exact_samples: bool = False,
    model_recipe: str | None = None,
    selected_variant: str | None = None,
    enhance_recipes: object | None = None,
) -> dict[str, object]:
    """Build a small all-appearance comparison while seeding the full-run cache."""

    if limit <= 0:
        raise ValueError("Appearance preview limit must be positive")
    recipes = _enhance_recipes(enhance_recipes)
    if not recipes.is_default and (model_recipe is not None or custom_model_id is not None):
        raise ValueError("Enhance recipes cannot be combined with another model selection.")
    if selected_variant is not None:
        from .approved_pack import VARIANTS
        if not exact_samples or selected_variant not in VARIANTS:
            raise ValueError("A selected appearance is supported only for exact comparison samples.")
    project_root = Path(__file__).resolve().parents[2]
    custom_backend_identity: str | None = None
    if model_recipe is not None:
        if custom_model_id is not None or cleaner_factory is not None or blend_cleaner_factory is not None or not exact_samples:
            raise ValueError("Recipe comparison requires exact samples and no competing model selection.")
        from .model_recipes import (
            BUILT_IN_SHORT_NAMES, BUILT_INS, ModelRecipe, resolve_enhance_treatment, resolve_recipe,
        )
        if read_settings(project_root, gpu_backend)[0] == "directml":
            # GitHub #5: Compare Models built CUDA cleaners on DirectML installs; use Enhance's resolver.
            from .upscale import resolve_pbrify_backend
            dml_backend = resolve_pbrify_backend(
                model_path, backend=gpu_backend,
                directml_model_path=directml_model_path, directml_device_id=directml_device_id,
            )
            directml_hd, directml_td = _directml_blend_model_paths(project_root)
            treatment = resolve_enhance_treatment(
                ModelRecipe.from_json(model_recipe), dml_backend, project_root=project_root,
                source_paths={BUILT_IN_SHORT_NAMES[row[0]]: project_root / row[3] for row in BUILT_INS},
                directml_paths={
                    "pbrify": dml_backend.execution_model_path,
                    "hdcube3": hdcube3_directml_model_path or directml_hd,
                    "texturedat2": texturedat2_directml_model_path or directml_td,
                },
                custom_model_root=custom_model_root,
            )
            cleaner_factory = treatment.factory
            custom_backend_identity = f"model-recipe-v1-{dml_backend.cache_identity}-{treatment.model_identity}"
        else:
            model_path, custom_backend_identity, cleaner_factory = resolve_recipe(
                ModelRecipe.from_json(model_recipe), project_root, custom_model_root,
                device_id=int(os.environ.get("FFXI_TEXTURE_FOUNDRY_CUDA_DEVICE_ID", "0")),
            )
        hdcube3_model_path = texturedat2_model_path = model_path
        blend_cleaner_factory = cleaner_factory
    if custom_model_id is not None:
        if cleaner_factory is not None or blend_cleaner_factory is not None:
            raise ValueError("A Custom Model cannot be combined with an injected cleaner.")
        from .custom_models import (
            CustomModelRegistry,
            create_custom_model_cleaner,
            custom_model_cache_identity,
        )

        custom_record, custom_path = CustomModelRegistry(custom_model_root).require_executable(
            custom_model_id
        )
        model_path = custom_path
        hdcube3_model_path = custom_path
        texturedat2_model_path = custom_path
        custom_engine = read_settings(project_root, gpu_backend)[0]
        custom_backend_identity = custom_model_cache_identity(custom_record, custom_engine)
        custom_cleaner: object | None = None

        def cleaner_factory(_path: Path) -> object:
            nonlocal custom_cleaner
            if custom_cleaner is None:
                custom_cleaner = create_custom_model_cleaner(
                    custom_model_id,
                    root=custom_model_root,
                    gpu_workload_mode=FULL_SPEED_GPU_MODE,
                    device_id=directml_device_id if custom_engine == "directml" else None,
                    engine=custom_engine,
                )
            return custom_cleaner

        blend_cleaner_factory = cleaner_factory
    if not model_path.is_file():
        raise FileNotFoundError(f"PBRify model is missing: {model_path}")
    hdcube3_model_path = hdcube3_model_path or (
        model_path if cleaner_factory is not None else
        project_root / "models" / "character-upscaler-detour" / "4xHDcube3_500k.pth"
    )
    texturedat2_model_path = texturedat2_model_path or (
        model_path if cleaner_factory is not None else
        project_root / "models" / "character-upscaler-detour" / "4xTextureDAT2_otf.safetensors"
    )
    source_model_paths = {
        "pbrify": model_path, "hdcube3": hdcube3_model_path, "texturedat2": texturedat2_model_path,
    }
    cache_root = (
        cache_root.resolve()
        if cache_root is not None
        else project_root / "work" / "cache" / "cleaner-v1"
    )
    model_hash = _sha256(model_path)
    candidates: list[dict[str, object]] = []
    for job_path in job_paths:
        job_path = job_path.resolve()
        job = json.loads(job_path.read_text(encoding="utf-8"))
        source = Path(job["sourceDatPath"]).resolve()
        if _sha256(source) != str(job["sourceSha256"]).lower():
            raise RuntimeError(f"The source DAT changed before appearance preview: {source}")
        workspace = Path(job["workspacePath"]).resolve()
        analysis_path = Path(
            job.get("analysisReportPath")
            or workspace / "artifacts" / "analysis-report.json"
        ).resolve()
        if not analysis_path.is_file():
            continue
        analysis = json.loads(analysis_path.read_text(encoding="utf-8"))
        if not analysis.get("analysis_succeeded") or not analysis.get("process_allowed"):
            continue
        preferred_blocks = {
            int(block_index): order
            for order, block_index in enumerate(job.get("previewBlockIndices") or [])
        }
        preview_priority = int(job.get("previewPriority", 1000))
        for eligible in analysis.get("categories", {}).get("eligible", []):
            block_index = int(eligible["block_index"])
            candidates.append(
                {
                    "job_path": str(job_path),
                    "job": job,
                    "workspace": workspace,
                    "source": source,
                    "source_hash": str(job["sourceSha256"]).lower(),
                    "source_size": int(analysis.get("source_size", source.stat().st_size)),
                    "source_mtime_ns": int(analysis.get("source_mtime_ns", source.stat().st_mtime_ns)),
                    "block_index": block_index,
                    "metadata": eligible,
                    "eligible": eligible,
                    "preview_priority": preview_priority,
                    "preferred_order": preferred_blocks.get(block_index),
                }
            )
    if exact_samples:
        # Custom Models comparisons use only the named blocks, in manifest order.
        # Never quietly replace an unavailable sample with a different texture.
        selected = []
        for job_path in job_paths:
            job = json.loads(job_path.read_text(encoding="utf-8"))
            requested = job.get("previewBlockIndices") or []
            if not requested or len(requested) != len(set(requested)):
                raise ValueError("The comparison sample selection is missing or duplicated.")
            expected_names = job.get("previewTextureNames") or []
            if len(expected_names) != len(requested):
                raise ValueError("The comparison sample names are missing.")
            for position, block in enumerate(requested):
                matches = [c for c in candidates if c["job_path"] == str(job_path.resolve())
                           and c["block_index"] == block]
                if len(matches) != 1:
                    raise ValueError(f"Comparison sample unavailable: {job['sourceRelativePath']} block {block}")
                actual_name = " ".join(str(matches[0]["metadata"]["texture_name"]).split())
                if actual_name != expected_names[position]:
                    raise ValueError(f"Comparison sample changed: {job['sourceRelativePath']} block {block}")
                selected.append(matches[0])
        if len(selected) != limit:
            raise ValueError("The comparison sample count does not match the curated set.")
    else:
        selected = _representative_preview_candidates(candidates, limit)
    if not selected:
        raise RuntimeError("No scanned enhanceable textures are available for appearance preview")

    for group in _group_candidates_by_job(selected):
        first = group[0]
        extracted_root = Path(first["workspace"]) / "artifacts" / "extracted"
        manifest = _ensure_extracted_textures(
            Path(first["source"]),
            extracted_root,
            [candidate["eligible"] for candidate in group],
            str(first["source_hash"]),
            int(first["source_size"]),
            int(first["source_mtime_ns"]),
        )
        metadata_by_index = {
            int(row["block_index"]): row for row in manifest["textures"]
        }
        for candidate in group:
            block_index = int(candidate["block_index"])
            metadata = metadata_by_index.get(block_index)
            if metadata is None:
                raise RuntimeError(
                    f"Appearance preview extraction is missing block {block_index}"
                )
            candidate["extracted_root"] = extracted_root
            candidate["metadata"] = metadata

    backend_identity = custom_backend_identity or "injected-test-v1"
    resolved_backend = None
    recipe_identities: tuple[str, str] | None = None
    if cleaner_factory is None:
        from .upscale import create_pbrify_cleaner, resolve_pbrify_backend

        resolved_backend = resolve_pbrify_backend(
            model_path,
            backend=gpu_backend,
            directml_model_path=directml_model_path,
            directml_device_id=directml_device_id,
        )
        backend_identity = resolved_backend.cache_identity

        if not recipes.is_default:
            # The recipe decides which cleaner each existing treatment group uses; nothing else forks.
            directml_hd, directml_td = _directml_blend_model_paths(project_root)
            environment, everything_else = _resolve_recipe_treatments(
                recipes,
                resolved_backend,
                project_root=project_root,
                source_paths=source_model_paths,
                directml_paths={
                    "pbrify": resolved_backend.execution_model_path,
                    "hdcube3": hdcube3_directml_model_path or directml_hd,
                    "texturedat2": texturedat2_directml_model_path or directml_td,
                },
                custom_model_root=custom_model_root,
            )
            cleaner_factory, blend_cleaner_factory = environment.factory, everything_else.factory
            recipe_identities = (environment.model_identity, everything_else.model_identity)
        else:
            def cleaner_factory(_path: Path) -> object:
                return create_pbrify_cleaner(resolved_backend)
            if resolved_backend.name == "vulkan":
                from .upscale import create_vulkan_blend50_cleaner
                from .ncnn_vulkan import validate_source_weights
                validate_source_weights(project_root, {"hdcube3": hdcube3_model_path, "texturedat2": texturedat2_model_path})

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_vulkan_blend50_cleaner(resolved_backend)
            elif resolved_backend.name == "directml":
                default_hd_dml, default_td_dml = _directml_blend_model_paths(project_root)
                hdcube3_model_path = hdcube3_directml_model_path or default_hd_dml
                texturedat2_model_path = texturedat2_directml_model_path or default_td_dml
                from .upscale import create_directml_blend50_cleaner

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_directml_blend50_cleaner(
                        hdcube3_model_path,
                        texturedat2_model_path,
                        device_id=resolved_backend.device_id or 0,
                    )
            else:
                from .upscale import create_blend50_cleaner

                def blend_cleaner_factory(_path: Path) -> object:
                    return create_blend50_cleaner(
                        hdcube3_model_path,
                        texturedat2_model_path,
                        device_id=resolved_backend.device_id or 0,
                    )
    elif not recipes.is_default:
        raise ValueError("Enhance recipes require the production GPU backend, not an injected cleaner.")
    elif blend_cleaner_factory is None:
        blend_cleaner_factory = cleaner_factory
    if not hdcube3_model_path.is_file():
        raise FileNotFoundError(f"HDCube3 model is missing: {hdcube3_model_path}")
    if not texturedat2_model_path.is_file():
        raise FileNotFoundError(f"TextureDAT2 model is missing: {texturedat2_model_path}")
    hdcube3_model_hash = _sha256(hdcube3_model_path)
    texturedat2_model_hash = _sha256(texturedat2_model_path)
    blend_model_identity = hashlib.sha256(
        (
            f"hdcube3={hdcube3_model_hash}\ntexturedat2={texturedat2_model_hash}"
            "\nblend-rgb=0.5,0.5\nalpha=source-lanczos"
        ).encode("utf-8")
    ).hexdigest()
    if recipe_identities is not None:
        model_hash, blend_model_identity = recipe_identities
    from .m2_pack import (
        _resize_rgba_preserving_hidden_rgb,
        refine_4x_masters,
    )

    cleaners: dict[str, object] = {}

    def cleaner_for(treatment: str) -> object:
        if treatment not in cleaners:
            factory = cleaner_factory if treatment == PBRIFY_V4_TREATMENT else blend_cleaner_factory
            cleaners[treatment] = factory(model_path)  # type: ignore[operator]
        return cleaners[treatment]
    policy_set = load_policy_set()
    original_root = output_root / "original"
    current_root = output_root / "current-2x"
    current_3x_root = output_root / "current-3x"
    current_4x_single_root = output_root / "current-4x-single"
    current_4x_root = output_root / "current-4x"
    for directory in (original_root / "textures", current_root / "textures"):
        directory.mkdir(parents=True, exist_ok=True)
    current_3x_root.mkdir(parents=True, exist_ok=True)
    current_4x_single_root.mkdir(parents=True, exist_ok=True)
    current_4x_root.mkdir(parents=True, exist_ok=True)
    manifest_rows: list[dict[str, object]] = []
    cache_hits = 0
    cleaned_count = 0
    refined_cache_hits = 0
    refined_count = 0
    preview_rows: list[dict[str, object]] = []
    for sample_index, candidate in enumerate(selected):
        metadata = candidate["metadata"]
        eligible = candidate["eligible"]
        block_index = int(candidate["block_index"])
        source_png = Path(candidate["extracted_root"]) / str(metadata["output_file"])
        width = int(metadata["width"])
        height = int(metadata["height"])
        source_hash = _sha256(source_png)
        policy_id = str(eligible.get("policy_id") or FAITHFUL_PROFILE_ID)
        policy_version = int(eligible.get("policy_version") or 1)
        job = candidate["job"]
        treatment_route = route_texture_treatment(
            metadata.get("texture_name"),
            is_world_area=bool(job.get("isWorldArea")),
            is_furniture_or_world_object=bool(job.get("isFurnitureOrWorldObject")),
        )
        treatment_model_identity = (
            model_hash
            if treatment_route.treatment == PBRIFY_V4_TREATMENT
            else blend_model_identity
        )
        cache_key = _cleaner_cache_key(
            source_hash,
            treatment_model_identity,
            wrap_padding,
            backend_identity=backend_identity,
            policy_id=policy_id,
            policy_version=policy_version,
            treatment=treatment_route.treatment,
        )
        cache_png = cache_root / cache_key[:2] / f"{cache_key}.png"
        expected_4x = (width * 4, height * 4)
        preview_rows.append(
            {
                "sample_index": sample_index,
                "candidate": candidate,
                "metadata": metadata,
                "eligible": eligible,
                "block_index": block_index,
                "source_png": source_png,
                "source_hash": source_hash,
                "policy_id": policy_id,
                "policy_version": policy_version,
                "job": job,
                "treatment_route": treatment_route,
                "treatment_model_identity": treatment_model_identity,
                "cache_png": cache_png,
                "expected_4x": expected_4x,
            }
        )

    # Keep preview's first pass aligned with cumulative Enhance: select the same treatment
    # groups and let the cleaner apply its equal-dimension grouping inside each group. The
    # cache identity intentionally remains unchanged, so a preview-produced entry must be the
    # exact production entry for the same source and route.
    missing_clean = [
        row
        for row in preview_rows
        if not _valid_png(Path(row["cache_png"]), row["expected_4x"])
    ]
    cache_hits = len(preview_rows) - len(missing_clean)
    for treatment in (PBRIFY_V4_TREATMENT, BLEND50_TREATMENT):
        treatment_rows = [
            row for row in missing_clean
            if row["treatment_route"].treatment == treatment
        ]
        for start in range(0, len(treatment_rows), CLEANER_GROUP_IMAGES):
            group = treatment_rows[start : start + CLEANER_GROUP_IMAGES]
            cleaner = cleaner_for(treatment)
            opened = [Image.open(Path(row["source_png"])).convert("RGBA") for row in group]
            try:
                if hasattr(cleaner, "upscale_images"):
                    cleaned_images = cleaner.upscale_images(  # type: ignore[union-attr]
                        opened, wrap_padding=wrap_padding
                    )
                else:
                    cleaned_images = [
                        cleaner.upscale_image(image, wrap_padding=wrap_padding)  # type: ignore[union-attr]
                        for image in opened
                    ]
            finally:
                for image in opened:
                    image.close()
            for row, cleaned in zip(group, cleaned_images, strict=True):
                if cleaned.size != row["expected_4x"]:
                    raise RuntimeError(
                        f"Cleaner returned {cleaned.size} for preview block {row['block_index']}; "
                        f"expected {row['expected_4x']}"
                    )
                _save_png_atomic(cleaned, Path(row["cache_png"]))
                cleaned_count += 1

    # Refined 4x uses the same grouped second-pass helper as production Enhance. Refined cache
    # keys are computed only after the grouped first pass has established the shared cleaned
    # master, preserving the existing identity and alpha/resizing behavior.
    for row in preview_rows:
        row["cleaned_hash"] = _sha256(Path(row["cache_png"]))
        refined_key = _refined_4x_cache_key(
            str(row["source_hash"]),
            str(row["cleaned_hash"]),
            str(row["treatment_model_identity"]),
            wrap_padding,
            backend_identity=backend_identity,
            treatment=row["treatment_route"].treatment,
        )
        row["refined_cache_png"] = (
            cache_root
            / REFINED_FOUR_X_RECIPE
            / refined_key[:2]
            / f"{refined_key}.png"
        )

    comparison_variant = selected_variant or "palette-4x-single"
    comparison_uses_refinement = comparison_variant in {"palette-4x", "color-pop-4x"}
    missing_refined = [] if not comparison_uses_refinement else [
        row
        for row in preview_rows
        if not _valid_png(Path(row["refined_cache_png"]), row["expected_4x"])
    ]
    refined_cache_hits = 0 if not comparison_uses_refinement else len(preview_rows) - len(missing_refined)
    for treatment in (PBRIFY_V4_TREATMENT, BLEND50_TREATMENT):
        treatment_rows = [
            row for row in missing_refined
            if row["treatment_route"].treatment == treatment
        ]
        for start in range(0, len(treatment_rows), CLEANER_GROUP_IMAGES):
            group = treatment_rows[start : start + CLEANER_GROUP_IMAGES]
            cleaner = cleaner_for(treatment)
            pairs: list[tuple[Image.Image, Image.Image]] = []
            opened: list[Image.Image] = []
            for row in group:
                source_image = Image.open(Path(row["source_png"])).convert("RGBA")
                cleaned_image = Image.open(Path(row["cache_png"])).convert("RGBA")
                opened.extend([source_image, cleaned_image])
                pairs.append((source_image, cleaned_image))
            try:
                refined_images = refine_4x_masters(
                    pairs, cleaner, wrap_padding=wrap_padding
                )
            finally:
                for image in opened:
                    image.close()
            for row, refined in zip(group, refined_images, strict=True):
                if refined.size != row["expected_4x"]:
                    raise RuntimeError(
                        f"Refine returned {refined.size} for preview block {row['block_index']}; "
                        f"expected {row['expected_4x']}"
                    )
                _save_png_atomic(refined, Path(row["refined_cache_png"]))
                refined_count += 1

    if exact_samples:
        # Models comparisons use one shared appearance. Inference always produces the
        # native 4x master; Double performs the established second cleaner pass, and
        # format-fit reduction plus color treatment happen afterward exactly as they do
        # for selected production outputs.
        from .approved_pack import requested_scale
        from .color_pop import (
            _review_replacement_fits,
            _save_rgb_preview,
            _write_selected_treatment,
        )
        from .m2_pack import _resize_rgba_preserving_hidden_rgb

        requested = requested_scale(comparison_variant)
        enhanced = comparison_variant.startswith("color-pop")
        review_root = output_root / "review"
        review_rows = []
        for row in preview_rows:
            index = int(row["sample_index"])
            metadata = row["metadata"]
            width = int(metadata["width"])
            height = int(metadata["height"])
            texture_format = str(metadata["texture_format"])
            fitting = [
                scale for scale in range(requested, 0, -1)
                if _review_replacement_fits(width * scale, height * scale, texture_format)
            ]
            if not fitting:
                raise RuntimeError(f"No comparison output scale fits sample {index}")
            actual_scale = fitting[0]
            materialized_scale = max(2, actual_scale)
            name = f"{index:04d}_sample.png"
            original_preview = review_root / "rgb-preview" / "original" / name
            selected_output = review_root / "selected" / name
            selected_preview = review_root / "rgb-preview" / "selected" / name
            master_path = Path(row["refined_cache_png"] if comparison_uses_refinement else row["cache_png"])
            prepared_master = master_path
            if materialized_scale != 4:
                prepared_master = review_root / "prepared" / f"{materialized_scale}x" / name
                with Image.open(master_path) as master:
                    resized = _resize_rgba_preserving_hidden_rgb(
                        master.convert("RGBA"),
                        (width * materialized_scale, height * materialized_scale),
                    )
                _save_png_atomic(resized, prepared_master)
            with Image.open(Path(row["source_png"])) as source:
                original = source.convert("RGBA")
            _save_rgb_preview(original, original_preview)
            selected_size = _write_selected_treatment(
                original, prepared_master, selected_output, selected_preview,
                enhanced=enhanced, block_index=index, scale=materialized_scale,
                pop_amount=pop_amount, blur_radius=None,
            )
            expected_size = (width * materialized_scale, height * materialized_scale)
            if selected_size != expected_size:
                raise RuntimeError(
                    f"Comparison sample {index} is {selected_size}; expected {expected_size}"
                )
            review_rows.append({
                "block_index": index,
                "texture_name": f"{str(metadata['texture_name']).strip()} · {row['job']['sourceRelativePath']}",
                "texture_format": texture_format,
                "source_width": width,
                "source_height": height,
                "selected_variant": comparison_variant,
                "requested_scale": requested,
                "actual_scale": actual_scale,
                "materialized_scale": materialized_scale,
                "four_x_supported": _review_replacement_fits(width * 4, height * 4, texture_format),
                "three_x_supported": _review_replacement_fits(width * 3, height * 3, texture_format),
                "original_preview": str(original_preview.resolve()),
                "selected_output": str(selected_output.resolve()),
                "selected_preview": str(selected_preview.resolve()),
                "texture_treatment": row["treatment_route"].treatment,
                "texture_treatment_reason": row["treatment_route"].reason,
            })
        review_path = review_root / "report.json"
        _write_report(review_path, {"selected_variant": comparison_variant, "textures": review_rows})
        report = {"schema_version": 1, "status": "completed", "sample_count": len(review_rows),
                  "new_clean_count": cleaned_count, "cache_hit_count": cache_hits,
                  "new_refine_count": refined_count, "refine_cache_hit_count": refined_cache_hits,
                  "review_report": str(review_path.resolve()), "gallery": "",
                  "custom_model_id": custom_model_id, "enhancement_backend_identity": backend_identity}
        _write_report(output_root / "appearance-preview-report.json", report)
        return report

    for row in preview_rows:
        metadata = row["metadata"]
        eligible = row["eligible"]
        sample_index = int(row["sample_index"])
        block_index = int(row["block_index"])
        source_png = Path(row["source_png"])
        width = int(metadata["width"])
        height = int(metadata["height"])
        cache_png = Path(row["cache_png"])
        refined_cache_png = Path(row["refined_cache_png"])

        output_name = f"{sample_index:04d}_sample.png"
        original_target = original_root / "textures" / output_name
        two_x_target = current_root / "textures" / output_name
        three_x_target = current_3x_root / output_name
        single_four_x_target = current_4x_single_root / output_name
        four_x_target = current_4x_root / output_name
        _materialize_cached_file(source_png, original_target)
        if comparison_uses_refinement:
            _materialize_cached_file(refined_cache_png, four_x_target)
        _materialize_cached_file(cache_png, single_four_x_target)
        with Image.open(cache_png) as master:
            two_x = _resize_rgba_preserving_hidden_rgb(master, (width * 2, height * 2))
            three_x = _resize_rgba_preserving_hidden_rgb(master, (width * 3, height * 3))
        _save_png_atomic(two_x, two_x_target)
        _save_png_atomic(three_x, three_x_target)
        manifest_rows.append(
            {
                **metadata,
                "block_index": sample_index,
                "texture_name": (
                    f"{str(metadata['texture_name']).strip()} · {row['job']['sourceRelativePath']}"
                ),
                "output_file": f"textures/{output_name}",
                "asset_class": str(eligible.get("asset_class") or "zone-material"),
                "classification_source": str(eligible.get("classification_source") or ""),
                "classification_confidence": str(eligible.get("classification_confidence") or ""),
                "policy_id": row["policy_id"],
                "policy_version": row["policy_version"],
                "policy_label": str(
                    eligible.get("policy_label")
                    or policy_set.profiles[FAITHFUL_PROFILE_ID].label
                ),
                "policy_action": "enhance",
                "policy_reason": str(eligible.get("policy_reason") or ""),
                "creative_enabled": False,
                "texture_treatment": row["treatment_route"].treatment,
                "texture_treatment_reason": row["treatment_route"].reason,
            }
        )

    manifest = {"texture_count": len(manifest_rows), "textures": manifest_rows}
    _write_report(original_root / "manifest.json", manifest)
    _write_report(current_root / "manifest.json", manifest)
    from .color_pop import generate_color_pop_bakeoff

    review_root = output_root / "review"
    gallery = generate_color_pop_bakeoff(
        original_root,
        current_root,
        current_4x_root if comparison_uses_refinement else None,
        review_root,
        three_x_dir=current_3x_root,
        single_four_x_dir=current_4x_single_root,
        block_indices=list(range(len(manifest_rows))),
        pop_amount=pop_amount,
        title="Choose the full-run appearance",
    )
    report = {
        "schema_version": 1,
        "status": "completed",
        "sample_count": len(manifest_rows),
        "new_clean_count": cleaned_count,
        "cache_hit_count": cache_hits,
        "new_refine_count": refined_count,
        "refine_cache_hit_count": refined_cache_hits,
        "restoration_recipe": REFINED_FOUR_X_RECIPE,
        "model_recipe_id": recipes.identity,
        "pbrify_model_sha256": model_hash,
        "hdcube3_model_sha256": hdcube3_model_hash,
        "texturedat2_model_sha256": texturedat2_model_hash,
        "gallery": str(gallery.resolve()),
        "review_report": str((review_root / "report.json").resolve()),
    }
    if custom_model_id is not None:
        report["enhancement_backend_identity"] = backend_identity
        report["custom_model_id"] = custom_model_id
        report["custom_model_name"] = str(custom_record["display_name"])
    _write_report(output_root / "appearance-preview-report.json", report)
    _event(
        f"Appearance preview ready: {len(manifest_rows)} textures, "
        f"{cleaned_count} newly cleaned, {cache_hits} cache hits; "
        f"{refined_count} refined 4x, {refined_cache_hits} refined cache hits.",
        kind="complete",
    )
    return report


def compact_build_output_root(workspace: Path, variant: str) -> Path:
    from .approved_pack import compact_variant_root

    return workspace / "b" / compact_variant_root(variant)


def build_job(
    job_path: Path,
    *,
    variant: str,
    texconv_path: Path | None = None,
    encoder: object | None = None,
    direct_build: bool = False,
    texconv_sha256: str | None = None,
) -> dict[str, object]:
    """Build one prepared variant and refuse completion unless every guard passes."""
    from .approved_pack import VARIANTS, build_approved_packs, requested_scale

    if variant not in VARIANTS:
        raise ValueError(f"Unknown build variant: {variant}")

    job_path = job_path.resolve()
    job = json.loads(job_path.read_text(encoding="utf-8"))
    source = Path(job["sourceDatPath"]).resolve()
    game_root = Path(job["gameRootPath"]).resolve()
    workspace = Path(job["workspacePath"]).resolve()
    project_root = Path(__file__).resolve().parents[2]
    texconv_path = (
        texconv_path.resolve()
        if texconv_path is not None
        else project_root / "tools" / "texconv.exe"
    )
    decisions_path = Path(
        job.get("reviewDecisionsPath")
        or workspace / "artifacts" / "review-decisions.json"
    ).resolve()
    process_report_path = Path(
        job.get("processReportPath")
        or workspace / "artifacts" / "process" / "process-report.json"
    ).resolve()

    if not direct_build and not decisions_path.is_file():
        raise RuntimeError("Save Review choices before Build.")
    if not process_report_path.is_file():
        raise RuntimeError("The completed Process report is missing.")
    if not texconv_path.is_file():
        raise FileNotFoundError(f"DirectXTex texconv is missing: {texconv_path}")

    process_report = json.loads(process_report_path.read_text(encoding="utf-8"))
    if process_report.get("status") != "completed":
        raise RuntimeError("Process must be completed before Build.")
    source_hash = str(process_report.get("source_sha256", "")).lower()
    source_size = int(process_report.get("source_size", -1))
    source_mtime_ns = int(process_report.get("source_mtime_ns", -1))
    if (source_hash != str(job["sourceSha256"]).lower() or len(source_hash) != 64 or
            source_size < 0 or source_mtime_ns < 0):
        raise RuntimeError("The saved Process report does not contain an authoritative source snapshot.")
    _event("Checking the original DAT metadata before building…")
    source_size, source_mtime_ns = _verify_source_snapshot(
        source, source_hash, source_size, source_mtime_ns,
        "The source DAT changed after processing; build refused.",
    )
    if process_report.get("restoration_recipe") != REFINED_FOUR_X_RECIPE:
        raise RuntimeError("Process output predates the routed restoration recipe.")
    direct_rows: list[dict[str, object]] | None = None
    if direct_build:
        direct_rows = list(process_report.get("textures", []))
        direct_indices = [int(row["block_index"]) for row in direct_rows]
        if len(direct_indices) != len(set(direct_indices)):
            raise RuntimeError("Prepared texture outputs contain duplicate block indices.")
        if not direct_indices:
            raise RuntimeError("Process prepared no textures for Build.")
        if process_report.get("selected_variant") != variant:
            raise RuntimeError("Process prepared a different appearance than Build requested.")
        review_indices = set(direct_indices)
        included_indices = set(direct_indices)
        review_root = process_report_path.parent / "selected"
    else:
        review_report_path = Path(str(process_report.get("review_report", ""))).resolve()
        if not review_report_path.is_file():
            raise RuntimeError("The reviewed image report is missing.")
        review_root = review_report_path.parent
        review_report = json.loads(review_report_path.read_text(encoding="utf-8"))
        review_indices = {int(row["block_index"]) for row in review_report["textures"]}

        decisions = json.loads(decisions_path.read_text(encoding="utf-8"))
        decision_rows = list(decisions.get("textures", []))
        decision_indices = [int(row["block_index"]) for row in decision_rows]
        if len(decision_indices) != len(set(decision_indices)):
            raise RuntimeError("Review choices contain duplicate block indices.")
        if set(decision_indices) != review_indices:
            raise RuntimeError("Review choices do not exactly cover the processed texture set.")
        included_indices = {
            int(row["block_index"]) for row in decision_rows if bool(row.get("included"))
        }
        if not included_indices:
            raise RuntimeError("Review excluded every texture; there is nothing to build.")
        if int(decisions.get("included_texture_count", -1)) != len(included_indices):
            raise RuntimeError("Review choice totals do not match the included textures.")

    definition = VARIANTS[variant]
    scale = requested_scale(variant)
    if scale == 3 and not direct_build:
        report_field = str(definition["report_field"])
        missing_blocks = []
        for row in review_report["textures"]:
            block_index = int(row["block_index"])
            if block_index not in included_indices:
                continue
            raw = row.get(report_field)
            if not isinstance(raw, str) or not raw.strip() or not Path(raw).is_file():
                missing_blocks.append(block_index)
        if missing_blocks:
            raise RuntimeError(
                f"3x review assets are missing for {len(missing_blocks)} textures. "
                "Use the project-wide Enhance action to prepare current review choices "
                "from finished work."
            )
    treatment = "Enhanced color" if variant.startswith("color-pop") else "Standard color"
    _event(
        f"Building {len(included_indices)} approved textures at {scale}x…"
    )
    output_root = compact_build_output_root(workspace, variant)
    build_arguments: dict[str, object] = {
        "approved_indices": included_indices,
        "variants": [variant],
        "prepared_rows": direct_rows,
        "texconv_sha256": texconv_sha256,
        "source_sha256": source_hash,
        "post_write_verify": not direct_build,
    }
    pending_intents = list(job.get("pendingTextureIntents") or [])
    if any(not bool(intent.get("keepOriginal")) for intent in pending_intents):
        raise RuntimeError("Build received an unsupported non-Keep-original texture intent.")
    keep_original_indices = [int(intent["blockIndex"]) for intent in pending_intents]
    if len(keep_original_indices) != len(set(keep_original_indices)):
        raise RuntimeError("Build received duplicate Keep-original texture intents.")
    # Textures the graphics card could not hold stayed original in Process; the rest of the DAT is built.
    keep_original_indices += sorted(
        {int(row["block_index"]) for row in process_report.get("kept_original_for_gpu_memory") or []}
        - set(keep_original_indices))
    build_arguments["keep_original_indices"] = keep_original_indices
    if encoder is not None:
        build_arguments["encoder"] = encoder
    full_report = build_approved_packs(
        source,
        game_root,
        review_root,
        output_root,
        texconv_path,
        **build_arguments,
    )
    pack = full_report["packs"][variant]
    validation = pack["validation"]
    validation_summary = {
        "untouched_blocks_byte_exact": bool(validation["untouched_blocks_byte_exact"]),
        "gate_zero_b_passed": bool(validation["gate_0b_still_passes"]),
        "alpha_exact_after_quantization": bool(validation["alpha_integrity"]["exact_match"]),
        "all_replacements_single_mip": bool(validation["decoded_rgb"]["all_single_mip"]),
        "decoded_replacement_count": int(validation["decoded_rgb"]["textures_checked"]),
        "post_write_texture_count": int(pack["decoded_texture_count"]),
    }
    if not all(
        validation_summary[key]
        for key in (
            "untouched_blocks_byte_exact",
            "gate_zero_b_passed",
            "alpha_exact_after_quantization",
            "all_replacements_single_mip",
        )
    ):
        raise RuntimeError("A required post-build validation did not pass.")

    status_summary = (
        f"Built {treatment} {scale}x: {len(included_indices)} textures, "
        f"{int(pack['output_bytes']):,} bytes. All validations passed."
    )
    fallback_count = int(pack.get("fallback_texture_count", 0))
    if fallback_count:
        status_summary += (
            f" {fallback_count} texture{'s' if fallback_count != 1 else ''} used the "
            "largest lower scale that fit the DAT format."
        )
    report = {
        "schema_version": 1,
        "status": "completed",
        "completed_at_utc": datetime.now(timezone.utc).isoformat(),
        "variant": variant,
        "scale": scale,
        "treatment": treatment,
        "restoration_recipe": REFINED_FOUR_X_RECIPE,
        "alpha_recipe": pack["alpha_recipe"],
        "model_recipe_id": str(process_report.get("model_recipe_id") or DEFAULT_RECIPE_IDENTITY),
        "encoder": pack.get("encoder"),
        "policy_mode": (process_report.get("policy_routing") or {}).get("selection_policy"),
        "policy_profile_sha256": (process_report.get("policy_routing") or {}).get("profile_set_sha256"),
        "source_dat": str(source),
        "source_relative_path": full_report["source_relative_path"],
        "source_sha256": source_hash,
        "source_sha256_after_build": source_hash,
        "source_size": source_size,
        "source_mtime_ns": source_mtime_ns,
        "source_hash_matches": True,
        "included_texture_count": len(included_indices),
        "excluded_texture_count": len(review_indices - included_indices),
        "fallback_texture_count": fallback_count,
        "pack_name": pack["pack_name"],
        "pack_root": str((output_root / "xipivot" / str(pack["pack_name"])).resolve()),
        "output_dat": pack["output_dat"],
        "output_bytes": pack["output_bytes"],
        "output_sha256": pack["output_sha256"],
        "replaced_texture_count": pack["replaced_texture_count"],
        "validation_passed": True,
        "validation": validation_summary,
        "full_report": str((output_root / "approved-pack-report.json").resolve()),
        "installation_performed": False,
        "status_summary": status_summary,
    }
    variant_report_path = output_root / "build-report.json"
    latest_report_path = workspace / "artifacts" / "build" / "build-report.json"
    _write_report(variant_report_path, report)
    _write_report(latest_report_path, report)
    _event(status_summary, kind="complete")
    return report


def _default_build_workers() -> int:
    """Pick a build concurrency that suits this machine.

    Build is CPU-bound (DXT encoding via texconv plus DAT rebuild and validation), so it scales
    with cores. The cap keeps memory and open-file pressure bounded on low-core machines and
    stops one job from starving the rest of the system.
    """
    cores = os.cpu_count() or 2
    return max(1, min(8, cores // 2))


def _stable_tool_identity(path: Path) -> tuple[str, tuple[int, int]]:
    path = path.resolve()
    before = path.stat()
    identity = _sha256(path)
    after = path.stat()
    stamp = (before.st_size, before.st_mtime_ns)
    if stamp != (after.st_size, after.st_mtime_ns):
        raise RuntimeError("DirectXTex texconv changed while its identity was being verified")
    return identity, stamp


def build_jobs(
    job_paths: list[Path],
    *,
    variant: str,
    texconv_path: Path | None = None,
    max_workers: int | None = None,
    direct_build: bool = False,
) -> list[dict[str, object]]:
    """Build independent DATs with bounded CPU/encoder concurrency."""
    if max_workers is None:
        max_workers = _default_build_workers()
    if max_workers < 1 or max_workers > 8:
        raise ValueError("Build worker concurrency must be between 1 and 8")

    project_root = Path(__file__).resolve().parents[2]
    texconv_path = (
        texconv_path.resolve()
        if texconv_path is not None
        else project_root / "tools" / "texconv.exe"
    )
    if not texconv_path.is_file():
        raise FileNotFoundError(f"DirectXTex texconv is missing: {texconv_path}")
    texconv_sha256, texconv_stamp = _stable_tool_identity(texconv_path)

    total = len(job_paths)
    results: dict[int, dict[str, object]] = {}
    prepared: list[tuple[int, Path, dict[str, object], bool, str]] = []
    for position, job_path in enumerate(job_paths, start=1):
        try:
            job = json.loads(job_path.read_text(encoding="utf-8"))
            workflow_checkpoint = isinstance(job.get("stages"), list)
            source_label = str(job.get("sourceRelativePath", job_path.name))
            prepared.append((position, job_path, job, workflow_checkpoint, source_label))
        except Exception as error:
            results[position] = {
                "job_path": str(job_path.resolve()),
                "status": "failed",
                "report_path": None,
                "pack_root": None,
                "variant": variant,
                "status_summary": None,
                "error": str(error),
            }
            _event(
                f"Build failed for {job_path.name}: {error}",
                kind="batch-progress",
                phase="dat-failed",
                current=len(results),
                total=total,
                source_path=job_path.name,
            )

    def build_one(
        item: tuple[int, Path, dict[str, object], bool, str],
    ) -> tuple[int, str, dict[str, object]]:
        position, job_path, job, workflow_checkpoint, source_label = item
        _event(
            f"Building DAT {position}/{total}: {source_label}",
            kind="batch-progress",
            phase="dat-start",
            # Builds run concurrently, so a job's ordinal is not completed-batch progress.
            # Omitting current preserves the last true completion count and remains compatible
            # with already-running desktop releases whose JSON parser rejects an explicit null.
            total=total,
            source_path=source_label,
        )
        try:
            if workflow_checkpoint:
                _checkpoint_build(job_path, status="Running")
            report = build_job(
                job_path,
                variant=variant,
                texconv_path=texconv_path,
                direct_build=direct_build,
                texconv_sha256=texconv_sha256,
            )
            if workflow_checkpoint:
                _checkpoint_build(job_path, status="Completed", report=report)
            return position, source_label, {
                "job_path": str(job_path.resolve()),
                "status": "completed",
                "report_path": str(
                    (
                        Path(job["workspacePath"])
                        / "artifacts"
                        / "build"
                        / "build-report.json"
                    ).resolve()
                ),
                "pack_root": str(report["pack_root"]),
                "variant": str(report["variant"]),
                "status_summary": str(report["status_summary"]),
                "error": None,
            }
        except Exception as error:
            _raise_if_disk_full(error)
            if workflow_checkpoint:
                _checkpoint_build(job_path, status="Failed", error=str(error))
            return position, source_label, {
                "job_path": str(job_path.resolve()),
                "status": "failed",
                "report_path": None,
                "pack_root": None,
                "variant": variant,
                "status_summary": None,
                "error": str(error),
            }

    completed = len(results)
    with ThreadPoolExecutor(max_workers=min(max_workers, max(1, len(prepared)))) as executor:
        futures = [executor.submit(build_one, item) for item in prepared]
        for future in as_completed(futures):
            position, source_label, result = future.result()
            results[position] = result
            completed += 1
            succeeded = result["status"] == "completed"
            _event(
                (
                    f"Built DAT: {source_label}"
                    if succeeded
                    else f"Build failed for {source_label}: {result['error']}"
                ),
                kind="batch-progress",
                phase="dat-complete" if succeeded else "dat-failed",
                current=completed,
                total=total,
                source_path=source_label,
            )
    final_stat = texconv_path.stat()
    if texconv_stamp != (final_stat.st_size, final_stat.st_mtime_ns):
        raise RuntimeError("DirectXTex texconv changed during the build worker lifetime")
    return [results[position] for position in range(1, total + 1)]


def repair_job(
    job_path: Path, *, variant: str, saved_dat: Path, saved_dat_sha256: str,
    saved_report: Path, saved_report_sha256: str,
) -> dict[str, object]:
    """Bring one saved DAT up to the current transparency recipe without its images or the AI (GitHub #13).

    Writes the same kind of build report as Build, so the Library registers it with the same checks."""
    from .approved_pack import ALPHA_RECIPE, VARIANTS, repair_saved_alpha, requested_scale

    job = json.loads(job_path.read_text(encoding="utf-8"))
    workspace = Path(job["workspacePath"]).resolve()
    source = Path(job["sourceDatPath"]).resolve()
    source_bytes, source_hash, source_size, source_mtime_ns = _read_authoritative_source(source)
    if source_hash != str(job["sourceSha256"]).lower():
        raise RuntimeError("The source DAT changed after analysis; repair refused.")
    saved_bytes = saved_dat.read_bytes()
    report_bytes = saved_report.read_bytes()
    if (hashlib.sha256(saved_bytes).hexdigest() != saved_dat_sha256.lower()
            or hashlib.sha256(report_bytes).hexdigest() != saved_report_sha256.lower()):
        raise RuntimeError("The saved DAT or its report is damaged.")
    saved = json.loads(report_bytes)
    if (saved.get("status") != "completed" or saved.get("variant") != variant
            or saved.get("source_sha256") != source_hash or saved.get("output_sha256") != saved_dat_sha256.lower()
            or saved.get("restoration_recipe") != REFINED_FOUR_X_RECIPE or saved.get("alpha_recipe") is not None):
        raise RuntimeError("The saved DAT's report does not describe this repair.")

    repaired, facts = repair_saved_alpha(source_bytes, saved_bytes)
    relative = source.relative_to(Path(job["gameRootPath"]).resolve())
    output_root = compact_build_output_root(workspace, variant)
    pack_name = str(VARIANTS[variant]["pack_name"])
    output_dat = output_root / "xipivot" / pack_name / relative
    output_dat.parent.mkdir(parents=True, exist_ok=True)
    output_dat.write_bytes(repaired)
    count = int(facts["repaired_texture_count"])
    status_summary = (
        f"Updated the transparency of {count} texture{'s' if count != 1 else ''}; colours unchanged."
        if count else "Transparency was already right; nothing to change."
    )
    report = {
        **saved,
        "completed_at_utc": datetime.now(timezone.utc).isoformat(),
        "scale": requested_scale(variant),
        "alpha_recipe": ALPHA_RECIPE,
        "alpha_repaired_from": saved_dat_sha256.lower(),
        "alpha_repaired_texture_count": count,
        "source_dat": str(source),
        "source_relative_path": str(relative),
        "source_sha256_after_build": source_hash,
        "source_size": source_size,
        "source_mtime_ns": source_mtime_ns,
        "source_hash_matches": True,
        "pack_name": pack_name,
        "pack_root": str((output_root / "xipivot" / pack_name).resolve()),
        "output_dat": str(output_dat.resolve()),
        "output_bytes": len(repaired),
        "output_sha256": facts["sha256"],
        "validation_passed": True,
        "validation": {
            "untouched_blocks_byte_exact": True,
            "gate_zero_b_passed": True,
            "alpha_exact_after_quantization": True,
            "all_replacements_single_mip": True,
            "decoded_replacement_count": int(facts["replaced_texture_count"]),
            "post_write_texture_count": int(facts["decoded_texture_count"]),
        },
        "full_report": None,
        "status_summary": status_summary,
    }
    _write_report(workspace / "artifacts" / "build" / "build-report.json", report)
    return report


def repair_jobs(rows: list[dict[str, object]], *, variant: str, max_workers: int | None = None) -> list[dict[str, object]]:
    """Repair saved DATs side by side. A DAT that can't be repaired is only reported: it is enhanced as usual."""
    total = len(rows)

    def repair_one(row: dict[str, object]) -> dict[str, object]:
        job_path = Path(str(row["job"])).resolve()
        result: dict[str, object] = {
            "job_path": str(job_path), "status": "failed", "report_path": None, "pack_root": None,
            "variant": variant, "status_summary": None, "error": None,
        }
        try:
            report = repair_job(
                job_path, variant=variant,
                saved_dat=Path(str(row["savedDat"])), saved_dat_sha256=str(row["savedDatSha256"]),
                saved_report=Path(str(row["savedReport"])), saved_report_sha256=str(row["savedReportSha256"]),
            )
        except Exception as error:
            _raise_if_disk_full(error)
            return {**result, "error": str(error)}
        return {
            **result, "status": "completed", "pack_root": report["pack_root"],
            "report_path": str((job_path.parent / "artifacts" / "build" / "build-report.json").resolve()),
            "status_summary": report["status_summary"],
        }

    results: dict[int, dict[str, object]] = {}
    with ThreadPoolExecutor(max_workers=min(max_workers or _default_build_workers(), max(1, total))) as executor:
        futures = {executor.submit(repair_one, row): position for position, row in enumerate(rows)}
        for future in as_completed(futures):
            result = results[futures[future]] = future.result()
            _event(
                str(result["status_summary"] or f"Transparency not updated: {result['error']}"),
                kind="batch-progress",
                phase="dat-complete" if result["status"] == "completed" else "dat-failed",
                current=len(results),
                total=total,
                source_path=Path(str(result["job_path"])).parent.name,
            )
    return [results[position] for position in range(total)]


def seed_cleaner_cache(
    extracted_root: Path,
    cleaned_root: Path,
    model_path: Path,
    cache_root: Path,
    *,
    wrap_padding: int = 16,
) -> dict[str, int]:
    """Import already-verified deterministic cleaner outputs into the shared cache."""
    manifest = json.loads((extracted_root / "manifest.json").read_text(encoding="utf-8"))
    model_hash = _sha256(model_path)
    imported = 0
    reused = 0
    skipped = 0
    for row in manifest["textures"]:
        source_png = extracted_root / str(row["output_file"])
        cleaned_png = cleaned_root / Path(str(row["output_file"])).name
        expected_size = (int(row["width"]) * 4, int(row["height"]) * 4)
        if not source_png.is_file() or not _valid_png(cleaned_png, expected_size):
            skipped += 1
            continue
        key = _cleaner_cache_key(_sha256(source_png), model_hash, wrap_padding)
        target = cache_root / key[:2] / f"{key}.png"
        if _valid_png(target, expected_size):
            reused += 1
            continue
        _copy_atomic(cleaned_png, target)
        imported += 1
    return {"imported": imported, "reused": reused, "skipped": skipped}


def main() -> None:
    parser = argparse.ArgumentParser(description="FFXI Texture Foundry desktop worker")
    subparsers = parser.add_subparsers(dest="command", required=True)
    analyze_parser = subparsers.add_parser("analyze", help="Analyze one saved desktop job")
    analyze_parser.add_argument("--job", required=True, type=Path)
    analyze_many_parser = subparsers.add_parser(
        "analyze-many",
        help="Analyze multiple DAT jobs in one persistent worker",
    )
    analyze_many_parser.add_argument("--job", action="append", type=Path)
    analyze_many_parser.add_argument("--job-list", type=Path)
    analyze_many_parser.add_argument("--result", required=True, type=Path)
    process_parser = subparsers.add_parser("process", help="Process one analyzed desktop job")
    process_parser.add_argument("--job", required=True, type=Path)
    process_parser.add_argument(
        "--model",
        type=Path,
        default=Path(__file__).resolve().parents[2]
        / "models"
        / "pbrify"
        / "4x-PBRify_UpscalerV4.safetensors",
    )
    process_parser.add_argument(
        "--hdcube3-model",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "models" / "character-upscaler-detour" / "4xHDcube3_500k.pth",
    )
    process_parser.add_argument(
        "--texturedat2-model",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "models" / "character-upscaler-detour" / "4xTextureDAT2_otf.safetensors",
    )
    process_parser.add_argument("--wrap-padding", type=int, default=16)
    process_parser.add_argument("--color-pop", type=float, default=0.60)
    process_parser.add_argument(
        "--gpu-mode", choices=GPU_WORKLOAD_MODES, default=FULL_SPEED_GPU_MODE
    )
    process_parser.add_argument("--custom-model-id")
    process_parser.add_argument("--custom-model-root", type=Path)
    process_parser.add_argument("--enhance-recipes", help="Persistent Environment / Everything Else recipes as JSON")
    process_many_parser = subparsers.add_parser(
        "process-many",
        help="Process multiple analyzed DAT jobs sequentially with one GPU cleaner",
    )
    process_many_parser.add_argument("--job", action="append", type=Path)
    process_many_parser.add_argument("--job-list", type=Path)
    process_many_parser.add_argument("--result", required=True, type=Path)
    process_many_parser.add_argument(
        "--model",
        type=Path,
        default=Path(__file__).resolve().parents[2]
        / "models"
        / "pbrify"
        / "4x-PBRify_UpscalerV4.safetensors",
    )
    process_many_parser.add_argument(
        "--hdcube3-model",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "models" / "character-upscaler-detour" / "4xHDcube3_500k.pth",
    )
    process_many_parser.add_argument(
        "--texturedat2-model",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "models" / "character-upscaler-detour" / "4xTextureDAT2_otf.safetensors",
    )
    process_many_parser.add_argument("--wrap-padding", type=int, default=16)
    process_many_parser.add_argument("--color-pop", type=float, default=0.60)
    process_many_parser.add_argument(
        "--gpu-mode", choices=GPU_WORKLOAD_MODES, default=FULL_SPEED_GPU_MODE
    )
    process_many_parser.add_argument("--gpu-mode-control", type=Path)
    process_many_parser.add_argument("--stop-after-current-dat-control", type=Path)
    process_many_parser.add_argument("--direct-build", action="store_true")
    process_many_parser.add_argument("--custom-model-id")
    process_many_parser.add_argument("--custom-model-root", type=Path)
    process_many_parser.add_argument("--enhance-recipes", help="Persistent Environment / Everything Else recipes as JSON")
    process_many_parser.add_argument(
        "--variant",
        choices=(
            "palette",
            "color-pop",
            "palette-3x",
            "color-pop-3x",
            "palette-4x",
            "color-pop-4x",
            "palette-4x-single",
            "color-pop-4x-single",
        ),
    )
    process_service_parser = subparsers.add_parser(
        "process-service",
        help="Retain GPU models across process batches for one Enhance run",
    )
    process_service_parser.add_argument(
        "--model",
        type=Path,
        default=Path(__file__).resolve().parents[2]
        / "models"
        / "pbrify"
        / "4x-PBRify_UpscalerV4.safetensors",
    )
    process_service_parser.add_argument(
        "--hdcube3-model",
        type=Path,
        default=Path(__file__).resolve().parents[2]
        / "models"
        / "character-upscaler-detour"
        / "4xHDcube3_500k.pth",
    )
    process_service_parser.add_argument(
        "--texturedat2-model",
        type=Path,
        default=Path(__file__).resolve().parents[2]
        / "models"
        / "character-upscaler-detour"
        / "4xTextureDAT2_otf.safetensors",
    )
    process_service_parser.add_argument("--wrap-padding", type=int, default=16)
    process_service_parser.add_argument("--color-pop", type=float, default=0.60)
    process_service_parser.add_argument("--custom-model-id")
    process_service_parser.add_argument("--custom-model-root", type=Path)
    process_service_parser.add_argument("--enhance-recipes", help="Persistent Environment / Everything Else recipes as JSON")
    preview_parser = subparsers.add_parser(
        "preview-appearances",
        help="Prepare a small representative comparison before the full Enhance run",
    )
    preview_parser.add_argument("--job-list", required=True, type=Path)
    preview_parser.add_argument("--output", required=True, type=Path)
    preview_parser.add_argument("--limit", type=int, default=10)
    preview_parser.add_argument(
        "--model",
        type=Path,
        default=Path(__file__).resolve().parents[2]
        / "models"
        / "pbrify"
        / "4x-PBRify_UpscalerV4.safetensors",
    )
    preview_parser.add_argument(
        "--hdcube3-model",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "models" / "character-upscaler-detour" / "4xHDcube3_500k.pth",
    )
    preview_parser.add_argument(
        "--texturedat2-model",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "models" / "character-upscaler-detour" / "4xTextureDAT2_otf.safetensors",
    )
    preview_parser.add_argument("--wrap-padding", type=int, default=16)
    preview_parser.add_argument("--color-pop", type=float, default=0.60)
    preview_parser.add_argument("--custom-model-id")
    preview_parser.add_argument("--custom-model-root", type=Path)
    preview_parser.add_argument("--enhance-recipes", help="Persistent Environment / Everything Else recipes as JSON")
    preview_parser.add_argument("--exact-samples", action="store_true")
    preview_parser.add_argument("--model-recipe")
    preview_parser.add_argument("--selected-variant")
    build_parser = subparsers.add_parser("build", help="Build one reviewed DAT variant")
    build_parser.add_argument("--job", required=True, type=Path)
    build_parser.add_argument(
        "--variant",
        required=True,
        choices=(
            "palette",
            "color-pop",
            "palette-3x",
            "color-pop-3x",
            "palette-4x",
            "color-pop-4x",
            "palette-4x-single",
            "color-pop-4x-single",
        ),
    )
    build_parser.add_argument(
        "--texconv",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "tools" / "texconv.exe",
    )
    build_many_parser = subparsers.add_parser(
        "build-many",
        help="Build multiple reviewed DAT jobs in one persistent worker",
    )
    build_many_parser.add_argument("--job", action="append", type=Path)
    build_many_parser.add_argument("--job-list", type=Path)
    build_many_parser.add_argument("--result", required=True, type=Path)
    build_many_parser.add_argument(
        "--variant",
        required=True,
        choices=(
            "palette",
            "color-pop",
            "palette-3x",
            "color-pop-3x",
            "palette-4x",
            "color-pop-4x",
            "palette-4x-single",
            "color-pop-4x-single",
        ),
    )
    build_many_parser.add_argument(
        "--texconv",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "tools" / "texconv.exe",
    )
    build_many_parser.add_argument("--direct-build", action="store_true")
    repair_parser = subparsers.add_parser(
        "repair-alpha-many", help="Update the transparency of DATs saved with an older recipe, without the AI"
    )
    repair_parser.add_argument("--repairs", required=True, type=Path)
    repair_parser.add_argument("--result", required=True, type=Path)
    repair_parser.add_argument("--variant", required=True)
    seed_parser = subparsers.add_parser(
        "seed-cleaner-cache",
        help="Import previously verified cleaner PNGs into the content cache",
    )
    seed_parser.add_argument("--extracted", required=True, type=Path)
    seed_parser.add_argument("--cleaned", required=True, type=Path)
    seed_parser.add_argument("--cache", required=True, type=Path)
    seed_parser.add_argument(
        "--model",
        type=Path,
        default=Path(__file__).resolve().parents[2]
        / "models"
        / "pbrify"
        / "4x-PBRify_UpscalerV4.safetensors",
    )
    seed_parser.add_argument("--wrap-padding", type=int, default=16)
    normal_maps_parser = subparsers.add_parser(
        "normal-maps",
        help="Make the missing normal maps for the surface textures of finished DATs",
    )
    normal_maps_parser.add_argument("--job", required=True, type=Path)
    normal_maps_parser.add_argument("--gpu-control", type=Path)
    normal_maps_parser.add_argument("--prune", action="store_true", help="Remove maps no source uses instead")
    normal_maps_status_parser = subparsers.add_parser("normal-maps-status", help="Describe the normal-map store")
    normal_maps_status_parser.add_argument("--job", required=True, type=Path, help="The same job file normal-maps takes")
    normal_maps_status_parser.add_argument("--result", required=True, type=Path)
    normal_maps_carry_parser = subparsers.add_parser(
        "normal-maps-carry", help="Keep the maps of older builds that are about to be deleted, for the new builds")
    normal_maps_carry_parser.add_argument("--job", required=True, type=Path)
    subparsers.add_parser("normal-maps-download", help="Download the pinned normal-map model")
    capacity_parser = subparsers.add_parser(
        "gpu-capacity",
        help="Count the textures this graphics card has too little memory for",
    )
    capacity_parser.add_argument("--structural-cache", required=True, type=Path)
    capacity_parser.add_argument("--dats", required=True, type=Path, help="JSON list of inventory DAT SHA-256s")
    capacity_parser.add_argument("--result", required=True, type=Path)
    args = parser.parse_args()

    try:
        if args.command == "analyze":
            report = analyze_job(args.job)
            print(
                json.dumps(
                    {
                        "type": "result",
                        "report": str(
                            (Path(json.loads(args.job.read_text(encoding="utf-8"))["workspacePath"])
                             / "artifacts" / "analysis-report.json").resolve()
                        ),
                        "process_allowed": report["process_allowed"],
                    }
                ),
                flush=True,
            )
        elif args.command == "analyze-many":
            results = analyze_jobs(_job_paths(args.job, args.job_list))
            _write_report(
                args.result,
                {
                    "schema_version": 1,
                    "completed_at_utc": datetime.now(timezone.utc).isoformat(),
                    "results": results,
                },
            )
            _event(
                f"Scan batch finished: {sum(row['status'] == 'completed' for row in results)} completed, "
                f"{sum(row['status'] != 'completed' for row in results)} failed.",
                kind="result",
            )
        elif args.command == "process":
            report = process_job(
                args.job,
                model_path=args.model,
                hdcube3_model_path=args.hdcube3_model,
                texturedat2_model_path=args.texturedat2_model,
                wrap_padding=args.wrap_padding,
                pop_amount=args.color_pop,
                gpu_workload_mode=args.gpu_mode,
                custom_model_id=args.custom_model_id,
                custom_model_root=args.custom_model_root,
                enhance_recipes=args.enhance_recipes,
            )
            print(
                json.dumps(
                    {
                        "type": "result",
                        "report": str(
                            (
                                Path(json.loads(args.job.read_text(encoding="utf-8"))["workspacePath"])
                                / "artifacts"
                                / "process"
                                / "process-report.json"
                            ).resolve()
                        ),
                        "gallery": report["gallery"],
                    }
                ),
                flush=True,
            )
        elif args.command == "process-many":
            results = process_jobs(
                _job_paths(args.job, args.job_list),
                model_path=args.model,
                hdcube3_model_path=args.hdcube3_model,
                texturedat2_model_path=args.texturedat2_model,
                wrap_padding=args.wrap_padding,
                pop_amount=args.color_pop,
                selected_variant=args.variant,
                gpu_workload_mode=args.gpu_mode,
                gpu_workload_control_path=args.gpu_mode_control,
                stop_after_current_dat_control_path=args.stop_after_current_dat_control,
                direct_build=args.direct_build,
                custom_model_id=args.custom_model_id,
                custom_model_root=args.custom_model_root,
                enhance_recipes=args.enhance_recipes,
            )
            _write_process_batch_report(args.result, results)
            print(
                json.dumps(
                    {
                        "type": "result",
                        "report": str(args.result.resolve()),
                        "completed": sum(row["status"] == "completed" for row in results),
                        "failed": sum(row["status"] == "failed" for row in results),
                    }
                ),
                flush=True,
            )
        elif args.command == "process-service":
            process_service(
                model_path=args.model,
                hdcube3_model_path=args.hdcube3_model,
                texturedat2_model_path=args.texturedat2_model,
                wrap_padding=args.wrap_padding,
                pop_amount=args.color_pop,
                custom_model_id=args.custom_model_id,
                custom_model_root=args.custom_model_root,
                enhance_recipes=args.enhance_recipes,
            )
        elif args.command == "preview-appearances":
            report = preview_appearances(
                _job_paths(None, args.job_list),
                args.output,
                model_path=args.model,
                hdcube3_model_path=args.hdcube3_model,
                texturedat2_model_path=args.texturedat2_model,
                limit=args.limit,
                wrap_padding=args.wrap_padding,
                pop_amount=args.color_pop,
                custom_model_id=args.custom_model_id,
                custom_model_root=args.custom_model_root,
                exact_samples=args.exact_samples,
                model_recipe=args.model_recipe,
                selected_variant=args.selected_variant,
                enhance_recipes=args.enhance_recipes,
            )
            print(
                json.dumps(
                    {
                        "type": "result",
                        "report": str(
                            (args.output / "appearance-preview-report.json").resolve()
                        ),
                        "gallery": report["gallery"],
                    }
                ),
                flush=True,
            )
        elif args.command == "build":
            report = build_job(
                args.job,
                variant=args.variant,
                texconv_path=args.texconv,
            )
            print(
                json.dumps(
                    {
                        "type": "result",
                        "report": str(
                            (
                                Path(json.loads(args.job.read_text(encoding="utf-8"))["workspacePath"])
                                / "artifacts"
                                / "build"
                                / "build-report.json"
                            ).resolve()
                        ),
                        "output_dat": report["output_dat"],
                    }
                ),
                flush=True,
            )
        elif args.command == "build-many":
            results = build_jobs(
                _job_paths(args.job, args.job_list),
                variant=args.variant,
                texconv_path=args.texconv,
                direct_build=args.direct_build,
            )
            _write_report(
                args.result,
                {
                    "schema_version": 1,
                    "completed_at_utc": datetime.now(timezone.utc).isoformat(),
                    "results": results,
                },
            )
            _event(
                f"Build batch finished: {sum(row['status'] == 'completed' for row in results)} completed, "
                f"{sum(row['status'] != 'completed' for row in results)} failed.",
                kind="result",
            )
        elif args.command == "repair-alpha-many":
            results = repair_jobs(json.loads(args.repairs.read_text(encoding="utf-8")), variant=args.variant)
            _write_report(
                args.result,
                {
                    "schema_version": 1,
                    "completed_at_utc": datetime.now(timezone.utc).isoformat(),
                    "results": results,
                },
            )
            _event(
                f"Transparency updated in {sum(row['status'] == 'completed' for row in results)} of "
                f"{len(results)} saved DATs.",
                kind="result",
            )
        elif args.command == "seed-cleaner-cache":
            result = seed_cleaner_cache(
                args.extracted,
                args.cleaned,
                args.model,
                args.cache,
                wrap_padding=args.wrap_padding,
            )
            print(json.dumps({"type": "result", **result}), flush=True)
        elif args.command == "normal-maps":
            from .normal_maps import make_normal_maps, prune

            job = json.loads(args.job.read_text(encoding="utf-8"))
            root = Path(job["outputRoot"])
            views = Path(job["viewsRoot"]) if job.get("viewsRoot") else None
            texconv = Path(__file__).resolve().parents[2] / "tools" / "texconv.exe" if job.get("xiris") else None

            def pause_after(seconds: float) -> float:
                mode = _requested_gpu_workload_mode(args.gpu_control, FULL_SPEED_GPU_MODE)
                return gpu_workload_policy(mode).pause_seconds(seconds)

            if args.prune:
                result = prune(list(job["sources"]), root, views_root=views, texconv=texconv,
                               missing=list(job.get("missing") or []))
                message = f"Removed {result['removed']:,} unused normal maps."
            else:
                result = make_normal_maps(list(job["sources"]), root, views_root=views, texconv=texconv,
                                          remake_older=bool(job.get("remakeOlder")), event=_event,
                                          pause_after=pause_after, sets=list(job.get("sets") or []),
                                          missing=list(job.get("missing") or []),
                                          generate=job.get("generate", True), colors=bool(job.get("colors")))
                message = ""   # (no text: the run's own "N made, N failed" summary stays the last line shown)
            _event(message, kind="result", **result)
        elif args.command == "normal-maps-status":
            from .normal_maps import status

            job = json.loads(args.job.read_text(encoding="utf-8"))
            _write_report(args.result, status(Path(job["outputRoot"]), list(job["sources"])))
        elif args.command == "normal-maps-carry":
            from .normal_maps import carry_over_maps

            job = json.loads(args.job.read_text(encoding="utf-8"))
            result = carry_over_maps(list(job["builds"]), Path(job["outputRoot"]), event=_event,
                                     texconv=Path(__file__).resolve().parents[2] / "tools" / "texconv.exe")
            _event("", kind="result", **result)
        elif args.command == "normal-maps-download":
            from .download_models import download_normal_map_model

            def report(done: int, total: int) -> None:
                _event(f"Downloading the normal-map model: {done / 1e9:.1f} of {total / 1e9:.1f} GB",
                       phase="normal-map-model", current=done // 1024**2, total=total // 1024**2)

            download_normal_map_model(Path(__file__).resolve().parents[2], report)
            _event("The normal-map model is ready.", kind="result")
        elif args.command == "gpu-capacity":
            from .dat_catalog import _load_structural_cache
            from .gpu_capacity import capacity, card_bytes
            from .inference_settings import installed_engine

            total = card_bytes()
            records = _load_structural_cache(args.structural_cache)
            wanted = {str(sha).lower() for sha in json.loads(args.dats.read_text(encoding="utf-8"))}
            report: dict[str, object] = {"cardBytes": None}
            if total is not None:
                report = capacity(total, (texture for sha in wanted if sha in records
                                          for texture in records[sha].get("textures") or []), installed_engine())
            _write_report(args.result, report)
            print(json.dumps({"type": "result", "message": "Graphics card checked.", **report}), flush=True)
    except Exception as error:
        _event(str(error), kind="error")
        raise SystemExit(2) from error


if __name__ == "__main__":
    main()
