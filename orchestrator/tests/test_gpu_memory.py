"""Offline DXGI ABI, conservative identity matching and facade-budget regressions."""

import ctypes
from dataclasses import replace
import json

import pytest

from orchestrator import gpu_memory as gm
from orchestrator.config import ConfigurationError
from orchestrator.configuration import ConfigurationFacade
from orchestrator.pipelines import PipelineCatalog
from orchestrator.probe import GpuInfo, ProbeReport
from orchestrator.resolution import (
    GPUDevice, HardwareSnapshot, ResolutionError, hardware_from_report, resolve_configuration,
)
from test_resolution import config, pipeline


class FakeDXGI:
    """Real function pointers/vtables exercise ctypes argtypes, slots and structs."""

    def __init__(self, *, create_hr: int = 0, enum_hr: int = 0,
                 desc_hr: int = 0, null_factory: bool = False,
                 null_adapter: bool = False) -> None:
        self.releases = []
        self.indices = []
        self.keepalive = []
        convention = getattr(ctypes, "WINFUNCTYPE", ctypes.CFUNCTYPE)

        def com(slots: int, methods: dict) -> ctypes.c_void_p:
            vtable = (ctypes.c_void_p * slots)()
            for slot, (restype, args, callback) in methods.items():
                function = convention(restype, ctypes.c_void_p, *args)(callback)
                self.keepalive.append(function)
                vtable[slot] = ctypes.cast(function, ctypes.c_void_p).value
            instance = (ctypes.c_void_p * 1)(ctypes.addressof(vtable))
            self.keepalive.extend((vtable, instance))
            return ctypes.cast(instance, ctypes.c_void_p)

        def get_desc(this: object, output: object) -> int:
            desc = gm._DXGI_ADAPTER_DESC1()
            name = "NVIDIA GeForce RTX 4090".encode("utf-16-le")
            ctypes.memmove(ctypes.addressof(desc.Description), name, len(name))
            desc.VendorId = 0x10DE
            desc.DedicatedVideoMemory = 24 * 1024**3
            desc.SharedSystemMemory = 31 * 1024**3 + 512 * 1024**2
            desc.AdapterLuid.HighPart = -1
            ctypes.memmove(output, ctypes.byref(desc), ctypes.sizeof(desc))
            return desc_hr

        adapter = com(11, {
            2: (ctypes.c_uint32, (), lambda this: self.releases.append("adapter") or 0),
            10: (ctypes.c_int32, (ctypes.POINTER(gm._DXGI_ADAPTER_DESC1),), get_desc),
        })

        def enum(this: object, index: int, output: object) -> int:
            self.indices.append(index)
            if index > 0:
                return -2005270526  # signed DXGI_ERROR_NOT_FOUND = 0x887A0002
            output[0] = None if null_adapter else adapter.value
            return enum_hr

        factory = com(13, {
            2: (ctypes.c_uint32, (), lambda this: self.releases.append("factory") or 0),
            12: (ctypes.c_int32,
                 (ctypes.c_uint32, ctypes.POINTER(ctypes.c_void_p)), enum),
        })

        def create(iid: object, output: object) -> int:
            assert iid.contents.Data1 == 0x770AAE78
            assert iid.contents.Data2 == 0xF26F
            assert bytes(iid.contents.Data4) == bytes.fromhex("a829253c83d1b387")
            output[0] = None if null_factory else factory.value
            return create_hr

        self.CreateDXGIFactory1 = convention(
            ctypes.c_int32, ctypes.POINTER(gm._GUID), ctypes.POINTER(ctypes.c_void_p)
        )(create)


def test_dxgi_struct_layout_and_com_enumeration() -> None:
    assert ctypes.sizeof(gm._GUID) == 16
    assert ctypes.sizeof(gm._LUID) == 8
    desc = gm._DXGI_ADAPTER_DESC1
    assert desc.VendorId.offset == 256
    assert desc.DedicatedVideoMemory.offset == 272
    assert desc.SharedSystemMemory.offset == 272 + 2 * ctypes.sizeof(ctypes.c_size_t)
    assert ctypes.sizeof(desc) == (312 if ctypes.sizeof(ctypes.c_void_p) == 8 else 296)
    fake = FakeDXGI()
    assert gm._enumerate_adapters(fake) == (
        gm.AdapterMemory("NVIDIA GeForce RTX 4090", int(31.5 * 1024**3), 0x10DE),
    )
    assert fake.indices == [0, 1]
    assert fake.releases == ["adapter", "factory"]
    assert fake.CreateDXGIFactory1.restype is ctypes.c_int32


