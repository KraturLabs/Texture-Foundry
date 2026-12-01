from __future__ import annotations

import argparse
import json
import re
import struct
from collections import Counter, defaultdict
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable, Iterable, Mapping

from .dat_writer import (
    BLOCK_ALIGNMENT,
    BLOCK_HEADER_SIZE,
    BLOCK_SIZE_UNITS_MASK,
    IMAGE_BLOCK_TYPE,
    PNG_SIGNATURE,
    DatFormatError,
    _validate_png,
    discover_dats,
)
from .dat_reachability import load_active_dat_index
from .eligibility import (
    protected_treatment_lane,
    texture_prefix,
)
from .extract_dat import TextureBlockInfo, scan_texture_blocks
from .policy_routing import PolicySet, load_policy_set, route_texture


CHARACTER_RACE_FAMILIES = ("Hume", "Elvaan", "Tarutaru", "Mithra", "Galka")
_NON_CONTENT_TABLE_PATTERN = re.compile(r"^(?:F|V)TABLE(?:[0-9]+)?\.DAT$", re.IGNORECASE)
DEFAULT_UI_MAP_DAT_EXCLUSIONS_PATH = (
    Path(__file__).resolve().parents[2] / "config" / "ui_map_dat_exclusions.json"
)


@dataclass(frozen=True)
class IdentityEvidence:
    path: str
    display_name: str
    category: str
    confidence: str
    source: str
    source_ref: str
    note: str = ""
    priority: int = 0
    details: dict[str, object] | None = None


def normalize_dat_path(value: str) -> str:
    """Return a stable slash-separated DAT path without changing its volume name."""

    return "/".join(part for part in value.replace("\\", "/").split("/") if part)


def is_non_content_dat_path(relative_path: str) -> bool:
    """Return whether a discovered DAT is metadata/state rather than texture content."""

    normalized = normalize_dat_path(relative_path)
    parts = normalized.split("/")
    return bool(parts and parts[0].casefold() == "user") or bool(
        parts and _NON_CONTENT_TABLE_PATTERN.fullmatch(parts[-1])
    )


def load_ui_map_dat_exclusions(
    path: Path = DEFAULT_UI_MAP_DAT_EXCLUSIONS_PATH,
) -> frozenset[str]:
    payload = json.loads(path.resolve().read_text(encoding="utf-8"))
    values = payload.get("paths")
    if payload.get("schema_version") != 1 or not isinstance(values, list) or not values:
        raise ValueError("The UI/map DAT exclusion list is invalid")
    normalized = tuple(normalize_dat_path(str(value)).casefold() for value in values)
    pattern = re.compile(r"^rom(?:[1-9][0-9]*)?/\d+/\d+\.dat$")
    if len(set(normalized)) != len(normalized) or any(pattern.fullmatch(value) is None for value in normalized):
        raise ValueError("The UI/map DAT exclusion list contains an invalid or duplicate path")
    return frozenset(normalized)


def character_races_from_entry(entry: Mapping[str, object] | None) -> list[str]:
    """Return playable race families backed by structured character-model evidence."""

    categories = entry.get("identity_categories") if entry else None
    category_values = {str(value).casefold() for value in categories} if isinstance(categories, list) else set()
    if not entry or (
        str(entry.get("category", "")).casefold() != "character-model"
        and "character-model" not in category_values
    ):
        return []
    found: set[str] = set()
    evidence = entry.get("identity_evidence")
    if not isinstance(evidence, list):
        return []
    for item in evidence:
        if not isinstance(item, Mapping):
            continue
        details = item.get("details")
        groups = details.get("groups") if isinstance(details, Mapping) else None
        if not isinstance(groups, list):
            continue
        for group in groups:
            if not isinstance(group, Mapping):
                continue
            race = str(group.get("race", "")).strip().casefold()
            for family in CHARACTER_RACE_FAMILIES:
                if race == family.casefold() or race.startswith(family.casefold() + " "):
                    found.add(family)
                    break
    return [family for family in CHARACTER_RACE_FAMILIES if family in found]


def _identity_key(value: str) -> str:
    return normalize_dat_path(value).casefold()


