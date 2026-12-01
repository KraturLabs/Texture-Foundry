from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from ffxi_texture_lab.catalog_collections import (
    COLLECTIONS_SCHEMA_VERSION,
    build_collections,
    collection_report,
    entry_associations,
    load_definitions,
    slugify,
)


def texture_entry(
    path: str,
    *,
    category: str = "zone-scenery",
    evidence: list[dict[str, object]] | None = None,
    categories: list[str] | None = None,
    workflow_status: str = "analyzable",
    textures: int = 10,
    eligible: int = 4,
    protected: int = 5,
    unsupported: int = 1,
    client_usage_status: str = "unknown",
    treatment_lane_counts: dict[str, int] | None = None,
) -> dict[str, object]:
    return {
        "relative_path": path,
        "identity_status": "known" if category != "unknown" else "unknown",
        "display_name": f"{path} asset",
        "category": category,
        "confidence": "metadata-exact",
        "identity_categories": categories if categories is not None else [category],
        "identity_evidence": evidence or [],
        "workflow_status": workflow_status,
        "texture_count": textures,
        "eligible_texture_count": eligible,
        "protected_texture_count": protected,
        "unsupported_processing_texture_count": unsupported,
        "client_usage_status": client_usage_status,
        "active_file_ids": [],
        "treatment_lane_counts": treatment_lane_counts or {},
    }


def zone_seed_evidence(zone: str, role: str = "MODEL") -> dict[str, object]:
    return {
        "source": "Vanalytics zone seed path table",
        "category": "zone-scenery" if role == "MODEL" else "map",
        "details": {"zone": zone, "role": role},
    }


def altana_zone_evidence(label: str, section: str) -> dict[str, object]:
    return {
        "source": "AltanaViewer maintained asset mapping",
        "category": "zone-scenery",
        "details": {"labels": [label], "sections": [section]},
    }


def project_zone_evidence(zone: str) -> dict[str, object]:
    return {
        "source": "FFXI Texture Lab verified zone identity",
        "category": "zone-scenery",
        "details": {"zone": zone},
    }


def race_evidence(race: str, slot: str) -> dict[str, object]:
    return {
        "source": "Vanalytics normalized race/slot model path table",
        "category": "character-model",
        "details": {"groups": [{"race": race, "type": slot, "model_ids": [1]}]},
    }


BASTOK_DEFINITIONS = {
    "schema_version": 1,
    "regions": [
        {
            "id": "region:bastok-city",
            "label": "Bastok city scenery",
            "description": "Four Bastok city zones.",
            "zones": ["Bastok Mines", "Bastok Markets", "Port Bastok", "Metalworks"],
        }
    ],
}


class SlugTests(unittest.TestCase):
    def test_slugs_are_lowercase_and_stable_across_source_spellings(self) -> None:
        self.assertEqual(slugify("Bastok Mines"), "bastok-mines")
        self.assertEqual(slugify("Bastok_Mines"), "bastok-mines")
        self.assertEqual(slugify("Bastok Markets [S]"), "bastok-markets-s")
        self.assertEqual(slugify("  Port Bastok  "), "port-bastok")