@pytest.mark.parametrize("kwargs,releases,operation", [
    ({"create_hr": -2147467259}, ["factory"], "CreateDXGIFactory1"),
    ({"enum_hr": -2147467259}, ["adapter", "factory"], "EnumAdapters1"),
    ({"desc_hr": -2147467259}, ["adapter", "factory"], "GetDesc1"),
    ({"null_factory": True}, [], "null factory"),
    ({"null_adapter": True}, ["factory"], "null adapter"),
])
def test_com_failure_always_releases(kwargs: dict, releases: list, operation: str) -> None:
    fake = FakeDXGI(**kwargs)
    with pytest.raises(OSError, match=operation):
        gm._enumerate_adapters(fake)
    assert fake.releases == releases


def test_hresult_signed_and_unsigned_failures() -> None:
    gm._check_hresult(1, "success with status")
    for hr in (-2147467259, 0x80004005):
        with pytest.raises(OSError, match="0x80004005"):
            gm._check_hresult(hr, "test")


def test_probe_unsupported_and_dll_failure_are_explicit_unknown(monkeypatch) -> None:
    monkeypatch.setattr(gm.sys, "platform", "linux")
    assert "only on Windows" in gm.probe_shared_gpu_memory().unknown_reason
    monkeypatch.setattr(gm.sys, "platform", "win32")

    def fail(*args: object, **kwargs: object) -> None:
        assert kwargs == {"winmode": 0x00000800}
        raise OSError("driver unavailable")

    monkeypatch.setattr(gm.ctypes, "WinDLL", fail, raising=False)
    report = gm.probe_shared_gpu_memory()
    assert "driver unavailable" in report.unknown_reason
    assert report.match(("NVIDIA A",))[0].gib is None


def test_probe_success_uses_dxgi_without_hosts(monkeypatch) -> None:
    monkeypatch.setattr(gm.sys, "platform", "win32")
    fake = FakeDXGI()
    monkeypatch.setattr(gm.ctypes, "WinDLL", lambda *a, **k: fake, raising=False)
    assert gm.probe_shared_gpu_memory().match(("nvidia geforce rtx 4090",))[0].gib == 31.5


def adapter(name: str, gib: float = 16, vendor: int = 0x10DE,
            software: bool = False) -> gm.AdapterMemory:
    return gm.AdapterMemory(name, int(gib * 1024**3), vendor, software)


def test_exact_name_matching_not_adapter_index_or_substring() -> None:
    report = gm.SharedMemoryReport((adapter("Intel", vendor=0x8086),
                                   adapter("NVIDIA B", 32), adapter("NVIDIA A", 0)))
    capacities = report.match((" NVIDIA   a ", "nvidia b", "NVIDIA", "Intel"))
    assert [value.gib for value in capacities] == [0, 32, None, None]
    assert all(value.unknown_reason for value in capacities[2:])
    assert gm.SharedMemoryReport((adapter("A", software=True),)).match(("A",))[0].gib is None


@pytest.mark.parametrize("dxgi_count,legacy_count", [(2, 1), (1, 2), (2, 2), (3, 2)])
@pytest.mark.parametrize("capacity_bytes", [0, 8259379200])
def test_duplicate_names_report_invariant_capacity_not_identity(
    dxgi_count: int, legacy_count: int, capacity_bytes: int,
) -> None:
    adapters = tuple(gm.AdapterMemory(" NVIDIA   L4 ", capacity_bytes, 0x10DE)
                     for _ in range(dxgi_count))
    values = gm.SharedMemoryReport(adapters).match(("nvidia l4",) * legacy_count)
    assert len(values) == legacy_count
    assert all(v.gib == capacity_bytes / 1024**3 and v.unknown_reason is None for v in values)


@pytest.mark.parametrize("names", [("A",), ("A", "a"), ("a", "A", " A ")])
@pytest.mark.parametrize("capacities", [(16, 32), (32, 16), (16, 16, 32)])
def test_duplicate_differing_capacities_are_unknown_not_ordinal_paired(
    names: tuple[str, ...], capacities: tuple[int, ...],
) -> None:
    report = gm.SharedMemoryReport(tuple(adapter("A", gib) for gib in capacities))
    values = report.match(names)
    assert len(values) == len(names)
    assert all(v.gib is None and "capacities differ" in v.unknown_reason for v in values)


