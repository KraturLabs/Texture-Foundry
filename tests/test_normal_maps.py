from __future__ import annotations

import json
import os
import struct
from pathlib import Path

import numpy as np
import pytest
from PIL import Image

from ffxi_texture_lab.normal_maps import (
    NORMAL_RECIPE,
    Store,
    carry_over_maps,
    dxt_key,
    make_normal_maps,
    maps_from,
    prune,
    status,
    write_xiris_pack,
    XIRIS_HEIGHT_GAIN,
    channel_word,
    xiris_height,
)

RED, BLUE = 0xF800, 0x001F
# Four DXT1 blocks (8x8): one all red, three all blue, so the picture is not one colour.
TWO_COLOUR_8X8 = struct.pack("<HHI", RED, BLUE, 0) + struct.pack("<HHI", RED, BLUE, 0x55555555) * 3
FLAT_8X8 = struct.pack("<HHI", RED, BLUE, 0) * 4
WIDE_16X8 = (struct.pack("<HHI", RED, BLUE, 0) + struct.pack("<HHI", RED, BLUE, 0x55555555)) * 4
TEXCONV = Path(__file__).resolve().parents[1] / "tools" / "texconv.exe"


def _a1_block(name: str, width: int, height: int, payload: bytes, *, dxt3: bool = False) -> bytes:
    size = -(-(16 + 69 + len(payload)) // 16) * 16
    block = bytearray(size)
    block[0:4] = b"img\0"
    struct.pack_into("<I", block, 4, (size // 16) << 7 | 0x20)
    start = 16
    block[start] = 0xA1
    block[start + 1:start + 17] = name.ljust(16).encode("latin-1")
    struct.pack_into("<ii", block, start + 21, width, height)
    struct.pack_into("<H", block, start + 31, 8)
    block[start + 57:start + 61] = b"3TXD" if dxt3 else b"1TXD"
    struct.pack_into("<I", block, start + 61, len(payload))
    block[start + 69:start + 69 + len(payload)] = payload
    return bytes(block)


def _luma_depth(calls: list[int]):
    def depth(rgb: np.ndarray) -> np.ndarray:
        calls.append(rgb.shape[0])
        return rgb.mean(-1).astype(np.float32) / 255
    return depth


def _dat(path: Path, *blocks: bytes) -> dict:
    path.write_bytes(b"".join(blocks))
    return {"path": str(path), "relativePath": f"ROM/1/{path.stem}.DAT"}


def _rows(root: Path, name: str) -> list[dict]:
    return [json.loads(line) for line in (root / name).read_text().splitlines()]


def test_keys_match_the_renderer_key() -> None:
    # Reference values from Vana's independent Python implementation (vana-packs inspect_materials.content_key).
    assert dxt_key(8, 8, False, TWO_COLOUR_8X8) == "d221a3db09297a14"
    dxt3 = bytes(range(8)) + struct.pack("<HHI", 0x07E0, BLUE, 0)
    assert dxt_key(4, 4, True, dxt3) == "61edbb489432baa8"
    assert dxt_key(8, 8, False, TWO_COLOUR_8X8[:-1]) is None


def test_makes_normal_and_height_maps_for_surface_textures_once(tmp_path: Path) -> None:
    source = _dat(
        tmp_path / "35.DAT",
        _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8),
        _a1_block("effect  glow", 8, 8, TWO_COLOUR_8X8[8:] + TWO_COLOUR_8X8[:8]),   # not a surface: no map
        _a1_block("model   flat", 8, 8, FLAT_8X8),                                    # one colour: no map
        _a1_block("tim     wide", 16, 8, WIDE_16X8),                                  # wider than max_side
    )
    root = tmp_path / "store"
    calls: list[int] = []

    first = make_normal_maps([source], root, depth=_luma_depth(calls), max_side=8)

    rows = _rows(root, "maps.jsonl")
    assert sorted((row["name"].strip(), row["type"], "s" in row) for row in rows) == [
        ("model   flat", "height", False), ("model   flat", "normal", False),
        ("model   wall", "height", True), ("model   wall", "normal", True),
        ("tim     wide", "height", True), ("tim     wide", "normal", True)]
    assert first["made"] == 2 and first["failed"] == 0
    wall = next(row["key"] for row in rows if row["name"].startswith("model   wall"))
    normal = np.asarray(Image.open(root / "normals" / f"{wall}.png"))
    assert normal.shape == (8, 8, 3) and normal[..., 2].min() > 128   # pointing up, out of the surface
    height = Image.open(root / "heights" / f"{wall}.png")
    assert height.size == (8, 8) and np.asarray(height).dtype == np.uint16
    wide = next(row["key"] for row in rows if row["name"].startswith("tim"))
    assert Image.open(root / "normals" / f"{wide}.png").size == (8, 4)   # capped, proportions kept
    [dat] = _rows(root, "dats.jsonl")
    assert [texture[0] for texture in dat["textures"]] == [0, 2, 3] and dat["done"] == {
        "normal": NORMAL_RECIPE, "height": dat["done"]["height"]}

    calls.clear()
    second = make_normal_maps([source], root, depth=_luma_depth(calls), max_side=8)
    assert second["made"] == 0 and second["existing_dats"] == 1 and calls == []

    # The same textures in another file are recognised by their pixels, not their file.
    copy = _dat(tmp_path / "36.DAT", Path(source["path"]).read_bytes())
    assert make_normal_maps([copy], root, depth=_luma_depth(calls), max_side=8)["made"] == 0 and calls == []


def _stored(objects: Path, data: bytes, relative: str = "ROM/1/35.DAT") -> dict:
    """A DAT in the Library's object store, objects/<ab>/<sha256>, as the app passes its active pack."""
    import hashlib
    sha = hashlib.sha256(data).hexdigest()
    path = objects / sha[:2] / sha
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return {"path": str(path), "relativePath": relative, "sha256": sha}


def _dxt3(alpha_byte: int, colour: bytes = TWO_COLOUR_8X8) -> bytes:
    return b"".join(bytes([alpha_byte]) * 8 + colour[i:i + 8] for i in range(0, 32, 8))


def test_maps_carry_over_to_a_rebuild_that_changed_only_transparency(tmp_path: Path) -> None:
    """GitHub #13: the transparency fix gives each texture a new key but the same colour, so its maps stay."""
    objects, root = tmp_path / "objects", tmp_path / "maps"
    old = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x87), dxt3=True))
    calls: list[int] = []
    assert make_normal_maps([old], root, depth=_luma_depth(calls))["made"] == 1
    old_key = dxt_key(8, 8, True, _dxt3(0x87))

    new = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x88), dxt3=True))
    calls.clear()
    result = make_normal_maps([new], root, depth=_luma_depth(calls))
    new_key = dxt_key(8, 8, True, _dxt3(0x88))
    assert new_key != old_key and calls == []
    assert result["made"] == 0 and result["reused"] == 1
    store = Store(root)
    for map_type in ("normal", "height"):
        assert store.path(new_key, map_type).read_bytes() == store.path(old_key, map_type).read_bytes()
        assert store.maps[(new_key, map_type)]["from"] == old_key and "s" in store.maps[(new_key, map_type)]
    assert status(root, [new])["maps"] == {"normal": 2, "height": 2}
    assert store.dat_done(new["sha256"])
    # A map replaced later (maps are only ever replaced) leaves the other key's map as it was.
    kept = store.path(new_key, "normal").read_bytes()
    Image.new("RGB", (8, 8), (1, 2, 3)).save(tmp_path / "other.png")
    os.replace(tmp_path / "other.png", store.path(old_key, "normal"))
    assert store.path(new_key, "normal").read_bytes() == kept

    # Another colour, a file outside the object store, or an older build no longer stored: made by the model.
    recoloured = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x99, WIDE_16X8[:32]), dxt3=True))
    loose = _dat(tmp_path / "35.DAT", _a1_block("model   quf_f3", 8, 8, _dxt3(0x77), dxt3=True))
    loose["relativePath"] = "ROM/1/35.DAT"
    gone = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x66), dxt3=True))
    for source in (recoloured, loose, gone):
        if source is gone:
            for path in objects.rglob("*"):
                if path.is_file() and path.name != gone["sha256"] and path.name != recoloured["sha256"]:
                    path.unlink()
        calls.clear()
        result = make_normal_maps([source], root, depth=_luma_depth(calls))
        assert result["made"] == 1 and result["reused"] == 0 and calls, source["path"]