class AssociationTests(unittest.TestCase):
    def test_unclassified_dats_are_grouped_by_the_app_instead_of_catalog_collections(self) -> None:
        rows, _ = entry_associations(
            texture_entry("ROM10/4/9.DAT", category="unknown", protected=0)
        )

        self.assertFalse(any(str(row["kind"]).startswith("unclassified-") for row in rows))

    def test_zone_model_role_creates_scenery_and_subrooms_stay_separate(self) -> None:
        rows, labels = entry_associations(
            texture_entry(
                "ROM/1/35.DAT",
                evidence=[
                    zone_seed_evidence("Bastok Markets"),
                    altana_zone_evidence("Bastok Markets", "zones_base_game (XIData Recovered)"),
                ],
            )
        )

        ids = [row["id"] for row in rows]
        self.assertIn("zone:bastok-markets", ids)
        self.assertNotIn("zone-interior:bastok-markets", ids)
        self.assertEqual(labels["bastok-markets"], "Bastok Markets")

        verified_rows, verified_labels = entry_associations(
            texture_entry(
                "ROM/1/34.DAT",
                evidence=[project_zone_evidence("Bastok Mines")],
            )
        )
        self.assertIn("zone:bastok-mines", [row["id"] for row in verified_rows])
        self.assertEqual(verified_labels["bastok-mines"], "Bastok Mines")

        interior_rows, _ = entry_associations(
            texture_entry(
                "ROM/1/61.DAT",
                evidence=[altana_zone_evidence("Bastok_Markets", "zones_subrooms (XIData Recovered)")],
            )
        )
        interior_ids = [row["id"] for row in interior_rows]
        self.assertIn("zone-interior:bastok-markets", interior_ids)
        self.assertNotIn("zone:bastok-markets", interior_ids)

    def test_map_role_never_becomes_zone_scenery(self) -> None:
        rows, _ = entry_associations(
            texture_entry(
                "ROM/18/65.DAT",
                category="map",
                evidence=[zone_seed_evidence("Bastok Markets", role="MAP_PATHS")],
            )
        )

        self.assertEqual(
            [row["id"] for row in rows],
            ["identity:map", "other:optional-protected"],
        )

    def test_character_evidence_yields_race_family_and_equipment_slot(self) -> None:
        rows, _ = entry_associations(
            texture_entry(
                "ROM/28/8.DAT",
                category="character-model",
                evidence=[race_evidence("Hume Male", "Body"), race_evidence("Hume Female", "Body")],
            )
        )

        ids = [row["id"] for row in rows]
        self.assertIn("race:hume", ids)
        self.assertIn("equipment:body", ids)
        self.assertNotIn("race:elvaan", ids)

    def test_race_presentation_includes_base_and_wearables_but_not_weapon_only_models(self) -> None:
        base_rows, _ = entry_associations(
            texture_entry(
                "ROM/27/82.DAT",
                category="character-model",
                evidence=[race_evidence("Hume Male", "Face")],
            )
        )
        wearable_rows, _ = entry_associations(
            texture_entry(
                "ROM/28/8.DAT",
                category="character-model",
                evidence=[race_evidence("Hume Male", "Body")],
            )
        )
        weapon_rows, _ = entry_associations(
            texture_entry(
                "ROM/28/9.DAT",
                category="character-model",
                evidence=[race_evidence("Hume Male", "Main")],
            )
        )

        self.assertIn("race:hume", [row["id"] for row in base_rows])
        self.assertIn("race:hume", [row["id"] for row in wearable_rows])
        self.assertIn("equipment:body", [row["id"] for row in wearable_rows])
        self.assertNotIn("race:hume", [row["id"] for row in weapon_rows])
        self.assertIn("equipment:main", [row["id"] for row in weapon_rows])

    def test_mixed_wearable_weapon_path_retains_every_recorded_race(self) -> None:
        rows, _ = entry_associations(
            texture_entry(
                "ROM/138/119.DAT",
                category="character-model",
                evidence=[
                    race_evidence("Mithra", "Main"),
                    race_evidence("Galka", "Head"),
                ],
            )
        )

        ids = [row["id"] for row in rows]
        self.assertIn("race:mithra", ids)
        self.assertIn("race:galka", ids)
        self.assertIn("equipment:head", ids)
        self.assertIn("equipment:main", ids)

    def test_bundled_weapon_only_race_association_is_hidden_without_losing_equipment(self) -> None:
        entry = texture_entry("ROM/200/64.DAT", category="character-model", evidence=[])
        entry["bundled_collection_associations"] = [
            {"id": "race:galka", "kind": "playable-race", "label": "Galka characters"},
            {"id": "equipment:sub", "kind": "equipment-slot", "label": "Sub equipment appearances"},
        ]

        rows, _ = entry_associations(entry)

        ids = [row["id"] for row in rows]
        self.assertNotIn("race:galka", ids)
        self.assertIn("equipment:sub", ids)

    def test_animation_and_effect_identity_share_one_presented_effect_collection(self) -> None:
        animation_rows, _ = entry_associations(
            texture_entry("ROM/1/38.DAT", category="animation")
        )
        effect_rows, _ = entry_associations(
            texture_entry("ROM/1/39.DAT", category="effect")
        )

        self.assertIn("identity:effect", [row["id"] for row in animation_rows])
        self.assertNotIn("identity:animation", [row["id"] for row in animation_rows])
        self.assertIn("identity:effect", [row["id"] for row in effect_rows])

    def test_associations_are_deterministically_ordered_and_deduplicated(self) -> None:
        rows, _ = entry_associations(
            texture_entry(
                "ROM/1/35.DAT",
                evidence=[
                    zone_seed_evidence("Bastok Markets"),
                    altana_zone_evidence("Bastok Markets", "zones_base_game (XIData Recovered)"),
                ],
            )
        )

        self.assertEqual([row["id"] for row in rows], sorted(row["id"] for row in rows))
        self.assertEqual(len({row["id"] for row in rows}), len(rows))
        zone = next(row for row in rows if row["id"] == "zone:bastok-markets")
        self.assertEqual(
            zone["sources"],
            ["AltanaViewer maintained asset mapping", "Vanalytics zone seed path table"],
        )


