"""Normalized, additive collection memberships for an enriched DAT catalog.

Identity says what a DAT contains. An association says which understandable
collections it belongs to. Neither decides enhancement policy: per-block
eligibility and the DAT safety gates stay exactly where they are.

Every association is derived from an exact recorded source mapping or from an
explicit tracked definition in ``config/collection_definitions.json``. Region
rollups list their zones by exact name; no membership is guessed from a
substring, an internal texture name, or a thumbnail.
"""
from __future__ import annotations

import argparse
import json
import re
from collections import defaultdict
from pathlib import Path
from typing import Mapping, MutableMapping

from .dat_catalog import (
    CHARACTER_RACE_FAMILIES,
    character_races_from_entry,
    normalize_dat_path,
    write_catalog,
)


COLLECTIONS_SCHEMA_VERSION = 1
EVERYTHING_RESTORABLE_ID = "preset:everything-restorable"

FAMILY_ORDER = (
    "environment",
    "playable-characters",
    "equipment",
    "npcs-and-monsters",
    "furniture-and-objects",
    "effects",
    "images",
    "unclassified",
    "other",
    "diagnostic",
)

FAMILY_LABELS = {
    "environment": "Zones and regions",
    "playable-characters": "Playable characters",
    "equipment": "Equipment",
    "npcs-and-monsters": "NPCs and monsters",
    "furniture-and-objects": "Furniture and world objects",
    "effects": "Effects",
    "images": "Images and cutscenes",
    "unclassified": "Unclassified",
    "other": "Other",
    "diagnostic": "Diagnostic - needs human identity",
}

EQUIPMENT_SLOTS = ("Main", "Sub", "Range", "Head", "Body", "Hands", "Legs", "Feet")
WEARABLE_EQUIPMENT_SLOTS = frozenset({"head", "body", "hands", "legs", "feet"})
WEAPON_EQUIPMENT_SLOTS = frozenset({"main", "sub", "range"})

_IDENTITY_FAMILY = {
    "zone-scenery": "environment",
    "character-model": "playable-characters",
    "entity-model": "npcs-and-monsters",
    "effect": "effects",
    "animation": "effects",
    "furniture": "furniture-and-objects",
    "object": "furniture-and-objects",
    "map": "other",
    "ui": "other",
    "image": "images",
    "cutscene-artwork": "images",
    "unknown": "unclassified",
    "named-asset": "unclassified",
}

_IDENTITY_LABEL = {
    "zone-scenery": "All zone scenery",
    "character-model": "All character models",
    "entity-model": "NPCs and monsters",
    "effect": "Effects",
    "animation": "Effects",
    "furniture": "Furniture",
    "object": "World objects",
    "map": "Maps",
    "ui": "Interface",
    "image": "Images",
    "cutscene-artwork": "Cutscene artwork",
    "audio": "Audio resources",
    "npc-list": "Zone NPC lists",
    "event-data": "Zone event data",
    "dialog-text": "Zone dialog text",
    "unknown": "Unknown DATs",
    "named-asset": "Generically named assets",
}

_ZONE_SEED_SOURCE = "Vanalytics zone seed path table"
_PROJECT_ZONE_SOURCE = "FFXI Texture Lab verified zone identity"
_ALTANA_ASSET_SOURCE = "AltanaViewer maintained asset mapping"
_ALTANA_SUBROOM_SECTION = "zones_subrooms"

_SLUG_PATTERN = re.compile(r"[^a-z0-9]+")


def slugify(value: str) -> str:
    """Return a stable lowercase machine-readable identifier fragment."""

    return _SLUG_PATTERN.sub("-", value.strip().casefold()).strip("-")


def _evidence_rows(entry: Mapping[str, object]) -> list[Mapping[str, object]]:
    evidence = entry.get("identity_evidence")
    if not isinstance(evidence, list):
        return []
    return [row for row in evidence if isinstance(row, Mapping)]


def _details(row: Mapping[str, object]) -> Mapping[str, object]:
    details = row.get("details")
    return details if isinstance(details, Mapping) else {}


def _add(
    associations: MutableMapping[str, dict[str, object]],
    collection_id: str,
    kind: str,
    source: str,
) -> None:
    bucket = associations.setdefault(
        collection_id,
        {"id": collection_id, "kind": kind, "sources": set()},
    )
    bucket["sources"].add(source)  # type: ignore[union-attr]