def load_verified_identities(path: Path) -> list[IdentityEvidence]:
    document = json.loads(path.read_text(encoding="utf-8"))
    rows = document.get("identities")
    if not isinstance(rows, list):
        raise ValueError(f"Identity file has no identities list: {path}")
    identities: list[IdentityEvidence] = []
    for row in rows:
        if not isinstance(row, dict):
            raise ValueError(f"Identity row is not an object: {path}")
        has_path = "path" in row
        has_paths = "paths" in row
        if has_path == has_paths:
            raise ValueError(f"Identity row must contain exactly one of path or paths: {path}")
        raw_paths = [row["path"]] if has_path else row["paths"]
        if not isinstance(raw_paths, list) or not raw_paths:
            raise ValueError(f"Identity row paths must be a non-empty list: {path}")
        normalized_paths = [normalize_dat_path(str(value)) for value in raw_paths]
        if any(not value for value in normalized_paths):
            raise ValueError(f"Identity row contains an empty path: {path}")
        if len({value.casefold() for value in normalized_paths}) != len(normalized_paths):
            raise ValueError(f"Identity row contains duplicate paths: {path}")
        for verified_path in normalized_paths:
            identities.append(
                IdentityEvidence(
                    path=verified_path,
                    display_name=str(row["display_name"]),
                    category=str(row["category"]),
                    confidence=str(row.get("confidence", "verified")),
                    source=str(row.get("source", "project identity override")),
                    source_ref=str(row.get("source_ref", path)),
                    note=str(row.get("note", "")),
                    priority=100,
                    details=dict(row["details"])
                    if isinstance(row.get("details"), dict)
                    else None,
                )
            )
    return identities


def _summarize_model_group(race: str, model_type: str, model_ids: list[int]) -> str:
    if len(model_ids) == 1:
        return f"{race} {model_type} model {model_ids[0]}"
    return f"{race} {model_type} models ({len(model_ids)} IDs)"


def load_race_model_identities(
    metadata_root: Path,
    *,
    repository_url: str = "https://github.com/Xenonsmurf/FFXI-DATS",
    repository_commit: str = "",
) -> list[IdentityEvidence]:
    """Load exact path facts from FFXI-DATS race-specific model metadata.

    Several model IDs can intentionally resolve to the same physical DAT, so rows are
    grouped rather than pretending that one model ID owns the whole file.
    """

    rows_by_path: dict[str, list[dict[str, object]]] = defaultdict(list)
    files = sorted(metadata_root.rglob("*.json"), key=lambda item: str(item).casefold())
    if not files:
        raise ValueError(f"No model metadata JSON files found under {metadata_root}")
    for metadata_path in files:
        rows = json.loads(metadata_path.read_text(encoding="utf-8-sig"))
        if not isinstance(rows, list):
            continue
        for row in rows:
            if not isinstance(row, dict) or not row.get("Path"):
                continue
            path = normalize_dat_path(str(row["Path"]))
            rows_by_path[_identity_key(path)].append(row)

    identities: list[IdentityEvidence] = []
    for grouped_rows in rows_by_path.values():
        path = normalize_dat_path(str(grouped_rows[0]["Path"]))
        groups: dict[tuple[str, str], set[int]] = defaultdict(set)
        for row in grouped_rows:
            race = str(row.get("Race", "Unknown race")).strip()
            model_type = str(row.get("Type", "Model")).strip()
            try:
                model_id = int(row.get("ModelID", -1))
            except (TypeError, ValueError):
                model_id = -1
            groups[(race, model_type)].add(model_id)

        summaries = [
            _summarize_model_group(race, model_type, sorted(model_ids))
            for (race, model_type), model_ids in sorted(groups.items())
        ]
        display_name = summaries[0]
        if len(summaries) > 1:
            display_name = f"{summaries[0]} + {len(summaries) - 1} related model group(s)"
        details = {
            "record_count": len(grouped_rows),
            "groups": [
                {
                    "race": race,
                    "type": model_type,
                    "model_ids": sorted(model_ids),
                }
                for (race, model_type), model_ids in sorted(groups.items())
            ],
        }
        source_ref = repository_url
        if repository_commit:
            source_ref = f"{repository_url}/tree/{repository_commit}/Race%20specific%20model%20dats"
        identities.append(
            IdentityEvidence(
                path=path,
                display_name=display_name,
                category="character-model",
                confidence="metadata-exact",
                source="Xenonsmurf/FFXI-DATS race-specific model metadata",
                source_ref=source_ref,
                note="Exact DAT path metadata; multiple model IDs may share one physical DAT.",
                priority=60,
                details=details,
            )
        )
    return identities


_MAP_ROW = re.compile(
    r"^\|\s*(?P<zone>[^|]+?)\s*\|\s*(?P<path>(?:ROM[^|]*?/)?\d+\.DAT)\s*\|",
    re.IGNORECASE,
)