class BuildCollectionsTests(unittest.TestCase):
    def bastok_catalog(self) -> dict[str, object]:
        return {
            "summary": {},
            "entries": [
                texture_entry("ROM/1/34.DAT", evidence=[zone_seed_evidence("Bastok Mines")]),
                texture_entry("ROM/1/35.DAT", evidence=[zone_seed_evidence("Bastok Markets")]),
                texture_entry("ROM/1/36.DAT", evidence=[zone_seed_evidence("Port Bastok")]),
                texture_entry("ROM/1/37.DAT", evidence=[zone_seed_evidence("Metalworks")]),
                texture_entry(
                    "ROM/1/75.DAT",
                    evidence=[altana_zone_evidence("Metalworks", "zones_subrooms (XIData Recovered)")],
                ),
                texture_entry("ROM/18/65.DAT", category="map", evidence=[zone_seed_evidence("Bastok Markets", role="MAP_PATHS")]),
                texture_entry(
                    "ROM/28/8.DAT",
                    category="character-model",
                    evidence=[race_evidence("Hume Male", "Body"), race_evidence("Hume Female", "Body")],
                ),
                texture_entry(
                    "ROM/28/9.DAT",
                    category="character-model",
                    evidence=[race_evidence("Elvaan Male", "Head")],
                ),
                texture_entry("ROM/9/9.DAT", category="unknown", categories=[], workflow_status="needs-format-support"),
            ],
        }

    def test_region_rollup_resolves_only_the_defined_city_scenery_dats(self) -> None:
        catalog = build_collections(self.bastok_catalog(), BASTOK_DEFINITIONS)
        by_id = {row["id"]: row for row in catalog["collections"]}

        self.assertEqual(
            by_id["region:bastok-city"]["dat_paths"],
            ["ROM/1/34.DAT", "ROM/1/35.DAT", "ROM/1/36.DAT", "ROM/1/37.DAT"],
        )
        self.assertEqual(by_id["region:bastok-city"]["missing_zones"], [])
        self.assertNotIn("ROM/1/75.DAT", by_id["region:bastok-city"]["dat_paths"])
        self.assertNotIn("ROM/18/65.DAT", by_id["region:bastok-city"]["dat_paths"])

    def test_race_collection_holds_both_genders_and_excludes_other_races(self) -> None:
        catalog = build_collections(self.bastok_catalog(), BASTOK_DEFINITIONS)
        by_id = {row["id"]: row for row in catalog["collections"]}

        self.assertEqual(by_id["race:hume"]["dat_paths"], ["ROM/28/8.DAT"])
        self.assertEqual(by_id["race:elvaan"]["dat_paths"], ["ROM/28/9.DAT"])
        self.assertEqual(by_id["race:hume"]["family"], "playable-characters")

    def test_counts_separate_selected_dats_from_processable_textures(self) -> None:
        catalog = build_collections(self.bastok_catalog(), BASTOK_DEFINITIONS)
        by_id = {row["id"]: row for row in catalog["collections"]}
        region = by_id["region:bastok-city"]

        self.assertEqual(region["dat_count"], 4)
        self.assertEqual(region["texture_count"], 40)
        self.assertEqual(region["eligible_texture_count"], 16)
        self.assertEqual(region["selectable_texture_count"], 16)
        self.assertEqual(region["protected_texture_count"], 20)
        self.assertEqual(region["unsupported_processing_texture_count"], 4)
        self.assertEqual(region["blocked_dat_count"], 0)
        self.assertEqual(by_id["identity:unknown"]["blocked_dat_count"], 1)
        self.assertFalse(by_id["identity:unknown"]["diagnostic"])
        self.assertEqual(by_id["identity:unknown"]["family"], "unclassified")

    def test_animation_and_effect_entries_build_one_effects_family(self) -> None:
        catalog = {
            "summary": {},
            "entries": [
                texture_entry("ROM/1/38.DAT", category="animation", protected=0),
                texture_entry("ROM/1/39.DAT", category="effect", protected=0),
            ],
        }

        build_collections(catalog)
        by_id = {row["id"]: row for row in catalog["collections"]}

        self.assertEqual(by_id["identity:effect"]["family"], "effects")
        self.assertEqual(by_id["identity:effect"]["label"], "Effects")
        self.assertEqual(
            by_id["identity:effect"]["dat_paths"],
            ["ROM/1/38.DAT", "ROM/1/39.DAT"],
        )
        self.assertNotIn("identity:animation", by_id)
        self.assertIn(
            {"id": "effects", "label": "Effects"},
            catalog["collection_families"],
        )

    def test_everything_preset_contains_only_active_dats_with_restorable_textures(self) -> None:
        catalog = self.bastok_catalog()
        catalog["entries"][1]["client_usage_status"] = "not-table-referenced"
        next(
            row for row in catalog["entries"] if row["relative_path"] == "ROM/28/8.DAT"
        )["eligible_texture_count"] = 0

        enriched = build_collections(catalog, BASTOK_DEFINITIONS)
        preset = next(
            row for row in enriched["collections"] if row["id"] == "preset:everything-restorable"
        )

        expected = sorted(
            row["relative_path"]
            for row in enriched["entries"]
            if row["workflow_status"] == "analyzable"
            and row.get("client_usage_status") != "not-table-referenced"
            and row["eligible_texture_count"] > 0
        )
        self.assertEqual(preset["dat_paths"], expected)
        self.assertNotIn("ROM/1/35.DAT", preset["dat_paths"])
        self.assertNotIn("ROM/28/8.DAT", preset["dat_paths"])

    def test_unreferenced_dats_get_a_diagnostic_collection_and_are_blocked(self) -> None:
        catalog = {
            "summary": {},
            "entries": [
                texture_entry(
                    "ROM/0/54.DAT",
                    category="character-model",
                    client_usage_status="not-table-referenced",
                    treatment_lane_counts={"characters-and-equipment": 10},
                )
            ],
        }

        enriched = build_collections(catalog)
        by_id = {row["id"]: row for row in enriched["collections"]}
        legacy = by_id["usage:not-table-referenced"]

        self.assertTrue(legacy["diagnostic"])
        self.assertEqual(legacy["blocked_dat_count"], 1)
        self.assertEqual(legacy["not_table_referenced_dat_count"], 1)
        self.assertEqual(legacy["not_table_referenced_texture_count"], 10)
        self.assertEqual(legacy["treatment_lane_counts"], {"characters-and-equipment": 10})
        self.assertIn(
            "usage:not-table-referenced",
            [row["id"] for row in enriched["entries"][0]["collections"]],
        )

    def test_missing_zone_is_reported_rather_than_silently_dropped(self) -> None:
        definitions = {
            "schema_version": 1,
            "regions": [
                {
                    "id": "region:bastok-city",
                    "label": "Bastok city scenery",
                    "description": "",
                    "zones": ["Bastok Mines", "Zone That Client Lacks"],
                }
            ],
        }

        catalog = build_collections(self.bastok_catalog(), definitions)
        region = next(row for row in catalog["collections"] if row["id"] == "region:bastok-city")

        self.assertEqual(region["dat_paths"], ["ROM/1/34.DAT"])
        self.assertEqual(region["missing_zones"], ["Zone That Client Lacks"])

    def test_build_is_deterministic_and_records_schema_and_entry_membership(self) -> None:
        first = build_collections(self.bastok_catalog(), BASTOK_DEFINITIONS)
        second = build_collections(self.bastok_catalog(), BASTOK_DEFINITIONS)

        self.assertEqual(first["collections"], second["collections"])
        self.assertEqual(first["collections_schema_version"], COLLECTIONS_SCHEMA_VERSION)
        self.assertEqual(first["summary"]["collection_count"], len(first["collections"]))
        markets = next(row for row in first["entries"] if row["relative_path"] == "ROM/1/35.DAT")
        self.assertEqual(
            [row["id"] for row in markets["collections"]],
            [
                "identity:zone-scenery",
                "other:optional-protected",
                "region:bastok-city",
                "zone:bastok-markets",
            ],
        )
        families = [row["family"] for row in first["collections"]]
        self.assertEqual(families, sorted(families, key=lambda value: families.index(value)))
        report = collection_report(first)
        self.assertEqual(report["collection_count"], len(first["collections"]))

    def test_every_collection_id_is_lowercase_and_every_path_is_catalogued(self) -> None:
        catalog = build_collections(self.bastok_catalog(), BASTOK_DEFINITIONS)
        known = {row["relative_path"] for row in catalog["entries"]}

        for row in catalog["collections"]:
            self.assertEqual(row["id"], row["id"].casefold())
            self.assertIn(":", row["id"])
            self.assertTrue(row["label"])
            self.assertTrue(row["description"])
            self.assertEqual(row["dat_count"], len(row["dat_paths"]))
            self.assertLessEqual(set(row["dat_paths"]), known)


class DefinitionFileTests(unittest.TestCase):
    def test_project_definitions_load_and_stay_within_the_supported_schema(self) -> None:
        definitions = load_definitions(Path("config/collection_definitions.json"))

        ids = [str(region["id"]) for region in definitions["regions"]]
        self.assertIn("region:bastok-city", ids)
        self.assertEqual(len(ids), len(set(ids)))

    def test_unsupported_or_malformed_definitions_fail_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "definitions.json"
            path.write_text(json.dumps({"schema_version": 99, "regions": []}), encoding="utf-8")
            with self.assertRaises(ValueError):
                load_definitions(path)

            path.write_text(
                json.dumps({"schema_version": 1, "regions": [{"id": "bastok", "zones": ["A"]}]}),
                encoding="utf-8",
            )
            with self.assertRaises(ValueError):
                load_definitions(path)

            path.write_text(
                json.dumps({"schema_version": 1, "regions": [{"id": "region:a", "zones": []}]}),
                encoding="utf-8",
            )
            with self.assertRaises(ValueError):
                load_definitions(path)


if __name__ == "__main__":
    unittest.main()