def _zone_associations(
    entry: Mapping[str, object], associations: MutableMapping[str, dict[str, object]]
) -> dict[str, str]:
    """Record zone scenery and zone interior memberships; return zone slug -> label."""

    zone_labels: dict[str, str] = {}
    for row in _evidence_rows(entry):
        details = _details(row)
        source = str(row.get("source", ""))
        if source == _ZONE_SEED_SOURCE and str(details.get("role", "")) == "MODEL":
            zone = str(details.get("zone", "")).strip()
            slug = slugify(zone)
            if not slug:
                continue
            zone_labels[slug] = zone
            _add(associations, f"zone:{slug}", "zone-scenery", source)
        elif source == _PROJECT_ZONE_SOURCE and str(row.get("category", "")) == "zone-scenery":
            zone = str(details.get("zone", "")).strip()
            slug = slugify(zone)
            if not slug:
                continue
            zone_labels[slug] = zone
            _add(associations, f"zone:{slug}", "zone-scenery", source)
        elif source == _ALTANA_ASSET_SOURCE and str(row.get("category", "")) == "zone-scenery":
            sections = details.get("sections")
            labels = details.get("labels")
            if not isinstance(sections, list) or not isinstance(labels, list):
                continue
            interior = any(str(section).startswith(_ALTANA_SUBROOM_SECTION) for section in sections)
            for raw_label in labels:
                zone = str(raw_label).replace("_", " ").strip()
                slug = slugify(zone)
                if not slug:
                    continue
                if interior:
                    _add(associations, f"zone-interior:{slug}", "zone-interior", source)
                else:
                    zone_labels[slug] = zone
                    _add(associations, f"zone:{slug}", "zone-scenery", source)
    return zone_labels


def _race_associations(
    entry: Mapping[str, object], associations: MutableMapping[str, dict[str, object]]
) -> None:
    recorded_types: set[str] = set()
    for row in _evidence_rows(entry):
        groups = _details(row).get("groups")
        if not isinstance(groups, list):
            continue
        for group in groups:
            if isinstance(group, Mapping):
                model_type = str(group.get("type", "")).strip().casefold()
                if model_type:
                    recorded_types.add(model_type)

    if recorded_types and recorded_types <= WEAPON_EQUIPMENT_SLOTS:
        # Main, Sub, and Range retain their exact race evidence and Equipment membership,
        # but they are separate user-facing content rather than part of a race selection.
        return

    for race in character_races_from_entry(entry):
        _add(
            associations,
            f"race:{slugify(race)}",
            "playable-race",
            "catalog character-model race evidence",
        )


def _equipment_associations(
    entry: Mapping[str, object], associations: MutableMapping[str, dict[str, object]]
) -> None:
    slots = {slot.casefold(): slot for slot in EQUIPMENT_SLOTS}
    for row in _evidence_rows(entry):
        if str(row.get("category", "")) != "character-model":
            continue
        groups = _details(row).get("groups")
        if not isinstance(groups, list):
            continue
        for group in groups:
            if not isinstance(group, Mapping):
                continue
            slot = slots.get(str(group.get("type", "")).strip().casefold())
            if slot is None:
                continue
            _add(
                associations,
                f"equipment:{slugify(slot)}",
                "equipment-slot",
                str(row.get("source", "unknown")),
            )


def _identity_associations(
    entry: Mapping[str, object], associations: MutableMapping[str, dict[str, object]]
) -> None:
    categories = entry.get("identity_categories")
    values = [str(value) for value in categories] if isinstance(categories, list) else []
    if not values:
        values = [str(entry.get("category", "unknown"))]
    for category in dict.fromkeys(values):
        presented_category = "effect" if category == "animation" else category
        _add(
            associations,
            f"identity:{presented_category}",
            "identity",
            "catalog identity category",
        )


def _usage_associations(
    entry: Mapping[str, object], associations: MutableMapping[str, dict[str, object]]
) -> None:
    if str(entry.get("client_usage_status", "unknown")) == "not-table-referenced":
        _add(
            associations,
            "usage:not-table-referenced",
            "client-usage",
            "selected client FTABLE/VTABLE mapping",
        )


