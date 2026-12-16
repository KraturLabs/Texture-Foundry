from __future__ import annotations

import hashlib
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import pytest

from ffxi_texture_lab import download_models

BODY = bytes(range(256)) * 400   # 100 KiB


class _RangeServer(BaseHTTPRequestHandler):
    ranges: list[str | None] = []
    honour_range = True
    stop_at: int | None = None

    def do_GET(self) -> None:  # noqa: N802
        wanted = self.headers.get("Range")
        _RangeServer.ranges.append(wanted)
        start = int(wanted.split("=")[1].split("-")[0]) if wanted and _RangeServer.honour_range else 0
        self.send_response(206 if start else 200)
        self.send_header("Content-Length", str(len(BODY) - start))
        self.end_headers()
        self.wfile.write(BODY[start:_RangeServer.stop_at])

    def log_message(self, *args: object) -> None:
        pass


@pytest.fixture()
def model(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    server = ThreadingHTTPServer(("127.0.0.1", 0), _RangeServer)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    _RangeServer.ranges, _RangeServer.honour_range, _RangeServer.stop_at = [], True, None
    spec = download_models.DownloadSpec("PBRFusion4.safetensors", f"http://127.0.0.1:{server.server_port}/model",
                                        len(BODY), hashlib.sha256(BODY).hexdigest())
    monkeypatch.setattr(download_models, "NORMAL_MAP_MODEL", spec)
    partial = tmp_path / "models" / "pbrfusion4" / "PBRFusion4.safetensors.download"
    partial.parent.mkdir(parents=True)
    yield tmp_path, partial
    server.shutdown()


def test_an_interrupted_download_carries_on_where_it_stopped(model) -> None:
    root, partial = model
    partial.write_bytes(BODY[:30000])   # what an earlier attempt left
    seen: list[int] = []

    target = download_models.download_normal_map_model(root, lambda done, total: seen.append(done), engine="cuda")

    assert target.read_bytes() == BODY and not partial.exists()
    assert _RangeServer.ranges == ["bytes=30000-"] and seen[-1] == len(BODY)


def test_a_server_that_ignores_the_range_starts_over(model) -> None:
    root, partial = model
    partial.write_bytes(b"x" * 30000)
    _RangeServer.honour_range = False

    assert download_models.download_normal_map_model(root, engine="cuda").read_bytes() == BODY


def test_a_connection_that_ends_early_keeps_what_arrived(model) -> None:
    root, partial = model
    _RangeServer.stop_at = 40000

    with pytest.raises(ConnectionError, match="stopped early"):
        download_models.download_normal_map_model(root, engine="cuda")
    assert partial.read_bytes() == BODY[:40000]

    _RangeServer.stop_at = None
    assert download_models.download_normal_map_model(root, engine="cuda").read_bytes() == BODY
    assert _RangeServer.ranges == [None, "bytes=40000-"]


def test_only_a_missing_or_damaged_file_is_fetched(model) -> None:
    root, _partial = model
    target = root / "tools" / "texconv.exe"
    for damaged in (None, b"damaged"):
        if damaged:
            target.write_bytes(damaged)
        download_models.fetch(download_models.NORMAL_MAP_MODEL, target)
        assert target.read_bytes() == BODY
    download_models.fetch(download_models.NORMAL_MAP_MODEL, target)
    assert len(_RangeServer.ranges) == 2


def test_texconv_pin_matches_the_environment_check() -> None:
    from ffxi_texture_lab.environment_check import EXPECTED_TEXCONV_SHA256
    assert download_models.TEXCONV.sha256 == EXPECTED_TEXCONV_SHA256


def test_a_damaged_download_is_thrown_away(model) -> None:
    root, partial = model
    partial.write_bytes(b"x" * 30000)   # wrong bytes that the server then extends

    with pytest.raises(RuntimeError, match="SHA-256"):
        download_models.download_normal_map_model(root, engine="cuda")
    assert not partial.exists()


def test_directml_installs_download_both_files_of_the_converted_graph(model, monkeypatch) -> None:
    root, _partial = model
    url = download_models.NORMAL_MAP_MODEL.url
    specs = tuple(download_models.DownloadSpec(name, url, len(BODY), hashlib.sha256(BODY).hexdigest())
                  for name in ("pbrfusion4-depth-fp16.onnx", "pbrfusion4-depth-fp16.onnx.data"))
    monkeypatch.setattr(download_models, "NORMAL_MAP_DIRECTML_FILES", specs)
    seen: list[tuple[int, int]] = []

    target = download_models.download_normal_map_model(root, lambda done, total: seen.append((done, total)),
                                                       engine="directml")

    folder = root / "models" / "pbrfusion4"
    assert target == folder / "pbrfusion4-depth-fp16.onnx"
    assert all((folder / spec.filename).read_bytes() == BODY for spec in specs)
    assert not (folder / "PBRFusion4.safetensors").exists()
    assert seen[-1] == (2 * len(BODY), 2 * len(BODY)) and [done for done, _ in seen] == sorted(done for done, _ in seen)