def test_invariant_capacity_requires_every_exact_hardware_nvidia_candidate() -> None:
    report = gm.SharedMemoryReport((
        adapter("A", 16), adapter("a", 16), adapter("A", 32, vendor=0x8086),
        adapter("A", 64, software=True), adapter("A extra", 128),
    ))
    values = report.match(("A", "a", "missing", ""))
    assert [v.gib for v in values] == [16, 16, None, None]
    assert all(v.unknown_reason for v in values[2:])
    assert gm.SharedMemoryReport().match(("A",))[0].gib is None
    failed = gm.SharedMemoryReport(report.adapters, unknown_reason="Incomplete enumeration")
    assert failed.match(("A",))[0] == gm.SharedMemoryCapacity(None, "Incomplete enumeration")


@pytest.mark.parametrize("value", [-1, float("nan"), float("inf"), True, "32"])
def test_gpu_capacity_validation(value: object) -> None:
    with pytest.raises(ConfigurationError):
        GPUDevice("cuda:0", 8, 8, shared_system_memory_gib=value)


def test_gpu_capacity_optional_zero_and_serializable() -> None:
    for value in (None, 0, 31.5):
        device = GPUDevice("cuda:0", 8, 8, shared_system_memory_gib=value)
        assert device.to_dict()["shared_system_memory_gib"] == value
        json.dumps(device.to_dict(), allow_nan=False)
    with pytest.raises(ConfigurationError):
        GPUDevice("cuda:0", 8, 8, shared_system_memory_gib=1,
                  shared_system_memory_unknown_reason="unavailable")


def test_hardware_adaptation_optional_query_and_no_half_ram_guess(monkeypatch) -> None:
    from orchestrator import resolution

    calls = []
    report = ProbeReport(gpus=[GpuInfo("NVIDIA A", 8, 2)], min_free_vram_gb=5)

    def probe() -> gm.SharedMemoryReport:
        calls.append(True)
        return gm.SharedMemoryReport((adapter("NVIDIA A", 23.5),))

    monkeypatch.setattr(resolution, "probe_shared_gpu_memory", probe)
    snapshot = hardware_from_report(report, available_ram_gib=64)
    assert calls == [True]
    assert snapshot.devices[0].shared_system_memory_gib == 23.5
    assert snapshot.devices[0].free_vram_gib == 5
    unknown = hardware_from_report(report, available_ram_gib=64, obtain_shared_memory=False)
    assert calls == [True]
    assert unknown.devices[0].shared_system_memory_gib is None
    assert "not requested" in unknown.devices[0].shared_system_memory_unknown_reason
    hardware_from_report(ProbeReport(), available_ram_gib=64)
    assert calls == [True]


def test_hardware_adaptation_injected_report_matches_reversed_devices() -> None:
    report = ProbeReport(gpus=[GpuInfo("A", 8, 2), GpuInfo("B", 16, 2)])
    result = hardware_from_report(report, available_ram_gib=32,
                                  shared_memory_report=gm.SharedMemoryReport((
                                      adapter("B", 31), adapter("A", 12))))
    assert [d.shared_system_memory_gib for d in result.devices] == [12, 31]
    assert [d.free_vram_gib for d in result.devices] == [6, 14]


@pytest.mark.parametrize("legacy_count", [1, 2])
def test_hardware_adaptation_preserves_actual_l4_invariant_capacity(legacy_count: int) -> None:
    report = ProbeReport(gpus=[GpuInfo("NVIDIA L4", 24, 2) for _ in range(legacy_count)],
                         min_free_vram_gb=22)
    shared = gm.SharedMemoryReport((gm.AdapterMemory("NVIDIA L4", 8259379200, 0x10DE),) * 2)
    snapshot = hardware_from_report(report, available_ram_gib=16, shared_memory_report=shared)
    assert len(snapshot.devices) == legacy_count
    for device in snapshot.devices:
        assert device.shared_system_memory_gib == 8259379200 / 1024**3
        assert device.shared_system_memory_unknown_reason is None
        assert device.free_vram_gib == 22