def test_maps_are_kept_when_the_older_build_is_about_to_be_deleted(tmp_path: Path, monkeypatch) -> None:
    """GitHub #13: Update textures deletes the older builds, which OlderBuilds would have needed later."""
    from ffxi_texture_lab import normal_maps

    objects, root = tmp_path / "objects", tmp_path / "maps"
    old = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x87), dxt3=True))
    new = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x88), dxt3=True))
    pair = {"path": new["path"], "sha256": new["sha256"], "olderSha256": old["sha256"]}
    assert carry_over_maps([pair], root) == {"carried": 0, "dats": 0, "failed": 0} and not root.exists()

    calls: list[int] = []
    make_normal_maps([old], root, depth=_luma_depth(calls))
    unknown = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x55, WIDE_16X8[:32]), dxt3=True))
    recoloured = {"path": unknown["path"], "sha256": unknown["sha256"], "olderSha256": old["sha256"]}
    missing = {"path": str(objects / "gone"), "sha256": "0" * 64, "olderSha256": old["sha256"]}
    packed: list[Path] = []
    monkeypatch.setattr(normal_maps, "write_xiris_pack", lambda folder, *rest: packed.append(folder))
    assert carry_over_maps([missing, pair, recoloured], root, texconv=tmp_path / "texconv.exe") == {
        "carried": 1, "dats": 2, "failed": 1}
    assert packed == []   # (no XIris pack is kept here)
    Path(old["path"]).unlink()

    # The older build is gone: its maps stay without the model, and a texture with another colour is still made.
    calls.clear()
    assert Store(root).dat_done(new["sha256"]) and not Store(root).dat_done(unknown["sha256"])
    assert make_normal_maps([new], root, depth=_luma_depth(calls))["made"] == 0 and calls == []
    assert make_normal_maps([unknown], root, depth=_luma_depth(calls))["made"] == 1 and calls


def test_maps_from_before_sizes_were_listed_are_kept_too(tmp_path: Path) -> None:
    objects, root = tmp_path / "objects", tmp_path / "maps"
    old = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x87), dxt3=True))
    new = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x88), dxt3=True))
    make_normal_maps([old], root, depth=_luma_depth([]))
    lines = [json.loads(line) for line in (root / "dats.jsonl").read_text(encoding="utf-8").splitlines()]
    for line in lines:
        line["textures"] = [texture[:3] for texture in line["textures"]]
    (root / "dats.jsonl").write_text("".join(json.dumps(line) + "\n" for line in lines), encoding="utf-8")
    pair = {"path": new["path"], "sha256": new["sha256"], "olderSha256": old["sha256"]}
    assert carry_over_maps([pair], root)["carried"] == 1 and Store(root).dat_done(new["sha256"])


def test_carried_maps_reach_the_xiris_pack(tmp_path: Path, monkeypatch) -> None:
    from ffxi_texture_lab import normal_maps

    objects, root = tmp_path / "objects", tmp_path / "maps"
    old = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x87), dxt3=True))
    new = _stored(objects, _a1_block("model   quf_f3", 8, 8, _dxt3(0x88), dxt3=True))
    make_normal_maps([old], root, depth=_luma_depth([]))
    old_key, new_key = dxt_key(8, 8, True, _dxt3(0x87)), dxt_key(8, 8, True, _dxt3(0x88))
    made = {key: [root / "xiris" / "maps" / key[:2] / f"{key}.{kind}" for kind in ("vmat", "vhgt")]
            for key in (old_key, new_key)}
    made[old_key][0].parent.mkdir(parents=True)
    for path in made[old_key]:
        path.write_bytes(b"encoded " + path.suffix.encode())
    (root / "xiris" / "index.bin").write_bytes(b"VMIX")
    packed: list[Path] = []
    monkeypatch.setattr(normal_maps, "write_xiris_pack", lambda folder, *rest: packed.append(folder))
    pair = {"path": new["path"], "sha256": new["sha256"], "olderSha256": old["sha256"]}
    assert carry_over_maps([pair], root, texconv=tmp_path / "texconv.exe")["carried"] == 1
    assert packed == [root]
    # The encoded files come along as they are: same maps, same bytes, and not older than the maps they were made from.
    assert [path.read_bytes() for path in made[new_key]] == [path.read_bytes() for path in made[old_key]]
    assert made[new_key][0].stat().st_mtime_ns >= Store(root).path(new_key, "normal").stat().st_mtime_ns
    # Again: nothing is left to keep, so nothing is packed.
    assert carry_over_maps([pair], root, texconv=tmp_path / "texconv.exe")["carried"] == 0 and packed == [root]


