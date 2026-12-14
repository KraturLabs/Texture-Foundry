"""Persistent Enhance recipes: Environment (PBRify-routed group) and Everything Else (50/50 group).

These exercise the production seam with fakes only: no model weights, GPU or package runtime.
"""
import hashlib
import io
import json
import shutil
from contextlib import redirect_stdout
from pathlib import Path

import pytest
from PIL import Image
from ffxi_texture_lab.app_worker import analyze_job
from ffxi_texture_lab.custom_models import CustomModelError
from test_app_worker import make_dxt1_texture_block


DEFAULT_ID = "environment=builtin:pbrify-v4;everything-else=builtin:hdcube3+builtin:texturedat2"


def test_enhance_recipes_default_identity_and_custom_detection():
    from ffxi_texture_lab.model_recipes import DEFAULT_RECIPE_IDENTITY, EnhanceRecipes, ModelRecipe
    from ffxi_texture_lab.app_worker import DEFAULT_RECIPE_IDENTITY as WORKER_DEFAULT
    from ffxi_texture_lab.treatment_routing import BLEND50_TREATMENT, PBRIFY_V4_TREATMENT
    default = EnhanceRecipes()
    assert default.identity == DEFAULT_RECIPE_IDENTITY == WORKER_DEFAULT == DEFAULT_ID
    assert default.is_default and not default.uses_custom_models
    assert EnhanceRecipes.from_json(None) == default
    assert EnhanceRecipes.from_json(json.dumps(default.to_dict())) == default
    assert default.for_treatment(PBRIFY_V4_TREATMENT) == ModelRecipe("builtin:pbrify-v4")
    assert default.for_treatment(BLEND50_TREATMENT) == ModelRecipe("builtin:hdcube3", "builtin:texturedat2")
    swapped = EnhanceRecipes(ModelRecipe("builtin:hdcube3", "builtin:pbrify-v4"), ModelRecipe("builtin:texturedat2"))
    assert not swapped.is_default and swapped.identity == "environment=builtin:hdcube3+builtin:pbrify-v4;everything-else=builtin:texturedat2"
    # Blend order is part of identity: the 50/50 midpoint is applied Primary-then-Blend.
    assert EnhanceRecipes(ModelRecipe("builtin:pbrify-v4", "builtin:hdcube3")).identity != swapped.identity
    custom = EnhanceRecipes(everything_else=ModelRecipe("custom-abc", None))
    assert custom.uses_custom_models and custom.model_ids == ("builtin:pbrify-v4", "custom-abc")


@pytest.mark.parametrize("payload", [
    '{"environment":{"primary":"builtin:pbrify-v4"}}',
    '{"environment":{"primary":"builtin:pbrify-v4"},"everything_else":{"primary":"builtin:hdcube3"},"extra":1}',
    '{"environment":{"primary":"builtin:pbrify-v4","blend_with":"builtin:pbrify-v4"},"everything_else":{"primary":"builtin:hdcube3"}}',
    '{"environment":{"primary":"builtin:pbrify-v4","weight":0.5},"everything_else":{"primary":"builtin:hdcube3"}}',
    '[]',
])
def test_enhance_recipes_reject_missing_slots_weights_and_same_model(payload):
    from ffxi_texture_lab.model_recipes import EnhanceRecipes
    with pytest.raises(ValueError):
        EnhanceRecipes.from_json(payload)


class _FakeBackend:
    def __init__(self, name, model_path, runtime=None):
        self.name = name
        self.display_name = f"fake {name}"
        self.cache_identity = f"{name}-fake"
        self.execution_model_path = model_path
        self.device_id = 0
        self.runtime = runtime


class _PathCleaner:
    """Records which weights were loaded; paints a colour derived from the path so routing is visible."""
    loads: list = []
    colors: dict = {}

    def __init__(self, path, *args, **kwargs):
        self.path = str(path)
        self.loads.append(self.path)

    def upscale_images(self, images, wrap_padding=0):
        color = self.colors[self.path]
        return [Image.new("RGBA", (im.width * 4, im.height * 4), (color, color, color, 255)) for im in images]

    def set_gpu_workload_mode(self, mode):
        pass


def _builtin_files(tmp_path):
    paths = {}
    for i, short in enumerate(("pbrify", "hdcube3", "texturedat2")):
        path = tmp_path / f"{short}.bin"
        path.write_bytes(short.encode())
        paths[short] = path
        _PathCleaner.colors[str(path)] = 40 + 60 * i
    return paths


