"""Per-model text parameters: context window, reasoning control and sampling.

One request interface works for every text model: a call names a reasoning mode
(``off`` | ``low`` | ``high``) and optionally the context window it needs. The
catalog declares, per model, how that maps onto the model's chat template and
which sampling set to use::

    "params": {
        "context": 8192,              # n_ctx at load; the window when a call names none
        "max_context": 16384,         # largest window a call may request
        "reasoning": {"control": "enable_thinking"},
        "sampling": {"off": {"temperature": 0.7, "top_p": 0.8},
                     "on": {"temperature": 0.6, "top_p": 0.95}},
        "chat_template_kwargs": {...} # static template options (never reasoning)
    }

Reasoning controls:

* ``reasoning_effort`` -- ``chat_template_kwargs.reasoning_effort`` gets the mode
  verbatim (``off``/``low``/``high``) and ``enable_thinking`` agrees with it:
  llama-server injects ``enable_thinking=true`` otherwise, and Qwen4's template
  rejects that next to ``reasoning_effort=off`` (exp. 0115, HTTP 500).
* ``enable_thinking`` -- ``chat_template_kwargs.enable_thinking`` is ``False`` for
  ``off`` and ``True`` for ``low``/``high`` (no gradation).
* ``none`` -- the model does not reason; the mode is accepted and ignored.

Sampling: ``on`` applies to ``low``/``high`` (falling back to ``off``), ``off``
otherwise. An explicit request temperature overrides the set's temperature; the
other sampling values always come from the catalog. Without any temperature the
host uses :data:`DEFAULT_TEMPERATURE`.
"""

from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Any, Mapping

REASONING_MODES = ("off", "low", "high")
REASONING_CONTROLS = ("reasoning_effort", "enable_thinking", "none")
#: OpenAI-compatible and llama.cpp sampling fields a catalog set may carry.
SAMPLING_KEYS = frozenset({
    "temperature", "top_p", "top_k", "min_p", "presence_penalty", "frequency_penalty",
    "repeat_penalty",
})
DEFAULT_TEMPERATURE = 0.7
DEFAULT_CONTEXT = 4096
#: Protocol bounds of a requested context window (tokens).
CONTEXT_FLOOR = 512
CONTEXT_CEILING = 1 << 20
_PARAM_KEYS = frozenset({"context", "max_context", "reasoning", "sampling",
                         "chat_template_kwargs"})
_RESERVED_TEMPLATE_KEYS = frozenset({"enable_thinking", "reasoning_effort"})


def _window(value: Any, name: str) -> int:
    if type(value) is not int or not CONTEXT_FLOOR <= value <= CONTEXT_CEILING:
        raise ValueError(f"{name} must be an integer in {CONTEXT_FLOOR}..{CONTEXT_CEILING}")
    return value


def _sampling_set(value: Any, name: str) -> dict[str, float | int]:
    if not isinstance(value, dict) or set(value) - SAMPLING_KEYS:
        raise ValueError(f"sampling.{name} allows only {sorted(SAMPLING_KEYS)}")
    for key, number in value.items():
        if (type(number) not in (int, float) or not math.isfinite(number)
                or (key == "top_k" and type(number) is not int)):
            raise ValueError(f"sampling.{name}.{key} must be a finite number")
    return dict(value)


@dataclass(frozen=True)
class TextModelParams:
    """Validated text-model ``params`` from the catalog."""

    context: int = DEFAULT_CONTEXT
    max_context: int = DEFAULT_CONTEXT
    reasoning_control: str = "none"
    sampling_off: Mapping[str, float | int] = field(default_factory=dict)
    sampling_on: Mapping[str, float | int] = field(default_factory=dict)
    chat_template_kwargs: Mapping[str, Any] = field(default_factory=dict)

    @classmethod
    def parse(cls, params: Mapping[str, Any]) -> TextModelParams:
        """Reject unknown keys and malformed values (raises ``ValueError``)."""
        unknown = set(params) - _PARAM_KEYS
        if unknown:
            raise ValueError(f"unknown text model params: {sorted(unknown)}")
        context = _window(params.get("context", DEFAULT_CONTEXT), "context")
        maximum = _window(params.get("max_context", context), "max_context")
        if maximum < context:
            raise ValueError("max_context must be at least context")
        reasoning = params.get("reasoning", {"control": "none"})
        if (not isinstance(reasoning, dict) or set(reasoning) != {"control"}
                or reasoning["control"] not in REASONING_CONTROLS):
            raise ValueError(f"reasoning must be {{'control': one of {REASONING_CONTROLS}}}")
        sampling = params.get("sampling", {})
        if not isinstance(sampling, dict) or set(sampling) - {"off", "on"}:
            raise ValueError("sampling may only hold 'off' and 'on' sets")
        if reasoning["control"] == "none" and "on" in sampling:
            raise ValueError("a model without reasoning has no 'on' sampling set")
        template = params.get("chat_template_kwargs", {})
        if not isinstance(template, dict) or set(template) & _RESERVED_TEMPLATE_KEYS:
            raise ValueError("chat_template_kwargs must be an object without reasoning keys; "
                             "declare reasoning.control instead")
        return cls(
            context=context, max_context=maximum, reasoning_control=reasoning["control"],
            sampling_off=_sampling_set(sampling.get("off", {}), "off"),
            sampling_on=_sampling_set(sampling.get("on", sampling.get("off", {})), "on"),
            chat_template_kwargs=dict(template),
        )

    def template_kwargs(self, reasoning: str) -> dict[str, Any]:
        """Static template options plus the model's reasoning switch for ``reasoning``."""
        if reasoning not in REASONING_MODES:
            raise ValueError(f"reasoning must be one of {REASONING_MODES}")
        kwargs = dict(self.chat_template_kwargs)
        if self.reasoning_control == "reasoning_effort":
            kwargs["reasoning_effort"] = reasoning
            kwargs["enable_thinking"] = reasoning != "off"
        elif self.reasoning_control == "enable_thinking":
            kwargs["enable_thinking"] = reasoning != "off"
        return kwargs

    def sampling(self, reasoning: str, temperature: float | None) -> dict[str, float | int]:
        """The sampling fields for one request; an explicit temperature wins."""
        thinking = reasoning != "off" and self.reasoning_control != "none"
        chosen = dict(self.sampling_on if thinking else self.sampling_off)
        if temperature is not None:
            chosen["temperature"] = temperature
        chosen.setdefault("temperature", DEFAULT_TEMPERATURE)
        return chosen


def context_bucket(window: int, current: int, maximum: int) -> int:
    """The n_ctx to (re)start with so ``window`` fits: never below ``current``.

    Grows in powers of two (so repeated slightly larger calls do not restart each
    time), clamped to ``maximum``. The caller rejects ``window > maximum`` first.
    """
    if window <= current:
        return current
    bucket = 1 << (window - 1).bit_length()
    return max(current, min(bucket, maximum))