def _special_selection_associations(
    entry: Mapping[str, object], associations: MutableMapping[str, dict[str, object]]
) -> None:
    if (
        str(entry.get("workflow_status", "")) != "analyzable"
        or int(entry.get("eligible_texture_count", 0) or 0) < 1
    ):
        return
    if int(entry.get("protected_texture_count", 0) or 0) > 0:
        _add(
            associations,
            "other:optional-protected",
            "other-policy",
            "exact keep-original policy inventory",
        )


def _bundled_associations(
    entry: Mapping[str, object], associations: MutableMapping[str, dict[str, object]]
) -> dict[str, str]:
    zone_labels: dict[str, str] = {}
    rows = entry.get("bundled_collection_associations", [])
    if not isinstance(rows, list):
        raise ValueError("Bundled collection associations must be a list")
    bundled_equipment_slots = {
        str(row.get("id", "")).split(":", 1)[1]
        for row in rows
        if isinstance(row, Mapping)
        and str(row.get("kind", "")) == "equipment-slot"
        and str(row.get("id", "")).startswith("equipment:")
    }
    include_in_race = (
        not bundled_equipment_slots
        or not bundled_equipment_slots <= WEAPON_EQUIPMENT_SLOTS
    )
    for row in rows:
        if not isinstance(row, Mapping):
            raise ValueError("Bundled collection association must be an object")
        collection_id = str(row.get("id", "")).strip().casefold()
        kind = str(row.get("kind", "")).strip()
        label = str(row.get("label", "")).strip()
        if not collection_id or not kind:
            raise ValueError("Bundled collection association is incomplete")
        if kind == "playable-race" and not include_in_race:
            continue
        _add(associations, collection_id, kind, "bundled identity catalog")
        if kind in {"zone-scenery", "zone-interior"}:
            zone_labels[collection_id.split(":", 1)[1]] = label.removesuffix(
                " scenery"
            ).removesuffix(" interiors")
    return zone_labels


def entry_associations(entry: Mapping[str, object]) -> tuple[list[dict[str, object]], dict[str, str]]:
    """Return this DAT's additive collection memberships and its zone labels."""

    associations: dict[str, dict[str, object]] = {}
    zone_labels = _bundled_associations(entry, associations)
    zone_labels.update(_zone_associations(entry, associations))
    _race_associations(entry, associations)
    _equipment_associations(entry, associations)
    _identity_associations(entry, associations)
    _usage_associations(entry, associations)
    _special_selection_associations(entry, associations)
    rows = [
        {
            "id": bucket["id"],
            "kind": bucket["kind"],
            "sources": sorted(bucket["sources"], key=str.casefold),  # type: ignore[arg-type]
        }
        for bucket in associations.values()
    ]
    rows.sort(key=lambda row: str(row["id"]))
    return rows, zone_labels


def _collection_description(collection_id: str, kind: str, label: str) -> str:
    if kind == "zone-scenery":
        return f"Main zone scenery DATs recorded for {label.removesuffix(' scenery')}."
    if kind == "zone-interior":
        zone = label.removesuffix(" interiors")
        return f"Interior and sub-room scenery DATs recorded separately from the main {zone} zone."
    if kind == "playable-race":
        race = label.removesuffix(" characters")
        return (
            f"Base character and wearable Head, Body, Hands, Legs, and Feet DATs whose "
            f"evidence names the {race} family, including every gender variant recorded for it."
        )
    if kind == "equipment-slot":
        slot = label.removesuffix(" equipment appearances")
        return f"Character-model DATs recorded as {slot}-slot appearances."
    if collection_id == "identity:unknown":
        return (
            "Texture-bearing DATs with no provenance-backed identity yet. Shown for "
            "diagnosis; never a default processing selection."
        )
    if collection_id == "identity:named-asset":
        return (
            "DATs that only carry a generic community name. Shown for diagnosis; never a "
            "default processing selection."
        )
    if collection_id == "usage:not-table-referenced":
        return (
            "Physical texture DATs that the selected client's active FTABLE/VTABLE mapping "
            "cannot address. Previewable in Lab, excluded from projects and Do It All."
        )
    if kind == "unclassified-bank":
        return f"Actionable uncataloged textures found in {label}."
    if kind == "unclassified-dat":
        return "An actionable texture DAT whose content has not been classified yet."
    if kind == "other-policy":
        return (
            "Recognized, resizeable textures that Texture Foundry deliberately keeps original "
            "unless the user explicitly opts in through Other."
        )
    return f"Every catalogued DAT whose identity evidence includes {collection_id.split(':', 1)[1]}."


