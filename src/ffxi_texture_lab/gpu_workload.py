from __future__ import annotations

from dataclasses import dataclass


FULL_SPEED_GPU_MODE = "full-speed"
GAMING_GPU_MODE = "gaming"
GPU_WORKLOAD_MODES = (FULL_SPEED_GPU_MODE, GAMING_GPU_MODE)


@dataclass(frozen=True)
class GpuWorkloadPolicy:
    """Portable GPU scheduling policy for supported CUDA and DirectML devices.

    Windows does not expose a reliable per-process GPU utilization cap. Gaming mode therefore
    uses short single-image passes and a measured duty cycle. The yield calculation adapts to
    the actual card instead of assuming a particular VRAM size or processing speed.
    """

    mode: str
    max_batch_images: int
    target_active_fraction: float
    release_cached_memory: bool

    def pause_seconds(self, active_seconds: float) -> float:
        if active_seconds <= 0 or self.target_active_fraction >= 1:
            return 0.0
        return active_seconds * (1.0 - self.target_active_fraction) / self.target_active_fraction


_POLICIES = {
    FULL_SPEED_GPU_MODE: GpuWorkloadPolicy(
        mode=FULL_SPEED_GPU_MODE,
        max_batch_images=8,
        target_active_fraction=1.0,
        release_cached_memory=False,
    ),
    GAMING_GPU_MODE: GpuWorkloadPolicy(
        mode=GAMING_GPU_MODE,
        max_batch_images=1,
        target_active_fraction=0.35,
        release_cached_memory=True,
    ),
}


def gpu_workload_policy(mode: str) -> GpuWorkloadPolicy:
    try:
        return _POLICIES[mode]
    except KeyError as error:
        raise ValueError(f"Unknown GPU workload mode: {mode}") from error
