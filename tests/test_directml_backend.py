from __future__ import annotations

from unittest.mock import patch

import numpy as np
import pytest
from PIL import Image
from spandrel.__helpers.size_req import SizeRequirements, pad_tensor

torch = pytest.importorskip("torch")

from ffxi_texture_lab.gpu_workload import GAMING_GPU_MODE, gpu_workload_policy
from ffxi_texture_lab import upscale
from ffxi_texture_lab.upscale import DirectMlPbrifyCleaner


class _FakeDirectMlSession:
    def run(self, _outputs: list[str], inputs: dict[str, np.ndarray]) -> list[np.ndarray]:
        source = inputs["input"]
        return [
            np.full(
                (source.shape[0], 3, source.shape[2] * 4, source.shape[3] * 4),
                0.5,
                dtype=np.float32,
            )
        ]


class _RepeatingDirectMlSession:
    def __init__(self) -> None:
        self.inputs: list[np.ndarray] = []

    def run(self, _outputs: list[str], inputs: dict[str, np.ndarray]) -> list[np.ndarray]:
        source = inputs["input"]
        self.inputs.append(source.copy())
        return [np.repeat(np.repeat(source, 4, axis=2), 4, axis=3)]


def _directml_cleaner(
    session: object,
    *,
    minimum_input_size: int | None,
) -> DirectMlPbrifyCleaner:
    cleaner = object.__new__(DirectMlPbrifyCleaner)
    cleaner.workload_policy = gpu_workload_policy("full-speed")
    cleaner.minimum_input_size = minimum_input_size
    cleaner.session = session
    cleaner.input_name = "input"
    cleaner.output_name = "output"
    cleaner.fixed_sessions = {}
    cleaner.size_pixels_run = {}
    return cleaner


def _pattern(width: int, height: int) -> Image.Image:
    values = np.arange(width * height * 3, dtype=np.uint16).reshape(height, width, 3)
    return Image.fromarray((values % 256).astype(np.uint8), mode="RGB")


def test_directml_gaming_mode_yields_and_preserves_alpha() -> None:
    cleaner = object.__new__(DirectMlPbrifyCleaner)
    cleaner.workload_policy = gpu_workload_policy(GAMING_GPU_MODE)
    cleaner.minimum_input_size = None
    cleaner.session = _FakeDirectMlSession()
    cleaner.input_name = "input"
    cleaner.output_name = "output"
    source = Image.new("RGBA", (4, 4), (20, 40, 60, 128))

    with (
        patch("ffxi_texture_lab.upscale.time.perf_counter", side_effect=[10.0, 10.35]),
        patch("ffxi_texture_lab.upscale.time.sleep") as sleep,
    ):
        output = cleaner.upscale_image(source)

    assert output.size == (16, 16)
    assert output.mode == "RGBA"
    assert output.getchannel("A").getextrema() == (128, 128)
    sleep.assert_called_once_with(pytest.approx(0.65))


def test_directml_mode_can_switch_between_dat_boundaries() -> None:
    cleaner = object.__new__(DirectMlPbrifyCleaner)
    cleaner.workload_policy = gpu_workload_policy(GAMING_GPU_MODE)

    cleaner.set_gpu_workload_mode("full-speed")

    assert cleaner.workload_policy.mode == "full-speed"
    assert cleaner.workload_policy.pause_seconds(1.0) == 0


def test_directml_group_api_retains_single_image_execution_parity() -> None:
    cleaner = object.__new__(DirectMlPbrifyCleaner)
    cleaner.workload_policy = gpu_workload_policy("full-speed")
    cleaner.minimum_input_size = None
    cleaner.session = _FakeDirectMlSession()
    cleaner.input_name = "input"
    cleaner.output_name = "output"
    sources = [
        Image.new("RGBA", (4, 4), (20, 40, 60, 128)),
        Image.new("RGBA", (4, 4), (80, 100, 120, 255)),
    ]

    single = [cleaner.upscale_image(source) for source in sources]
    grouped = cleaner.upscale_images(sources)

    assert [image.tobytes() for image in grouped] == [image.tobytes() for image in single]


def test_directml_without_minimum_preserves_existing_input_and_output() -> None:
    session = _RepeatingDirectMlSession()
    cleaner = _directml_cleaner(session, minimum_input_size=None)
    source = _pattern(2, 1)

    output = cleaner.upscale_image(source)

    assert session.inputs[0].shape == (1, 3, 1, 2)
    expected_input = np.transpose(np.asarray(source, dtype=np.float32) / 255.0, (2, 0, 1))[None]
    assert np.array_equal(session.inputs[0], expected_input)
    assert output.size == (8, 4)


