from __future__ import annotations

from .extract_dat import TextureBlockInfo


TREATMENT_LANE_LABELS: dict[str, str] = {
    "restorable-now": "Restorable now",
    "indexed-enhancement": "Indexed enhancement",
    "characters-and-equipment": "Characters and equipment",
    "npcs-and-monsters": "NPCs and monsters",
    "effects-and-animations": "Effects and animations",
    "maps-and-interface": "Maps and interface",
    "water-sky-weather": "Water, sky, and weather",
    "scenery-specialized": "Specialized scenery",
    "furniture-and-objects": "Furniture and objects",
    "cutscenes-and-images": "Cutscenes and images",
    "identity-needed": "Identity needed",
    "other-specialized": "Other specialized content",
    "standalone-images": "Standalone images",
    "unsupported-native-originals": "Unsupported native originals",
}


# A complete current-parser inventory of both registered installations found these
# layouts only in already-adequate special assets (shared zone decals, translucent
# effects, glows, and a small effect/text strip). They remain parser-visible so a
# mixed DAT can be rebuilt safely, but they are not enhancement work or codec debt.
INTENTIONALLY_ORIGINAL_LAYOUTS: frozenset[tuple[int, str]] = frozenset(
    {
        (0xB1, "INDEX4"),
        (0xB1, "BGR32"),
        (0x91, "INDEX8_PAL32"),
    }
)


def texture_prefix(texture_name: str) -> str:
    stripped = texture_name.strip()
    if not stripped:
        return ""
    return stripped.split(maxsplit=1)[0].casefold()


def codec_capability(texture: TextureBlockInfo) -> tuple[str, str]:
    """Describe byte-level support separately from content-policy approval."""

    if (texture.flag, texture.texture_format) in INTENTIONALLY_ORIGINAL_LAYOUTS:
        return (
            "intentionally-original",
            "reviewed native special-asset layout is deliberately kept at its original resolution",
        )

    if texture.flag == 0xA1 and texture.texture_format in {"DXT1", "DXT3"}:
        return "enhancement-ready", "proven dimension-changing A1/DXT writer path"
    if texture.flag == 0xA1 and texture.texture_format == "EMPTY_A1":
        return "empty-placeholder", "valid texture metadata with no stored pixel payload"
    if texture.flag == 0xB1 and texture.texture_format == "INDEX8":
        return (
            "enhancement-ready",
            "dimension-changing B1 palette/index writer with balanced source-palette quantization",
        )
    if texture.flag == 0x81 and texture.texture_format == "INDEX8_DXT3":
        return (
            "enhancement-ready",
            "dimension-changing synchronized palette-plus-DXT3 writer",
        )
    if texture.flag == 0x81 and texture.texture_format == "BGR32_DXT3":
        return (
            "lossless-noop",
            "byte-exact direct-BGRA plus DXT3 parse and same-size serialization; synchronized resizing is gated",
        )
    if texture.flag in {0x01, 0x91} and texture.texture_format in {
        "INDEX8_PAL16",
        "INDEX8_PAL32",
    }:
        return (
            "lossless-noop",
            "byte-exact plain indexed parse and same-size serialization; resizing is gated",
        )
    if texture.flag == 0x05 and texture.texture_format == "INDEX8_AUX5888":
        return (
            "lossless-noop",
            "byte-exact primary indexed image plus opaque auxiliary-region serialization; resizing is gated",
        )
    if texture.flag == 0xB1 and texture.texture_format in {"INDEX4", "BGR32"}:
        return (
            "lossless-noop",
            "byte-exact packed/direct parse and same-size serialization; resizing is gated",
        )
    return "preview-only", "decoded for inspection without a proven replacement encoder"


def cleaner_eligibility(texture: TextureBlockInfo) -> tuple[str, str]:
    """Return whether the texture can enter the broad empirical enhancement build.

    Names and semantic categories no longer gate restoration.  Eligibility is a
    codec capability question: every format with a dimension-changing writer is
    sent through the cleaner, while formats that only have byte-exact no-op support
    remain original and are reported as codec limitations.
    """

    if texture.flag == 0xA1 and texture.texture_format in {"DXT1", "DXT3"}:
        return "eligible", "enhanceable A1/DXT texture; semantic protection is disabled"
    if texture.flag == 0xB1 and texture.texture_format == "INDEX8":
        return (
            "eligible",
            "enhanceable B1/INDEX8 texture using balanced source-palette quantization",
        )
    if texture.flag == 0x81 and texture.texture_format == "INDEX8_DXT3":
        return (
            "eligible",
            "enhanceable paired INDEX8/DXT3 texture using synchronized resized representations",
        )

    capability, capability_reason = codec_capability(texture)
    if capability == "empty-placeholder":
        return "ignored-original", "empty placeholder has no pixels to enhance or count"
    if capability == "intentionally-original":
        return (
            "ignored-original",
            "reviewed native special-asset layout is intentionally kept original and excluded from enhancement counts",
        )
    if capability == "lossless-noop":
        return (
            "unsupported-processing",
            f"same-size codec only; dimension-changing enhancement is not implemented: {capability_reason}",
        )
    return "unsupported-processing", capability_reason


def protected_treatment_lane(prefix: str, catalog_category: str) -> str:
    """Route a protected texture using its stable prefix and enriched DAT identity."""

    prefix = prefix.casefold()
    if prefix in {"effect", "eff", "jobabi", "lf01", "lf02", "lf03", "bird"}:
        return "effects-and-animations"
    if prefix in {"menu", "font", "menumap", "ex_data"} or prefix.startswith(
        ("ex2_data", "ex3_data")
    ):
        return "maps-and-interface"
    if prefix in {
        "sea",
        "moon",
        "star",
        "suny",
        "clod",
        "mist",
        "fine",
        "dust",
        "dryw",
        "smk",
        "cubemap",
    }:
        return "water-sky-weather"

    identity_lane = {
        "character-model": "characters-and-equipment",
        "entity-model": "npcs-and-monsters",
        "effect": "effects-and-animations",
        "animation": "effects-and-animations",
        "map": "maps-and-interface",
        "ui": "maps-and-interface",
        "zone-scenery": "scenery-specialized",
        "furniture": "furniture-and-objects",
        "object": "furniture-and-objects",
        "cutscene-artwork": "cutscenes-and-images",
        "image": "cutscenes-and-images",
        "unknown": "identity-needed",
        "named-asset": "identity-needed",
    }
    return identity_lane.get(catalog_category.casefold(), "other-specialized")


def treatment_lane(texture: TextureBlockInfo, catalog_category: str) -> str:
    """Organize work without granting enhancement permission.

    Exact prefix contracts take precedence. Otherwise the provenance-backed DAT
    category supplies a broad research lane. These labels describe what must be
    investigated next; ``cleaner_eligibility`` remains the safety authority.
    """

    category, _ = cleaner_eligibility(texture)
    if category == "eligible":
        return "restorable-now"
    if category == "ignored-original":
        return "unsupported-native-originals"
    if category == "unsupported-processing":
        return "indexed-enhancement"
    return protected_treatment_lane(texture_prefix(texture.texture_name), catalog_category)
