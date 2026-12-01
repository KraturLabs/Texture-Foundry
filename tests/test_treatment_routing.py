from ffxi_texture_lab.treatment_routing import (
    BLEND50_TREATMENT,
    PBRIFY_V4_TREATMENT,
    route_texture_treatment,
)
from ffxi_texture_lab.app_worker import _cleaner_cache_key


def route(name: str, *, world: bool = False, furniture: bool = False) -> str:
    return route_texture_treatment(
        name,
        is_world_area=world,
        is_furniture_or_world_object=furniture,
    ).treatment


def test_non_world_furniture_defaults_to_blend50() -> None:
    assert route("skin body") == BLEND50_TREATMENT


def test_world_and_furniture_materials_default_to_pbrify() -> None:
    assert route("wall stone", world=True) == PBRIFY_V4_TREATMENT
    assert route("table wood", furniture=True) == PBRIFY_V4_TREATMENT
    assert route("grass", world=True) == PBRIFY_V4_TREATMENT


def test_effect_prefix_applies_in_both_scoped_contexts() -> None:
    assert route(" effect glow ", furniture=True) == BLEND50_TREATMENT
    assert route("effect 01", world=True) == BLEND50_TREATMENT
    assert route("Effect01", world=True) == PBRIFY_V4_TREATMENT
    assert route("effective", furniture=True) == PBRIFY_V4_TREATMENT


def test_world_only_approved_exceptions() -> None:
    for name in ("lf1", "LF204", "rain 01", "cloud", "sea 02", "mizu", "light", "ligt 1"):
        assert route(name, world=True) == BLEND50_TREATMENT
    for name in ("lf", "lf12 wall", "sun", "lighting", "waterfall"):
        assert route(name, world=True) == PBRIFY_V4_TREATMENT
    assert route("rain 01", furniture=True) == PBRIFY_V4_TREATMENT


def test_only_the_five_exact_furniture_chest_names_match() -> None:
    for name in ("box hika", "BOX   KIRA", "box pika", "box pou", "box smok"):
        assert route(name, furniture=True) == BLEND50_TREATMENT
    assert route("box smoke", furniture=True) == PBRIFY_V4_TREATMENT
    assert route("box hika 1", furniture=True) == PBRIFY_V4_TREATMENT


def test_cache_identity_separates_pbrify_and_blend50() -> None:
    common = dict(source_sha256="a" * 64, model_sha256="b" * 64, wrap_padding=16)
    assert _cleaner_cache_key(**common, treatment=PBRIFY_V4_TREATMENT) != _cleaner_cache_key(
        **common, treatment=BLEND50_TREATMENT
    )