def _blank_totals() -> dict[str, object]:
    return {
        "dat_paths": [],
        "texture_count": 0,
        "eligible_texture_count": 0,
        "protected_texture_count": 0,
        "ignored_original_texture_count": 0,
        "unsupported_processing_texture_count": 0,
        "blocked_dat_count": 0,
        "selectable_texture_count": 0,
        "selectable_eligible_texture_count": 0,
        "not_table_referenced_dat_count": 0,
        "not_table_referenced_texture_count": 0,
        "treatment_lane_counts": defaultdict(int),
        "sources": set(),
    }


def _accumulate(bucket: dict[str, object], entry: Mapping[str, object]) -> None:
    bucket["dat_paths"].append(normalize_dat_path(str(entry["relative_path"])))  # type: ignore[union-attr]
    for key in (
        "texture_count",
        "eligible_texture_count",
        "protected_texture_count",
        "ignored_original_texture_count",
        "unsupported_processing_texture_count",
    ):
        bucket[key] = int(bucket[key]) + int(entry.get(key, 0) or 0)
    usage_status = str(entry.get("client_usage_status", "unknown"))
    if usage_status == "not-table-referenced":
        bucket["not_table_referenced_dat_count"] = (
            int(bucket["not_table_referenced_dat_count"]) + 1
        )
        bucket["not_table_referenced_texture_count"] = (
            int(bucket["not_table_referenced_texture_count"])
            + int(entry.get("texture_count", 0) or 0)
        )
    elif str(entry.get("workflow_status", "")) == "analyzable":
        actionable = int(entry.get("eligible_texture_count", 0) or 0)
        bucket["selectable_texture_count"] = int(bucket["selectable_texture_count"]) + int(
            actionable
        )
        bucket["selectable_eligible_texture_count"] = int(
            bucket["selectable_eligible_texture_count"]
        ) + int(entry.get("eligible_texture_count", 0) or 0)
    lane_counts = entry.get("treatment_lane_counts")
    if isinstance(lane_counts, Mapping):
        target = bucket["treatment_lane_counts"]
        for lane, count in lane_counts.items():
            target[str(lane)] += int(count)  # type: ignore[index]
    if str(entry.get("workflow_status", "")) != "analyzable" or usage_status == "not-table-referenced":
        bucket["blocked_dat_count"] = int(bucket["blocked_dat_count"]) + 1


def load_definitions(path: Path | None) -> dict[str, object]:
    if path is None:
        return {"schema_version": COLLECTIONS_SCHEMA_VERSION, "regions": []}
    document = json.loads(path.read_text(encoding="utf-8-sig"))
    if int(document.get("schema_version", 0)) != COLLECTIONS_SCHEMA_VERSION:
        raise ValueError(
            f"Unsupported collection definition schema in {path}; expected {COLLECTIONS_SCHEMA_VERSION}."
        )
    regions = document.get("regions")
    if not isinstance(regions, list):
        raise ValueError(f"Collection definitions must contain a regions list: {path}")
    seen: set[str] = set()
    for region in regions:
        if not isinstance(region, Mapping):
            raise ValueError(f"Region definition is not an object: {path}")
        region_id = str(region.get("id", ""))
        if not region_id.startswith("region:") or region_id != region_id.casefold():
            raise ValueError(f"Region ids must be lowercase and start with 'region:': {region_id}")
        if region_id in seen:
            raise ValueError(f"Duplicate region definition id: {region_id}")
        seen.add(region_id)
        zones = region.get("zones")
        if not isinstance(zones, list) or not zones:
            raise ValueError(f"Region {region_id} must list at least one exact zone name.")
    return document


