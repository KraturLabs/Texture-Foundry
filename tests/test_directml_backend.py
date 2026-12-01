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
        ) -> None:
            created.append((model_path, device_id, gpu_workload_mode, minimum_input_size))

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
        (hdcube, 3, GAMING_GPU_MODE, 2),
        (texturedat, 3, GAMING_GPU_MODE, 16),
    ]
    assert cleaner.hdcube3 is not cleaner.texturedat2


def test_standalone_directml_pbrify_does_not_receive_a_minimum(monkeypatch, tmp_path) -> None:
    created: list[int | None] = []

    class FakeCleaner:
        def __init__(
            self,
            _model_path,
            *,
            device_id,
            gpu_workload_mode,
            minimum_input_size=None,
        ) -> None:
            created.append(minimum_input_size)

    monkeypatch.setattr(upscale, "DirectMlPbrifyCleaner", FakeCleaner)
    backend = upscale.PbrifyBackend(
        name=upscale.DIRECTML_GPU_BACKEND,
        display_name="DirectML",
        cache_identity="directml-test",
        execution_model_path=tmp_path / "pbrify.onnx",
        device_id=2,
    )

    upscale.create_pbrify_cleaner(backend)

    assert created == [None]
