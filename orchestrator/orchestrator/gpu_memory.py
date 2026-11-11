"""Read-only Windows DXGI shared-system-memory *capacity*, never a VRAM budget.

No GPU hosts, subprocesses, COM initialization, downloads or file writes are needed.
Adapter names are the only identity available in legacy GpuInfo. Capacity can be
reported for a unique name match OR as an invariant value shared by all exact
hardware NVIDIA name matches, even with duplicate legacy names. The latter does
not establish adapter identity or require equal enumeration counts. Differing
capacities and missing matches remain unknown; ordinals are never paired.
"""

from __future__ import annotations

import ctypes
from dataclasses import dataclass
import sys
from typing import Any


class _GUID(ctypes.Structure):
    _fields_ = [("Data1", ctypes.c_uint32), ("Data2", ctypes.c_uint16),
                ("Data3", ctypes.c_uint16), ("Data4", ctypes.c_ubyte * 8)]


class _LUID(ctypes.Structure):
    _fields_ = [("LowPart", ctypes.c_uint32), ("HighPart", ctypes.c_int32)]


class _DXGI_ADAPTER_DESC1(ctypes.Structure):
    # WCHAR is UTF-16, including in tests on platforms where c_wchar is 32-bit.
    _fields_ = [("Description", ctypes.c_uint16 * 128),
                ("VendorId", ctypes.c_uint32), ("DeviceId", ctypes.c_uint32),
                ("SubSysId", ctypes.c_uint32), ("Revision", ctypes.c_uint32),
                ("DedicatedVideoMemory", ctypes.c_size_t),
                ("DedicatedSystemMemory", ctypes.c_size_t),
                ("SharedSystemMemory", ctypes.c_size_t),
                ("AdapterLuid", _LUID), ("Flags", ctypes.c_uint32)]


@dataclass(frozen=True)
class AdapterMemory:
    name: str
    shared_system_memory_bytes: int
    vendor_id: int
    software: bool = False


@dataclass(frozen=True)
class SharedMemoryCapacity:
    gib: float | None = None
    unknown_reason: str | None = None


def _normalize(name: str) -> str:
    return " ".join(name.split()).casefold()


@dataclass(frozen=True)
class SharedMemoryReport:
    adapters: tuple[AdapterMemory, ...] = ()
    unknown_reason: str | None = None

    def match(self, names: tuple[str, ...]) -> tuple[SharedMemoryCapacity, ...]:
        """Return unique or invariant capacity, not proof of adapter identity.

        Compare exact hardware NVIDIA names after whitespace/case normalization.
        Every observed candidate must report the same byte capacity; duplicate
        requested names can reuse that invariant without any ordinal pairing.
        """
        normalized = tuple(_normalize(name) for name in names)
        result = []
        for name in normalized:
            matches = [a for a in self.adapters if a.vendor_id == 0x10DE
                       and not a.software and _normalize(a.name) == name]
            capacities = {a.shared_system_memory_bytes for a in matches}
            reason = self.unknown_reason
            if reason is None:
                if not name or not matches:
                    reason = "No exact NVIDIA DXGI adapter-name match"
                elif len(capacities) != 1:
                    reason = "Ambiguous adapter name; matching DXGI shared capacities differ"
            result.append(SharedMemoryCapacity(
                None if reason else matches[0].shared_system_memory_bytes / 1024**3,
                reason,
            ))
        return tuple(result)


def _com_method(pointer: ctypes.c_void_p, slot: int, restype: Any,
                *argtypes: Any) -> Any:
    # WINFUNCTYPE is stdcall (essential on 32-bit Windows); unified ABI on Win64.
    convention = getattr(ctypes, "WINFUNCTYPE", ctypes.CFUNCTYPE)
    vtable = ctypes.cast(pointer, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
    return convention(restype, ctypes.c_void_p, *argtypes)(vtable[slot])


def _release(pointer: ctypes.c_void_p) -> None:
    if pointer.value:
        _com_method(pointer, 2, ctypes.c_uint32)(pointer)


def _check_hresult(hr: int, operation: str) -> None:
    if hr & 0x80000000:
        raise OSError(f"{operation} failed (HRESULT 0x{hr & 0xFFFFFFFF:08X})")


def _enumerate_adapters(dxgi: Any) -> tuple[AdapterMemory, ...]:
    """Separate ABI boundary for offline tests with real ctypes COM vtables."""
    iid = _GUID(0x770AAE78, 0xF26F, 0x4DBA,
                (ctypes.c_ubyte * 8)(0xA8, 0x29, 0x25, 0x3C, 0x83, 0xD1, 0xB3, 0x87))
    create = dxgi.CreateDXGIFactory1
    create.argtypes = [ctypes.POINTER(_GUID), ctypes.POINTER(ctypes.c_void_p)]
    create.restype = ctypes.c_int32  # HRESULT is signed 32-bit, not platform c_long.
    factory = ctypes.c_void_p()
    adapters = []
    try:
        _check_hresult(create(ctypes.byref(iid), ctypes.byref(factory)), "CreateDXGIFactory1")
        if not factory.value:
            raise OSError("CreateDXGIFactory1 returned a null factory")
        enum = _com_method(factory, 12, ctypes.c_int32, ctypes.c_uint32,
                           ctypes.POINTER(ctypes.c_void_p))
        for index in range(256):
            adapter = ctypes.c_void_p()
            try:
                hr = enum(factory, index, ctypes.byref(adapter))
                if hr & 0xFFFFFFFF == 0x887A0002:  # DXGI_ERROR_NOT_FOUND: normal end.
                    return tuple(adapters)
                _check_hresult(hr, "EnumAdapters1")
                if not adapter.value:
                    raise OSError("EnumAdapters1 returned a null adapter")
                desc = _DXGI_ADAPTER_DESC1()
                get_desc = _com_method(adapter, 10, ctypes.c_int32,
                                       ctypes.POINTER(_DXGI_ADAPTER_DESC1))
                _check_hresult(get_desc(adapter, ctypes.byref(desc)), "GetDesc1")
                name = bytes(desc.Description).decode("utf-16-le").split("\0", 1)[0]
                adapters.append(AdapterMemory(name, desc.SharedSystemMemory,
                                              desc.VendorId, bool(desc.Flags & 2)))
            finally:
                _release(adapter)
        raise OSError("DXGI adapter enumeration exceeded safety limit")
    finally:
        _release(factory)


def probe_shared_gpu_memory() -> SharedMemoryReport:
    """Return actual DXGI capacity or an explicit unknown, never half of RAM.

    This is a driver-reported upper capacity, not usage, currently available
    memory, a reservation, or dedicated VRAM. Shared capacity overlaps system RAM.
    """
    if sys.platform != "win32":
        return SharedMemoryReport(unknown_reason="DXGI is available only on Windows")
    try:
        # Restrict loading to System32; do not search the working directory.
        dxgi = ctypes.WinDLL("dxgi.dll", winmode=0x00000800)
        return SharedMemoryReport(_enumerate_adapters(dxgi))
    except (OSError, AttributeError, UnicodeError) as exc:
        return SharedMemoryReport(unknown_reason=f"DXGI capacity unavailable: {exc}")