@pytest.mark.parametrize(
    ("width", "height"),
    [
        (2, 1),
        (4, 4),
        (9, 15),
        (12, 12),
        (15, 13),
        (16, 16),
        (9, 16),
        (16, 9),
    ],
)
def test_directml_minimum_matches_spandrel_padding_and_crops_4x_output(
    width: int,
    height: int,
) -> None:
    session = _RepeatingDirectMlSession()
    cleaner = _directml_cleaner(session, minimum_input_size=16)
    source = _pattern(width, height)

    output = cleaner.upscale_image(source)

    source_nchw = np.transpose(np.asarray(source, dtype=np.float32) / 255.0, (2, 0, 1))[None]
    _did_pad, expected = pad_tensor(
        torch.from_numpy(source_nchw),
        SizeRequirements(minimum=16),
    )
    assert np.array_equal(session.inputs[0], expected.numpy())
    assert session.inputs[0].shape == (1, 3, max(16, height), max(16, width))
    assert output.size == (width * 4, height * 4)


def test_directml_minimum_preserves_external_wrap_padding_and_crop() -> None:
    session = _RepeatingDirectMlSession()
    cleaner = _directml_cleaner(session, minimum_input_size=16)
    source = _pattern(4, 4)

    output = cleaner.upscale_image(source, wrap_padding=16)

    source_rgb = np.asarray(source, dtype=np.float32) / 255.0
    wrapped = np.pad(source_rgb, ((1, 1), (1, 1), (0, 0)), mode="wrap")
    wrapped_nchw = np.transpose(wrapped, (2, 0, 1))[None]
    _did_pad, expected = pad_tensor(
        torch.from_numpy(wrapped_nchw),
        SizeRequirements(minimum=16),
    )
    assert np.array_equal(session.inputs[0], expected.numpy())
    assert session.inputs[0].shape == (1, 3, 16, 16)
    assert output.size == (16, 16)
    expected_pixels = np.repeat(np.repeat(np.asarray(source), 4, axis=0), 4, axis=1)
    assert np.array_equal(np.asarray(output), expected_pixels)


@pytest.mark.parametrize(("width", "height"), [(2, 1), (1, 2), (1, 1), (2, 2), (4, 4)])
def test_directml_hdcube3_minimum_matches_spandrel_and_crops_4x_output(
    width: int,
    height: int,
) -> None:
    session = _RepeatingDirectMlSession()
    cleaner = _directml_cleaner(session, minimum_input_size=2)
    source = _pattern(width, height)

    output = cleaner.upscale_image(source)

    source_nchw = np.transpose(np.asarray(source, dtype=np.float32) / 255.0, (2, 0, 1))[None]
    _did_pad, expected = pad_tensor(
        torch.from_numpy(source_nchw),
        SizeRequirements(minimum=2),
    )
    assert np.array_equal(session.inputs[0], expected.numpy())
    assert session.inputs[0].shape == (1, 3, max(2, height), max(2, width))
    assert output.size == (width * 4, height * 4)
    expected_pixels = np.repeat(np.repeat(np.asarray(source), 4, axis=0), 4, axis=1)
    assert np.array_equal(np.asarray(output), expected_pixels)


def test_directml_blend_factory_uses_two_independent_directml_sessions(
    tmp_path, monkeypatch
) -> None:
    created: list[tuple[object, int, str, int | None]] = []

    class FakeCleaner:
        def __init__(
            self,
            model_path,
            *,
            device_id,
            gpu_workload_mode,
            minimum_input_size=None,
            bytes_per_pixel=None,
        ) -> None:
            created.append((model_path, device_id, gpu_workload_mode, minimum_input_size, bytes_per_pixel))

    monkeypatch.setattr(upscale, "DirectMlPbrifyCleaner", FakeCleaner)
    hdcube = tmp_path / "hdcube.onnx"
    texturedat = tmp_path / "texturedat.onnx"

    cleaner = upscale.create_directml_blend50_cleaner(
        hdcube,
        texturedat,
        device_id=3,
        gpu_workload_mode=GAMING_GPU_MODE,
    )

    assert isinstance(cleaner, upscale.Blend50Cleaner)
    assert created == [
        (hdcube, 3, GAMING_GPU_MODE, 2, upscale.DIRECTML_BYTES_PER_PIXEL["ESRGAN"]),
        (texturedat, 3, GAMING_GPU_MODE, 16, upscale.DIRECTML_BYTES_PER_PIXEL["DAT"]),
    ]
    assert cleaner.hdcube3 is not cleaner.texturedat2


