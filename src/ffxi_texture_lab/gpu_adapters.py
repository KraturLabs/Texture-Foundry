"""Graphics adapters as Windows' DXGI lists them. An adapter's index is the device id DirectML uses."""
from __future__ import annotations

import ctypes
import json
import os
import uuid
from dataclasses import asdict, dataclass

DXGI_ERROR_NOT_FOUND = 0x887A0002
DXGI_ADAPTER_FLAG_SOFTWARE = 2
_IID_FACTORY1 = "770aae78-f26f-4dba-a829-253c83d1b387"
_IID_ADAPTER3 = "645967a4-1392-4310-a798-8053ce3e93fd"
# Developer switch: a number of GiB caps every adapter's budget, to rehearse a smaller card on a larger one.
BUDGET_CAP_ENV = "FFXI_TEXTURE_FOUNDRY_DIRECTML_BUDGET_GIB"
VENDORS = {0x10DE: "NVIDIA", 0x1002: "AMD", 0x1022: "AMD", 0x8086: "Intel", 0x1414: "Microsoft"}


@dataclass(frozen=True)
class Adapter:
    index: int
    name: str
    vendor: str
    dedicated_bytes: int
    shared_bytes: int
    software: bool
    luid: str  # "0x<high>_0x<low>", as Windows' GPU performance counters name the adapter
    local_budget_bytes: int | None = None  # what Windows lets this process use now, per segment
    nonlocal_budget_bytes: int | None = None
    local_usage_bytes: int | None = None  # what this process uses now
    nonlocal_usage_bytes: int | None = None


class _Guid(ctypes.Structure):
    _fields_ = [("data", ctypes.c_ubyte * 16)]


class _Desc1(ctypes.Structure):
    _fields_ = [
        ("Description", ctypes.c_wchar * 128),
        ("VendorId", ctypes.c_uint),
        ("DeviceId", ctypes.c_uint),
        ("SubSysId", ctypes.c_uint),
        ("Revision", ctypes.c_uint),
        ("DedicatedVideoMemory", ctypes.c_size_t),
        ("DedicatedSystemMemory", ctypes.c_size_t),
        ("SharedSystemMemory", ctypes.c_size_t),
        ("LuidLow", ctypes.c_uint32),
        ("LuidHigh", ctypes.c_int32),
        ("Flags", ctypes.c_uint),
    ]


class _MemoryInfo(ctypes.Structure):
    _fields_ = [
        ("Budget", ctypes.c_uint64),
        ("CurrentUsage", ctypes.c_uint64),
        ("AvailableForReservation", ctypes.c_uint64),
        ("CurrentReservation", ctypes.c_uint64),
    ]


def _guid(text: str) -> _Guid:
    return _Guid.from_buffer_copy(uuid.UUID(text).bytes_le)


def _call(obj: ctypes.c_void_p, index: int, *args: object, argtypes: tuple = ()) -> int:
    """Call COM vtable slot `index` on `obj`; returns the raw HRESULT (or ULONG for Release)."""
    vtable = ctypes.cast(obj, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
    method = ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.c_void_p, *argtypes)(vtable[index])
    return method(obj, *args)


def _release(obj: ctypes.c_void_p) -> None:
    _call(obj, 2)


def _memory(adapter: ctypes.c_void_p) -> list[_MemoryInfo | None]:
    """This process's budget and usage on the adapter's local and non-local memory."""
    adapter3 = ctypes.c_void_p()
    iid = _guid(_IID_ADAPTER3)
    if _call(adapter, 0, ctypes.byref(iid), ctypes.byref(adapter3),
             argtypes=(ctypes.POINTER(_Guid), ctypes.POINTER(ctypes.c_void_p))) < 0:
        return [None, None]  # Windows before 10 has no IDXGIAdapter3
    try:
        groups: list[_MemoryInfo | None] = []
        for group in (0, 1):  # DXGI_MEMORY_SEGMENT_GROUP_LOCAL, _NON_LOCAL
            info = _MemoryInfo()
            result = _call(adapter3, 14, 0, group, ctypes.byref(info),
                           argtypes=(ctypes.c_uint, ctypes.c_int, ctypes.POINTER(_MemoryInfo)))
            groups.append(info if result >= 0 else None)
        return groups
    finally:
        _release(adapter3)