def load_map_identities(
    zones_markdown: Path,
    *,
    repository_url: str = "https://github.com/xurion/ffxi-map-dats",
    repository_commit: str = "",
) -> list[IdentityEvidence]:
    """Load exact map-resource paths without treating them as zone scenery."""

    source_ref = f"{repository_url}/blob/master/ZONES.md"
    if repository_commit:
        source_ref = f"{repository_url}/blob/{repository_commit}/ZONES.md"
    identities: list[IdentityEvidence] = []
    for line in zones_markdown.read_text(encoding="utf-8-sig").splitlines():
        match = _MAP_ROW.match(line)
        if not match:
            continue
        zone = match.group("zone").strip()
        path = normalize_dat_path(match.group("path"))
        identities.append(
            IdentityEvidence(
                path=path,
                display_name=f"{zone} map",
                category="map",
                confidence="metadata-exact",
                source="xurion/ffxi-map-dats zone map table",
                source_ref=source_ref,
                note="This identifies an in-game map resource, not zone scenery.",
                priority=80,
            )
        )
    if not identities:
        raise ValueError(f"No map DAT rows found in {zones_markdown}")
    return identities


def build_identity_index(
    identities: Iterable[IdentityEvidence],
) -> dict[str, list[IdentityEvidence]]:
    index: dict[str, list[IdentityEvidence]] = defaultdict(list)
    for identity in identities:
        index[_identity_key(identity.path)].append(identity)
    for evidence in index.values():
        evidence.sort(key=lambda row: (-row.priority, row.display_name.casefold()))
    return dict(index)


def _png_dimensions(data: bytes) -> tuple[int, int]:
    if len(data) < 24:
        raise ValueError("Standalone PNG is too short to contain IHDR dimensions")
    return struct.unpack_from(">II", data, 16)


def _texture_summary(
    textures: list[TextureBlockInfo],
    catalog_category: str = "unknown",
    *,
    source_data: bytes | None = None,
    policy_set: PolicySet | None = None,
) -> dict[str, object]:
    active_policy_set = policy_set or load_policy_set()
    routes = [
        route_texture(texture, active_policy_set, source_data=source_data)
        for texture in textures
    ]
    eligibility = Counter(route.category for route in routes)
    protected_prefix_counts = Counter(
        texture_prefix(texture.texture_name)
        for texture, route in zip(textures, routes)
        if route.category == "protected"
    )
    protected_treatment_lane_counts: Counter[str] = Counter()
    treatment_lane_counts: Counter[str] = Counter()
    for texture, route in zip(textures, routes):
        if route.category == "eligible":
            lane = "restorable-now"
        elif route.category == "ignored-original":
            lane = "unsupported-native-originals"
        elif route.category == "unsupported-processing":
            lane = "indexed-enhancement"
        elif route.category == "protected":
            lane = protected_treatment_lane(
                texture_prefix(texture.texture_name), catalog_category
            )
            protected_treatment_lane_counts[lane] += 1
        else:
            lane = "unclassified"
        treatment_lane_counts[lane] += 1
    return {
        "texture_count": len(textures),
        "eligible_texture_count": eligibility.get("eligible", 0),
        "protected_texture_count": eligibility.get("protected", 0),
        "ignored_original_texture_count": eligibility.get("ignored-original", 0),
        "unsupported_processing_texture_count": eligibility.get("unsupported-processing", 0),
        "format_counts": dict(sorted(Counter(row.texture_format for row in textures).items())),
        "dimensions": sorted({f"{row.width}x{row.height}" for row in textures}),
        "texture_names": sorted({row.texture_name.strip() for row in textures}, key=str.casefold),
        "treatment_lane_counts": dict(sorted(treatment_lane_counts.items())),
        "protected_prefix_counts": dict(sorted(protected_prefix_counts.items())),
        "protected_treatment_lane_counts": dict(
            sorted(protected_treatment_lane_counts.items())
        ),
    }


STRUCTURAL_CACHE_SCHEMA_VERSION = 1
STRUCTURAL_SEMANTICS_VERSION = 1


def _texture_from_structural(value: object) -> TextureBlockInfo | None:
    if not isinstance(value, dict):
        return None
    fields = (
        "block_index", "block_offset", "block_size", "block_name", "texture_name",
        "flag", "texture_format", "width", "height", "payload_offset", "payload_size",
    )
    if any(field not in value for field in fields):
        return None
    if any(type(value[field]) is not int for field in (
        "block_index", "block_offset", "block_size", "flag", "width", "height",
        "payload_offset", "payload_size",
    )):
        return None
    if any(not isinstance(value[field], str) for field in (
        "block_name", "texture_name", "texture_format",
    )):
        return None
    if any(value[field] < 0 for field in (
        "block_index", "block_offset", "block_size", "flag", "width", "height",
        "payload_offset", "payload_size",
    )):
        return None
    return TextureBlockInfo(**{field: value[field] for field in fields})


