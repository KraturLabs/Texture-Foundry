from __future__ import annotations

import struct
import re
from pathlib import Path


_ROM_BANK_PATTERN = re.compile(r"ROM([1-9][0-9]*)", re.IGNORECASE)


def _table_banks(root: Path) -> list[tuple[int, Path, str]]:
    banks: list[tuple[int, Path, str]] = [(1, root, "")]
    for folder in root.iterdir():
        if not folder.is_dir():
            continue
        match = _ROM_BANK_PATTERN.fullmatch(folder.name)
        if match is None:
            continue
        bank = int(match.group(1))
        if bank < 2 or bank > 255:
            continue
        banks.append((bank, folder, str(bank)))
    banks.sort(key=lambda row: row[0])
    return banks


def load_active_dat_index(game_root: Path) -> dict[str, tuple[int, ...]] | None:
    """Return normalized DAT paths addressable through this client's file tables.

    FFXI layers FTABLE/VTABLE pairs from the base client through every numbered
    ROM bank present in that installation. Later
    non-zero rows replace earlier rows for the same file id. A minimal fixture or
    legacy catalog root with no base tables returns ``None`` so callers can retain
    backward-compatible "unknown" reachability. A partial or malformed table pair
    fails closed because it cannot support a trustworthy active-content claim.
    """

    root = game_root.resolve()
    base_ftable = root / "FTABLE.DAT"
    base_vtable = root / "VTABLE.DAT"
    if not base_ftable.exists() and not base_vtable.exists():
        return None
    if not base_ftable.is_file() or not base_vtable.is_file():
        raise ValueError("FFXI file-table discovery requires both FTABLE.DAT and VTABLE.DAT")

    merged_paths: list[tuple[int, int] | None] | None = None
    for bank, folder, suffix in _table_banks(root):
        ftable_path = folder / f"FTABLE{suffix}.DAT"
        vtable_path = folder / f"VTABLE{suffix}.DAT"
        if not ftable_path.exists() and not vtable_path.exists():
            continue
        if not ftable_path.is_file() or not vtable_path.is_file():
            raise ValueError(
                f"FFXI file-table bank {bank} is incomplete: {ftable_path}, {vtable_path}"
            )

        ftable = ftable_path.read_bytes()
        vtable = vtable_path.read_bytes()
        if len(ftable) != len(vtable) * 2:
            raise ValueError(
                f"FFXI file-table bank {bank} has mismatched sizes: "
                f"{len(ftable)} FTABLE bytes, {len(vtable)} VTABLE bytes"
            )
        if merged_paths is None:
            merged_paths = [None] * len(vtable)
        elif len(vtable) != len(merged_paths):
            raise ValueError(
                f"FFXI file-table bank {bank} has {len(vtable)} rows; "
                f"expected {len(merged_paths)}"
            )

        for file_id, volume in enumerate(vtable):
            if volume == 0:
                continue
            if volume != bank:
                raise ValueError(
                    f"FFXI VTABLE bank {bank} row {file_id} names unexpected ROM{volume}"
                )
            encoded_path = struct.unpack_from("<H", ftable, file_id * 2)[0]
            merged_paths[file_id] = (volume, encoded_path)

    if merged_paths is None:
        return None

    file_ids_by_path: dict[str, list[int]] = {}
    for file_id, row in enumerate(merged_paths):
        if row is None:
            continue
        volume, encoded_path = row
        rom = "ROM" if volume == 1 else f"ROM{volume}"
        relative_path = f"{rom}/{encoded_path >> 7}/{encoded_path & 0x7F}.DAT"
        file_ids_by_path.setdefault(relative_path.casefold(), []).append(file_id)
    return {
        path: tuple(file_ids)
        for path, file_ids in sorted(file_ids_by_path.items(), key=lambda item: item[0])
    }