def _fake_registry(monkeypatch, tmp_path, healthy=True):
    from ffxi_texture_lab import model_recipes
    custom = tmp_path / "custom-one.pth"
    custom.write_bytes(b"custom weights")
    _PathCleaner.colors[str(custom)] = 250

    class FakeRegistry:
        def __init__(self, root): pass
        def require_executable(self, key):
            if not healthy:
                raise CustomModelError("Custom model is not executable: corrupt. Revalidate or import it again.")
            return {"id": key, "display_name": "Custom SPAN", "content_sha256": "c" * 64}, custom
    monkeypatch.setattr(model_recipes, "CustomModelRegistry", FakeRegistry)
    monkeypatch.setattr(model_recipes, "custom_model_cache_identity", lambda row, engine="cuda": "custom-identity-" + row["id"])
    monkeypatch.setattr(model_recipes, "create_custom_model_cleaner", lambda key, **kw: _PathCleaner(custom))
    return custom


@pytest.mark.parametrize("backend_name", ["cuda", "vulkan", "directml"])
def test_builtin_recipes_use_each_backend_and_keep_source_identity(tmp_path, monkeypatch, backend_name):
    from ffxi_texture_lab import upscale, ncnn_vulkan
    from ffxi_texture_lab.model_recipes import ModelRecipe, resolve_enhance_treatment
    paths = _builtin_files(tmp_path)
    graphs = {k: tmp_path / f"{k}.onnx" for k in paths}
    for k, g in graphs.items():
        g.write_bytes(b"graph " + k.encode()); _PathCleaner.colors[str(g)] = _PathCleaner.colors[str(paths[k])]
    _PathCleaner.loads = []
    vulkan_calls = []

    class FakeVulkanCleaner(_PathCleaner):
        def __init__(self, session, model, mode):
            vulkan_calls.append(model); self.path = str(paths[model])
    monkeypatch.setattr(upscale, "PbrifyCleaner", _PathCleaner)
    monkeypatch.setattr(upscale, "DirectMlPbrifyCleaner", _PathCleaner)
    monkeypatch.setattr(upscale, "VulkanCleaner", FakeVulkanCleaner)
    validated = []
    monkeypatch.setattr(ncnn_vulkan, "validate_source_weights", lambda root, rows: validated.extend(rows))
    backend = _FakeBackend(backend_name, paths["pbrify"], runtime=object())
    single = resolve_enhance_treatment(ModelRecipe("builtin:texturedat2"), backend, project_root=tmp_path,
                                       source_paths=paths, directml_paths=graphs)
    blend = resolve_enhance_treatment(ModelRecipe("builtin:pbrify-v4", "builtin:hdcube3"), backend,
                                      project_root=tmp_path, source_paths=paths, directml_paths=graphs)
    assert not _PathCleaner.loads and not vulkan_calls  # resolution validates, never loads weights
    assert single.model_identity == hashlib.sha256(b"texturedat2").hexdigest()
    assert blend.label == "PBRify V4 + HDCube3 50/50" and single.label == "TextureDAT2"
    reverse = resolve_enhance_treatment(ModelRecipe("builtin:hdcube3", "builtin:pbrify-v4"), backend,
                                        project_root=tmp_path, source_paths=paths, directml_paths=graphs)
    assert blend.model_identity != reverse.model_identity != single.model_identity
    # Identity is the source weights, independent of the execution backend.
    other = resolve_enhance_treatment(ModelRecipe("builtin:texturedat2"), _FakeBackend("cuda", paths["pbrify"]),
                                      project_root=tmp_path, source_paths=paths, directml_paths=graphs)
    assert other.model_identity == single.model_identity
    cleaner = blend.factory(paths["pbrify"])
    assert blend.factory(paths["pbrify"]) is cleaner and isinstance(cleaner, upscale.Blend50Cleaner)
    out = cleaner.upscale_images([Image.new("RGBA", (2, 2), (0, 0, 0, 77))])[0]
    assert out.size == (8, 8) and out.getpixel((0, 0)) == (70, 70, 70, 77)
    assert single.factory(paths["pbrify"]).upscale_images([Image.new("RGBA", (2, 2))])[0].getpixel((0, 0))[0] == 160
    if backend_name == "vulkan":
        assert vulkan_calls == ["pbrify", "hdcube3", "texturedat2"] and validated == ["texturedat2", "pbrify", "hdcube3", "hdcube3", "pbrify"]
    elif backend_name == "directml":
        assert _PathCleaner.loads == [str(graphs["pbrify"]), str(graphs["hdcube3"]), str(graphs["texturedat2"])]
    else:
        assert _PathCleaner.loads == [str(paths["pbrify"]), str(paths["hdcube3"]), str(paths["texturedat2"])]