def _valid_structural_record(value: object) -> bool:
    if not isinstance(value, dict):
        return False
    layout = value.get("layout")
    if layout not in {"block-container", "opaque", "standalone-png"}:
        return False
    if type(value.get("byte_count")) is not int or value["byte_count"] < 0:
        return False
    textures = value.get("textures")
    if not isinstance(textures, list):
        return False
    parsed = [_texture_from_structural(item) for item in textures]
    if any(item is None for item in parsed):
        return False
    for key in ("writer_offsets", "extractor_offsets"):
        offsets = value.get(key)
        if not isinstance(offsets, list) or any(type(item) is not int or item < 0 for item in offsets):
            return False
    if layout == "block-container":
        return (
            isinstance(value.get("gate_0b_matches"), bool)
            and value.get("workflow_status") in {"analyzable", "needs-format-support"}
            and value["extractor_offsets"] == [item["block_offset"] for item in textures]
            and ((value["gate_0b_matches"] and value["writer_offsets"] == value["extractor_offsets"])
                 or (not value["gate_0b_matches"] and value["writer_offsets"] != value["extractor_offsets"]))
        ) or (
            not textures and not value["writer_offsets"] and not value["extractor_offsets"]
            and "gate_0b_matches" not in value and "workflow_status" not in value
        )
    if layout == "standalone-png":
        dimensions = value.get("dimensions")
        return (
            len(textures) == 0 and value["writer_offsets"] == []
            and value["extractor_offsets"] == []
            and value.get("gate_0b_matches") is None
            and value.get("workflow_status") == "protected-standalone-image"
            and isinstance(dimensions, list) and len(dimensions) == 2
            and all(type(item) is int and item > 0 for item in dimensions)
        )
    return not textures and not value["writer_offsets"] and not value["extractor_offsets"]


def _load_structural_cache(path: Path | None, semantics_version: int = STRUCTURAL_SEMANTICS_VERSION) -> dict[str, dict[str, object]]:
    if path is None or not path.is_file():
        return {}
    try:
        payload = json.loads(path.read_text(encoding="utf-8"))
        if (not isinstance(payload, dict) or
                payload.get("schema_version") != STRUCTURAL_CACHE_SCHEMA_VERSION or
                payload.get("semantics_version") != semantics_version or
                not isinstance(payload.get("records"), dict)):
            return {}
        return {
            str(sha): record for sha, record in payload["records"].items()
            if re.fullmatch(r"[0-9a-f]{64}", str(sha)) and _valid_structural_record(record)
        }
    except (OSError, ValueError, TypeError, json.JSONDecodeError):
        return {}


def _write_structural_cache(path: Path | None, records: dict[str, dict[str, object]], semantics_version: int = STRUCTURAL_SEMANTICS_VERSION) -> None:
    if path is None:
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    payload = {
        "schema_version": STRUCTURAL_CACHE_SCHEMA_VERSION,
        "semantics_version": semantics_version,
        "records": records,
    }
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    temporary.replace(path)


def treatment_lane_counts_from_entry(entry: Mapping[str, object]) -> dict[str, int]:
    """Rebuild treatment lanes after the entry's identity has been enriched."""

    lanes: Counter[str] = Counter()
    lanes["restorable-now"] = int(entry.get("eligible_texture_count", 0))
    lanes["indexed-enhancement"] = int(
        entry.get("unsupported_processing_texture_count", 0)
    )
    lanes["unsupported-native-originals"] = int(
        entry.get("ignored_original_texture_count", 0)
    )
    prefix_counts = entry.get("protected_prefix_counts")
    fixed_protected_lanes = entry.get("protected_treatment_lane_counts", {})
    if isinstance(fixed_protected_lanes, Mapping):
        for lane, count in fixed_protected_lanes.items():
            lanes[str(lane)] += int(count)
    else:
        raise ValueError("Catalog entry has invalid fixed protected-treatment lanes")
    if str(entry.get("layout", "")).casefold() == "standalone-png":
        lanes["standalone-images"] += int(entry.get("protected_texture_count", 0))
    elif isinstance(prefix_counts, Mapping):
        for prefix, count in prefix_counts.items():
            lanes[protected_treatment_lane(str(prefix), str(entry.get("category", "unknown")))] += int(count)
    else:
        raise ValueError("Catalog entry lacks protected-prefix evidence needed to rebuild treatment lanes")

    result = {key: value for key, value in sorted(lanes.items()) if value}
    if sum(result.values()) != int(entry.get("texture_count", 0)):
        raise ValueError(
            f"Treatment lanes account for {sum(result.values())} of "
            f"{int(entry.get('texture_count', 0))} textures in {entry.get('relative_path', 'unknown DAT')}"
        )
    return result