def test_facade_budget_available_when_no_pipeline_eligible() -> None:
    catalog = PipelineCatalog([replace(pipeline("blocked"), adapter_available=False)])
    facade = ConfigurationFacade(catalog)
    snapshot = HardwareSnapshot((GPUDevice("cuda:0", 8, 7, shared_system_memory_gib=32),), 32)
    draft = config(resources={"game_vram_reserve_gib": 1, "game_ram_reserve_gib": 4,
                              "vram_safety_margin_fraction": 0.25})
    assert not facade.preview_configuration(draft, snapshot).feasible
    description = facade.describe_hardware(snapshot, draft.to_dict())
    assert description["selection"] == "resource_preview"
    assert description["resolution_error"]["code"] == "NO_ELIGIBLE_PIPELINE"
    assert description["selected_device_id"] == "cuda:0"
    assert description["budget"]["ai_vram_gib"] == 4
    assert description["budget"]["ai_ram_gib"] == 28
    device = description["devices"][0]
    assert device["total_gpu_memory_capacity_gib"] == 40
    assert device["dedicated_used_gib"] == 1
    assert device["shared_system_memory_unknown_reason"] is None
    assert "not equivalent" in description["memory_explanation"]
    json.dumps(description, allow_nan=False)


def test_preview_auto_max_budget_ties_and_explicit_cpu_gpu() -> None:
    facade = ConfigurationFacade(PipelineCatalog([], capabilities={"agentic": True}))
    snapshot = HardwareSnapshot((GPUDevice("cuda:2", 24, 4), GPUDevice("cuda:1", 8, 7),
                                 GPUDevice("cuda:0", 8, 7)), 32)
    auto = facade.describe_hardware(snapshot, config())
    assert auto["selected_device_id"] == "cuda:0"
    assert auto["devices"][0]["total_gpu_memory_capacity_gib"] is None
    assert auto["devices"][0]["shared_system_memory_unknown_reason"]
    for choice in ("cpu", "cuda:2"):
        view = facade.describe_hardware(snapshot, config(resources={"device": choice}))
        assert view["selected_device_id"] == choice
    with pytest.raises(ResolutionError, match="Unknown device"):
        facade.describe_hardware(snapshot, config(resources={"device": "cuda:99"}))
    cpu = facade.describe_hardware(HardwareSnapshot(available_ram_gib=16), config())
    assert cpu["selected_device_id"] == "cpu"
    assert cpu["budget"]["ai_vram_gib"] == 0


def test_feasible_preview_matches_actual_resolver_not_max_budget_heuristic() -> None:
    catalog = PipelineCatalog([pipeline("text", vram=1)])
    facade = ConfigurationFacade(catalog)
    snapshot = HardwareSnapshot((GPUDevice("cuda:1", 24, 24), GPUDevice("cuda:0", 8, 8)), 32)
    resolved = resolve_configuration(config(), snapshot, catalog)
    view = facade.describe_hardware(snapshot, config())
    assert resolved.budget.device_id == "cuda:0"  # Equal portfolio => stable device ID.
    assert view["budget"] == resolved.budget.to_dict()
    assert view["selection"] == "resolved_portfolio"
    assert view["resolution_error"] is None


def test_shared_capacity_never_makes_unfitting_pipeline_fit() -> None:
    catalog = PipelineCatalog([pipeline("too-large", vram=9)])
    base = GPUDevice("cuda:0", 8, 8)
    for device in (base, replace(base, shared_system_memory_gib=1024)):
        snapshot = HardwareSnapshot((device,), 32)
        # Over-budget portfolios resolve as an explicit best-effort fallback;
        # shared system memory must never be credited as dedicated VRAM.
        result = resolve_configuration(config(), snapshot, catalog)
        assert result.budget.ai_vram_gib == 8
        assert result.accounting.scheduled_peak_vram_gib > result.budget.ai_vram_gib
        assert any("No complete portfolio fits" in w for w in result.warnings)
        view = ConfigurationFacade(catalog).describe_hardware(snapshot, config())
        assert view["budget"]["ai_vram_gib"] == 8


def test_facade_reuses_game_attribution_reserve_and_margin() -> None:
    snapshot = HardwareSnapshot((GPUDevice("cuda:0", 20, 16, game_vram_used_gib=3),), 32)
    view = ConfigurationFacade(PipelineCatalog([])).describe_hardware(snapshot, config(resources={
        "game_vram_reserve_gib": 5, "vram_safety_margin_fraction": 0.1,
    }))
    assert view["budget"]["unconsumed_game_vram_reserve_gib"] == 2
    assert view["budget"]["safety_margin_gib"] == 2
    assert view["budget"]["ai_vram_gib"] == 12