def test_custom_recipe_requires_cuda_and_healthy_model(tmp_path, monkeypatch):
    from ffxi_texture_lab import upscale
    from ffxi_texture_lab.model_recipes import CUSTOM_MODEL_ENGINE_MESSAGE, ModelRecipe, resolve_enhance_treatment
    paths = _builtin_files(tmp_path)
    monkeypatch.setattr(upscale, "PbrifyCleaner", _PathCleaner)
    custom = _fake_registry(monkeypatch, tmp_path)
    _PathCleaner.loads = []
    for backend_name in ("vulkan",):  # CUDA and DirectML run Custom Models; Vulkan never did
        with pytest.raises(RuntimeError, match="this processing engine can't run"):
            resolve_enhance_treatment(ModelRecipe("builtin:pbrify-v4", "custom-one"), _FakeBackend(backend_name, paths["pbrify"]),
                                      project_root=tmp_path, source_paths=paths, directml_paths=paths)
    assert not _PathCleaner.loads
    treatment = resolve_enhance_treatment(ModelRecipe("custom-one", "builtin:hdcube3"), _FakeBackend("cuda", paths["pbrify"]),
                                          project_root=tmp_path, source_paths=paths, directml_paths=paths)
    assert treatment.label == "Custom SPAN + HDCube3 50/50"
    expected = hashlib.sha256(
        f"primary=custom-identity-custom-one\nblend-with={hashlib.sha256(b'hdcube3').hexdigest()}"
        "\nblend-rgb=0.5,0.5\nalpha=source-lanczos".encode()).hexdigest()
    assert treatment.model_identity == expected
    out = treatment.factory(paths["pbrify"]).upscale_images([Image.new("RGBA", (2, 2))])[0]
    assert out.getpixel((0, 0))[0] == (250 + 100) // 2
    assert _PathCleaner.loads == [str(custom), str(paths["hdcube3"])]
    _fake_registry(monkeypatch, tmp_path, healthy=False)
    with pytest.raises(CustomModelError, match="not executable"):
        resolve_enhance_treatment(ModelRecipe("custom-one"), _FakeBackend("cuda", paths["pbrify"]),
                                  project_root=tmp_path, source_paths=paths, directml_paths=paths)
    assert CUSTOM_MODEL_ENGINE_MESSAGE.startswith("This Enhance recipe uses a Custom Model")


def _routed_world_job(tmp_path):
    original = make_dxt1_texture_block(b"wall stone") + make_dxt1_texture_block(b"effect glow")
    source = tmp_path / "game" / "ROM" / "1" / "35.DAT"
    source.parent.mkdir(parents=True)
    source.write_bytes(original)
    workspace = tmp_path / "job"
    workspace.mkdir()
    job_path = workspace / "job.json"
    job_path.write_text(json.dumps({
        "name": "Routed world", "sourceDatPath": str(source), "sourceRelativePath": "ROM/1/35.DAT",
        "sourceSha256": hashlib.sha256(original).hexdigest(), "workspacePath": str(workspace),
        "gameRootPath": str(tmp_path / "game"), "isWorldArea": True, "isFurnitureOrWorldObject": False}))
    analyze_job(job_path)
    return job_path


def _production_backend(monkeypatch, tmp_path, name="cuda"):
    from ffxi_texture_lab import upscale
    paths = _builtin_files(tmp_path)
    monkeypatch.setattr(upscale, "PbrifyCleaner", _PathCleaner)
    monkeypatch.setattr(upscale, "resolve_pbrify_backend", lambda model_path, **kw: _FakeBackend(name, model_path))
    return paths


def _cache_files(root):
    return sorted(p.relative_to(root).as_posix() for p in root.rglob("*.png"))


