from __future__ import annotations

import json
import struct
import tempfile
import unittest
from pathlib import Path

from ffxi_texture_lab.dat_catalog import (
    _catalog_structure,
    build_identity_index,
    character_races_from_entry,
    load_map_identities,
    load_race_model_identities,
    load_ui_map_dat_exclusions,
    load_verified_identities,
    is_non_content_dat_path,
    scan_catalog,
)
from ffxi_texture_lab.dat_reachability import load_active_dat_index
from ffxi_texture_lab.dat_writer import DatFile


def make_dxt1_texture_block(name: bytes = b"test") -> bytes:
    raw = bytearray(96)
    raw[:4] = b"tex\0"
    struct.pack_into("<I", raw, 4, 0x20 | ((len(raw) // 16) << 7))
    start = 16
    raw[start] = 0xA1
    raw[start + 1 : start + 1 + len(name)] = name
    struct.pack_into("<ii", raw, start + 21, 4, 4)
    struct.pack_into("<HH", raw, start + 29, 1, 4)
    raw[start + 57 : start + 61] = b"1TXD"
    struct.pack_into("<II", raw, start + 61, 8, 16)
    return bytes(raw)


def write_base_file_tables(root: Path, paths_by_file_id: list[tuple[int, int] | None]) -> None:
    ftable = bytearray(len(paths_by_file_id) * 2)
    vtable = bytearray(len(paths_by_file_id))
    for file_id, row in enumerate(paths_by_file_id):
        if row is None:
            continue
        folder, file_number = row
        struct.pack_into("<H", ftable, file_id * 2, (folder << 7) | file_number)
        vtable[file_id] = 1
    (root / "FTABLE.DAT").write_bytes(ftable)
    (root / "VTABLE.DAT").write_bytes(vtable)


class DatCatalogTests(unittest.TestCase):
    def test_non_content_dat_paths_exclude_tables_and_user_state_but_keep_inactive_rom(self) -> None:
        self.assertTrue(is_non_content_dat_path("FTABLE.DAT"))
        self.assertTrue(is_non_content_dat_path("ROM10/VTABLE10.DAT"))
        self.assertTrue(is_non_content_dat_path("USER/1362c/timestamp.dat"))
        self.assertFalse(is_non_content_dat_path("ROM10/1/2.DAT"))

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            active = root / "ROM" / "1" / "35.DAT"
            inactive = root / "ROM" / "1" / "36.DAT"
            active.parent.mkdir(parents=True)
            active.write_bytes(make_dxt1_texture_block(b"active"))
            inactive.write_bytes(make_dxt1_texture_block(b"inactive"))
            (root / "USER" / "1362c").mkdir(parents=True)
            (root / "USER" / "1362c" / "state.dat").write_bytes(make_dxt1_texture_block(b"state"))
            write_base_file_tables(root, [None] * 35 + [(1, 35)])
            (root / "ROM10").mkdir()
            (root / "ROM10" / "FTABLE10.DAT").write_bytes(bytes(72))
            (root / "ROM10" / "VTABLE10.DAT").write_bytes(bytes(36))

            report = scan_catalog(root, {})
            paths = {row["relative_path"] for row in report["entries"]}

            self.assertIn("ROM/1/35.DAT", paths)
            self.assertIn("ROM/1/36.DAT", paths)
            self.assertNotIn("USER/1362c/state.dat", paths)
            self.assertNotIn("FTABLE.DAT", paths)
            self.assertNotIn("VTABLE.DAT", paths)
            self.assertNotIn("ROM10/FTABLE10.DAT", paths)
            self.assertNotIn("ROM10/VTABLE10.DAT", paths)
            self.assertEqual(report["summary"]["dat_files_scanned"], 2)

    def test_catalog_structure_matches_writer_classification_without_raw_block_copies(self) -> None:
        valid_png = (
            b"\x89PNG\r\n\x1a\n"
            + struct.pack(">I", 13) + b"IHDR" + bytes(13) + bytes(4)
            + struct.pack(">I", 0) + b"IEND" + bytes(4)
        )
        cases = {
            "texture": make_dxt1_texture_block(b"catalog"),
            "large": make_dxt1_texture_block(b"large") * 64,
            "png": valid_png,
            "opaque": b"not a recognized DAT layout",
            "empty": b"",
            "trailing": make_dxt1_texture_block(b"trailing") + b"\0",
        }

        for label, data in cases.items():
            with self.subTest(label=label):
                document = DatFile.from_bytes(data)
                layout, image_offsets = _catalog_structure(data)
                expected_offsets = tuple(
                    block.offset
                    for block in document.blocks
                    if block.block_type == 0x20
                )
                self.assertEqual(layout, document.layout)
                self.assertEqual(image_offsets, expected_offsets)

    def test_ui_map_exclusion_set_is_complete_and_skipped_before_inspection(self) -> None:
        exclusions = load_ui_map_dat_exclusions()
        self.assertEqual(len(exclusions), 1571)
        self.assertIn("rom/280/15.dat", exclusions)
        self.assertIn("rom/18/125.dat", exclusions)
        self.assertIn("rom/118/106.dat", exclusions)
        self.assertIn("rom/17/24.dat", exclusions)
        self.assertIn("rom/239/93.dat", exclusions)
        self.assertIn("rom5/5/82.dat", exclusions)
        self.assertNotIn("rom/8/31.dat", exclusions)

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            ui_path = root / "ROM" / "280" / "15.DAT"
            map_path = root / "ROM" / "17" / "24.DAT"
            world_path = root / "ROM" / "1" / "35.DAT"
            ui_path.parent.mkdir(parents=True)
            map_path.parent.mkdir(parents=True)
            world_path.parent.mkdir(parents=True)
            ui_path.write_bytes(make_dxt1_texture_block(b"menu"))
            map_path.write_bytes(make_dxt1_texture_block(b"menumap"))
            world_path.write_bytes(make_dxt1_texture_block(b"stone"))

            report = scan_catalog(root, {})

            self.assertEqual([row["relative_path"] for row in report["entries"]], ["ROM/1/35.DAT"])
            self.assertEqual(report["summary"]["dat_files_scanned"], 1)

    def test_character_race_families_come_only_from_structured_character_evidence(self) -> None:
        entry = {
            "category": "character-model",
            "identity_evidence": [
                {
                    "details": {
                        "groups": [
                            {"race": "Hume Female", "type": "Body"},
                            {"race": "Hume Male", "type": "Body"},
                            {"race": "Galka", "type": "Body"},
                        ]
                    }
                }
            ],
        }

        self.assertEqual(character_races_from_entry(entry), ["Hume", "Galka"])
        self.assertEqual(character_races_from_entry({**entry, "category": "unknown"}), [])
        self.assertEqual(character_races_from_entry(None), [])

    def test_map_metadata_is_explicitly_labeled_as_map_not_scenery(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            zones = Path(directory) / "ZONES.md"
            zones.write_text(
                "| Zone | DAT Location | Covered? |\n"
                "| --- | --- | --- |\n"
                "| Bastok Markets | ROM/18/65.DAT | yes |\n",
                encoding="utf-8",
            )

            identities = load_map_identities(zones, repository_commit="abc123")

            self.assertEqual(len(identities), 1)
            self.assertEqual(identities[0].display_name, "Bastok Markets map")
            self.assertEqual(identities[0].category, "map")
            self.assertIn("abc123", identities[0].source_ref)

    def test_shared_model_dat_is_grouped_instead_of_assigned_to_one_id(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "Body.json").write_text(
                json.dumps(
                    [
                        {"Race": "Hume Male", "Type": "Body", "ModelID": 1, "Path": "ROM/28/8.DAT"},
                        {"Race": "Hume Male", "Type": "Body", "ModelID": 2, "Path": "ROM/28/8.DAT"},
                    ]
                ),
                encoding="utf-8",
            )

            identities = load_race_model_identities(root)

            self.assertEqual(len(identities), 1)
            self.assertEqual(identities[0].display_name, "Hume Male Body models (2 IDs)")
            self.assertEqual(identities[0].details["record_count"], 2)  # type: ignore[index]

            game_root = root / "game"
            dat_path = game_root / "ROM" / "28" / "8.DAT"
            dat_path.parent.mkdir(parents=True)
            dat_path.write_bytes(make_dxt1_texture_block(b"body"))
            report = scan_catalog(game_root, build_identity_index(identities))
            self.assertEqual(report["entries"][0]["category"], "character-model")
            self.assertEqual(
                report["entries"][0]["identity_evidence"][0]["details"]["record_count"],
                2,
            )

    def test_scan_names_only_evidenced_paths_and_places_rest_in_unknown(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            known_path = root / "ROM" / "1" / "35.DAT"
            unknown_path = root / "ROM" / "1" / "36.DAT"
            known_path.parent.mkdir(parents=True)
            known_path.write_bytes(make_dxt1_texture_block(b"known"))
            unknown_path.write_bytes(make_dxt1_texture_block(b"mystery"))
            identities_path = root / "identities.json"
            identities_path.write_text(
                json.dumps(
                    {
                        "identities": [
                            {
                                "path": "ROM/1/35.DAT",
                                "display_name": "Bastok Markets scenery",
                                "category": "zone-scenery",
                                "details": {"zone": "Bastok Markets"},
                            }
                        ]
                    }
                ),
                encoding="utf-8",
            )
            index = build_identity_index(load_verified_identities(identities_path))

            report = scan_catalog(root, index)
            entries = {row["relative_path"]: row for row in report["entries"]}

            self.assertEqual(report["summary"]["texture_bearing_dat_files"], 2)
            self.assertEqual(report["summary"]["known_dat_files"], 1)
            self.assertEqual(report["summary"]["unknown_dat_files"], 1)
            self.assertEqual(entries["ROM/1/35.DAT"]["display_name"], "Bastok Markets scenery")
            self.assertEqual(
                entries["ROM/1/35.DAT"]["identity_evidence"][0]["details"]["zone"],
                "Bastok Markets",
            )
            self.assertEqual(entries["ROM/1/35.DAT"]["workflow_status"], "analyzable")
            self.assertEqual(entries["ROM/1/36.DAT"]["category"], "unknown")
            self.assertEqual(entries["ROM/1/36.DAT"]["texture_names"], ["mystery"])
            self.assertEqual(entries["ROM/1/35.DAT"]["client_usage_status"], "unknown")
            self.assertEqual(report["summary"]["file_table_status"], "unavailable")

    def test_verified_identity_can_apply_to_an_explicit_path_group(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            identities_path = Path(directory) / "identities.json"
            identities_path.write_text(
                json.dumps(
                    {
                        "identities": [
                            {
                                "paths": ["ROM/1/35.DAT", "rom/1/36.dat"],
                                "display_name": "Validated scenery group",
                                "category": "zone-scenery",
                                "details": {"classification_pass": "unclassified-cleanup-v1"},
                            }
                        ]
                    }
                ),
                encoding="utf-8",
            )

            identities = load_verified_identities(identities_path)

            self.assertEqual(
                [identity.path for identity in identities],
                ["ROM/1/35.DAT", "rom/1/36.dat"],
            )
            self.assertTrue(all(identity.category == "zone-scenery" for identity in identities))
            self.assertTrue(all(identity.priority == 100 for identity in identities))

    def test_verified_identity_rejects_ambiguous_or_duplicate_path_groups(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            identities_path = Path(directory) / "identities.json"
            base = {"display_name": "Invalid group", "category": "effect"}
            for row in (
                {**base, "path": "ROM/1/35.DAT", "paths": ["ROM/1/36.DAT"]},
                {**base, "paths": ["ROM/1/35.DAT", "rom/1/35.dat"]},
            ):
                identities_path.write_text(
                    json.dumps({"identities": [row]}), encoding="utf-8"
                )
                with self.assertRaises(ValueError):
                    load_verified_identities(identities_path)

    def test_conservative_unclassified_cleanup_has_exact_approved_path_counts(self) -> None:
        document = json.loads(Path("config/dat_identities.json").read_text(encoding="utf-8"))
        groups = {
            row["category"]: row
            for row in document["identities"]
            if row.get("details", {}).get("classification_pass")
            == "unclassified-cleanup-v1"
        }

        self.assertEqual(
            {category: len(row["paths"]) for category, row in groups.items()},
            {
                "zone-scenery": 66,
                "character-model": 162,
                "entity-model": 24,
                "effect": 735,
            },
        )
        paths = [path.casefold() for row in groups.values() for path in row["paths"]]
        self.assertEqual(len(paths), 987)
        self.assertEqual(len(set(paths)), 987)

    def test_scan_separates_table_referenced_and_physical_legacy_dats(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            active_path = root / "ROM" / "1" / "35.DAT"
            legacy_path = root / "ROM" / "1" / "36.DAT"
            active_path.parent.mkdir(parents=True)
            active_path.write_bytes(make_dxt1_texture_block(b"model active"))
            legacy_path.write_bytes(make_dxt1_texture_block(b"tim legacy"))
            write_base_file_tables(root, [(1, 35), None])

            index = load_active_dat_index(root)
            report = scan_catalog(root, {})
            entries = {row["relative_path"]: row for row in report["entries"]}

            self.assertEqual(index, {"rom/1/35.dat": (0,)})
            self.assertEqual(entries["ROM/1/35.DAT"]["client_usage_status"], "table-referenced")
            self.assertEqual(entries["ROM/1/35.DAT"]["active_file_ids"], [0])
            self.assertEqual(
                entries["ROM/1/36.DAT"]["client_usage_status"], "not-table-referenced"
            )
            self.assertEqual(entries["ROM/1/36.DAT"]["active_file_ids"], [])
            self.assertEqual(report["summary"]["table_referenced_texture_resources"], 1)
            self.assertEqual(report["summary"]["not_table_referenced_texture_resources"], 1)
            self.assertEqual(
                entries["ROM/1/35.DAT"]["treatment_lane_counts"], {"restorable-now": 1}
            )
            self.assertEqual(
                entries["ROM/1/36.DAT"]["treatment_lane_counts"], {"restorable-now": 1}
            )
            self.assertEqual(entries["ROM/1/36.DAT"]["protected_prefix_counts"], {})
            self.assertEqual(
                report["summary"]["table_referenced_treatment_lane_counts"],
                {"restorable-now": 1},
            )
            self.assertEqual(
                report["summary"]["not_table_referenced_treatment_lane_counts"],
                {"restorable-now": 1},
            )

    def test_partial_file_table_pair_fails_closed(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "FTABLE.DAT").write_bytes(b"\0\0")

            with self.assertRaisesRegex(ValueError, "requires both"):
                load_active_dat_index(root)

    def test_file_table_discovery_includes_future_numbered_rom_banks(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            write_base_file_tables(root, [None])
            rom10 = root / "ROM10"
            rom10.mkdir()
            ftable = bytearray(2)
            struct.pack_into("<H", ftable, 0, (4 << 7) | 9)
            (rom10 / "FTABLE10.DAT").write_bytes(ftable)
            (rom10 / "VTABLE10.DAT").write_bytes(bytes([10]))
            dat = rom10 / "4" / "9.DAT"
            dat.parent.mkdir()
            dat.write_bytes(make_dxt1_texture_block(b"future"))

            self.assertEqual(load_active_dat_index(root), {"rom10/4/9.dat": (0,)})


if __name__ == "__main__":
    unittest.main()
