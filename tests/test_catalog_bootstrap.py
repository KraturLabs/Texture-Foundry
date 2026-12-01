from __future__ import annotations

import json
import hashlib

import pytest
import struct
from pathlib import Path

from ffxi_texture_lab.catalog_bootstrap import build_starter_catalog


def make_dxt1_texture_block(name: bytes) -> bytes:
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


def test_starter_catalog_builds_verified_bastok_collection(tmp_path: Path) -> None:
    game_root = tmp_path / "game"
    rom = game_root / "ROM" / "1"
    rom.mkdir(parents=True)
    zones = {
        "34": "Bastok Mines",
        "35": "Bastok Markets",
        "36": "Port Bastok",
        "37": "Metalworks",
    }
    identities = []
    for dat_id, zone in zones.items():
        (rom / f"{dat_id}.DAT").write_bytes(make_dxt1_texture_block(zone.encode("ascii")))
        identities.append(
            {
                "path": f"ROM/1/{dat_id}.DAT",
                "display_name": f"{zone} scenery",
                "category": "zone-scenery",
                "source": "FFXI Texture Lab verified zone identity",
                "details": {"zone": zone},
            }
        )
    identities_path = tmp_path / "identities.json"
    identities_path.write_text(json.dumps({"identities": identities}), encoding="utf-8")
    definitions_path = tmp_path / "collections.json"
    definitions_path.write_text(
        json.dumps(
            {
                "schema_version": 1,
                "regions": [
                    {
                        "id": "region:bastok-city",
                        "label": "Bastok city scenery",
                        "description": "Verified pilot region.",
                        "zones": list(zones.values()),
                    }
                ],
            }
        ),
        encoding="utf-8",
    )
    output = tmp_path / "catalog.json"

    catalog = build_starter_catalog(
        game_root,
        output,
        identities_path,
        definitions_path,
    )

    region = next(row for row in catalog["collections"] if row["id"] == "region:bastok-city")
    assert region["dat_paths"] == [
        "ROM/1/34.DAT",
        "ROM/1/35.DAT",
        "ROM/1/36.DAT",
        "ROM/1/37.DAT",
    ]
    assert region["missing_zones"] == []
    assert output.is_file()


def incremental_fixture(tmp_path: Path):
    from ffxi_texture_lab.policy_routing import load_policy_set

    root = tmp_path / "game"
    rom = root / "ROM" / "1"
    rom.mkdir(parents=True)
    (rom / "1.DAT").write_bytes(make_dxt1_texture_block(b"stone"))
    (rom / "2.DAT").write_bytes(make_dxt1_texture_block(b"wood"))
    (rom / "3.DAT").write_bytes(b"no texture payload")
    identities = tmp_path / "identities.json"
    identities.write_text(json.dumps({"identities": []}), encoding="utf-8")
    definitions = tmp_path / "collections.json"
    definitions.write_text(json.dumps({"schema_version": 1, "regions": []}), encoding="utf-8")

    def manifest(version=1, omit=()):
        # Fixture inventory models the existing C# hash pass; production does not hash again.
        files = {}
        for path in root.rglob("*.DAT"):
            relative = path.relative_to(root).as_posix().casefold()
            if relative in omit:
                continue
            stat = path.stat()
            files[relative] = {
                "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
                "byte_count": stat.st_size,
                "mtime_utc_ticks": stat.st_mtime_ns // 100 + 621355968000000000,
            }
        path = tmp_path / "inventory.json"
        path.write_text(json.dumps({
            "game_root": str(root), "inspection_version": version,
            "policy_sha256": load_policy_set().sha256,
            "discovery_context": "fixture", "files": files,
        }), encoding="utf-8")
        return path

    def build(name, previous=None, inventory=None):
        return build_starter_catalog(root, tmp_path / name, identities, definitions,
                                     inventory_manifest=inventory, previous_catalog=previous)

    return root, manifest, build


def meaningful(catalog):
    result = {key: value for key, value in catalog.items() if key not in {
        "generated_at_utc", "inspection_records", "structural_cache_records",
        "inspection_context", "discovery_context", "discovery_counts", "discovery_elapsed_ms",
    }}
    for entry in result.get("entries", []):
        entry.pop("source_sha256", None)
    return result