def _entry_identity(
    relative_path: str, identity_index: dict[str, list[IdentityEvidence]]
) -> dict[str, object]:
    evidence = identity_index.get(_identity_key(relative_path), [])
    if not evidence:
        return {
            "identity_status": "unknown",
            "display_name": "Unknown DAT",
            "category": "unknown",
            "confidence": "unknown",
            "identity_evidence": [],
            "identity_categories": [],
            "identity_names": [],
        }
    selected = evidence[0]
    return {
        "identity_status": "known",
        "display_name": selected.display_name,
        "category": selected.category,
        "confidence": selected.confidence,
        "identity_categories": list(dict.fromkeys(row.category for row in evidence)),
        "identity_names": list(dict.fromkeys(row.display_name for row in evidence)),
        "identity_evidence": [
            {
                key: value
                for key, value in asdict(row).items()
                if key != "priority" and value is not None and value != ""
            }
            for row in evidence
        ],
    }


def _catalog_structure(data: bytes) -> tuple[str, tuple[int, ...]]:
    """Read only the structural data catalog inspection needs from a DAT.

    This deliberately mirrors DatFile's format classification and block walk,
    but does not slice and retain every block's raw payload for writer use.
    """
    if data.startswith(PNG_SIGNATURE):
        try:
            _validate_png(data)
        except DatFormatError:
            return "opaque", ()
        return "standalone-png", ()

    offset = 0
    has_blocks = False
    image_offsets: list[int] = []
    while offset < len(data):
        if len(data) - offset < BLOCK_HEADER_SIZE:
            return "opaque", ()
        packed = struct.unpack_from("<I", data, offset + 4)[0]
        size_units = (packed >> 7) & BLOCK_SIZE_UNITS_MASK
        if size_units == 0:
            return "opaque", ()
        block_end = offset + size_units * BLOCK_ALIGNMENT
        if block_end > len(data):
            return "opaque", ()
        has_blocks = True
        if packed & 0x7F == IMAGE_BLOCK_TYPE:
            image_offsets.append(offset)
        offset = block_end

    if not has_blocks:
        return "opaque", ()
    return "block-container", tuple(image_offsets)


def _inspect_dat(dat_path: Path, accounting: dict[str, object]) -> dict[str, object]:
    """Read and return path-independent structural data from one DAT."""
    data = dat_path.read_bytes()
    accounting["byte_count"] = len(data)
    layout, writer_offsets = _catalog_structure(data)
    accounting["layout"] = layout
    if layout == "block-container":
        if not writer_offsets:
            return {
                "byte_count": len(data), "layout": layout, "textures": [],
                "writer_offsets": [], "extractor_offsets": [],
            }
        textures = scan_texture_blocks(data)
        extractor_offsets = tuple(texture.block_offset for texture in textures)
        gate_0b_matches = writer_offsets == extractor_offsets
        entry_layout = layout
        workflow_status = "analyzable" if gate_0b_matches else "needs-format-support"
    elif layout == "standalone-png":
        width, height = _png_dimensions(data)
        textures = []
        textures = []
        gate_0b_matches = None
        writer_offsets = ()
        extractor_offsets = ()
        entry_layout = layout
        workflow_status = "protected-standalone-image"
    else:
        return {
            "byte_count": len(data), "layout": layout, "textures": [],
            "writer_offsets": [], "extractor_offsets": [],
        }

    return {
        "byte_count": len(data), "layout": entry_layout,
        "textures": [asdict(texture) for texture in textures],
        "writer_offsets": list(writer_offsets), "extractor_offsets": list(extractor_offsets),
        "gate_0b_matches": gate_0b_matches, "workflow_status": workflow_status,
        **({"dimensions": [width, height]} if layout == "standalone-png" else {}),
    }


