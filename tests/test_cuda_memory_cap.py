from __future__ import annotations

from unittest.mock import patch

import pytest

from ffxi_texture_lab import upscale
from ffxi_texture_lab.upscale import allocator_limit_bytes, planning_vram_bytes

GIB = 1024**3


def test_limit_keeps_five_percent_of_the_card_outside_the_cache() -> None:
    assert allocator_limit_bytes(int(14.5 * GIB), 16 * GIB, 0) == pytest.approx(13.7 * GIB, abs=1)


def test_memory_already_reserved_by_this_process_stays_usable() -> None:
    # A cleaner created mid-run, after earlier work reserved 10 GiB, gets the same limit.
    before = allocator_limit_bytes(int(14.5 * GIB), 16 * GIB, 0)
    during = allocator_limit_bytes(int(4.5 * GIB), 16 * GIB, 10 * GIB)
    assert during == before


def test_small_cards_keep_at_least_512_mib_of_headroom() -> None:
    assert allocator_limit_bytes(int(3.5 * GIB), 4 * GIB, 0) == 3 * GIB


def test_limit_is_never_negative_or_larger_than_the_card() -> None:
    assert allocator_limit_bytes(GIB // 10, 16 * GIB, 0) == 0
    assert allocator_limit_bytes(20 * GIB, 16 * GIB, 0) == 16 * GIB


def test_planning_counts_reusable_cache_but_stops_at_the_cap() -> None:
    free, reserved, allocated = 2 * GIB, 12 * GIB, 9 * GIB
    assert planning_vram_bytes(free, reserved, allocated, 16 * GIB) == 5 * GIB
    assert planning_vram_bytes(free, reserved, allocated, 13 * GIB) == 4 * GIB
    assert planning_vram_bytes(free, reserved, allocated, 8 * GIB) == 0


def test_cleaner_caps_the_allocator_from_live_device_memory(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    pytest.importorskip("torch", exc_type=ImportError)
    upscale._load_cuda()
    cuda = upscale.torch.cuda
    with (
        patch.object(cuda, "mem_get_info", return_value=(int(14.5 * GIB), 16 * GIB)),
        patch.object(cuda, "memory_reserved", return_value=0),
        patch.object(cuda, "set_per_process_memory_fraction") as set_fraction,
    ):
        upscale._cap_cuda_allocator(0)
        monkeypatch.setenv(upscale.CUDA_ALLOCATOR_CAP_ENV, "0")
        upscale._cap_cuda_allocator(0)

    set_fraction.assert_called_once()
    fraction, device = set_fraction.call_args.args
    assert device == 0
    assert fraction == pytest.approx(13.7 / 16)


def test_batch_planning_reads_the_active_cap() -> None:
    pytest.importorskip("torch", exc_type=ImportError)
    upscale._load_cuda()
    cuda = upscale.torch.cuda
    cleaner = object.__new__(upscale.PbrifyCleaner)
    cleaner.device_id = 0
    with (
        patch.object(cuda, "mem_get_info", return_value=(2 * GIB, 16 * GIB)),
        patch.object(cuda, "memory_reserved", return_value=12 * GIB),
        patch.object(cuda, "memory_allocated", return_value=9 * GIB),
        patch.object(cuda, "get_per_process_memory_fraction", return_value=13 / 16),
    ):
        assert cleaner._available_vram() == 4 * GIB


def test_memory_summary_is_absent_until_a_cleaner_uses_cuda() -> None:
    pytest.importorskip("torch", exc_type=ImportError)
    upscale._load_cuda()
    with patch.object(upscale.torch.cuda, "is_initialized", return_value=False):
        assert upscale.cuda_memory_summary(0) is None
        upscale.reset_cuda_memory_peaks(0)  # must not touch an uninitialised device


def test_memory_summary_reports_card_cap_and_peaks() -> None:
    pytest.importorskip("torch", exc_type=ImportError)
    upscale._load_cuda()
    cuda = upscale.torch.cuda
    with (
        patch.object(cuda, "is_initialized", return_value=True),
        patch.object(cuda, "mem_get_info", return_value=(GIB, 16 * GIB)),
        patch.object(cuda, "get_per_process_memory_fraction", return_value=0.875),
        patch.object(cuda, "max_memory_reserved", return_value=12 * GIB),
        patch.object(cuda, "max_memory_allocated", return_value=9 * GIB),
    ):
        assert upscale.cuda_memory_summary(0) == {
            "device_total_bytes": 16 * GIB,
            "allocator_limit_bytes": 14 * GIB,
            "peak_reserved_bytes": 12 * GIB,
            "peak_allocated_bytes": 9 * GIB,
        }


def _estimating_cleaner(bytes_per_pixel: int | None, available: int) -> upscale.PbrifyCleaner:
    cleaner = object.__new__(upscale.PbrifyCleaner)
    cleaner.live_bytes_per_pixel = bytes_per_pixel
    cleaner._available_vram = lambda: available  # type: ignore[method-assign]
    return cleaner


def test_memory_fit_counts_the_wrap_padding_the_pass_will_add() -> None:
    cleaner = _estimating_cleaner(4_500, 6 * GIB)
    # 1024x1024 with 16 px of wrap padding per side runs as 1056x1056.
    assert cleaner.texture_memory_fit(1024, 1024, 16) == (True, 1056 * 1056 * 4_500, 6 * GIB)
    # Padding never exceeds a quarter of the side: an 8x8 texture gets 2 px.
    assert cleaner.texture_memory_fit(8, 8, 16)[1] == 12 * 12 * 4_500
    assert cleaner.texture_memory_fit(2048, 2048, 16)[0] is False


def test_custom_models_have_no_memory_estimate() -> None:
    assert _estimating_cleaner(None, 6 * GIB).texture_memory_fit(1024, 1024, 16) is None


def test_blend_must_fit_both_of_its_models() -> None:
    blend = upscale.Blend50Cleaner(
        _estimating_cleaner(1_600, 6 * GIB), _estimating_cleaner(4_500, 5 * GIB)
    )
    fits, needed, available = blend.texture_memory_fit(1024, 1024, 16)
    assert (fits, needed, available) == (True, 1056 * 1056 * 4_500, 5 * GIB)
    assert blend.texture_memory_fit(1100, 1100, 16)[0] is False
    no_estimates = upscale.Blend50Cleaner(object(), _estimating_cleaner(None, GIB))
    assert no_estimates.texture_memory_fit(64, 64, 16) is None


def test_a_number_of_gib_rehearses_a_smaller_card(monkeypatch: pytest.MonkeyPatch) -> None:
    pytest.importorskip("torch", exc_type=ImportError)
    upscale._load_cuda()
    cuda = upscale.torch.cuda
    monkeypatch.setenv(upscale.CUDA_ALLOCATOR_CAP_ENV, "6")
    with (
        patch.object(cuda, "mem_get_info", return_value=(int(14.5 * GIB), 16 * GIB)),
        patch.object(cuda, "memory_reserved", return_value=0),
        patch.object(cuda, "set_per_process_memory_fraction") as set_fraction,
    ):
        upscale._cap_cuda_allocator(0)
        monkeypatch.setenv(upscale.CUDA_ALLOCATOR_CAP_ENV, "lots")
        with pytest.raises(ValueError, match="number of GiB"):
            upscale._cap_cuda_allocator(0)
    assert set_fraction.call_args.args == (6 / 16, 0)


@pytest.mark.parametrize("broken", [False, True])
def test_an_invalid_pass_runs_again_at_full_precision_or_is_refused(broken: bool) -> None:
    torch = pytest.importorskip("torch", exc_type=ImportError)
    upscale._load_cuda()

    class Descriptor:
        dtype, seen = torch.float16, []

        def to(self, dtype):
            self.dtype = dtype

        def __call__(self, batch):
            self.seen.append(batch.dtype)
            return batch * float("nan") if broken or self.dtype == torch.float16 else batch * 2

    cleaner = object.__new__(upscale.PbrifyCleaner)
    cleaner.dtype, cleaner.descriptor = torch.float16, Descriptor()
    cleaner.descriptor.seen = []
    batch = torch.full((1, 3, 4, 4), 0.25, dtype=torch.float16)
    if broken:
        with pytest.raises(RuntimeError, match="invalid picture"):
            cleaner._forward(batch)
    else:
        assert (cleaner._forward(batch) == 0.5).all()
    assert cleaner.descriptor.seen == [torch.float16, torch.float32] and cleaner.descriptor.dtype == torch.float16
