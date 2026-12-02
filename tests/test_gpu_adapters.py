from __future__ import annotations

import sys

import pytest

from ffxi_texture_lab.gpu_adapters import Adapter, list_adapters, pick_directml_adapter

GIB = 1024**3


def adapter(index: int, name: str, vendor: str, dedicated: float, *, software: bool = False) -> Adapter:
    return Adapter(index, name, vendor, int(dedicated * GIB), 48 * GIB, software, f"0x0_0x{index}")


def test_a_discrete_card_beats_integrated_graphics() -> None:
    chosen = pick_directml_adapter([
        adapter(0, "Intel(R) UHD Graphics", "Intel", 0.125),
        adapter(1, "AMD Radeon RX 6700 XT", "AMD", 12),
    ])
    assert chosen is not None and chosen.name == "AMD Radeon RX 6700 XT"


def test_integrated_graphics_alone_is_used_but_never_the_software_renderer() -> None:
    chosen = pick_directml_adapter([
        adapter(0, "AMD Radeon(TM) Graphics", "AMD", 2),
        adapter(1, "Microsoft Basic Render Driver", "Microsoft", 0, software=True),
    ])
    assert chosen is not None and chosen.index == 0
    assert pick_directml_adapter([adapter(0, "Microsoft Basic Render Driver", "Microsoft", 0, software=True)]) is None
    assert pick_directml_adapter([]) is None


def test_a_card_listed_again_by_a_virtual_display_keeps_its_first_index() -> None:
    # Virtual display drivers list the card that renders them as another adapter with the same name.
    chosen = pick_directml_adapter([
        adapter(0, "AMD Radeon RX 7900 XTX", "AMD", 24),
        adapter(1, "AMD Radeon(TM) Graphics", "AMD", 2),
        adapter(2, "AMD Radeon RX 7900 XTX", "AMD", 24),
    ])
    assert chosen is not None and chosen.index == 0


@pytest.mark.skipif(sys.platform != "win32", reason="DXGI is Windows-only")
def test_this_pc_lists_its_adapters_in_device_id_order() -> None:
    found = list_adapters()
    assert found, "DXGI listed no adapters"
    assert [item.index for item in found] == list(range(len(found)))
    for item in found:
        assert item.name and item.luid.startswith("0x")
        assert item.software or item.dedicated_bytes + item.shared_bytes > 0
