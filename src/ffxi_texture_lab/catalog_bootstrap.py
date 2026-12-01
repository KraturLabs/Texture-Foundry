"""Build a conservative local starter catalog for the desktop application."""
from __future__ import annotations

import argparse
import json
import time
from pathlib import Path
from typing import Callable

from .catalog_collections import build_collections, load_definitions
from .catalog_identity_index import apply_catalog_identity_index, load_catalog_identity_index
from .policy_routing import load_policy_set
from .dat_catalog import (
    DEFAULT_UI_MAP_DAT_EXCLUSIONS_PATH,
    build_identity_index,
    load_ui_map_dat_exclusions,
    load_verified_identities,
    scan_catalog,
    write_catalog,
)

ProgressCallback = Callable[[int, int, int], None]


def build_starter_catalog(
    game_root: Path,
    output: Path,
    verified_identities: Path,
    collection_definitions: Path,
    *,
    identity_index: Path | None = None,
    progress: ProgressCallback | None = None,
    inventory_manifest: Path | None = None,
    previous_catalog: Path | None = None,
    excluded_dats: Path = DEFAULT_UI_MAP_DAT_EXCLUSIONS_PATH,
    structural_cache: Path | None = None,
) -> dict[str, object]:
    root = game_root.resolve()
    if not root.is_dir() or not (root / "ROM").is_dir():
        raise ValueError(f"The selected folder is not an FFXI game root: {root}")
    started = time.monotonic()
    if structural_cache is None and inventory_manifest is not None:
        structural_cache = output.resolve().parent / "structural-cache.json"
    inventory = {}
    records = {}
    context = None
    structural_semantics_version = 1
    if inventory_manifest is not None:
        manifest = json.loads(inventory_manifest.read_text(encoding="utf-8"))
        if Path(manifest["game_root"]).resolve() != root:
            raise ValueError("Discovery inventory belongs to a different game root")
        if manifest["policy_sha256"] != load_policy_set().sha256:
            raise ValueError("Discovery policy changed after inventory preparation")
        context = {
            "inspection_version": manifest["inspection_version"],
            "policy_sha256": manifest["policy_sha256"],
        }
        structural_semantics_version = manifest["inspection_version"]
        inventory = manifest["files"]
        # Legacy catalog records are deliberately never trusted as structural records.
        if previous_catalog is not None:
            try:
                previous = json.loads(previous_catalog.read_text(encoding="utf-8"))
                if isinstance(previous, dict) and Path(previous.get("game_root", "")).resolve() == root:
                    records = {
                        str(entry["relative_path"]).casefold(): {"sha256": entry.get("source_sha256")}
                        for entry in previous.get("entries", [])
                        if isinstance(entry, dict) and isinstance(entry.get("relative_path"), str)
                    }
            except (OSError, ValueError, KeyError, TypeError, json.JSONDecodeError):
                pass
    identities = load_verified_identities(verified_identities)
    exclusions = load_ui_map_dat_exclusions(excluded_dats)
    catalog = scan_catalog(root, build_identity_index(identities), progress=progress,
                           inventory=inventory, previous_records=records,
                           excluded_paths=exclusions, structural_cache_path=structural_cache,
                           structural_semantics_version=structural_semantics_version)
    if identity_index is not None:
        apply_catalog_identity_index(catalog, load_catalog_identity_index(identity_index))
    build_collections(catalog, load_definitions(collection_definitions))
    if context is not None:
        catalog["inspection_context"] = context
        catalog["discovery_context"] = manifest["discovery_context"]
    catalog["discovery_elapsed_ms"] = round((time.monotonic() - started) * 1000)
    write_catalog(catalog, output.resolve())
    return catalog


def _event(message: str, *, kind: str = "progress", **details: object) -> None:
    print(json.dumps({"type": kind, "message": message, **details}), flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Build a read-only starter catalog from the selected FFXI installation."
    )
    parser.add_argument("--game-root", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--verified-identities", required=True, type=Path)
    parser.add_argument("--collection-definitions", required=True, type=Path)
    parser.add_argument("--identity-index", required=True, type=Path)
    parser.add_argument("--inventory-manifest", type=Path)
    parser.add_argument("--previous-catalog", type=Path)
    parser.add_argument("--structural-cache", type=Path)
    parser.add_argument("--excluded-dats", required=True, type=Path)
    args = parser.parse_args()

    try:
        def show_progress(done: int, total: int, texture_dats: int) -> None:
            _event(
                f"Scanned {done:,} of {total:,} DATs; found {texture_dats:,} texture-bearing files…",
                current=done,
                total=total,
                texture_dats=texture_dats,
            )

        _event("Reading the selected FFXI installation without modifying it…")
        catalog = build_starter_catalog(
            args.game_root,
            args.output,
            args.verified_identities,
            args.collection_definitions,
            identity_index=args.identity_index,
            progress=show_progress,
            inventory_manifest=args.inventory_manifest,
            previous_catalog=args.previous_catalog,
            excluded_dats=args.excluded_dats,
            structural_cache=args.structural_cache,
        )
        summary = catalog["summary"]
        _event(
            f"Catalog ready: {summary['texture_bearing_dat_files']:,} texture DATs found.",
            kind="result",
            catalog=str(args.output.resolve()),
        )
    except Exception as error:
        _event(str(error), kind="error")
        raise SystemExit(2) from error


if __name__ == "__main__":
    main()
