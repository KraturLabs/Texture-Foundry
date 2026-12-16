"""Two-slot model recipes, using the existing CUDA cleaners and fixed RGB midpoint."""
from __future__ import annotations

from dataclasses import dataclass
import hashlib
import importlib.metadata
import json
from pathlib import Path
from typing import Callable

from .custom_models import CustomModelRegistry, create_custom_model_cleaner, custom_model_cache_identity
from .gpu_workload import FULL_SPEED_GPU_MODE
from .environment_check import EXPECTED_PBRIFY_SHA256, EXPECTED_HDCUBE3_SHA256, EXPECTED_TEXTUREDAT2_SHA256
from .treatment_routing import PBRIFY_V4_TREATMENT

# These are individual product assets, never registry entries or removable combinations.
BUILT_INS = (
    ("builtin:pbrify-v4", "PBRify V4", "DAT", "models/pbrify/4x-PBRify_UpscalerV4.safetensors"),
    ("builtin:hdcube3", "HDCube3", "ESRGAN", "models/character-upscaler-detour/4xHDcube3_500k.pth"),
    ("builtin:texturedat2", "TextureDAT2", "DAT", "models/character-upscaler-detour/4xTextureDAT2_otf.safetensors"),
)
BUILT_IN_HASHES = dict(zip((row[0] for row in BUILT_INS),
    (EXPECTED_PBRIFY_SHA256, EXPECTED_HDCUBE3_SHA256, EXPECTED_TEXTUREDAT2_SHA256)))
# The names the production worker and Vulkan runtime already use for the same three assets.
BUILT_IN_SHORT_NAMES = {"builtin:pbrify-v4": "pbrify", "builtin:hdcube3": "hdcube3", "builtin:texturedat2": "texturedat2"}