def _valid_inspection(value: object) -> bool:
    # Cache corruption is a miss, never an empty DAT or a scan error.
    if not isinstance(value, dict) or type(value.get("byte_count")) is not int or value["byte_count"] < 0:
        return False
    if not isinstance(value.get("layout"), str) or value["layout"] not in {"block-container", "opaque", "standalone-png"}:
        return False
    if "summary" not in value:
        return False
    summary = value["summary"]
    if summary is None:
        return value["layout"] in {"block-container", "opaque"} and set(value) == {"byte_count", "layout", "summary"}
    if not isinstance(summary, dict):
        return False
    counts = ("texture_count", "eligible_texture_count", "protected_texture_count",
              "ignored_original_texture_count", "unsupported_processing_texture_count")
    if any(type(summary.get(k)) is not int or summary[k] < 0 for k in counts):
        return False
    if summary["texture_count"] != sum(summary[k] for k in counts[1:]):
        return False
    for key in ("format_counts", "treatment_lane_counts", "protected_prefix_counts", "protected_treatment_lane_counts"):
        if not isinstance(summary.get(key), dict) or any(
            not isinstance(k, str) or type(v) is not int or v < 0 for k, v in summary[key].items()
        ):
            return False
    for key in ("dimensions", "texture_names"):
        if not isinstance(summary.get(key), list) or any(not isinstance(v, str) for v in summary[key]):
            return False
    for key in ("writer_offsets", "extractor_offsets"):
        if not isinstance(value.get(key), list) or any(type(v) is not int or v < 0 for v in value[key]):
            return False
    if value["layout"] == "block-container":
        if value.get("gate_0b_matches") is not True or value.get("workflow_status") != "analyzable":
            return False
        if value["writer_offsets"] != value["extractor_offsets"] or len(value["writer_offsets"]) != summary["texture_count"]:
            return False
    elif value["layout"] != "standalone-png" or value.get("gate_0b_matches") is not None or value.get("workflow_status") != "protected-standalone-image":
        return False
    try:
        treatment_lane_counts_from_entry({**summary, "layout": value["layout"]})
    except (ValueError, TypeError, KeyError):
        return False
    return True


