"""Apply the compact, bundled DAT identity catalog to a fresh installation scan."""
from __future__ import annotations

import json
from collections import Counter
from pathlib import Path
from typing import Mapping, MutableMapping

from .dat_catalog import normalize_dat_path, treatment_lane_counts_from_entry


IDENTITY_INDEX_SCHEMA_VERSION = 1
_ASSOCIATION_KINDS = {
    "zone-scenery",
    "zone-interior",
    "playable-race",
    "equipment-slot",
}


def load_catalog_identity_index(path: Path) -> dict[str, Mapping[str, object]]:
    document = json.loads(path.read_text(encoding="utf-8"))
    if int(document.get("schema_version", 0)) != IDENTITY_INDEX_SCHEMA_VERSION:
        raise ValueError(f"Unsupported catalog identity index schema: {path}")
    rows = document.get("entries")
    if not isinstance(rows, list):
        raise ValueError(f"Catalog identity index has no entries list: {path}")
    result: dict[str, Mapping[str, object]] = {}
    for row in rows:
        if not isinstance(row, Mapping):
            raise ValueError(f"Catalog identity index contains a non-object entry: {path}")
        relative_path = normalize_dat_path(str(row.get("path", "")))
        category = str(row.get("category", "")).strip().casefold()
        name = str(row.get("name", "")).strip()
        categories = row.get("categories")
        associations = row.get("associations", [])
        if not relative_path or not category or not name or not isinstance(categories, list):
            raise ValueError(f"Catalog identity index contains an incomplete entry: {path}")
        if not isinstance(associations, list):
            raise ValueError(f"Catalog identity index contains invalid associations: {path}")
        for association in associations:
            if not isinstance(association, Mapping) or str(association.get("kind", "")) not in _ASSOCIATION_KINDS:
                raise ValueError(f"Catalog identity index contains an unsupported association: {path}")
        key = relative_path.casefold()
        if key in result:
            raise ValueError(f"Catalog identity index repeats {relative_path}: {path}")
        result[key] = row
    return result


def apply_catalog_identity_index(
    catalog: MutableMapping[str, object],
    identity_index: Mapping[str, Mapping[str, object]],
) -> None:
    entries = catalog.get("entries")
    summary = catalog.get("summary")
    if not isinstance(entries, list) or not isinstance(summary, MutableMapping):
        raise ValueError("Catalog must contain entries and a summary")

    category_counts: Counter[str] = Counter()
    treatment_lane_counts: Counter[str] = Counter()
    lanes_by_usage: dict[str, Counter[str]] = {
        "table-referenced": Counter(),
        "not-table-referenced": Counter(),
        "unknown": Counter(),
    }
    known = 0
    for entry in entries:
        if not isinstance(entry, MutableMapping) or "relative_path" not in entry:
            raise ValueError("Catalog entry is not a path-bearing object")
        row = identity_index.get(normalize_dat_path(str(entry["relative_path"])).casefold())
        if row is not None:
            if str(entry.get("identity_status", "unknown")) != "known":
                category = str(row["category"])
                name = str(row["name"])
                categories = [str(value) for value in row.get("categories", [])]
                entry.update(
                    {
                        "identity_status": "known",
                        "display_name": name,
                        "category": category,
                        "confidence": "bundled-evidence",
                        "identity_categories": categories or [category],
                        "identity_names": [name],
                        "identity_evidence": [],
                    }
                )
            entry["bundled_collection_associations"] = list(row.get("associations", []))
        category = str(entry.get("category", "unknown"))
        category_counts[category] += 1
        known += str(entry.get("identity_status", "unknown")) == "known"
        if "protected_prefix_counts" in entry or str(entry.get("layout", "")).casefold() == "standalone-png":
            entry["treatment_lane_counts"] = treatment_lane_counts_from_entry(entry)
        lanes = entry.get("treatment_lane_counts", {})
        if isinstance(lanes, Mapping):
            normalized = {str(key): int(value) for key, value in lanes.items()}
            treatment_lane_counts.update(normalized)
            lanes_by_usage.setdefault(
                str(entry.get("client_usage_status", "unknown")), Counter()
            ).update(normalized)

    entries.sort(
        key=lambda entry: (
            str(entry.get("identity_status", "unknown")) != "known",
            str(entry.get("category", "unknown")).casefold(),
            str(entry.get("display_name", "")).casefold(),
            str(entry.get("relative_path", "")).casefold(),
        )
    )
    summary["known_dat_files"] = known
    summary["unknown_dat_files"] = len(entries) - known
    summary["category_counts"] = dict(sorted(category_counts.items()))
    summary["treatment_lane_counts"] = dict(sorted(treatment_lane_counts.items()))
    usage_summary_keys = {
        "table-referenced": "table_referenced_treatment_lane_counts",
        "not-table-referenced": "not_table_referenced_treatment_lane_counts",
        "unknown": "unknown_reachability_treatment_lane_counts",
    }
    for usage, summary_key in usage_summary_keys.items():
        summary[summary_key] = dict(sorted(lanes_by_usage[usage].items()))