def test_standalone_directml_pbrify_pads_like_spandrel_dat(monkeypatch, tmp_path) -> None:
    created: list[int | None] = []

    class FakeCleaner:
        def __init__(
            self,
            _model_path,
            *,
            device_id,
            gpu_workload_mode,
            minimum_input_size=None,
            bytes_per_pixel=None,
        ) -> None:
            created.append((minimum_input_size, bytes_per_pixel))

    monkeypatch.setattr(upscale, "DirectMlPbrifyCleaner", FakeCleaner)
    backend = upscale.PbrifyBackend(
        name=upscale.DIRECTML_GPU_BACKEND,
        display_name="DirectML",
        cache_identity="directml-test",
        execution_model_path=tmp_path / "pbrify.onnx",
        device_id=2,
    )

    upscale.create_pbrify_cleaner(backend)

    assert created == [(16, upscale.DIRECTML_BYTES_PER_PIXEL["DAT"])]


def test_directml_memory_check_keeps_what_cannot_fit_and_counts_its_own_pool(monkeypatch) -> None:
    from ffxi_texture_lab import gpu_adapters

    gib = 1024**3
    usage = {"local": 2 * gib}
    monkeypatch.setattr(gpu_adapters, "list_adapters", lambda: [gpu_adapters.Adapter(
        0, "Card", "AMD", 8 * gib, 0, False, "0x0_0x0", local_budget_bytes=7 * gib, local_usage_bytes=usage["local"])])
    cleaner = _directml_cleaner(_RepeatingDirectMlSession(), minimum_input_size=16)
    cleaner.device_id = 0
    cleaner.bytes_per_pixel = upscale.DIRECTML_BYTES_PER_PIXEL["DAT"]
    fits, needed, available = cleaner.texture_memory_fit(256, 256, 16)
    assert fits and available == 5 * gib and needed == 288 * 288 * cleaner.bytes_per_pixel + upscale.DIRECTML_FIXED_BYTES
    assert not cleaner.texture_memory_fit(512, 512, 16)[0]  # about 13.8 GiB
    cleaner.upscale_image(_pattern(256, 256), wrap_padding=16)
    usage["local"] += cleaner.pooled_bytes  # what the pass keeps is in this process's usage, and reusable
    assert cleaner.texture_memory_fit(256, 256, 16)[2] == 5 * gib
    cleaner.session = None
    monkeypatch.setattr(upscale.DirectMlPbrifyCleaner, "_open_session", lambda self: setattr(self, "pooled_bytes", 0) or "new")
    cleaner.release_transient_memory()
    assert cleaner.session == "new" and cleaner.pooled_bytes == 0


def test_a_texture_that_does_not_fit_first_takes_back_other_sessions_pools(monkeypatch) -> None:
    from ffxi_texture_lab import gpu_adapters

    gib = 1024**3
    usage = {"local": 6 * gib}  # another model's pool holds most of an 8 GB card
    monkeypatch.setattr(gpu_adapters, "list_adapters", lambda: [gpu_adapters.Adapter(
        0, "Card", "AMD", 8 * gib, 0, False, "0x0_0x0", local_budget_bytes=7 * gib, local_usage_bytes=usage["local"])])
    holder, runner = (_directml_cleaner(_RepeatingDirectMlSession(), minimum_input_size=16) for _ in range(2))
    for cleaner in (holder, runner):
        cleaner.device_id = 0
        cleaner.bytes_per_pixel = upscale.DIRECTML_BYTES_PER_PIXEL["DAT"]
    holder.pooled_bytes = 5 * gib
    monkeypatch.setattr(upscale, "_DIRECTML_SESSIONS", {holder, runner})

    def give_back(self) -> None:
        usage["local"] -= self.pooled_bytes
        self.pooled_bytes = 0

    monkeypatch.setattr(upscale.DirectMlPbrifyCleaner, "release_transient_memory", give_back)
    fits, _needed, available = runner.texture_memory_fit(256, 256, 16)
    assert fits and available == 6 * gib and holder.pooled_bytes == 0


def test_between_batches_directml_keeps_its_sessions_while_other_cleaners_still_release(monkeypatch) -> None:
    from ffxi_texture_lab.app_worker import _SharedCleanerFactory

    reopened = []
    monkeypatch.setattr(upscale.DirectMlPbrifyCleaner, "_open_session", lambda self: reopened.append(self) or "new")
    pair = [_directml_cleaner("kept", minimum_input_size=16) for _ in range(2)]
    for cleaner in pair:
        cleaner.pooled_bytes = 1024**3

    class _CudaLike:
        released = 0

        def release_transient_memory(self) -> None:
            self.released += 1

    cuda = _CudaLike()
    for cleaner in (upscale.Blend50Cleaner(*pair), cuda):
        factory = _SharedCleanerFactory(lambda _path, cleaner=cleaner: cleaner)
        factory(None)
        factory.release_transient_memory()
    assert not reopened and all(cleaner.session == "kept" for cleaner in pair) and cuda.released == 1
    pair[0].release_transient_memory()  # a texture that needs the memory, or out of memory, still reopens
    assert reopened == [pair[0]] and pair[0].session == "new"