@pytest.mark.parametrize("variant,refines", [("palette-4x-single", 0), ("palette-4x", 1), ("color-pop-4x", 1)])
def test_process_routes_environment_and_everything_else_recipes(tmp_path, monkeypatch, variant, refines):
    from ffxi_texture_lab.app_worker import process_job
    from ffxi_texture_lab.model_recipes import EnhanceRecipes, ModelRecipe
    paths = _production_backend(monkeypatch, tmp_path)
    job_path = _routed_world_job(tmp_path)
    recipes = EnhanceRecipes(ModelRecipe("builtin:pbrify-v4", "builtin:hdcube3"), ModelRecipe("builtin:texturedat2"))
    _PathCleaner.loads = []
    report = process_job(job_path, model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                         texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                         selected_variant=variant, enhance_recipes=json.dumps(recipes.to_dict()))
    rows = {row["texture_treatment"]: row for row in report["textures"]}
    assert set(rows) == {"pbrify-v4", "hdcube3-texturedat2-blend50"}
    assert report["model_recipe_id"] == recipes.identity and report["model_recipes"] == recipes.to_dict()
    assert report["new_refine_count"] == 2 * refines
    workspace = tmp_path / "job"
    env = Image.open(workspace / rows["pbrify-v4"]["cleaned_4x"]).getpixel((0, 0))[0]
    other = Image.open(workspace / rows["hdcube3-texturedat2-blend50"]["cleaned_4x"]).getpixel((0, 0))[0]
    assert env == (40 + 100) // 2 and other == 160  # Environment blended PBRify+HDCube3; Everything Else TextureDAT2 alone
    assert _PathCleaner.loads == [str(paths["pbrify"]), str(paths["hdcube3"]), str(paths["texturedat2"])]
    # Recipe identity reaches the recorded model set: the Environment slot carries the blend identity.
    assert report["model_sha256"] != hashlib.sha256(b"pbrify").hexdigest()
    first_cache = _cache_files(tmp_path / "cache")
    assert len(first_cache) == 2 + 2 * refines
    # Restoring the same recipe reuses every cache entry; a different recipe creates new ones.
    again = process_job(job_path, model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                        texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                        selected_variant=variant, enhance_recipes=json.dumps(recipes.to_dict()))
    assert again["resume_count"] == 2 and again["new_clean_count"] == 0 and _cache_files(tmp_path / "cache") == first_cache
    shutil.rmtree(workspace / "artifacts" / "process")
    reused = process_job(job_path, model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                         texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                         selected_variant=variant, enhance_recipes=json.dumps(recipes.to_dict()))
    assert reused["cache_hit_count"] == 2 and reused["new_clean_count"] == 0
    shutil.rmtree(workspace / "artifacts" / "process")
    changed = EnhanceRecipes(ModelRecipe("builtin:hdcube3"), ModelRecipe("builtin:texturedat2", "builtin:pbrify-v4"))
    other_report = process_job(job_path, model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                               texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                               selected_variant=variant, enhance_recipes=json.dumps(changed.to_dict()))
    assert other_report["new_clean_count"] == 2 and other_report["cache_hit_count"] == 0
    assert other_report["model_set_sha256"] != report["model_set_sha256"]
    assert len(_cache_files(tmp_path / "cache")) == 2 * len(first_cache)


def test_default_recipes_are_invisible_to_the_established_pipeline(tmp_path, monkeypatch):
    from ffxi_texture_lab.app_worker import process_job
    from ffxi_texture_lab.model_recipes import EnhanceRecipes
    job_path = _routed_world_job(tmp_path)
    model = tmp_path / "model.safetensors"
    model.write_bytes(b"fake deterministic model")
    calls = []

    class RecordingCleaner:
        def __init__(self, label): self.label = label
        def upscale_images(self, sources, wrap_padding=0):
            calls.append(self.label)
            return [s.convert("RGBA").resize((s.width * 4, s.height * 4)) for s in sources]

    def run(recipes):
        shutil.rmtree(tmp_path / "job" / "artifacts" / "process", ignore_errors=True)
        return process_job(job_path, model_path=model, cleaner_factory=lambda _p: RecordingCleaner("pbrify"),
                           blend_cleaner_factory=lambda _p: RecordingCleaner("blend50"), cache_root=tmp_path / "cache",
                           selected_variant="palette-4x", enhance_recipes=recipes)
    baseline = run(None)
    explicit = run(json.dumps(EnhanceRecipes().to_dict()))
    assert calls == ["pbrify", "blend50", "pbrify", "blend50"]
    assert explicit["cache_hit_count"] == 2 and explicit["refine_cache_hit_count"] == 2
    assert baseline["model_recipe_id"] == explicit["model_recipe_id"] == DEFAULT_ID
    for key in ("model_set_sha256", "model_sha256", "hdcube3_model_sha256", "texturedat2_model_sha256", "enhancement_backend_identity"):
        assert baseline[key] == explicit[key]
    assert [r["cleaned_4x_sha256"] for r in baseline["textures"]] == [r["cleaned_4x_sha256"] for r in explicit["textures"]]
    # Default identity is exactly the historical model-set hash: pbrify file hash plus the fixed 50/50 identity.
    blend = hashlib.sha256(
        f"hdcube3={baseline['hdcube3_model_sha256']}\ntexturedat2={baseline['texturedat2_model_sha256']}"
        "\nblend-rgb=0.5,0.5\nalpha=source-lanczos".encode()).hexdigest()
    assert baseline["model_set_sha256"] == hashlib.sha256(f"pbrify={baseline['model_sha256']}\nblend={blend}\n".encode()).hexdigest()
    with pytest.raises(ValueError, match="resolved treatment identities"):
        run('{"environment":{"primary":"builtin:hdcube3"},"everything_else":{"primary":"builtin:texturedat2"}}')