def build_collections(
    catalog: MutableMapping[str, object],
    definitions: Mapping[str, object] | None = None,
) -> MutableMapping[str, object]:
    """Attach normalized additive collections to an enriched catalog document."""

    entries = catalog.get("entries")
    if not isinstance(entries, list):
        raise ValueError("Catalog must contain an entries list")

    buckets: dict[str, dict[str, object]] = {}
    metadata: dict[str, dict[str, str]] = {}
    zone_labels: dict[str, str] = {}
    zone_members: dict[str, list[str]] = defaultdict(list)
    entries_by_path: dict[str, MutableMapping[str, object]] = {}

    for entry in entries:
        if not isinstance(entry, MutableMapping) or "relative_path" not in entry:
            raise ValueError("Catalog entry is not a path-bearing object")
        rows, labels = entry_associations(entry)
        entry["collections"] = rows
        entry.pop("bundled_collection_associations", None)
        path = normalize_dat_path(str(entry["relative_path"]))
        entries_by_path[path.casefold()] = entry
        for slug, label in labels.items():
            zone_labels.setdefault(slug, label)
        for row in rows:
            collection_id = str(row["id"])
            bucket = buckets.setdefault(collection_id, _blank_totals())
            _accumulate(bucket, entry)
            bucket["sources"].update(row["sources"])  # type: ignore[union-attr]
            if collection_id not in metadata:
                metadata[collection_id] = {"kind": str(row["kind"])}
            if str(row["kind"]) == "zone-scenery":
                zone_members[collection_id].append(path)

    documents: list[dict[str, object]] = []
    for collection_id, bucket in buckets.items():
        kind = metadata[collection_id]["kind"]
        label = _collection_label(collection_id, kind, zone_labels)
        family = _collection_family(collection_id, kind)
        documents.append(
            {
                "id": collection_id,
                "family": family,
                "kind": kind,
                "label": label,
                "description": _collection_description(collection_id, kind, label),
                "diagnostic": family == "diagnostic",
                "dat_count": len(bucket["dat_paths"]),  # type: ignore[arg-type]
                "blocked_dat_count": int(bucket["blocked_dat_count"]),
                "selectable_texture_count": int(bucket["selectable_texture_count"]),
                "selectable_eligible_texture_count": int(
                    bucket["selectable_eligible_texture_count"]
                ),
                "not_table_referenced_dat_count": int(
                    bucket["not_table_referenced_dat_count"]
                ),
                "not_table_referenced_texture_count": int(
                    bucket["not_table_referenced_texture_count"]
                ),
                "texture_count": int(bucket["texture_count"]),
                "eligible_texture_count": int(bucket["eligible_texture_count"]),
                "protected_texture_count": int(bucket["protected_texture_count"]),
                "ignored_original_texture_count": int(
                    bucket["ignored_original_texture_count"]
                ),
                "unsupported_processing_texture_count": int(
                    bucket["unsupported_processing_texture_count"]
                ),
                "treatment_lane_counts": dict(
                    sorted(bucket["treatment_lane_counts"].items())  # type: ignore[union-attr]
                ),
                "evidence_sources": sorted(bucket["sources"], key=str.casefold),  # type: ignore[arg-type]
                "dat_paths": sorted(bucket["dat_paths"], key=str.casefold),  # type: ignore[arg-type]
            }
        )

    documents.extend(
        _region_collections(definitions, zone_members, zone_labels, entries_by_path)
    )
    restorable_bucket = _blank_totals()
    for entry in entries:
        if (
            isinstance(entry, Mapping)
            and str(entry.get("workflow_status", "")) == "analyzable"
            and str(entry.get("client_usage_status", "unknown")) != "not-table-referenced"
            and int(entry.get("eligible_texture_count", 0) or 0) > 0
        ):
            _accumulate(restorable_bucket, entry)
    if restorable_bucket["dat_paths"]:
        documents.append(
            {
                "id": EVERYTHING_RESTORABLE_ID,
                "family": "diagnostic",
                "kind": "preset",
                "label": "Everything enhanceable",
                "description": (
                    "Every client-active DAT with at least one implemented enhancement path. "
                    "Only codec-limited blocks inside them remain original."
                ),
                "diagnostic": True,
                "dat_count": len(restorable_bucket["dat_paths"]),  # type: ignore[arg-type]
                "blocked_dat_count": 0,
                "selectable_texture_count": int(restorable_bucket["selectable_texture_count"]),
                "selectable_eligible_texture_count": int(
                    restorable_bucket["selectable_eligible_texture_count"]
                ),
                "not_table_referenced_dat_count": 0,
                "not_table_referenced_texture_count": 0,
                "texture_count": int(restorable_bucket["texture_count"]),
                "eligible_texture_count": int(restorable_bucket["eligible_texture_count"]),
                "protected_texture_count": int(restorable_bucket["protected_texture_count"]),
                "ignored_original_texture_count": int(
                    restorable_bucket["ignored_original_texture_count"]
                ),
                "unsupported_processing_texture_count": int(
                    restorable_bucket["unsupported_processing_texture_count"]
                ),
                "treatment_lane_counts": dict(
                    sorted(restorable_bucket["treatment_lane_counts"].items())  # type: ignore[union-attr]
                ),
                "evidence_sources": [],
                "dat_paths": sorted(restorable_bucket["dat_paths"], key=str.casefold),  # type: ignore[arg-type]
            }
        )
    documents.sort(key=lambda row: (FAMILY_ORDER.index(str(row["family"])), str(row["id"])))
    catalog["collections_schema_version"] = COLLECTIONS_SCHEMA_VERSION
    catalog["collection_families"] = [
        {"id": family, "label": FAMILY_LABELS[family]} for family in FAMILY_ORDER
    ]
    catalog["collections"] = documents
    catalog["collection_policy"] = (
        "Associations are additive and evidence-backed. Enhancement eligibility follows the "
        "implemented codec path, not a semantic protection category."
    )
    summary = catalog.get("summary")
    if isinstance(summary, MutableMapping):
        summary["collection_count"] = len(documents)
    _order_top_level(catalog)
    return catalog


