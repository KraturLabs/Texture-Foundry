from __future__ import annotations

import json
from pathlib import Path

import pytest

from ffxi_texture_lab.catalog_collections import build_collections
from ffxi_texture_lab.catalog_identity_index import (
    apply_catalog_identity_index,
    load_catalog_identity_index,
)
from ffxi_texture_lab.treatment_routing import BLEND50_TREATMENT, route_texture_treatment


def test_bundled_index_restores_known_identity_and_keeps_new_paths_unknown(
    tmp_path: Path,
) -> None:
    index_path = tmp_path / "identity-index.json"
    index_path.write_text(
        json.dumps(
            {
                "schema_version": 1,
                "entries": [
                    {
                        "path": "ROM/1/1.DAT",
                        "name": "Hume body model",
                        "category": "character-model",
                        "categories": ["character-model"],
                        "associations": [
                            {
                                "id": "race:hume",
                                "kind": "playable-race",
                                "label": "Hume characters",
                            }
                        ],
                    }
                ],
            }
        ),
        encoding="utf-8",
    )
    catalog: dict[str, object] = {
        "summary": {},
        "entries": [
            {
                "relative_path": "ROM/1/1.DAT",
                "identity_status": "unknown",
                "display_name": "Unknown DAT",
                "category": "unknown",
                "identity_categories": [],
                "workflow_status": "analyzable",
                "eligible_texture_count": 1,
                "protected_texture_count": 0,
                "texture_count": 1,
            },
            {
                "relative_path": "ROM10/4/9.DAT",
                "identity_status": "unknown",
                "display_name": "Unknown DAT",
                "category": "unknown",
                "identity_categories": [],
                "workflow_status": "analyzable",
                "eligible_texture_count": 1,
                "protected_texture_count": 0,
                "texture_count": 1,
            },
        ],
    }

    apply_catalog_identity_index(catalog, load_catalog_identity_index(index_path))
    build_collections(catalog)

    by_path = {row["relative_path"]: row for row in catalog["entries"]}
    assert by_path["ROM/1/1.DAT"]["category"] == "character-model"
    assert by_path["ROM10/4/9.DAT"]["identity_status"] == "unknown"
    assert "unknown_reachability_treatment_lane_counts" in catalog["summary"]
    collections = {row["id"]: row for row in catalog["collections"]}
    assert collections["race:hume"]["dat_paths"] == ["ROM/1/1.DAT"]


def test_identity_index_rejects_untrusted_association_kinds(tmp_path: Path) -> None:
    path = tmp_path / "identity-index.json"
    path.write_text(
        json.dumps(
            {
                "schema_version": 1,
                "entries": [
                    {
                        "path": "ROM/1/1.DAT",
                        "name": "Bad row",
                        "category": "unknown",
                        "categories": ["unknown"],
                        "associations": [
                            {"id": "bad:row", "kind": "executable-policy", "label": "Bad"}
                        ],
                    }
                ],
            }
        ),
        encoding="utf-8",
    )

    with pytest.raises(ValueError, match="unsupported association"):
        load_catalog_identity_index(path)


def test_shipped_identity_index_contains_the_full_known_catalog() -> None:
    index = load_catalog_identity_index(Path("config/catalog_identity_index.json"))
    categories = {str(row["category"]) for row in index.values()}

    assert len(index) == 35_177
    assert {
        "character-model",
        "entity-model",
        "effect",
        "animation",
        "zone-scenery",
        "furniture",
        "image",
    } <= categories


def test_shipped_index_projects_wearables_and_shared_edges_into_races_but_not_weapons() -> None:
    paths = [
        "ROM/56/111.DAT",  # Galka base Body appearance
        "ROM/138/119.DAT",  # Mithra/Galka shared Head plus Main edge
        "ROM/353/68.DAT",  # Hume/Elvaan shared Head edge
        "ROM/200/64.DAT",  # Mithra/Galka weapon-only path
    ]
    catalog: dict[str, object] = {
        "summary": {},
        "entries": [
            {
                "relative_path": path,
                "identity_status": "unknown",
                "display_name": "Unknown DAT",
                "category": "unknown",
                "identity_categories": [],
                "workflow_status": "analyzable",
                "client_usage_status": "table-referenced",
                "eligible_texture_count": 1,
                "protected_texture_count": 0,
                "ignored_original_texture_count": 0,
                "unsupported_processing_texture_count": 0,
                "texture_count": 1,
            }
            for path in paths
        ],
    }

    apply_catalog_identity_index(
        catalog,
        load_catalog_identity_index(Path("config/catalog_identity_index.json")),
    )
    build_collections(catalog)

    collections = {row["id"]: row for row in catalog["collections"]}
    assert collections["race:galka"]["dat_paths"] == ["ROM/138/119.DAT", "ROM/56/111.DAT"]
    assert collections["race:mithra"]["dat_paths"] == ["ROM/138/119.DAT"]
    assert collections["race:hume"]["dat_paths"] == ["ROM/353/68.DAT"]
    assert collections["race:elvaan"]["dat_paths"] == ["ROM/353/68.DAT"]
    assert collections["equipment:sub"]["dat_paths"] == ["ROM/200/64.DAT"]
    assert "ROM/200/64.DAT" not in collections["race:galka"]["dat_paths"]
    assert "ROM/200/64.DAT" not in collections["race:mithra"]["dat_paths"]


def test_weapon_99_no_longer_projects_into_furniture_or_world_objects() -> None:
    index = load_catalog_identity_index(Path("config/catalog_identity_index.json"))
    row = index["rom5/8/34.dat"]

    assert row["category"] == "entity-model"
    assert row["categories"] == ["entity-model"]
    assert "object" not in row["categories"]

    catalog: dict[str, object] = {
        "summary": {},
        "entries": [
            {
                "relative_path": "ROM5/8/34.DAT",
                "identity_status": "unknown",
                "display_name": "Unknown DAT",
                "category": "unknown",
                "identity_categories": [],
                "workflow_status": "analyzable",
                "eligible_texture_count": 1,
                "protected_texture_count": 0,
                "texture_count": 1,
            }
        ],
    }
    apply_catalog_identity_index(catalog, index)
    build_collections(catalog)

    entry = catalog["entries"][0]
    assert entry["identity_categories"] == ["entity-model"]
    collections = {row["id"]: row for row in catalog["collections"]}
    assert "identity:object" not in collections
    assert route_texture_treatment(
        "tim     hf_bow1_",
        is_world_area=False,
        is_furniture_or_world_object=False,
    ).treatment == BLEND50_TREATMENT


def test_current_conflicting_hash_occurrences_are_all_blend50() -> None:
    source_hash = "d5044a29ee6840dc73d1c1ff6f6003ebdd207b3e96fe99d9365bdf0146f3c816"
    index = load_catalog_identity_index(Path("config/catalog_identity_index.json"))
    occurrences = {
        source_hash: [
            ("ROM4/2/65.DAT", index["rom4/2/65.dat"]),
            ("ROM5/8/34.DAT", index["rom5/8/34.dat"]),
        ]
    }

    routes = set()
    for path, row in occurrences[source_hash]:
        assert row["category"] == "entity-model", path
        categories = {str(value) for value in row["categories"]}
        assert "object" not in categories, path
        routes.add(
            route_texture_treatment(
                "tim     hf_bow1_",
                is_world_area=False,
                is_furniture_or_world_object="object" in categories,
            ).treatment
        )

    assert routes == {BLEND50_TREATMENT}
    assert len(routes) == 1