def test_custom_recipe_blocks_before_any_gpu_work_off_cuda(tmp_path, monkeypatch):
    from ffxi_texture_lab.app_worker import process_job, process_jobs
    from ffxi_texture_lab.model_recipes import EnhanceRecipes, ModelRecipe
    paths = _production_backend(monkeypatch, tmp_path, name="vulkan")
    _fake_registry(monkeypatch, tmp_path)
    job_path = _routed_world_job(tmp_path)
    recipes = json.dumps(EnhanceRecipes(everything_else=ModelRecipe("custom-one")).to_dict())
    _PathCleaner.loads = []
    with pytest.raises(RuntimeError, match="this processing engine can't run"):
        process_job(job_path, model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                    texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                    selected_variant="palette-4x", enhance_recipes=recipes)
    assert not _PathCleaner.loads and not (tmp_path / "cache").exists()
    assert not (tmp_path / "job" / "artifacts" / "process" / "process-report.json").exists()
    # The batch entry blocks the whole run before any DAT is touched, never per-DAT failures.
    with pytest.raises(RuntimeError, match="this processing engine can't run"), redirect_stdout(io.StringIO()):
        process_jobs([job_path], model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                     texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                     selected_variant="palette-4x", enhance_recipes=recipes)
    assert not _PathCleaner.loads and not (tmp_path / "cache").exists()


def test_custom_recipe_runs_on_cuda_with_double_pass_and_persistent_session(tmp_path, monkeypatch):
    from ffxi_texture_lab import app_worker
    from ffxi_texture_lab.app_worker import process_jobs
    from ffxi_texture_lab.model_recipes import EnhanceRecipes, ModelRecipe
    paths = _production_backend(monkeypatch, tmp_path, name="cuda")
    custom = _fake_registry(monkeypatch, tmp_path)
    job_path = _routed_world_job(tmp_path)
    recipes = EnhanceRecipes(ModelRecipe("custom-one"), ModelRecipe("custom-one", "builtin:texturedat2"))
    state = app_worker._PersistentProcessingState()
    _PathCleaner.loads = []
    with redirect_stdout(io.StringIO()):
        results = process_jobs([job_path], model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                               texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                               selected_variant="palette-4x", persistent_state=state,
                               enhance_recipes=json.dumps(recipes.to_dict()))
    assert results[0]["status"] == "completed", results[0]["error"]
    report = json.loads(Path(results[0]["report_path"]).read_text())
    rows = {row["texture_treatment"]: row for row in report["textures"]}
    assert report["model_recipe_id"] == recipes.identity and report["new_refine_count"] == 2
    workspace = tmp_path / "job"
    assert Image.open(workspace / rows["pbrify-v4"]["four_x_master"]).getpixel((0, 0))[0] == 250
    assert Image.open(workspace / rows["hdcube3-texturedat2-blend50"]["four_x_master"]).getpixel((0, 0))[0] == (250 + 160) // 2
    # The Custom Model was loaded once per recipe slot and reused for the Double refinement.
    assert _PathCleaner.loads == [str(custom), str(custom), str(paths["texturedat2"])]
    assert state.configuration[-1] == recipes.identity
    with pytest.raises(RuntimeError, match="configuration changed"), redirect_stdout(io.StringIO()):
        process_jobs([], model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                     texturedat2_model_path=paths["texturedat2"], persistent_state=state,
                     enhance_recipes=json.dumps(EnhanceRecipes().to_dict()))


