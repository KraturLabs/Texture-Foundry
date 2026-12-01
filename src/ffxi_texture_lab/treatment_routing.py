from __future__ import annotations

import re
from dataclasses import dataclass


PBRIFY_V4_TREATMENT = "pbrify-v4"
BLEND50_TREATMENT = "hdcube3-texturedat2-blend50"
ROUTED_RESTORATION_RECIPE = "routed-pbrify-v4-hdcube3-texturedat2-50-50-v1"

_LF_NAME = re.compile(r"lf[0-9]+", re.IGNORECASE)
_ATMOSPHERIC_NAMES = frozenset(
    {
        "moon",
        "star",
        "suny",
        "clod",
        "mist",
        "fine",
        "dust",
        "dryw",
        "rain",
        "thdr",
        "snow",
        "cloud",
        "kumo",
        "cldsea",
        "fogd",
        "smk",
        "smoke",
    }
)
_WATER_NAMES = frozenset(
    {
        "sea",
        "seaefc",
        "mizu",
        "umi",
        "kawa",
        "ike",
        "funsui",
        "taki",
        "suimen",
        "water",
        "river",
    }
)
_WORLD_LIGHT_NAMES = frozenset({"light", "ligt"})
_FURNITURE_CHEST_EFFECT_NAMES = frozenset(
    {"box hika", "box kira", "box pika", "box pou", "box smok"}
)


@dataclass(frozen=True)
class TextureTreatmentRoute:
    treatment: str
    reason: str


def normalize_internal_name(value: object) -> str:
    return " ".join(str(value or "").split()).casefold()


def route_texture_treatment(
    texture_name: object,
    *,
    is_world_area: bool,
    is_furniture_or_world_object: bool,
) -> TextureTreatmentRoute:
    """Choose the production restoration treatment from job context and block name only."""

    if not (is_world_area or is_furniture_or_world_object):
        return TextureTreatmentRoute(BLEND50_TREATMENT, "non-world-furniture-default")

    name = normalize_internal_name(texture_name)
    first = name.split(" ", 1)[0] if name else ""
    if first == "effect":
        return TextureTreatmentRoute(BLEND50_TREATMENT, "effect-prefix")

    if is_world_area:
        if _LF_NAME.fullmatch(name):
            return TextureTreatmentRoute(BLEND50_TREATMENT, "world-lf-number")
        if first in _ATMOSPHERIC_NAMES:
            return TextureTreatmentRoute(BLEND50_TREATMENT, "world-atmospheric-allowlist")
        if first in _WATER_NAMES:
            return TextureTreatmentRoute(BLEND50_TREATMENT, "world-water-allowlist")
        if first in _WORLD_LIGHT_NAMES:
            return TextureTreatmentRoute(BLEND50_TREATMENT, "world-light-name")

    if is_furniture_or_world_object and name in _FURNITURE_CHEST_EFFECT_NAMES:
        return TextureTreatmentRoute(BLEND50_TREATMENT, "furniture-chest-effect-name")

    return TextureTreatmentRoute(PBRIFY_V4_TREATMENT, "world-furniture-material-default")