@pytest.mark.parametrize("change,reused,scanned,changed", [
    ("unchanged", 3, 0, 0), ("added", 3, 1, 0), ("changed", 2, 1, 1),
    ("deleted", 2, 0, 0), ("no-texture-changed", 2, 1, 0),
])
def test_incremental_matches_full_and_skips_parser(tmp_path, monkeypatch, change, reused, scanned, changed):
    import ffxi_texture_lab.dat_catalog as scanner

    root, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    if change == "added":
        (root / "ROM/1/4.DAT").write_bytes(make_dxt1_texture_block(b"new"))
    elif change == "changed":
        (root / "ROM/1/1.DAT").write_bytes(make_dxt1_texture_block(b"different"))
    elif change == "deleted":
        (root / "ROM/1/2.DAT").unlink()
    elif change == "no-texture-changed":
        (root / "ROM/1/3.DAT").write_bytes(make_dxt1_texture_block(b"nowtexture"))
    calls = []
    inspect = scanner._inspect_dat

    def counted(path, *args):
        calls.append(path)
        return inspect(path, *args)

    monkeypatch.setattr(scanner, "_inspect_dat", counted)
    incremental = build("incremental.json", tmp_path / "old.json", manifest())
    assert len(calls) == scanned
    assert incremental["discovery_counts"] == {"reused": reused, "scanned": scanned, "changed": changed}
    assert meaningful(incremental) == meaningful(build("full.json"))


@pytest.mark.parametrize("mutation", ["invalid-json", "wrong-schema", "incomplete-record", "legacy-catalog"])
def test_invalid_structural_cache_fails_closed(tmp_path, mutation):
    _, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    cache = tmp_path / "structural-cache.json"
    if mutation == "invalid-json":
        cache.write_text("{", encoding="utf-8")
    elif mutation == "wrong-schema":
        payload = json.loads(cache.read_text())
        payload["schema_version"] = 99
        cache.write_text(json.dumps(payload), encoding="utf-8")
    elif mutation == "incomplete-record":
        payload = json.loads(cache.read_text())
        payload["records"][next(iter(payload["records"]))]["textures"] = [{}]
        cache.write_text(json.dumps(payload), encoding="utf-8")
    else:
        cache.write_text(json.dumps({"inspection_records": {}}), encoding="utf-8")
    result = build("candidate.json", tmp_path / "old.json", manifest())
    assert result["discovery_counts"]["scanned"] == (1 if mutation == "incomplete-record" else 3)
    assert result["summary"]["scan_errors"] == 0


def test_rule_version_invalidates_inspection(tmp_path):
    _, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    result = build("new.json", tmp_path / "old.json", manifest(version=2))
    assert result["discovery_counts"]["scanned"] == 3
    assert meaningful(result) == meaningful(build("full.json"))


def test_uninventoried_and_stale_metadata_are_not_reused(tmp_path):
    _, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    path = manifest(omit=("rom/1/3.dat",))
    data = json.loads(path.read_text())
    data["files"]["rom/1/1.dat"]["mtime_utc_ticks"] -= 1
    path.write_text(json.dumps(data))
    result = build("new.json", tmp_path / "old.json", path)
    assert result["discovery_counts"] == {"reused": 1, "scanned": 2, "changed": 0}
    assert meaningful(result) == meaningful(build("full.json"))


def test_current_identity_and_reachability_are_reconstructed(tmp_path, monkeypatch):
    import ffxi_texture_lab.dat_catalog as scanner

    _, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    (tmp_path / "identities.json").write_text(json.dumps({"identities": [{
        "path": "ROM/1/1.DAT", "display_name": "New identity", "category": "zone-scenery",
        "source": "verified", "details": {"zone": "New zone"},
    }]}))
    (tmp_path / "collections.json").write_text(json.dumps({
        "schema_version": 1, "regions": [{"id": "region:new", "label": "New region",
                                        "description": "Test", "zones": ["New zone"]}],
    }))
    monkeypatch.setattr(scanner, "load_active_dat_index", lambda root: {"rom/1/1.dat": (42,)})
    result = build("new.json", tmp_path / "old.json", manifest())
    assert result["discovery_counts"]["scanned"] == 0
    assert meaningful(result) == meaningful(build("full.json"))
    entry = next(e for e in result["entries"] if e["relative_path"] == "ROM/1/1.DAT")
    assert entry["active_file_ids"] == [42]
    assert entry["display_name"] == "New identity"


def test_rename_does_not_reuse_path_context(tmp_path):
    root, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    (root / "ROM/1/1.DAT").rename(root / "ROM/1/4.DAT")
    result = build("new.json", tmp_path / "old.json", manifest())
    assert result["discovery_counts"]["reused"] == 3
    assert result["discovery_counts"]["scanned"] == 0
    assert meaningful(result) == meaningful(build("full.json"))