def _digest(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def _builtin_health(key: str, path: Path) -> str:
    try:
        return "validated" if _digest(path) == BUILT_IN_HASHES[key] else "corrupt"
    except FileNotFoundError:
        return "missing"
    except OSError:
        return "unreadable"


def built_in_models(project_root: Path) -> list[dict]:
    return [dict(id=key, display_name=name, architecture=architecture, family=architecture,
                 scale=4, is_built_in=True, status="validated", validation_fresh=True,
                 health=_builtin_health(key, project_root / relative))
            for key, name, architecture, relative in BUILT_INS]


@dataclass(frozen=True)
class ModelRecipe:
    primary: str
    blend_with: str | None = None

    def __post_init__(self):
        for value in ([self.primary] if self.blend_with is None else [self.primary, self.blend_with]):
            if not isinstance(value, str) or not value or not (
                    value in {row[0] for row in BUILT_INS} or value.startswith("custom-")):
                raise ValueError("A recipe requires a valid Primary and an optional Blend with model.")
        if self.primary == self.blend_with:
            raise ValueError("Primary and Blend with must use different models.")

    @classmethod
    def from_dict(cls, data: object) -> ModelRecipe:
        if not isinstance(data, dict) or set(data) - {"primary", "blend_with"} or "primary" not in data:
            raise ValueError("A recipe has exactly Primary and optional Blend with slots.")
        return cls(**data)

    @classmethod
    def from_json(cls, value: str) -> ModelRecipe:
        return cls.from_dict(json.loads(value))

    @property
    def model_ids(self) -> tuple[str, ...]:
        return (self.primary,) if self.blend_with is None else (self.primary, self.blend_with)

    def to_dict(self) -> dict[str, str | None]:
        return {"primary": self.primary, "blend_with": self.blend_with}

    @property
    def text(self) -> str:
        return "+".join(self.model_ids)


DEFAULT_ENVIRONMENT_RECIPE = ModelRecipe("builtin:pbrify-v4")
DEFAULT_EVERYTHING_ELSE_RECIPE = ModelRecipe("builtin:hdcube3", "builtin:texturedat2")
# The identity of the routing Texture Foundry shipped before recipes were configurable. Saved
# Library output without a recipe identity is exactly this configuration.
DEFAULT_RECIPE_IDENTITY = "environment=builtin:pbrify-v4;everything-else=builtin:hdcube3+builtin:texturedat2"
CUSTOM_MODEL_ENGINE_MESSAGE = (
    "This Enhance recipe uses a Custom Model, which this processing engine can't run. "
    "Run the Texture Foundry installer again before enhancing."
)


@dataclass(frozen=True)
class EnhanceRecipes:
    """The persistent production assignment: one recipe per existing treatment group."""

    environment: ModelRecipe = DEFAULT_ENVIRONMENT_RECIPE
    everything_else: ModelRecipe = DEFAULT_EVERYTHING_ELSE_RECIPE

    @classmethod
    def from_json(cls, value: str | None) -> EnhanceRecipes:
        if value is None:
            return cls()
        data = json.loads(value)
        if not isinstance(data, dict) or set(data) != {"environment", "everything_else"}:
            raise ValueError("Enhance recipes have exactly Environment and Everything Else entries.")
        return cls(ModelRecipe.from_dict(data["environment"]), ModelRecipe.from_dict(data["everything_else"]))

    def to_dict(self) -> dict[str, dict[str, str | None]]:
        return {"environment": self.environment.to_dict(), "everything_else": self.everything_else.to_dict()}

    def for_treatment(self, treatment: str) -> ModelRecipe:
        """Textures routed to PBRify use Environment; the 50/50 group uses Everything Else."""
        return self.environment if treatment == PBRIFY_V4_TREATMENT else self.everything_else

    @property
    def identity(self) -> str:
        return f"environment={self.environment.text};everything-else={self.everything_else.text}"

    @property
    def is_default(self) -> bool:
        return self.identity == DEFAULT_RECIPE_IDENTITY

    @property
    def model_ids(self) -> tuple[str, ...]:
        return self.environment.model_ids + self.everything_else.model_ids

    @property
    def uses_custom_models(self) -> bool:
        return any(not key.startswith("builtin:") for key in self.model_ids)


def resolve_recipe(recipe: ModelRecipe, project_root: Path, registry_root: Path | None = None,
                   device_id: int = 0):
    """Validate both slots before cache lookup; lazily construct only the chosen cleaners."""
    from .upscale import Blend50Cleaner, PbrifyCleaner
    resolved = []
    for key in (recipe.primary, recipe.blend_with):
        if key is None:
            continue
        builtin = next((row for row in BUILT_INS if row[0] == key), None)
        if builtin:
            path = project_root / builtin[3]
            digest = _digest(path)
            if digest != BUILT_IN_HASHES[key]:
                raise ValueError("A built-in model has changed. Run the Texture Foundry installer again.")
            identity = f"{key}-{digest}"
        else:
            record, path = CustomModelRegistry(registry_root).require_executable(key)
            identity = custom_model_cache_identity(record)
        resolved.append((key, path, identity, builtin is not None))
    identity = hashlib.sha256(json.dumps({
        "recipe": [row[2] for row in resolved], "blend": "rgb-midpoint-source-alpha-v1",
        "torch": importlib.metadata.version("torch"), "spandrel": importlib.metadata.version("spandrel"),
    }, sort_keys=True).encode()).hexdigest()
    cleaner = None

    def factory(_path):
        nonlocal cleaner
        if cleaner is None:
            children = []
            for key, path, _, builtin in resolved:
                children.append(PbrifyCleaner(path, device_id=device_id) if builtin else
                                create_custom_model_cleaner(key, root=registry_root,
                                    gpu_workload_mode=FULL_SPEED_GPU_MODE, device_id=device_id))
            cleaner = children[0] if len(children) == 1 else Blend50Cleaner(*children)
        return cleaner

    return resolved[0][1], f"model-recipe-v1-cuda-{identity}", factory


@dataclass(frozen=True)
class ResolvedTreatment:
    """One treatment group's production cleaner, memoized, plus its cache identity and label."""

    factory: Callable[[Path], object]
    model_identity: str
    label: str


def resolve_enhance_treatment(
    recipe: ModelRecipe,
    backend: object,
    *,
    project_root: Path,
    source_paths: dict[str, Path],
    directml_paths: dict[str, Path],
    gpu_workload_mode: str = FULL_SPEED_GPU_MODE,
    custom_model_root: Path | None = None,
) -> ResolvedTreatment:
    """Build one recipe on the already-resolved production backend.

    Built-ins use the same Vulkan, CUDA and DirectML cleaners as the Default path; Custom Models
    use the existing secure CUDA cleaner and fail closed on any other backend. Both slots are
    validated here, before any GPU work, so an unhealthy model can never be silently replaced.
    """
    from .upscale import (
        DIRECTML_BYTES_PER_PIXEL, Blend50Cleaner, DirectMlPbrifyCleaner, PbrifyCleaner, VulkanCleaner, model_sha256,
    )

    backend_name = str(getattr(backend, "name", ""))
    device_id = int(getattr(backend, "device_id", None) or 0)
    if backend_name not in ("cuda", "directml") and any(not key.startswith("builtin:") for key in recipe.model_ids):
        raise RuntimeError(CUSTOM_MODEL_ENGINE_MESSAGE)
    builders: list[Callable[[], object]] = []
    identities: list[str] = []
    labels: list[str] = []
    for key in recipe.model_ids:
        builtin = next((row for row in BUILT_INS if row[0] == key), None)
        if builtin is not None:
            short = BUILT_IN_SHORT_NAMES[key]
            source = source_paths[short]
            if not source.is_file():
                raise FileNotFoundError(f"{builtin[1]} model is missing: {source}")
            identities.append(model_sha256(source))
            labels.append(builtin[1])
            if backend_name == "vulkan":
                from .ncnn_vulkan import validate_source_weights

                validate_source_weights(project_root, {short: source})
                builders.append(lambda short=short: VulkanCleaner(backend.runtime, short, gpu_workload_mode))
            elif backend_name == "cuda":
                builders.append(lambda source=source: PbrifyCleaner(
                    source, gpu_workload_mode=gpu_workload_mode, device_id=device_id))
            elif backend_name == "directml":
                graph = directml_paths[short]
                if not graph.is_file():
                    raise FileNotFoundError(f"The DirectML model is missing: {graph}")
                minimum = {"hdcube3": 2, "texturedat2": 16, "pbrify": 16}.get(short)
                architecture = "ESRGAN" if short == "hdcube3" else "DAT"
                builders.append(lambda graph=graph, minimum=minimum, architecture=architecture: DirectMlPbrifyCleaner(
                    graph, device_id=device_id, gpu_workload_mode=gpu_workload_mode,
                    minimum_input_size=minimum, bytes_per_pixel=DIRECTML_BYTES_PER_PIXEL[architecture]))
            else:
                raise RuntimeError(f"Unsupported resolved GPU backend: {backend_name}")
        else:
            record, _path = CustomModelRegistry(custom_model_root).require_executable(key)
            identities.append(custom_model_cache_identity(record, backend_name))
            labels.append(str(record["display_name"]))
            builders.append(lambda key=key: create_custom_model_cleaner(
                key, root=custom_model_root, gpu_workload_mode=gpu_workload_mode, device_id=device_id,
                engine=backend_name))
    if len(identities) == 1:
        identity = identities[0]
    else:
        identity = hashlib.sha256(
            f"primary={identities[0]}\nblend-with={identities[1]}\nblend-rgb=0.5,0.5\nalpha=source-lanczos"
            .encode("utf-8")
        ).hexdigest()
    cleaner: object | None = None

    def factory(_path: Path) -> object:
        nonlocal cleaner
        if cleaner is None:
            children = [build() for build in builders]
            cleaner = children[0] if len(children) == 1 else Blend50Cleaner(*children)
        return cleaner

    return ResolvedTreatment(factory, identity, " + ".join(labels) + (" 50/50" if len(labels) == 2 else ""))
