from __future__ import annotations

import pytest

from ffxi_texture_lab.gpu_workload import (
    FULL_SPEED_GPU_MODE,
    GAMING_GPU_MODE,
    gpu_workload_policy,
)


def test_full_speed_keeps_adaptive_batching_without_an_artificial_pause() -> None:
    policy = gpu_workload_policy(FULL_SPEED_GPU_MODE)

    assert policy.max_batch_images == 8
    assert policy.pause_seconds(2.5) == 0
    assert not policy.release_cached_memory


def test_gaming_mode_uses_single_image_passes_and_hardware_adaptive_yield() -> None:
    policy = gpu_workload_policy(GAMING_GPU_MODE)

    assert policy.max_batch_images == 1
    assert policy.release_cached_memory
    assert policy.pause_seconds(0.35) == pytest.approx(0.65)
    assert policy.pause_seconds(0) == 0


def test_unknown_gpu_mode_fails_closed() -> None:
    with pytest.raises(ValueError, match="Unknown GPU workload mode"):
        gpu_workload_policy("turbo")
