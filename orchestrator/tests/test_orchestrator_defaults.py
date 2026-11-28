"""Public no-ID flows with mocked hosts/store: no weights, devices or network."""

from __future__ import annotations

from unittest.mock import Mock

import pytest

from orchestrator import ModelOrchestrator, Modality
from orchestrator.catalog import Catalog
from orchestrator.config import ConfigurationError
from test_startup_orchestrator import factory, mo


def test_public_chat_speech_and_transcription_need_no_ids(mo, tmp_path) -> None:
    messages = [{"role": "user", "content": "Hello"}]
    mo.text.chat.return_value = "Hello there."
    mo.stt.transcribe_stream.return_value = "Hello there."
    with mo:
        assert mo.chat(messages) == "Hello there."
        mo.speak("Hello there.", tmp_path / "reply.wav")
        assert mo.transcribe(tmp_path / "reply.wav") == "Hello there."
        assert mo.text.loaded_model_id == "text-fixture"
        assert mo.tts.loaded_model_id == "voice-fixture"
        assert mo.tts.speaker_id == 7
        assert mo.stt.loaded_model_id == "ears-fixture"
        mo.tts.synthesize.assert_called_once_with("Hello there.", tmp_path / "reply.wav")
    for host in mo._hosts.values():
        host.unload.assert_called_once()


def test_public_streaming_and_listening_need_no_ids(mo, tmp_path) -> None:
    mo.text.stream_chat.return_value = iter(["Hello", " there."])
    mo.text.stream_chat_with_tools.side_effect = (
        lambda messages, registry, **kwargs: (kwargs["on_text"]("Hello") or "Hello", [])
    )
    mo.tts.stream_sentences.return_value = iter([])
    mo.stt.transcribe_mic.return_value = "recorded"
    mo.stt.listen.return_value = "continuous"
    assert list(mo.stream_chat([])) == ["Hello", " there."]
    seen: list[str] = []
    assert mo.stream_chat_with_tools([], Mock(), on_text=seen.append) == ("Hello", [])
    assert seen == ["Hello"]  # callback ran synchronously before returning
    assert list(mo.speak_stream(iter(["Hello."]), tmp_path)) == []
    mo.speak_streaming("Hello.", tmp_path)
    assert mo.tts.speaker_id == 7
    assert mo.listen(Mock()) == "recorded"
    assert mo.listen_continuous(Mock()) == "continuous"
    for host in mo._hosts.values():
        host.load.assert_called_once()


def test_fixed_selection_is_reused_and_overrides_rejected(mo) -> None:
    messages = [{"role": "user", "content": "Hello"}]
    mo.text.chat.return_value = "Hello there."
    mo.text.stream_chat.return_value = iter(["Hello there."])
    assert mo.chat(messages) == "Hello there."
    assert list(mo.stream_chat(messages)) == ["Hello there."]
    assert mo.text.loaded_model_id == "text-fixture"
    mo.text.load.assert_called_once()
    with pytest.raises(ConfigurationError, match="Per-call"):
        mo.chat(messages, model_id="other")
    mo.ensure_model(Modality.TEXT)
    assert mo.text.loaded_model_id == "text-fixture"


def test_voice_override_persists_without_reselection(mo, tmp_path) -> None:
    mo.speak("Hello.", tmp_path / "one.wav", speaker_id=9)
    mo.speak("Again.", tmp_path / "two.wav")
    assert mo.tts.speaker_id == 9
    with pytest.raises(TypeError):
        mo.ensure_model(Modality.TTS, model_id="other")
    mo.ensure_model(Modality.TTS)
    assert mo.tts.speaker_id == 9


def test_empty_custom_catalog_is_not_replaced_by_shipped_catalog(monkeypatch, tmp_path) -> None:
    import orchestrator.orchestrator as module

    monkeypatch.setattr(module, "ModelStore", Mock())
    catalog = Catalog([])
    from orchestrator.pipelines import PipelineCatalog
    from orchestrator.resolution import HardwareSnapshot

    from orchestrator.resolution import ResolutionError

    # The shipped inventory now resolves; an empty custom one must not fall back to it.
    with pytest.raises(ResolutionError) as error:
        ModelOrchestrator(catalog=catalog, report=HardwareSnapshot(available_ram_gib=16),
                          pipeline_catalog=PipelineCatalog([]), store=Mock(), hosts={},
                          resolved_path=tmp_path / "resolved.json")
    assert error.value.code == "UNSUPPORTED_CAPABILITY"
    assert not (tmp_path / "resolved.json").exists()
    module.ModelStore.assert_not_called()


def test_invalid_catalog_voice_falls_back_to_zero(mo, tmp_path) -> None:
    mo.catalog.get("voice-fixture").params["speaker_id"] = 100
    mo.speak("Hello.", tmp_path / "reply.wav")
    assert mo.tts.speaker_id == 0