def test_empty_container_and_standalone_image_are_reused(tmp_path):
    import io
    from PIL import Image

    root, manifest, build = incremental_fixture(tmp_path)
    block = bytearray(16)
    struct.pack_into("<I", block, 4, 1 | (1 << 7))
    (root / "ROM/1/4.DAT").write_bytes(block)
    png = io.BytesIO()
    Image.new("RGBA", (4, 4)).save(png, format="PNG")
    (root / "ROM/1/5.DAT").write_bytes(png.getvalue())
    old = build("old.json", inventory=manifest())
    cache = json.loads((tmp_path / "structural-cache.json").read_text())
    assert any(record["layout"] == "block-container" and not record["textures"]
               for record in cache["records"].values())
    result = build("new.json", tmp_path / "old.json", manifest())
    assert result["discovery_counts"]["scanned"] == 0
    assert result["discovery_counts"]["reused"] == 5
    assert meaningful(result) == meaningful(build("full.json"))


def test_policy_changed_during_preparation_preserves_output(tmp_path):
    _, manifest, build = incremental_fixture(tmp_path)
    path = manifest()
    build("old.json", inventory=path)
    before = (tmp_path / "old.json").read_bytes()
    content = json.loads(path.read_text())
    content["policy_sha256"] = "changed-since-inventory"
    path.write_text(json.dumps(content))
    with pytest.raises(ValueError, match="policy changed"):
        build("old.json", inventory=path)
    assert (tmp_path / "old.json").read_bytes() == before


def test_shared_structural_cache_reuses_same_content_at_new_path(tmp_path, monkeypatch):
    import ffxi_texture_lab.dat_catalog as scanner
    root, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    (root / "ROM/1/1.DAT").rename(root / "ROM/1/4.DAT")
    calls = []
    original = scanner._inspect_dat
    monkeypatch.setattr(scanner, "_inspect_dat", lambda path, *args: (calls.append(path), original(path, *args))[1])
    result = build("new.json", tmp_path / "old.json", manifest())
    assert result["discovery_counts"]["reused"] == 3
    assert result["discovery_counts"]["scanned"] == 0
    assert calls == []
    assert {entry["relative_path"] for entry in result["entries"]} == {"ROM/1/2.DAT", "ROM/1/4.DAT"}


def test_policy_only_change_reprojects_without_structural_inspection(tmp_path, monkeypatch):
    import ffxi_texture_lab.catalog_bootstrap as bootstrap
    import ffxi_texture_lab.dat_catalog as scanner
    from dataclasses import replace
    from ffxi_texture_lab.policy_routing import load_policy_set

    _, manifest, build = incremental_fixture(tmp_path)
    build("old.json", inventory=manifest())
    policy = load_policy_set()
    changed_policy = replace(policy, sha256="f" * 64)
    monkeypatch.setattr(bootstrap, "load_policy_set", lambda: changed_policy)
    monkeypatch.setattr(scanner, "load_policy_set", lambda: changed_policy)
    inventory = manifest()
    inventory_payload = json.loads(inventory.read_text())
    inventory_payload["policy_sha256"] = changed_policy.sha256
    inventory.write_text(json.dumps(inventory_payload), encoding="utf-8")
    calls = []
    original = scanner._inspect_dat
    monkeypatch.setattr(scanner, "_inspect_dat", lambda path, *args: (calls.append(path), original(path, *args))[1])
    result = build("policy.json", tmp_path / "old.json", inventory)
    assert calls == []
    assert result["discovery_counts"] == {"reused": 3, "scanned": 0, "changed": 0}


def test_second_installation_reuses_shared_structural_records(tmp_path, monkeypatch):
    import shutil
    import ffxi_texture_lab.dat_catalog as scanner
    from ffxi_texture_lab.catalog_bootstrap import build_starter_catalog
    from ffxi_texture_lab.policy_routing import load_policy_set

    root, manifest, build = incremental_fixture(tmp_path)
    build("first.json", inventory=manifest())
    second = tmp_path / "second-game"
    shutil.copytree(root, second)
    files = {}
    for path in second.rglob("*.DAT"):
        stat = path.stat()
        files[path.relative_to(second).as_posix().casefold()] = {
            "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
            "byte_count": stat.st_size,
            "mtime_utc_ticks": stat.st_mtime_ns // 100 + 621355968000000000,
        }
    inventory = tmp_path / "second-inventory.json"
    inventory.write_text(json.dumps({
        "game_root": str(second), "inspection_version": 1,
        "policy_sha256": load_policy_set().sha256,
        "discovery_context": "second", "files": files,
    }), encoding="utf-8")
    calls = []
    original = scanner._inspect_dat
    monkeypatch.setattr(scanner, "_inspect_dat", lambda path, *args: (calls.append(path), original(path, *args))[1])
    result = build_starter_catalog(
        second, tmp_path / "second.json", tmp_path / "identities.json", tmp_path / "collections.json",
        inventory_manifest=inventory, structural_cache=tmp_path / "structural-cache.json",
    )
    assert calls == []
    assert result["discovery_counts"] == {"reused": 3, "scanned": 0, "changed": 0}
