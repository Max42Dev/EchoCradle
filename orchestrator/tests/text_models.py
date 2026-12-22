"""Small plain text models as test data (the shipped catalog has only Qwen4)."""

import json
from pathlib import Path

from orchestrator.catalog import Catalog, Modality, ModelDescriptor

_DATA = json.loads(Path(__file__).with_name("text_models.json").read_text(encoding="utf-8"))
SMALL = {entry["id"]: ModelDescriptor.from_dict(entry) for entry in _DATA["models"]}


def small_catalog() -> Catalog:
    """The shipped speech models with the small text models, Granite 8B preferred."""
    shipped = Catalog.default()
    return Catalog([*SMALL.values(), *(m for m in shipped if m.modality is not Modality.TEXT)],
                   preferred_models={
                       Modality.TEXT: "granite-4.2-8b-q4km",
                       **{m: shipped.preferred_model_id(m) for m in (Modality.TTS, Modality.STT)}})