def test_developer_custom_model_flag_and_recipes_are_exclusive(tmp_path, monkeypatch):
    from ffxi_texture_lab.app_worker import process_jobs, preview_appearances
    from ffxi_texture_lab.model_recipes import EnhanceRecipes, ModelRecipe
    paths = _production_backend(monkeypatch, tmp_path)
    recipes = json.dumps(EnhanceRecipes(ModelRecipe("builtin:hdcube3")).to_dict())
    with pytest.raises(ValueError, match="cannot be combined"):
        process_jobs([], model_path=paths["pbrify"], custom_model_id="custom-one", enhance_recipes=recipes)
    with pytest.raises(ValueError, match="cannot be combined"):
        preview_appearances([], tmp_path / "out", model_path=paths["pbrify"], custom_model_id="custom-one", enhance_recipes=recipes)


def test_preview_and_build_carry_the_recipe_identity(tmp_path, monkeypatch):
    from ffxi_texture_lab.app_worker import preview_appearances, process_job
    from ffxi_texture_lab.model_recipes import EnhanceRecipes, ModelRecipe
    paths = _production_backend(monkeypatch, tmp_path)
    job_path = _routed_world_job(tmp_path)
    recipes = EnhanceRecipes(ModelRecipe("builtin:hdcube3"), ModelRecipe("builtin:pbrify-v4", "builtin:texturedat2"))
    preview = preview_appearances([job_path], tmp_path / "preview", model_path=paths["pbrify"],
                                  hdcube3_model_path=paths["hdcube3"], texturedat2_model_path=paths["texturedat2"],
                                  cache_root=tmp_path / "cache", limit=2, enhance_recipes=json.dumps(recipes.to_dict()))
    assert preview["model_recipe_id"] == recipes.identity and preview["new_clean_count"] == 2
    report = process_job(job_path, model_path=paths["pbrify"], hdcube3_model_path=paths["hdcube3"],
                         texturedat2_model_path=paths["texturedat2"], cache_root=tmp_path / "cache",
                         selected_variant="palette-4x", enhance_recipes=json.dumps(recipes.to_dict()))
    assert report["cache_hit_count"] == 2  # Compare Samples seeded the full-run cache for the same recipes
    default_preview = preview_appearances([job_path], tmp_path / "default-preview", model_path=paths["pbrify"],
                                          hdcube3_model_path=paths["hdcube3"], texturedat2_model_path=paths["texturedat2"],
                                          cache_root=tmp_path / "cache", limit=2, cleaner_factory=lambda _p: _PathCleaner(paths["pbrify"]))
    assert default_preview["model_recipe_id"] == DEFAULT_ID


def test_compare_models_uses_directml_cleaners_on_directml_installs(monkeypatch, tmp_path):
    """GitHub #5: Compare Models built CUDA cleaners on DirectML installs."""
    from types import SimpleNamespace

    from ffxi_texture_lab import app_worker, model_recipes, upscale

    seen = {}
    monkeypatch.setattr(app_worker, "read_settings", lambda root, backend: ("directml", 0))
    monkeypatch.setattr(upscale, "resolve_pbrify_backend", lambda *a, **kw: SimpleNamespace(
        name="directml", device_id=0, cache_identity="dml", execution_model_path=tmp_path / "p.onnx"))
    monkeypatch.setattr(model_recipes, "resolve_recipe", lambda *a, **kw: pytest.fail("CUDA recipe path used"))

    def fake_treatment(recipe, backend, **kw):
        seen["backend"] = backend.name
        return model_recipes.ResolvedTreatment(lambda _p: None, "identity", "label")

    monkeypatch.setattr(model_recipes, "resolve_enhance_treatment", fake_treatment)
    model = tmp_path / "pbrify.safetensors"
    model.write_bytes(b"x")
    with pytest.raises(ValueError, match="sample count"):
        app_worker.preview_appearances([], tmp_path / "out", model_path=model, exact_samples=True,
                                       limit=1, model_recipe='{"primary": "builtin:pbrify-v4"}')
    assert seen["backend"] == "directml"