def test_a_failed_texture_is_tried_again_next_run(tmp_path: Path) -> None:
    source = _dat(tmp_path / "1.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))

    def broken(rgb: np.ndarray) -> np.ndarray:
        raise RuntimeError("out of luck")

    failed = make_normal_maps([source], tmp_path / "maps", depth=broken)
    assert failed["failed"] == 1 and failed["made"] == 0
    calls: list[int] = []
    retried = make_normal_maps([source], tmp_path / "maps", depth=_luma_depth(calls))
    assert retried["made"] == 1 and calls


def test_a_map_too_large_for_the_card_is_skipped_until_it_fits(tmp_path: Path) -> None:
    source = _dat(tmp_path / "1.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    calls: list[int] = []
    small = _luma_depth(calls)
    small.fits = lambda width, height: False  # type: ignore[attr-defined]

    skipped = make_normal_maps([source], tmp_path / "maps", depth=small)
    assert skipped["too_large"] == 1 and skipped["made"] == 0 and calls == []
    assert not (tmp_path / "maps" / "maps.jsonl").exists()
    assert _rows(tmp_path / "maps", "dats.jsonl")[0]["done"] == {}

    assert make_normal_maps([source], tmp_path / "maps", depth=_luma_depth(calls))["made"] == 1


def test_a_first_version_store_is_carried_forward(tmp_path: Path) -> None:
    source = _dat(tmp_path / "1.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    root = tmp_path / "maps"
    (root / "normals").mkdir(parents=True)
    key = dxt_key(8, 8, False, TWO_COLOUR_8X8)
    Image.new("RGB", (8, 8), (128, 128, 255)).save(root / "normals" / f"{key}.png")
    (root / "normals.jsonl").write_text(json.dumps(
        {"key": key, "name": "model   wall", "w": 8, "h": 8, "file": "ROM/1/1.DAT", "recipe": NORMAL_RECIPE,
         "s": 1.0}) + "\n")
    (root / "dats.jsonl").write_text(json.dumps({"sha256": "ab" * 32, "file": "ROM/1/1.DAT",
                                                 "recipe": NORMAL_RECIPE}) + "\n")

    assert Store(root).has(key, "normal") and not Store(root).has(key, "height")
    assert (root / "normals.jsonl.v1").is_file()
    calls: list[int] = []
    assert make_normal_maps([source], root, depth=_luma_depth(calls))["made"] == 1 and calls   # the height
    assert (root / "heights" / f"{key}.png").is_file()


def test_older_maps_stay_until_an_update_is_asked_for(tmp_path: Path) -> None:
    source = _dat(tmp_path / "1.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    root = tmp_path / "maps"
    calls: list[int] = []
    make_normal_maps([source], root, depth=_luma_depth(calls))
    store = Store(root)
    key = dxt_key(8, 8, False, TWO_COLOUR_8X8)
    store.record_map({**store.maps[(key, "normal")], "recipe": "an older recipe"})
    store.record_dat({**next(iter(store.dats.values())), "done": {"normal": "older", "height": "x"}})
    assert status(root, [source])["older"] == 1

    calls.clear()
    assert make_normal_maps([source], root, depth=_luma_depth(calls))["made"] == 0 and calls == []
    assert make_normal_maps([source], root, depth=_luma_depth(calls), remake_older=True)["made"] == 1
    assert status(root, [source])["older"] == 0 and status(root, [source])["maps"] == {"normal": 1, "height": 1}


def test_only_maps_an_update_can_remake_count_as_older(tmp_path: Path) -> None:
    """GitHub #8: maps of textures no longer used, or too large for the card, came back as older after every update."""
    used = _dat(tmp_path / "1.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    replaced = _dat(tmp_path / "2.DAT", _a1_block("model   kabe0", 16, 8, WIDE_16X8))
    root = tmp_path / "maps"
    depth = _luma_depth([])
    make_normal_maps([used, replaced], root, depth=depth)
    store = Store(root)
    for row in list(store.maps.values()):
        store.record_map({**row, "recipe": "an older recipe"})
    for row in list(store.dats.values()):
        store.record_dat({**row, "done": {"normal": "older", "height": "older"}})
    assert status(root, [used, replaced])["older"] == 4
    assert status(root, [used])["older"] == 2   # the other pack's maps stay, but no update reaches them

    depth.fits = lambda width, height: False
    make_normal_maps([used], root, depth=depth, remake_older=True)
    assert status(root, [used])["older"] == 0 and status(root, [used])["maps"] == {"normal": 2, "height": 2}
    assert Store(root).resolved(dxt_key(8, 8, False, TWO_COLOUR_8X8), "normal") is not None   # the older map stays in use

    depth.fits = lambda width, height: True
    assert make_normal_maps([used], root, depth=depth, remake_older=True)["made"] == 1   # more memory: made after all
    assert status(root, [used])["older"] == 0


def test_folders_are_hard_links_and_stale_ones_go(tmp_path: Path) -> None:
    pack = _dat(tmp_path / "35.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    nexthd = _dat(tmp_path / "40.DAT", _a1_block("model   kabe0", 16, 8, WIDE_16X8))
    pack["view"], nexthd["view"] = "FFXI/Texture Foundry", "FFXI/NextHD"
    root, views = tmp_path / "store", tmp_path / "Texture Foundry Normal Maps"
    calls: list[int] = []

    result = make_normal_maps([pack, nexthd], root, views_root=views, depth=_luma_depth(calls))

    assert result["links"] == 4
    link = views / "FFXI" / "Texture Foundry" / "ROM" / "1" / "35" / "000 wall normal.png"
    key = dxt_key(8, 8, False, TWO_COLOUR_8X8)
    assert os.path.samefile(link, root / "normals" / f"{key}.png")
    assert (views / "FFXI" / "NextHD" / "ROM" / "1" / "40" / "000 kabe0 height.png").is_file()
    assert "OpenGL" in (views / "README.txt").read_text()
    mine = views / "FFXI" / "NextHD" / "my notes.txt"
    mine.write_text("kept")

    make_normal_maps([pack], root, views_root=views, depth=_luma_depth(calls))
    assert not (views / "FFXI" / "NextHD" / "ROM").exists()
    assert mine.read_text() == "kept" and link.is_file()


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_xiris_pack_matches_its_format(tmp_path: Path) -> None:
    source = _dat(tmp_path / "1.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    root = tmp_path / "store"
    calls: list[int] = []
    result = make_normal_maps([source], root, texconv=TEXCONV, depth=_luma_depth(calls))
    key = dxt_key(8, 8, False, TWO_COLOUR_8X8)

    assert result["xiris_maps"] == 1
    index = (root / "xiris" / "index.bin").read_bytes()
    assert index[:4] == b"VMIX" and struct.unpack_from("<IQQ", index, 4) == (1, int(key, 16), int(key, 16))
    vmat = (root / "xiris" / "maps" / key[:2] / f"{key}.vmat").read_bytes()
    magic, version, width, height, levels = struct.unpack_from("<4sIIII", vmat)
    assert (magic, version, width, height, levels) == (b"VMAT", 1, 8, 8, 2)   # 8x8 and 4x4
    chain = 4 * 16 + 1 * 16
    assert len(vmat) == 20 + 2 * chain and vmat[20 + chain:20 + chain + 2] == bytes([107, 107])
    height = root / "xiris" / "maps" / key[:2] / f"{key}.vhgt"
    vhgt = height.read_bytes()   # the height, BC4: 8 bytes a block
    assert struct.unpack_from("<4sIIII", vhgt) == (b"VHGT", 1, 8, 8, 2) and len(vhgt) == 20 + 4 * 8 + 1 * 8

    # Heights from another recipe are made again, however new the file.
    assert {"roughness = none", "metal = none"} <= set((root / "xiris" / "pack.ini").read_text(encoding="utf-8").splitlines())
    (root / "xiris" / "heights-recipe.txt").write_text("older\n", encoding="utf-8")
    height.write_bytes(b"older")
    write_xiris_pack(root, TEXCONV)
    assert height.read_bytes() == vhgt

    # XIris connected after the maps were made: they're packed before the run starts on new textures.
    (root / "xiris" / "index.bin").unlink()
    new = _dat(tmp_path / "2.DAT", _a1_block("model   floor", 8, 8, TWO_COLOUR_8X8[::-1]))
    packed_at_first: list[bool] = []

    def depth(image):
        packed_at_first.append((root / "xiris" / "index.bin").is_file())
        return _luma_depth(calls)(image)

    make_normal_maps([source, new], root, texconv=TEXCONV, depth=depth)
    assert packed_at_first == [True]


def test_xiris_height_drops_broad_slopes_and_keeps_detail() -> None:
    y, x = np.mgrid[0:256, 0:256] / 256
    broad = 0.4 * np.sin(2 * np.pi * x)                  # one slope across the whole texture
    fine = 0.05 * np.sign(np.sin(2 * np.pi * 64 * y))    # sixty-four rows of small stones
    out = xiris_height((0.5 + broad + fine).astype(np.float32))
    (kept_broad, kept_fine, middle), *_ = np.linalg.lstsq(
        np.c_[broad.ravel(), fine.ravel(), np.ones(broad.size)], out.ravel(), rcond=None)
    assert kept_broad < 0.1 and abs(kept_fine - XIRIS_HEIGHT_GAIN) < 0.2 and abs(middle - 0.5) < 0.01
    assert 0 < out.min() and out.max() < 1


def test_light_lines_between_stones_are_carved_as_grooves() -> None:
    rgb = np.full((64, 64, 3), 60, np.uint8)
    rgb[:, 31:33] = 110                                   # a light grout line down the middle
    y, x = np.mgrid[0:64, 0:64] / 64
    _, height = maps_from((0.5 + 0.1 * np.sin(2 * np.pi * (x + y))).astype(np.float32), rgb)
    line, stones = height[:, 31:33].mean(), np.r_[height[:, 20:26], height[:, 38:44]].mean()
    assert line < stones - 0.05 * 65535


def _picture(path: Path, value, size: tuple[int, int] = (8, 8), mode: str = "L") -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if isinstance(value, np.ndarray):
        Image.fromarray(value).save(path)
    else:
        Image.new(mode, size, value).save(path)


def _wall_iwa_wide(tmp_path: Path) -> dict:
    source = _dat(tmp_path / "35.DAT",
                  _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8),
                  _a1_block("model   iwa", 8, 8, TWO_COLOUR_8X8[8:] + TWO_COLOUR_8X8[:8]),
                  _a1_block("tim     wide", 16, 8, WIDE_16X8))
    source["view"] = "FFXI/Pack"
    return source


def test_a_file_names_last_word_says_what_it_holds() -> None:
    assert channel_word("orm") == channel_word("arm") == {"occlusion": 0, "roughness": 1, "metallic": 2}
    assert channel_word("MRAO") == {"metallic": 0, "roughness": 1, "occlusion": 2}
    assert channel_word("meso") == {"metallic": 0, "emissive": 1, "smoothness": 2, "occlusion": 3}
    assert channel_word("gloss") == {"smoothness": "grey"} and channel_word("normal") == {"normal": "rgb"}
    assert channel_word("color") is None and channel_word("rr") is None and channel_word("ormxx") is None


def test_players_maps_win_over_generated_ones_and_are_linked(tmp_path: Path) -> None:
    source = _wall_iwa_wide(tmp_path)
    top, lower = tmp_path / "top" / "ROM" / "1" / "35", tmp_path / "lower" / "rom" / "1" / "35"
    _picture(top / "000 wall roughness.png", 200)
    _picture(top / "000 wall orm.png", (10, 50, 90), mode="RGB")            # roughness loses to the single file
    _picture(top / "001 iwa gloss.png", 255)                                # smoothness: roughness 0
    ramp = np.tile(np.linspace(0, 65535, 32).astype(np.uint16), (16, 1))   # (a 16-bit height, larger than the texture)
    _picture(top / "002 wide height.png", ramp)
    _picture(top / "003 nothing normal.png", 128)
    _picture(top / "notes.png", 0)
    _picture(lower / "000 wall roughness.png", 50)
    _picture(lower / "000 wall metallic.png", 30)                           # loses to the top set's packed file
    _picture(lower / "001 iwa metallic.png", 30, (8, 4))                    # wrong proportions
    root, views = tmp_path / "store", tmp_path / "views"
    calls: list[int] = []
    sets = [str(tmp_path / "top"), str(tmp_path / "lower")]
    wall, iwa = dxt_key(8, 8, False, TWO_COLOUR_8X8), dxt_key(8, 8, False, TWO_COLOUR_8X8[8:] + TWO_COLOUR_8X8[:8])
    wide = dxt_key(16, 8, False, WIDE_16X8)
    grey = lambda channel, key: np.asarray(Image.open(root / "imports" / channel / f"{key}.png"))  # noqa: E731

    result = make_normal_maps([source], root, views_root=views, depth=_luma_depth(calls), sets=sets)

    assert len(calls) == 2   # wall and iwa; wide's normal map comes from its height, without the AI
    assert result["your_maps"] == 3 and result["unmatched"] == 1
    assert (grey("roughness", wall) == 200).all() and (grey("metallic", wall) == 90).all()
    assert (grey("occlusion", wall) == 10).all() and (grey("roughness", iwa) == 0).all()
    normal = grey("normal", wide)
    assert normal.shape == (16, 32, 3) and normal[:, 2:-2, 0].max() < 128   # leaning away from the rising height
    report = (root / "imports-report.txt").read_text(encoding="utf-8")
    assert "003 nothing normal.png" in report and "notes.png" in report and "8x4" in report
    assert f"Not used for roughness: {lower / '000 wall roughness.png'}" in report
    assert f"Not used for metallic: {lower / '000 wall metallic.png'}" in report
    assert not (root / "imports" / "metallic" / f"{iwa}.png").exists()
    folder = views / "FFXI" / "Pack" / "ROM" / "1" / "35"
    assert os.path.samefile(folder / "000 wall roughness.png", root / "imports" / "roughness" / f"{wall}.png")
    assert os.path.samefile(folder / "002 wide normal.png", root / "imports" / "normal" / f"{wide}.png")
    assert os.path.samefile(folder / "000 wall normal.png", root / "normals" / f"{wall}.png")
    assert not (folder / "000 wall color.png").exists()

    before = (root / "imports.jsonl").read_text()
    calls.clear()
    make_normal_maps([source], root, views_root=views, depth=_luma_depth(calls), sets=sets)
    assert calls == [] and (root / "imports.jsonl").read_text() == before

    (top / "000 wall roughness.png").unlink()   # the lower set's file takes over
    make_normal_maps([source], root, views_root=views, depth=_luma_depth(calls), sets=sets)
    assert (grey("roughness", wall) == 50).all()

    result = make_normal_maps([source], root, views_root=views, depth=_luma_depth(calls), sets=[])
    assert len(calls) == 1 and not result.get("your_maps")   # without the set, the AI makes wide's maps
    assert not list((root / "imports").rglob("*.png")) and not (folder / "000 wall roughness.png").exists()
    assert not (root / "imports-report.txt").exists()
    assert os.path.samefile(folder / "002 wide normal.png", root / "normals" / f"{wide}.png")


def test_without_the_ai_a_run_takes_in_players_maps_and_colour_pictures(tmp_path: Path) -> None:
    source = _wall_iwa_wide(tmp_path)
    _picture(tmp_path / "set" / "ROM" / "1" / "35" / "000 wall height.png", 30000)
    root, views = tmp_path / "store", tmp_path / "views"

    def no_ai(rgb: np.ndarray) -> np.ndarray:
        raise AssertionError("the model ran")

    said: list[str] = []
    result = make_normal_maps([source], root, views_root=views, depth=no_ai, sets=[str(tmp_path / "set")],
                              generate=False, colors=True, event=lambda message, **details: said.append(message))
    wall, wide = dxt_key(8, 8, False, TWO_COLOUR_8X8), dxt_key(16, 8, False, WIDE_16X8)
    assert result["your_maps"] == 1 and result["made"] == 0 and not list((root / "normals").iterdir())
    assert said[-1] == "Custom maps used on 1 texture. Matched: wall (ROM/1/35.DAT) in Pack."
    assert np.asarray(Image.open(root / "imports" / "normal" / f"{wall}.png"))[..., 2].min() == 255   # flat height
    assert Image.open(root / "colors" / f"{wide}.png").size == (16, 8)
    folder = views / "FFXI" / "Pack" / "ROM" / "1" / "35"
    assert os.path.samefile(folder / "002 wide color.png", root / "colors" / f"{wide}.png")
    assert {path.name for path in folder.iterdir()} == {
        "000 wall color.png", "000 wall height.png", "000 wall normal.png", "001 iwa color.png", "002 wide color.png"}

    make_normal_maps([source], root, views_root=views, depth=no_ai, sets=[str(tmp_path / "set")], generate=False)
    assert not (root / "colors").exists() and not (folder / "002 wide color.png").exists()

    # Texture Foundry's own folders are never read as a set.
    make_normal_maps([source], root, views_root=views, depth=no_ai, sets=[str(views)], generate=False)
    assert not list((root / "imports").rglob("*.png"))


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_xiris_pack_carries_players_roughness_and_metal_at_their_size(tmp_path: Path) -> None:
    source = _wall_iwa_wide(tmp_path)
    folder = tmp_path / "set" / "ROM" / "1" / "35"
    _picture(folder / "000 wall rma.png", (200, 40, 0), (16, 16), "RGB")   # larger than the 8x8 texture
    _picture(folder / "002 wide occlusion.png", 99, (16, 8))                # nothing XIris reads: no file of its own
    root = tmp_path / "store"
    calls: list[int] = []
    make_normal_maps([source], root, texconv=TEXCONV, depth=_luma_depth(calls), sets=[str(tmp_path / "set")])
    wall, iwa = dxt_key(8, 8, False, TWO_COLOUR_8X8), dxt_key(8, 8, False, TWO_COLOUR_8X8[8:] + TWO_COLOUR_8X8[:8])

    vmat = (root / "xiris" / "maps" / wall[:2] / f"{wall}.vmat").read_bytes()
    _, _, width, height, levels = struct.unpack_from("<4sIIII", vmat)
    assert (width, height, levels) == (16, 16, 3)
    chain = 16 * 16 + 4 * 16 + 1 * 16
    second = vmat[20 + chain:]
    assert len(second) == chain and abs(second[0] - 200) <= 1 and abs(second[8] - 40) <= 1   # red and green endpoints
    other = (root / "xiris" / "maps" / iwa[:2] / f"{iwa}.vmat").read_bytes()
    assert other[20 + 4 * 16 + 16:][:2] == bytes([107, 107])   # Texture Foundry's own: the flat 0.42

    (folder / "000 wall rma.png").unlink()
    make_normal_maps([source], root, texconv=TEXCONV, depth=_luma_depth(calls), sets=[str(tmp_path / "set")])
    vmat = (root / "xiris" / "maps" / wall[:2] / f"{wall}.vmat").read_bytes()
    assert struct.unpack_from("<4sIIII", vmat)[2:4] == (8, 8)   # back to the generated maps

    fresh = make_normal_maps([source], tmp_path / "fresh", texconv=TEXCONV, depth=_luma_depth(calls),
                             sets=[str(tmp_path / "set")], generate=False)
    assert fresh["your_maps"] == 1 and fresh["xiris_maps"] == 0   # only occlusion: nothing for XIris yet


def test_prune_removes_only_unused_maps_and_waits_for_unread_sources(tmp_path: Path) -> None:
    kept = _dat(tmp_path / "1.DAT", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    gone = _dat(tmp_path / "2.DAT", _a1_block("model   kabe0", 16, 8, WIDE_16X8))
    root = tmp_path / "store"
    calls: list[int] = []
    make_normal_maps([kept, gone], root, depth=_luma_depth(calls))

    unread = _dat(tmp_path / "3.DAT", _a1_block("model   iwa", 8, 8, TWO_COLOUR_8X8[::-1]))
    with pytest.raises(RuntimeError, match="haven't been read"):
        prune([kept, unread], root)

    result = prune([kept], root)
    assert result["removed"] == 1 and result["freed_bytes"] > 0
    assert status(root, [kept])["maps"] == {"normal": 1, "height": 1}
    assert len(_rows(root, "dats.jsonl")) == 1


def test_capacity_counts_textures_a_card_cannot_take() -> None:
    from ffxi_texture_lab.gpu_capacity import capacity

    textures = [
        {"width": 1024, "height": 1024, "texture_format": "DXT3", "texture_name": "model   cut"},
        {"width": 256, "height": 256, "texture_format": "DXT1", "texture_name": "model   wall"},
        {"width": 256, "height": 256, "texture_format": "DXT1", "texture_name": "effect  glow"},
    ]
    six, eight = capacity(6 * 1024**3, textures), capacity(8 * 1024**3, textures)
    assert (six["enhanceTooLarge"], eight["enhanceTooLarge"]) == (1, 0)
    assert six["textureCount"] == 3
    # A 4x map of either surface texture works at PBRFusion's full 1024 working size; effects get no map.
    assert six["normalMapsTooLarge"]["4"] == 2 and eight["normalMapsTooLarge"]["4"] == 0
    assert capacity(4 * 1024**3, textures)["normalMapsTooLarge"]["2"] == 2
    # DirectML needs several times more per pixel: on an 8 GB budget a 1024x1024 texture is out, 256 fits.
    assert capacity(8 * 1024**3, textures, "directml")["enhanceTooLarge"] == 1
    assert capacity(8 * 1024**3, textures[1:], "directml")["enhanceTooLarge"] == 0


def _stand_in_graph(path: Path, *, broken: bool = False) -> Path:
    """A tiny graph with the real one's contract: (1, 3, H, W) fp16 picture in -1..1 -> (1, H, W) float32 height."""
    onnx = pytest.importorskip("onnx")
    from onnx import TensorProto, helper, numpy_helper

    nodes = [helper.make_node("Cast", ["image"], ["wide"], to=TensorProto.FLOAT),
             helper.make_node("ReduceMean", ["wide"], ["mean"], axes=[1], keepdims=0),
             helper.make_node("Div" if broken else "Mul", ["mean", "factor"], ["height"])]
    factor = numpy_helper.from_array(np.array(0.0 if broken else 0.5, dtype=np.float32), "factor")
    graph = helper.make_graph(nodes, "stand-in", [helper.make_tensor_value_info("image", TensorProto.FLOAT16, [1, 3, None, None])],
                              [helper.make_tensor_value_info("height", TensorProto.FLOAT, [1, None, None])], [factor])
    onnx.save(helper.make_model(graph, opset_imports=[helper.make_opsetid("", 17)]), path)
    return path


def _require_directml() -> int:
    ort = pytest.importorskip("onnxruntime")
    from ffxi_texture_lab.gpu_adapters import directml_adapter

    adapter = directml_adapter()
    if "DmlExecutionProvider" not in ort.get_available_providers() or adapter is None:
        pytest.skip("DirectML is not available on this PC")
    return adapter.index


def test_directml_depth_keeps_the_cuda_contract(tmp_path: Path) -> None:
    from ffxi_texture_lab.normal_maps import DirectMlDepth

    depth = DirectMlDepth(_stand_in_graph(tmp_path / "graph.onnx"), _require_directml())
    rgb = np.zeros((24, 40, 3), dtype=np.uint8)
    rgb[:, 20:] = 255
    height = depth(rgb)
    assert height.shape == (24, 40) and height.dtype == np.float32
    # The picture reaches the graph as -1..1 and comes back at the texture's own size.
    assert height[:, :16].max() < -0.45 and height[:, 24:].min() > 0.45
    assert depth.fits(64, 64)


def test_directml_depth_refuses_an_invalid_result(tmp_path: Path) -> None:
    from ffxi_texture_lab.normal_maps import DirectMlDepth

    depth = DirectMlDepth(_stand_in_graph(tmp_path / "graph.onnx", broken=True), _require_directml())
    with pytest.raises(RuntimeError, match="invalid result"):
        depth(np.full((16, 16, 3), 128, dtype=np.uint8))


def _blocks(count: int) -> list[bytes]:
    """Two-colour 8x8 textures, each its own content."""
    return [_a1_block(f"model   t{i}", 8, 8, struct.pack("<HHI", RED, i, 0) + struct.pack("<HHI", RED, i, 0x55555555) * 3)
            for i in range(1, count + 1)]


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
@pytest.mark.parametrize("damage", ["empty", "zeros", "short"])
@pytest.mark.parametrize("folder", ["normals", "heights"])
def test_a_damaged_map_costs_only_its_texture_and_is_made_again(tmp_path: Path, damage: str, folder: str) -> None:
    source = _dat(tmp_path / "1.DAT", *_blocks(3))
    root = tmp_path / "store"
    calls: list[int] = []
    make_normal_maps([source], root, depth=_luma_depth(calls))
    bad = sorted((root / folder).glob("*.png"))[1]
    data = bad.read_bytes()
    bad.write_bytes({"empty": b"", "zeros": bytes(len(data)), "short": data[:len(data) * 2 // 3]}[damage])

    events: list[str] = []
    write_xiris_pack(root, TEXCONV, lambda message, **_: events.append(message))
    made = sorted(path.stem for path in (root / "xiris" / "maps").rglob("*.vmat" if folder == "normals" else "*.vhgt"))
    assert made == sorted(path.stem for path in (root / folder).glob("*.png")) and len(made) == 2
    assert not bad.exists() and "1 damaged" in events[-1]

    calls.clear()
    result = make_normal_maps([source], root, texconv=TEXCONV, depth=_luma_depth(calls))
    assert result["made"] == 1 and len(calls) == 1 and bad.read_bytes() == data
    assert result["xiris_maps"] == 3 and len(list((root / "xiris" / "maps").rglob("*.vhgt"))) == 3


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_a_damaged_map_found_when_xiris_connects_is_made_again_in_the_same_run(tmp_path: Path) -> None:
    source = _dat(tmp_path / "1.DAT", *_blocks(2))
    root = tmp_path / "store"
    calls: list[int] = []
    make_normal_maps([source], root, depth=_luma_depth(calls))
    next((root / "normals").glob("*.png")).write_bytes(b"")
    result = make_normal_maps([source], root, texconv=TEXCONV, depth=_luma_depth(calls))
    assert result["made"] == 1 and result["xiris_maps"] == 2


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_a_stopped_pack_goes_on_and_never_passes_older_heights_as_current(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    from ffxi_texture_lab import normal_maps

    source = _dat(tmp_path / "1.DAT", *_blocks(130))
    root = tmp_path / "store"
    make_normal_maps([source], root, texconv=TEXCONV, depth=_luma_depth([]))
    pack = root / "xiris"
    whole = {path.relative_to(pack): path.read_bytes() for path in pack.rglob("*") if path.is_file()}
    for path in pack.rglob("*.vhgt"):
        path.write_bytes(b"older")
    (pack / "heights-recipe.txt").write_text("older\n", encoding="utf-8")
    (pack / "index.bin").unlink()
    original, kinds = normal_maps._texconv, []

    def stopped(texconv, texture_format, pictures, out):
        if len(pictures) == 30:   # the second group (they run side by side)
            raise KeyboardInterrupt
        return original(texconv, texture_format, pictures, out)

    monkeypatch.setattr(normal_maps, "_texconv", stopped)
    with pytest.raises(KeyboardInterrupt):
        write_xiris_pack(root, TEXCONV)
    assert not (pack / "index.bin").exists() and len(list(pack.rglob("*.vhgt"))) == 100
    assert b"older" not in {path.read_bytes() for path in pack.rglob("*.vhgt")}

    kinds.clear()
    monkeypatch.setattr(normal_maps, "_texconv",
                        lambda *args: kinds.append(len(args[2])) or original(*args))
    assert write_xiris_pack(root, TEXCONV) == 130
    assert sum(kinds) == 30   # only what was missing
    assert {path.relative_to(pack): path.read_bytes() for path in pack.rglob("*") if path.is_file()} == whole


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_only_abandoned_temp_folders_are_removed(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    import tempfile
    import time

    temp = tmp_path / "temp"
    for name in ("tf-xiris-old", "tf-xiris-new", "someone-else"):
        (temp / name / "dds").mkdir(parents=True)
    for name in ("tf-xiris-old", "someone-else"):
        os.utime(temp / name, (time.time() - 2 * 86400,) * 2)
    monkeypatch.setattr(tempfile, "tempdir", str(temp))
    write_xiris_pack(tmp_path / "store", TEXCONV)
    assert {path.name for path in temp.iterdir()} == {"tf-xiris-new", "someone-else"}


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_texconv_failing_by_itself_never_removes_maps(tmp_path: Path) -> None:
    source = _dat(tmp_path / "1.DAT", *_blocks(1))
    root = tmp_path / "store"
    make_normal_maps([source], root, depth=_luma_depth([]))
    from ffxi_texture_lab import normal_maps

    good = {path.stem: path for path in (root / "normals").glob("*.png")}
    with pytest.raises(RuntimeError, match="texconv could not encode"):
        normal_maps._texconv(TEXCONV, "NOT_A_FORMAT", good, tmp_path / "out")
    assert all(path.is_file() for path in good.values())


def test_a_log_cut_short_does_not_swallow_the_next_line(tmp_path: Path) -> None:
    store = Store(tmp_path)
    store.record_dat({"id": "a", "textures": [], "done": {}})
    with store.dats_log.open("ab") as lines:
        lines.write(b'{"id": "b", "text')
    Store(tmp_path).record_dat({"id": "c", "textures": [], "done": {}})
    assert set(Store(tmp_path).dats) == {"a", "c"}


@pytest.mark.parametrize("log", ["maps.jsonl", "dats.jsonl", "imports.jsonl"])
def test_a_damaged_log_line_costs_only_what_it_says(tmp_path: Path, log: str) -> None:
    source, root = _wall_iwa_wide(tmp_path), tmp_path / "store"
    _picture(tmp_path / "set" / "ROM" / "1" / "35" / "000 wall roughness.png", 200)
    run = lambda: make_normal_maps([source], root, depth=_luma_depth([]), sets=[str(tmp_path / "set")])  # noqa: E731
    run()
    first, *rest = (root / log).read_bytes().splitlines(keepends=True)
    (root / log).write_bytes(b"\xff\xfe\x80" + first[3:] + b"".join(rest) + b"0\n")
    result = run()
    assert result["failed"] == 0 and result["your_maps"] == 1
    assert len(Store(root).maps) == 6 and len(list((root / "normals").glob("*.png"))) == 3
    assert run()["existing_dats"] == 1   # (whole again: nothing left to do)


def test_players_pictures_are_read_once_one_at_a_time_and_progress_is_kept(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    from ffxi_texture_lab import normal_maps

    source = _wall_iwa_wide(tmp_path)
    folder = tmp_path / "set" / "ROM" / "1" / "35"
    _picture(folder / "000 wall orm.png", (10, 50, 90), mode="RGB")
    _picture(folder / "001 iwa orm.png", (10, 50, 90), mode="RGB")
    _picture(folder / "002 wide roughness.png", 7, (16, 8))
    reads: list[str] = []
    read = normal_maps._read_picture

    def bomb_for_wide(path: Path) -> np.ndarray:
        reads.append(path.name)
        if path.name.startswith("002"):
            raise Image.DecompressionBombError("a huge picture")
        return read(path)

    monkeypatch.setattr(normal_maps, "_read_picture", bomb_for_wide)
    ticks = iter(range(0, 100000, 60))
    monkeypatch.setattr(normal_maps.time, "monotonic", lambda: next(ticks))
    saves: list[int] = []
    save = Store.save_imports
    monkeypatch.setattr(Store, "save_imports", lambda self, rows: (saves.append(len(rows)), save(self, rows))[1])
    result = make_normal_maps([source], tmp_path / "store", depth=_luma_depth([]), sets=[str(tmp_path / "set")])
    assert reads == ["000 wall orm.png", "001 iwa orm.png", "002 wide roughness.png"]
    assert result["your_maps"] == 2 and saves == [1, 2, 3, 4, 5, 6, 6]
    assert "a huge picture" in (tmp_path / "store" / "imports-report.txt").read_text(encoding="utf-8")


def test_a_rom_folder_itself_is_a_set_and_maps_outside_one_are_reported(tmp_path: Path) -> None:
    from ffxi_texture_lab.normal_maps import _dat_path, read_sets

    inside, shot = tmp_path / "set" / "rom" / "1" / "35" / "000 wall normal.png", tmp_path / "set" / "shot.png"
    stray = tmp_path / "set" / "Romaeve" / "1" / "35" / "000 wall normal.png"   # (no ROM folder, only named like one)
    for path in (inside, shot, stray):
        _picture(path, 128)
    assert [entry["dat"] for entry in read_sets([str(tmp_path / "set" / "rom")])[0]] == ["rom/1/35.dat"]
    entries, problems = read_sets([str(tmp_path / "set")])
    assert [entry["path"] for entry in entries] == [str(inside)]
    assert problems == [f"Skipped: File is outside the ROM folder structure: {stray}"]
    assert _dat_path({"path": "x", "relativePath": "NextHD/ROM/1/35.DAT"}) == "rom/1/35.dat"
    assert len(read_sets([str(stray.parent)])[1]) == 1   # (nothing usable in the chosen folder: said, not ignored)


@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_players_maps_are_in_xiris_before_the_ai_runs_and_a_refused_height_leaves_it_the_texture(tmp_path: Path) -> None:
    source = _wall_iwa_wide(tmp_path)
    folder, root = tmp_path / "set" / "ROM" / "1" / "35", tmp_path / "store"
    _picture(folder / "000 wall normal.png", (128, 128, 255), mode="RGB")
    _picture(folder / "001 iwa height.png", 30000, (8, 4))   # wrong proportions
    wall = dxt_key(8, 8, False, TWO_COLOUR_8X8)

    class Stopped(BaseException):
        pass

    def stop(rgb: np.ndarray) -> np.ndarray:
        assert (root / "xiris" / "maps" / wall[:2] / f"{wall}.vmat").is_file()
        raise Stopped

    with pytest.raises(Stopped):
        make_normal_maps([source], root, texconv=TEXCONV, depth=stop, sets=[str(tmp_path / "set")])
    calls: list[int] = []
    result = make_normal_maps([source], root, texconv=TEXCONV, depth=_luma_depth(calls), sets=[str(tmp_path / "set")])
    assert result["made"] == len(calls) == 3 and result["your_maps"] == 1 and result["xiris_maps"] == 3


def test_an_unplugged_folder_keeps_its_maps_and_stops_a_clean_up(tmp_path: Path) -> None:
    source = _wall_iwa_wide(tmp_path)
    folder, root = tmp_path / "set", tmp_path / "store"
    _picture(folder / "ROM" / "1" / "35" / "000 wall roughness.png", 200)
    make_normal_maps([source], root, depth=_luma_depth([]), sets=[str(folder)])
    copy = root / "imports" / "roughness" / f"{dxt_key(8, 8, False, TWO_COLOUR_8X8)}.png"

    result = make_normal_maps([source], root, depth=_luma_depth([]), missing=[str(folder)])
    assert result["your_maps"] == 1 and copy.is_file()
    with pytest.raises(RuntimeError, match="No maps were removed"):
        prune([], root, missing=[str(folder)])
    make_normal_maps([source], root, depth=_luma_depth([]))   # (taken off the list: its maps go)
    assert not copy.exists()


@pytest.mark.skipif(os.name != "nt", reason="Windows file locking")
@pytest.mark.skipif(not TEXCONV.is_file(), reason="needs tools/texconv.exe")
def test_a_map_open_in_another_program_stops_nothing_and_is_never_lost(tmp_path: Path) -> None:
    source = _wall_iwa_wide(tmp_path)
    mine = tmp_path / "set" / "ROM" / "1" / "35" / "000 wall roughness.png"
    root, views = tmp_path / "store", tmp_path / "views"
    wall = dxt_key(8, 8, False, TWO_COLOUR_8X8)
    copy, linked = root / "imports" / "roughness" / f"{wall}.png", views / "FFXI" / "Pack" / "ROM" / "1" / "35"
    value = lambda: int(np.asarray(Image.open(copy))[0, 0])  # noqa: E731

    def run(**options) -> dict:
        return make_normal_maps([source], root, views_root=views, texconv=TEXCONV, depth=_luma_depth([]), **options)

    _picture(mine, 200)
    run(sets=[str(tmp_path / "set")])
    _picture(mine, 50)
    with copy.open("rb"), (linked / "000 wall roughness.png").open("rb"):   # the copy in use
        assert run(sets=[str(tmp_path / "set")])["xiris_maps"] == 3 and value() == 200
        assert "previous version is still in use" in (root / "imports-report.txt").read_text(encoding="utf-8")
        run()   # the folder was taken off the list
        assert copy.is_file()
    run(sets=[str(tmp_path / "set")])
    assert value() == 50
    _picture(mine, 90)
    with (root / "xiris" / "maps" / wall[:2] / f"{wall}.vmat").open("rb"):   # open in the game
        run(sets=[str(tmp_path / "set")])
    run(sets=[str(tmp_path / "set")])
    vmat = (root / "xiris" / "maps" / wall[:2] / f"{wall}.vmat").read_bytes()
    assert abs(vmat[20 + 4 * 16 + 16] - 90) <= 1
    run()
    assert not copy.exists() and not (linked / "000 wall roughness.png").exists()


def test_a_full_disk_stops_the_run_and_keeps_the_earlier_copy(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    from ffxi_texture_lab import normal_maps

    source = _wall_iwa_wide(tmp_path)
    mine, root = tmp_path / "set" / "ROM" / "1" / "35" / "000 wall roughness.png", tmp_path / "store"
    _picture(mine, 200)
    make_normal_maps([source], root, depth=_luma_depth([]), sets=[str(tmp_path / "set")])
    _picture(mine, 50)

    def full(descriptor: int) -> None:
        raise OSError(28, "No space left on device")

    monkeypatch.setattr(normal_maps.os, "fsync", full)
    with pytest.raises(OSError, match="No space left"):
        make_normal_maps([source], root, depth=_luma_depth([]), sets=[str(tmp_path / "set")])
    copy = root / "imports" / "roughness" / f"{dxt_key(8, 8, False, TWO_COLOUR_8X8)}.png"
    assert (np.asarray(Image.open(copy)) == 200).all() and not list(root.rglob("*.tmp.png"))


def test_capacity_for_normal_maps_uses_directmls_own_budget() -> None:
    from ffxi_texture_lab.gpu_capacity import capacity
    from ffxi_texture_lab.normal_maps import DIRECTML_MODEL_BYTES, DIRECTML_PASS_BYTES_PER_PIXEL, map_size, pass_bytes

    texture = {"width": 512, "height": 512, "texture_format": "DXT1", "texture_name": "model   wall"}
    needed = DIRECTML_MODEL_BYTES + pass_bytes(*map_size(1024, 1024), DIRECTML_PASS_BYTES_PER_PIXEL)
    assert capacity(needed, [texture], "directml")["normalMapsTooLarge"]["2"] == 0
    assert capacity(needed - 1, [texture], "directml")["normalMapsTooLarge"]["2"] == 1


def test_an_invalid_cuda_depth_runs_again_at_full_precision_or_is_refused() -> None:
    torch = pytest.importorskip("torch", exc_type=ImportError)
    if not torch.cuda.is_available():
        pytest.skip("needs an NVIDIA card")
    from types import SimpleNamespace

    from ffxi_texture_lab.normal_maps import PBRFusion4Depth

    class Vae(torch.nn.Module):
        def __init__(self, broken: bool) -> None:
            super().__init__()
            self.weight, self.broken, self.seen = torch.nn.Parameter(torch.ones(1)), broken, []

        def encode(self, x):
            return SimpleNamespace(latent_dist=SimpleNamespace(mode=lambda: x))

        def decode(self, x, return_dict):
            self.seen.append(self.weight.dtype)
            bad = self.broken or self.weight.dtype == torch.float16
            return (x * self.weight * (float("nan") if bad else 0.5),)

    class Unet(torch.nn.Module):
        def forward(self, x, *_args, **_kwargs):
            return (x,)

    def depth(broken: bool) -> PBRFusion4Depth:
        made = object.__new__(PBRFusion4Depth)
        made.torch, made.device, made.scaling, made.timestep = torch, torch.device("cuda"), 1.0, None
        made.prompt = made.task = torch.zeros(1, device="cuda").half()
        made.vae, made.unet = Vae(broken).cuda().half(), Unet()
        return made

    rescued = depth(False)
    height = rescued(np.full((384, 384, 3), 255, np.uint8))
    assert np.isfinite(height).all() and rescued.vae.seen == [torch.float16, torch.float32]
    assert rescued.vae.weight.dtype == torch.float16
    with pytest.raises(RuntimeError, match="invalid result"):
        depth(True)(np.full((384, 384, 3), 255, np.uint8))


def test_maps_follow_a_texture_whose_colour_was_edited_in_another_pack(tmp_path: Path) -> None:
    def pack(name: str, view: str, *blocks: bytes) -> dict:
        path = tmp_path / name / "ROM" / "1" / "35.DAT"
        path.parent.mkdir(parents=True, exist_ok=True)
        return {**_dat(path, *blocks), "view": view}

    original = pack("game", "FFXI/Original", _a1_block("model   wall", 8, 8, TWO_COLOUR_8X8))
    recoloured = TWO_COLOUR_8X8[8:] + TWO_COLOUR_8X8[:8]
    edited = pack("mine", "FFXI/My Pack", _a1_block("model   wall", 8, 8, recoloured))
    _picture(tmp_path / "set" / "ROM" / "1" / "35" / "000 wall normal.png", (128, 128, 255), mode="RGB")
    root, sets, said = tmp_path / "store", [str(tmp_path / "set")], []

    def run(*sources: dict) -> dict:
        return make_normal_maps(list(sources), root, sets=sets, generate=False,
                                event=lambda message, **details: said.append(message))

    run(original)
    new = dxt_key(8, 8, False, recoloured)
    assert (new, "normal") not in Store(root).imports
    run(edited, original)
    assert (new, "normal") in Store(root).imports
    assert "wall (ROM/1/35.DAT) in My Pack; wall (ROM/1/35.DAT) in Original." in said[-1]

    # Saved with a palette, the edited texture can't have maps: said even though the game's own texture took them.
    data = bytearray(_a1_block("model   wall", 8, 8, bytes(1200)))
    data[16] = 0x91
    struct.pack_into("<I", data, 16 + 53, 32)   # (256 colours of 32 bits)
    Path(edited["path"]).write_bytes(data)
    result = run(edited, original)
    report = (root / "imports-report.txt").read_text(encoding="utf-8")
    assert result["your_maps"] == 1 and "Maps only work on textures saved as DXT1 or DXT3, and wall in" in report
    assert "in My Pack" not in said[-1]
    assert "1 custom map was not used because the edited texture isn't saved as DXT1 or DXT3." in said[-1]

    # The other way round nothing is wrong: a pack replaces the game's own palette texture.
    Path(original["path"]).write_bytes(data)
    Path(edited["path"]).write_bytes(_a1_block("model   wall", 8, 8, recoloured))
    run(edited, original)
    assert not (root / "imports-report.txt").exists()