def list_adapters() -> list[Adapter]:
    """Every adapter DXGI reports, in DirectML's device-id order. Empty when DXGI is unavailable."""
    try:
        dxgi = ctypes.WinDLL("dxgi")
    except OSError:
        return []
    factory = ctypes.c_void_p()
    iid = _guid(_IID_FACTORY1)
    create = dxgi.CreateDXGIFactory1
    create.argtypes = (ctypes.POINTER(_Guid), ctypes.POINTER(ctypes.c_void_p))
    create.restype = ctypes.c_long
    if create(ctypes.byref(iid), ctypes.byref(factory)) < 0:
        return []
    adapters: list[Adapter] = []
    try:
        index = 0
        while True:
            adapter = ctypes.c_void_p()
            result = _call(factory, 12, index, ctypes.byref(adapter),
                           argtypes=(ctypes.c_uint, ctypes.POINTER(ctypes.c_void_p)))
            if result & 0xFFFFFFFF == DXGI_ERROR_NOT_FOUND:
                break
            if result < 0:
                raise OSError(f"DXGI could not list adapter {index}: 0x{result & 0xFFFFFFFF:08X}")
            try:
                desc = _Desc1()
                if _call(adapter, 10, ctypes.byref(desc), argtypes=(ctypes.POINTER(_Desc1),)) < 0:
                    raise OSError(f"DXGI could not describe adapter {index}")
                local, nonlocal_ = _memory(adapter)
                cap = os.environ.get(BUDGET_CAP_ENV)
                if cap and local:
                    local.Budget = min(int(local.Budget), int(float(cap) * 1024**3))
                adapters.append(Adapter(
                    index=index,
                    name=desc.Description,
                    vendor=VENDORS.get(desc.VendorId, f"0x{desc.VendorId:04X}"),
                    dedicated_bytes=int(desc.DedicatedVideoMemory),
                    shared_bytes=int(desc.SharedSystemMemory),
                    software=bool(desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE),
                    luid=f"0x{desc.LuidHigh & 0xFFFFFFFF:08X}_0x{desc.LuidLow:08X}",
                    local_budget_bytes=int(local.Budget) if local else None,
                    nonlocal_budget_bytes=int(nonlocal_.Budget) if nonlocal_ else None,
                    local_usage_bytes=int(local.CurrentUsage) if local else None,
                    nonlocal_usage_bytes=int(nonlocal_.CurrentUsage) if nonlocal_ else None,
                ))
            finally:
                _release(adapter)
            index += 1
    finally:
        _release(factory)
    return adapters


def pick_directml_adapter(adapters: list[Adapter]) -> Adapter | None:
    """The hardware adapter with the most dedicated memory (shared memory breaks ties); never software."""
    hardware = [adapter for adapter in adapters if not adapter.software]
    return max(hardware, key=lambda adapter: (adapter.dedicated_bytes, adapter.shared_bytes), default=None)


def directml_adapter(adapters: list[Adapter] | None = None) -> Adapter | None:
    """The adapter DirectML runs on: FFXI_TEXTURE_FOUNDRY_DIRECTML_DEVICE_ID when set, otherwise the best card."""
    adapters = list_adapters() if adapters is None else adapters
    configured = os.environ.get("FFXI_TEXTURE_FOUNDRY_DIRECTML_DEVICE_ID")
    if configured is not None:
        return next((adapter for adapter in adapters if adapter.index == int(configured)), None)
    return pick_directml_adapter(adapters)


if __name__ == "__main__":
    found = list_adapters()
    chosen = pick_directml_adapter(found)
    print(json.dumps({"adapters": [asdict(adapter) for adapter in found],
                      "directml_choice": chosen.index if chosen else None}, indent=2))
