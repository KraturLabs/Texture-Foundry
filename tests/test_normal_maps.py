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
    dxt_key,
    make_normal_maps,
    prune,
    status,
    write_xiris_pack,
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
    assert [b for b, _, _ in dat["textures"]] == [0, 2, 3] and dat["done"] == {
        "normal": NORMAL_RECIPE, "height": dat["done"]["height"]}

    calls.clear()
    second = make_normal_maps([source], root, depth=_luma_depth(calls), max_side=8)
    assert second["made"] == 0 and second["existing_dats"] == 1 and calls == []

    # The same textures in another file are recognised by their pixels, not their file.
    copy = _dat(tmp_path / "36.DAT", Path(source["path"]).read_bytes())
    assert make_normal_maps([copy], root, depth=_luma_depth(calls), max_side=8)["made"] == 0 and calls == []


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
    assert status(root)["older"] == 1

    calls.clear()
    assert make_normal_maps([source], root, depth=_luma_depth(calls))["made"] == 0 and calls == []
    assert make_normal_maps([source], root, depth=_luma_depth(calls), remake_older=True)["made"] == 1
    assert status(root)["older"] == 0 and status(root)["maps"] == {"normal": 1, "height": 1}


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
    assert status(root)["maps"] == {"normal": 1, "height": 1}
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