def _card(monkeypatch, budget_gib: float, usage: dict) -> None:
    from ffxi_texture_lab import gpu_adapters

    monkeypatch.setattr(gpu_adapters, "list_adapters", lambda: [gpu_adapters.Adapter(
        0, "Card", "AMD", 24 * 1024**3, 0, False, "0x0_0x0", local_budget_bytes=int(budget_gib * 1024**3),
        local_usage_bytes=usage["local"])])


def _sized_cleaner(monkeypatch, opened: list) -> DirectMlPbrifyCleaner:
    cleaner = _directml_cleaner(_RepeatingDirectMlSession(), minimum_input_size=16)
    cleaner.device_id = 0
    cleaner.bytes_per_pixel = upscale.DIRECTML_BYTES_PER_PIXEL["DAT"]
    monkeypatch.setattr(upscale.DirectMlPbrifyCleaner, "_open_session",
                        lambda self, size=None: opened.append(size) or _RepeatingDirectMlSession())
    return cleaner


def test_a_texture_size_gets_its_own_session_once_it_has_earned_one(monkeypatch) -> None:
    _card(monkeypatch, 24, {"local": 0})
    opened: list = []
    cleaner = _sized_cleaner(monkeypatch, opened)
    any_size = cleaner.session
    runs = -(-upscale.DIRECTML_FIXED_SIZE_AFTER_PIXELS // (160 * 160))  # 128x128 + 16 wrap padding a side
    for _ in range(runs + 2):
        cleaner.upscale_image(_pattern(128, 128), wrap_padding=16)
    assert opened == [(160, 160)] and len(any_size.inputs) == runs - 1
    assert len(cleaner.fixed_sessions[(160, 160)][0].inputs) == 3
    assert cleaner.pooled_bytes == cleaner._needed_bytes(160 * 160)  # fixed passes don't grow the any-size pool
    assert cleaner.texture_memory_fit(128, 128, 16)[0]
    cleaner.release_transient_memory()
    assert not cleaner.fixed_sessions and cleaner.size_pixels_run[(160, 160)] == 0


def test_no_fixed_session_without_spare_memory_and_none_closed_for_a_size_that_cannot_fit(monkeypatch) -> None:
    usage = {"local": 0}
    _card(monkeypatch, 8, usage)  # a quarter stays free: 6 GiB for this process
    opened: list = []
    cleaner = _sized_cleaner(monkeypatch, opened)
    for _ in range(16):
        cleaner.upscale_image(_pattern(128, 128), wrap_padding=16)  # 160x160: about 2.7 GiB fixed
    assert opened == [(160, 160)]
    usage["local"] = 3 * 1024**3
    for _ in range(6):
        cleaner.upscale_image(_pattern(256, 256), wrap_padding=16)  # 288x288: about 7 GiB, never fits
    assert opened == [(160, 160)] and (160, 160) in cleaner.fixed_sessions


def test_a_texture_that_needs_room_closes_fixed_sessions_before_other_models_pools(monkeypatch) -> None:
    gib = 1024**3
    usage = {"local": 6 * gib}  # 2 GiB free; the other model's fixed session holds 3
    _card(monkeypatch, 8, usage)
    opened: list = []
    runner, other = (_sized_cleaner(monkeypatch, opened) for _ in range(2))
    other.pooled_bytes = 2 * gib
    other.fixed_sessions[(96, 96)] = (_RepeatingDirectMlSession(), 3 * gib)
    monkeypatch.setattr(upscale, "_DIRECTML_SESSIONS", {runner, other})
    reopened = []

    def close(self, keep=None):
        usage["local"] -= sum(bytes_ for _s, bytes_ in self.fixed_sessions.values())
        self.fixed_sessions.clear()
        return True

    monkeypatch.setattr(upscale.DirectMlPbrifyCleaner, "drop_fixed_sessions", close)
    monkeypatch.setattr(upscale.DirectMlPbrifyCleaner, "release_transient_memory", lambda self: reopened.append(self))
    fits, _needed, _available = runner.texture_memory_fit(256, 256, 16)  # about 4.3 GiB
    assert fits and not other.fixed_sessions and not reopened and other.pooled_bytes == 2 * gib