def _inventory_match(path: Path, row: object) -> bool:
    if not isinstance(row, dict) or not isinstance(row.get("sha256"), str) or re.fullmatch(r"[0-9a-f]{64}", row["sha256"]) is None:
        return False
    stat = path.stat()
    # Windows stores timestamps in 100ns ticks since 0001; no DAT rehash here.
    return (stat.st_size == row.get("byte_count") and
            stat.st_mtime_ns // 100 + 621355968000000000 == row.get("mtime_utc_ticks"))


def scan_catalog(
    game_root: Path,
    identity_index: dict[str, list[IdentityEvidence]],
    *,
    progress: Callable[[int, int, int], None] | None = None,
    inventory: dict[str, dict[str, object]] | None = None,
    previous_records: dict[str, object] | None = None,
    excluded_paths: frozenset[str] | None = None,
    structural_cache_path: Path | None = None,
    structural_semantics_version: int = STRUCTURAL_SEMANTICS_VERSION,
) -> dict[str, object]:
    root = game_root.resolve()
    inventory = inventory or {}
    previous_records = previous_records or {}
    structural_cache = _load_structural_cache(structural_cache_path, structural_semantics_version)
    records: dict[str, dict[str, object]] = dict(structural_cache)
    reused = scanned = changed = 0
    excluded_paths = excluded_paths if excluded_paths is not None else load_ui_map_dat_exclusions()
    paths = [
        path for path in discover_dats(root)
        if normalize_dat_path(str(path.relative_to(root))).casefold() not in excluded_paths
        and not is_non_content_dat_path(str(path.relative_to(root)))
    ]
    active_dat_index = load_active_dat_index(root)
    policy_set = load_policy_set()
    layout_counts: Counter[str] = Counter()
    category_counts: Counter[str] = Counter()
    entries: list[dict[str, object]] = []
    errors: list[dict[str, object]] = []
    scanned_bytes = 0
    recognized_textures = 0
    recognized_image_block_textures = 0
    standalone_png_textures = 0
    writer_image_blocks = 0
    treatment_lane_counts: Counter[str] = Counter()
    table_referenced_treatment_lane_counts: Counter[str] = Counter()
    not_table_referenced_treatment_lane_counts: Counter[str] = Counter()
    unknown_reachability_treatment_lane_counts: Counter[str] = Counter()
    table_referenced_texture_resources = 0
    not_table_referenced_texture_resources = 0
    unknown_reachability_texture_resources = 0
    table_referenced_texture_dats = 0
    not_table_referenced_texture_dats = 0
    unknown_reachability_texture_dats = 0

    for position, dat_path in enumerate(paths, start=1):
        relative_path = normalize_dat_path(str(dat_path.relative_to(root)))
        try:
            identity = _entry_identity(relative_path, identity_index)
            active_file_ids = (
                list(active_dat_index.get(relative_path.casefold(), ()))
                if active_dat_index is not None
                else []
            )
            client_usage_status = (
                "unknown"
                if active_dat_index is None
                else "table-referenced"
                if active_file_ids
                else "not-table-referenced"
            )
            row = inventory.get(relative_path.casefold())
            cache_row = previous_records.get(relative_path.casefold())
            can_cache = _inventory_match(dat_path, row) if row is not None else False
            accounting: dict[str, object] = {}
            used_cache = False
            try:
                inspection = None
                cache_key = row.get("sha256") if isinstance(row, dict) else None
                cache_record = structural_cache.get(str(cache_key)) if can_cache else None
                if (_valid_structural_record(cache_record) and
                        cache_record["byte_count"] == row["byte_count"]):
                    inspection = cache_record
                    if not _inventory_match(dat_path, row):
                        inspection = None
                        can_cache = False
                if inspection is not None:
                    used_cache = True
                    accounting.update({"byte_count": inspection["byte_count"], "layout": inspection["layout"]})
                    reused += 1
                else:
                    scanned += 1
                    if (isinstance(cache_row, dict) and isinstance(row, dict) and
                            cache_row.get("sha256") != row.get("sha256")):
                        changed += 1
                    inspection = _inspect_dat(dat_path, accounting)
            finally:
                # Preserve full-scan accounting even when parsing fails after the read.
                scanned_bytes += accounting.get("byte_count", 0)
                if "layout" in accounting:
                    layout_counts[accounting["layout"]] += 1
            if (isinstance(row, dict) and isinstance(row.get("sha256"), str) and
                    can_cache and _valid_structural_record(inspection)):
                records[row["sha256"]] = inspection
            textures = [_texture_from_structural(item) for item in inspection["textures"]]
            if any(texture is None for texture in textures):
                raise ValueError("Structural cache contained an invalid texture record")
            textures = [texture for texture in textures if texture is not None]
            if inspection["layout"] == "standalone-png":
                dimensions = inspection.get("dimensions")
                if not isinstance(dimensions, list) or len(dimensions) != 2:
                    raise ValueError("Standalone image structural record lacks dimensions")
                summary = {
                    "texture_count": 1, "eligible_texture_count": 0,
                    "protected_texture_count": 1, "ignored_original_texture_count": 0,
                    "unsupported_processing_texture_count": 0, "format_counts": {"PNG": 1},
                    "dimensions": [f"{dimensions[0]}x{dimensions[1]}"], "texture_names": [],
                    "treatment_lane_counts": {"standalone-images": 1},
                    "protected_prefix_counts": {}, "protected_treatment_lane_counts": {},
                }
            elif not textures:
                if progress and (position == len(paths) or position % 500 == 0):
                    progress(position, len(paths), len(entries))
                continue
            else:
                summary = _texture_summary(textures, str(identity["category"]), policy_set=policy_set)
            summary = {**summary, "treatment_lane_counts": treatment_lane_counts_from_entry(
                {**summary, "category": identity["category"], "layout": inspection["layout"]})}
            writer_offsets = inspection["writer_offsets"]
            extractor_offsets = inspection["extractor_offsets"]
            current_writer_blocks = len(writer_offsets)
            gate_0b_matches = inspection["gate_0b_matches"]
            entry_layout = inspection["layout"]
            workflow_status = inspection["workflow_status"]
            category_counts[str(identity["category"])] += 1
            texture_count = int(summary["texture_count"])
            treatment_lane_counts.update(summary["treatment_lane_counts"])  # type: ignore[arg-type]
            if client_usage_status == "table-referenced":
                table_referenced_treatment_lane_counts.update(summary["treatment_lane_counts"])  # type: ignore[arg-type]
                table_referenced_texture_resources += texture_count
                table_referenced_texture_dats += 1
            elif client_usage_status == "not-table-referenced":
                not_table_referenced_treatment_lane_counts.update(summary["treatment_lane_counts"])  # type: ignore[arg-type]
                not_table_referenced_texture_resources += texture_count
                not_table_referenced_texture_dats += 1
            else:
                unknown_reachability_treatment_lane_counts.update(summary["treatment_lane_counts"])  # type: ignore[arg-type]
                unknown_reachability_texture_resources += texture_count
                unknown_reachability_texture_dats += 1
            recognized_textures += texture_count
            if entry_layout == "block-container":
                recognized_image_block_textures += texture_count
            else:
                standalone_png_textures += texture_count
            writer_image_blocks += current_writer_blocks
            entries.append(
                {
                    "relative_path": relative_path,
                    **({"source_sha256": row["sha256"]}
                       if isinstance(row, dict) and isinstance(row.get("sha256"), str) else {}),
                    **identity,
                    "client_usage_status": client_usage_status,
                    "active_file_ids": active_file_ids,
                    "byte_count": inspection["byte_count"],
                    "layout": entry_layout,
                    "workflow_status": workflow_status,
                    "writer_image_block_count": current_writer_blocks,
                    "gate_0b_matches": gate_0b_matches,
                    **summary,
                }
            )
            if gate_0b_matches is False:
                missing_offsets = sorted(set(writer_offsets) - set(extractor_offsets))
                unexpected_offsets = sorted(set(extractor_offsets) - set(writer_offsets))
                errors.append(
                    {
                        "relative_path": relative_path,
                        "error": (
                            f"Writer found {current_writer_blocks} image blocks but the "
                            f"extractor recognized {texture_count}"
                        ),
                        "missing_extractor_offsets": missing_offsets,
                        "unexpected_extractor_offsets": unexpected_offsets,
                    }
                )
        except (OSError, ValueError, json.JSONDecodeError) as error:
            layout_counts["error"] += 1
            errors.append({"relative_path": relative_path, "error": str(error)})
        if progress and (position == len(paths) or position % 500 == 0):
            progress(position, len(paths), len(entries))

    entries.sort(
        key=lambda row: (
            row["identity_status"] == "unknown",
            str(row["category"]).casefold(),
            row["client_usage_status"] == "not-table-referenced",
            str(row["display_name"]).casefold(),
            str(row["relative_path"]).casefold(),
        )
    )
    _write_structural_cache(structural_cache_path, records, structural_semantics_version)
    known_count = sum(row["identity_status"] == "known" for row in entries)
    return {
        "schema_version": 1,
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "game_root": str(root),
        "policy": (
            "Only exact, provenance-backed path metadata is named. Texture names and "
            "visual appearance are not used to guess a DAT identity."
        ),
        "summary": {
            "dat_files_scanned": len(paths),
            "bytes_scanned": scanned_bytes,
            "texture_bearing_dat_files": len(entries),
            "known_dat_files": known_count,
            "unknown_dat_files": len(entries) - known_count,
            "texture_resources": recognized_textures,
            "recognized_image_block_textures": recognized_image_block_textures,
            "standalone_png_textures": standalone_png_textures,
            "writer_image_blocks": writer_image_blocks,
            "layout_counts": dict(sorted(layout_counts.items())),
            "category_counts": dict(sorted(category_counts.items())),
            "scan_errors": len(errors),
            "file_table_status": "available" if active_dat_index is not None else "unavailable",
            "table_referenced_texture_bearing_dat_files": table_referenced_texture_dats,
            "not_table_referenced_texture_bearing_dat_files": not_table_referenced_texture_dats,
            "unknown_reachability_texture_bearing_dat_files": unknown_reachability_texture_dats,
            "table_referenced_texture_resources": table_referenced_texture_resources,
            "not_table_referenced_texture_resources": not_table_referenced_texture_resources,
            "unknown_reachability_texture_resources": unknown_reachability_texture_resources,
            "treatment_lane_counts": dict(sorted(treatment_lane_counts.items())),
            "table_referenced_treatment_lane_counts": dict(
                sorted(table_referenced_treatment_lane_counts.items())
            ),
            "not_table_referenced_treatment_lane_counts": dict(
                sorted(not_table_referenced_treatment_lane_counts.items())
            ),
            "unknown_reachability_treatment_lane_counts": dict(
                sorted(unknown_reachability_treatment_lane_counts.items())
            ),
        },
        "entries": entries,
        "errors": errors,
        "discovery_counts": {"reused": reused, "scanned": scanned, "changed": changed},
    }


def write_catalog(report: dict[str, object], output: Path) -> None:
    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = output.with_suffix(output.suffix + ".tmp")
    temporary.write_text(json.dumps(report, indent=2), encoding="utf-8")
    temporary.replace(output)


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Build a read-only catalog of texture-bearing FFXI DAT files."
    )
    parser.add_argument("game_root", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--verified-identities", type=Path)
    parser.add_argument("--race-model-metadata", type=Path)
    parser.add_argument("--race-model-commit", default="")
    parser.add_argument("--map-zones", type=Path)
    parser.add_argument("--map-commit", default="")
    parser.add_argument("--excluded-dats", type=Path, default=DEFAULT_UI_MAP_DAT_EXCLUSIONS_PATH)
    args = parser.parse_args()

    identities: list[IdentityEvidence] = []
    if args.verified_identities:
        identities.extend(load_verified_identities(args.verified_identities))
    if args.race_model_metadata:
        identities.extend(
            load_race_model_identities(
                args.race_model_metadata,
                repository_commit=args.race_model_commit,
            )
        )
    if args.map_zones:
        identities.extend(load_map_identities(args.map_zones, repository_commit=args.map_commit))
    identity_index = build_identity_index(identities)

    def show_progress(done: int, total: int, texture_dats: int) -> None:
        print(
            f"Scanned {done:,}/{total:,} DATs; found {texture_dats:,} texture-bearing files",
            flush=True,
        )

    report = scan_catalog(
        args.game_root,
        identity_index,
        progress=show_progress,
        excluded_paths=load_ui_map_dat_exclusions(args.excluded_dats),
    )
    write_catalog(report, args.output)
    print(json.dumps(report["summary"], indent=2))
    print(f"Catalog written to {args.output.resolve()}")


if __name__ == "__main__":
    main()
