"""resources.vram_caps: a per-capability VRAM ceiling for placement-aware models."""
from __future__ import annotations

import pytest

from orchestrator.config import ConfigurationError, OrchestratorConfig, ResourceConfig


def test_vram_caps_defaults_to_empty():
    assert ResourceConfig().vram_caps == {}


def test_vram_caps_accepts_known_capabilities_and_round_trips():
    config = OrchestratorConfig.from_dict({"resources": {"vram_caps": {"agentic": 12.0}}})
    assert config.resources.vram_caps == {"agentic": 12.0}
    assert OrchestratorConfig.from_dict(config.to_dict()).resources.vram_caps == {"agentic": 12.0}


def test_vram_caps_rejects_unknown_capability():
    with pytest.raises(ConfigurationError):
        ResourceConfig(vram_caps={"not_a_role": 4.0})


@pytest.mark.parametrize("value", [-1.0, float("nan"), "12", True])
def test_vram_caps_rejects_invalid_values(value):
    with pytest.raises(ConfigurationError):
        ResourceConfig(vram_caps={"agentic": value})


def test_placed_respects_cap():
    from orchestrator import resolution

    class Placement:
        def __init__(self):
            self.seen = []

        def plan(self, allotted):
            self.seen.append(allotted)

            class Plan:
                vram_gib = min(allotted, 15.0)
                ram_gib = 0.0

                def summary(self):
                    return {}

            return Plan()

    from dataclasses import dataclass

    @dataclass(frozen=True)
    class Fake:
        placement: object
        peak_vram_gib: float
        resident_vram_gib: float
        peak_ram_gib: float
        resident_ram_gib: float
        adapter_options: dict
        workload_limits: dict

    pipeline = Fake(Placement(), 0.0, 0.0, 0.0, 0.0, {}, {})
    capped = resolution._placed(pipeline, 20.0, 12.0)
    assert capped.adapter_options["vram_budget_gib"] == pytest.approx(12.0 - resolution.PLACEMENT_HEADROOM_GIB)
    uncapped = resolution._placed(pipeline, 20.0, None)
    assert uncapped.adapter_options["vram_budget_gib"] == pytest.approx(20.0 - resolution.PLACEMENT_HEADROOM_GIB)