_TOP_LEVEL_ORDER = (
    "schema_version",
    "generated_at_utc",
    "game_root",
    "collections_schema_version",
    "policy",
    "collection_policy",
    "summary",
    "collection_families",
    "collections",
)


def _order_top_level(catalog: MutableMapping[str, object]) -> None:
    """Keep the small header fields first so a reader can identify a catalog cheaply."""

    ordered = {key: catalog[key] for key in _TOP_LEVEL_ORDER if key in catalog}
    ordered.update({key: value for key, value in catalog.items() if key not in ordered})
    catalog.clear()
    catalog.update(ordered)


def _collection_label(collection_id: str, kind: str, zone_labels: Mapping[str, str]) -> str:
    if kind in {"zone-scenery", "zone-interior"}:
        slug = collection_id.split(":", 1)[1]
        zone = zone_labels.get(slug, slug.replace("-", " ").title())
        return f"{zone} scenery" if kind == "zone-scenery" else f"{zone} interiors"
    if kind == "playable-race":
        slug = collection_id.split(":", 1)[1]
        race = next(
            (family for family in CHARACTER_RACE_FAMILIES if slugify(family) == slug),
            slug.title(),
        )
        return f"{race} characters"
    if kind == "equipment-slot":
        slug = collection_id.split(":", 1)[1]
        slot = next((value for value in EQUIPMENT_SLOTS if slugify(value) == slug), slug.title())
        return f"{slot} equipment appearances"
    if kind == "client-usage":
        return "Legacy / not used by this client"
    if kind == "unclassified-bank":
        return collection_id.split(":", 1)[1].upper()
    if kind == "unclassified-dat":
        path = collection_id.split(":", 1)[1]
        return "/".join(path.split("/")[1:])
    if kind == "other-policy":
        return "Optional effects and special textures"
    category = collection_id.split(":", 1)[1]
    return _IDENTITY_LABEL.get(category, category.replace("-", " ").capitalize())


def _collection_family(collection_id: str, kind: str) -> str:
    if kind in {"zone-scenery", "zone-interior", "region"}:
        return "environment"
    if kind == "playable-race":
        return "playable-characters"
    if kind == "equipment-slot":
        return "equipment"
    if kind == "client-usage":
        return "diagnostic"
    if kind.startswith("unclassified-"):
        return "unclassified"
    if kind == "other-policy":
        return "other"
    return _IDENTITY_FAMILY.get(collection_id.split(":", 1)[1], "other")


