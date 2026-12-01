from __future__ import annotations

import copy

import pytest

torch = pytest.importorskip("torch", exc_type=ImportError)
pytest.importorskip("spandrel", exc_type=ImportError)

from spandrel.architectures.DAT.__arch.DAT import DAT  # noqa: E402
from spandrel.architectures.ESRGAN.__arch.RRDB import RRDBNet  # noqa: E402

from ffxi_texture_lab import memory_bounded  # noqa: E402


@pytest.fixture(autouse=True)
def tiny_chunks_and_bands(monkeypatch: pytest.MonkeyPatch) -> None:
    # Force several window chunks that straddle images in a batch, and several tail bands.
    monkeypatch.setattr(memory_bounded, "WINDOWS_PER_CHUNK", 3)
    monkeypatch.setattr(memory_bounded, "TAIL_BAND_PIXELS", 40)
    monkeypatch.delenv(memory_bounded.BOUNDED_MEMORY_ENV, raising=False)
    memory_bounded._mask_cache.clear()


def _tiny_dat() -> DAT:
    torch.manual_seed(1)
    # Four blocks per group give spatial and channel attention, shifted and unshifted.
    return DAT(
        img_size=16, embed_dim=24, split_size=[2, 4], depth=[4, 4], num_heads=[2, 2],
        expansion_factor=2.0, drop_path_rate=0.0, upscale=4,
    ).eval()


def _assert_matches(model: torch.nn.Module, shapes: list[tuple[int, ...]], *, atol: float) -> None:
    bounded = copy.deepcopy(model)
    assert memory_bounded.bound_model_memory(bounded) > 0
    torch.manual_seed(0)
    for shape in shapes:
        x = torch.rand(*shape)
        with torch.inference_mode():
            expected, actual = model(x), bounded(x)
        if atol == 0:
            assert torch.equal(expected, actual), shape
        else:
            assert torch.allclose(expected, actual, rtol=0, atol=atol), shape


DAT_SHAPES = [(1, 3, 16, 16), (2, 3, 20, 28), (1, 3, 36, 12)]
TAIL_SHAPES = [(2, 3, 20, 28), (1, 3, 36, 12)]


def test_bounded_dat_attention_is_bit_identical(monkeypatch: pytest.MonkeyPatch) -> None:
    # Chunked windows, sparse masks and early release run the same operations on the same
    # values. 16x16 hits the training-size mask; the others pad, shift and batch.
    monkeypatch.setattr(memory_bounded, "TAIL_BAND_PIXELS", 10**9)
    _assert_matches(_tiny_dat(), DAT_SHAPES, atol=0)


def test_banded_tails_match_within_float_rounding() -> None:
    # Bands are the same arithmetic, but CPU convolutions choose size-dependent algorithms.
    # The production GPU path was bit-identical on an RTX 5080.
    torch.manual_seed(2)
    esrgan = RRDBNet(num_filters=8, num_blocks=1, scale=4).eval()
    _assert_matches(esrgan, TAIL_SHAPES, atol=1e-6)
    _assert_matches(_tiny_dat(), DAT_SHAPES, atol=1e-6)


def test_switch_and_other_spandrel_versions_leave_models_untouched(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    model = _tiny_dat()
    monkeypatch.setenv(memory_bounded.BOUNDED_MEMORY_ENV, "0")
    assert memory_bounded.bound_model_memory(model) == 0
    monkeypatch.delenv(memory_bounded.BOUNDED_MEMORY_ENV)
    monkeypatch.setattr(memory_bounded.spandrel, "__version__", "0.4.3")
    assert memory_bounded.bound_model_memory(model) == 0
    assert type(model) is DAT