def _region_collections(
    definitions: Mapping[str, object] | None,
    zone_members: Mapping[str, list[str]],
    zone_labels: Mapping[str, str],
    entries_by_path: Mapping[str, MutableMapping[str, object]],
) -> list[dict[str, object]]:
    regions = (definitions or {}).get("regions")
    if not isinstance(regions, list):
        return []
    result: list[dict[str, object]] = []
    for region in regions:
        if not isinstance(region, Mapping):
            continue
        region_id = str(region["id"])
        paths: list[str] = []
        missing: list[str] = []
        for zone_name in region["zones"]:  # type: ignore[union-attr]
            slug = slugify(str(zone_name))
            members = zone_members.get(f"zone:{slug}")
            if not members:
                missing.append(str(zone_name))
                continue
            paths.extend(members)
        unique = sorted(dict.fromkeys(paths), key=str.casefold)
        bucket = _blank_totals()
        for path in unique:
            entry = entries_by_path.get(path.casefold())
            if entry is None:
                continue
            _accumulate(bucket, entry)
        for path in unique:
            entry = entries_by_path.get(path.casefold())
            if entry is None:
                continue
            rows = entry.get("collections")
            if isinstance(rows, list) and not any(
                str(row.get("id")) == region_id for row in rows if isinstance(row, Mapping)
            ):
                rows.append(
                    {
                        "id": region_id,
                        "kind": "region",
                        "sources": ["project collection definitions"],
                    }
                )
                rows.sort(key=lambda row: str(row["id"]))
        result.append(
            {
                "id": region_id,
                "family": "environment",
                "kind": "region",
                "label": str(region.get("label", region_id)),
                "description": str(region.get("description", "")),
                "diagnostic": False,
                "dat_count": len(bucket["dat_paths"]),  # type: ignore[arg-type]
                "blocked_dat_count": int(bucket["blocked_dat_count"]),
                "selectable_texture_count": int(bucket["selectable_texture_count"]),
                "selectable_eligible_texture_count": int(
                    bucket["selectable_eligible_texture_count"]
                ),
                "not_table_referenced_dat_count": int(
                    bucket["not_table_referenced_dat_count"]
                ),
                "not_table_referenced_texture_count": int(
                    bucket["not_table_referenced_texture_count"]
                ),
                "texture_count": int(bucket["texture_count"]),
                "eligible_texture_count": int(bucket["eligible_texture_count"]),
                "protected_texture_count": int(bucket["protected_texture_count"]),
                "ignored_original_texture_count": int(
                    bucket["ignored_original_texture_count"]
                ),
                "unsupported_processing_texture_count": int(
                    bucket["unsupported_processing_texture_count"]
                ),
                "treatment_lane_counts": dict(
                    sorted(bucket["treatment_lane_counts"].items())  # type: ignore[union-attr]
                ),
                "evidence_sources": ["project collection definitions"],
                "missing_zones": missing,
                "dat_paths": sorted(bucket["dat_paths"], key=str.casefold),  # type: ignore[arg-type]
            }
        )
    return result


def collection_report(catalog: Mapping[str, object]) -> dict[str, object]:
    collections = catalog.get("collections")
    rows = collections if isinstance(collections, list) else []
    by_family: dict[str, int] = defaultdict(int)
    for row in rows:
        if isinstance(row, Mapping):
            by_family[str(row.get("family", "other"))] += 1
    return {
        "collections_schema_version": COLLECTIONS_SCHEMA_VERSION,
        "collection_count": len(rows),
        "collections_by_family": {family: by_family[family] for family in FAMILY_ORDER if by_family[family]},
        "regions": [
            {
                "id": row["id"],
                "dat_count": row["dat_count"],
                "dat_paths": row["dat_paths"],
                "missing_zones": row.get("missing_zones", []),
            }
            for row in rows
            if isinstance(row, Mapping) and row.get("kind") == "region"
        ],
    }


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Attach normalized additive collections to an enriched DAT catalog."
    )
    parser.add_argument("--catalog", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--definitions", type=Path)
    args = parser.parse_args()

    catalog = json.loads(args.catalog.read_text(encoding="utf-8-sig"))
    definitions = load_definitions(args.definitions)
    build_collections(catalog, definitions)
    write_catalog(catalog, args.output)
    print(json.dumps(collection_report(catalog), indent=2))


if __name__ == "__main__":
    main()
