"""The timeline every service run writes into its log, and how it is printed."""

from __future__ import annotations

import asyncio
import logging

import pytest

from orchestrator import service_log, timeline
from orchestrator.paths import logs_dir
from orchestrator.service_protocol import JobSpec
from test_service_visual import finish, runtime

LOG = """\
2026-12-22 17:39:00,000 INFO __main__: timeline {"event": "queued", "job": "a", "ref": "max-mesh"}
2026-12-22 17:39:00,000 INFO __main__: timeline {"event": "wait", "job": "a", "reason": "dependency"}
2026-12-22 17:39:01,000 INFO __main__: Admitted blocking job a (image)
2026-12-22 17:39:10,000 INFO __main__: timeline {"event": "wait", "job": "a", "reason": "resources", "resource": "ram"}
2026-12-22 17:39:12,000 INFO __main__: timeline {"event": "start", "job": "a"}
2026-12-22 17:39:12,000 INFO orchestrator.admission: timeline {"event": "unload", "role": "agentic"}
2026-12-22 17:39:12,000 INFO orchestrator.admission: timeline {"event": "load", "role": "image_to_3d"}
2026-12-22 17:39:20,000 INFO orchestrator.admission: timeline {"event": "loaded", "role": "image_to_3d"}
2026-12-22 17:39:20,000 INFO __main__: timeline {"event": "ready", "job": "a"}
2026-12-22 17:39:50,500 INFO __main__: timeline {"event": "end", "job": "a", "state": "succeeded"}
2026-12-22 17:39:51,000 INFO __main__: timeline {broken
2026-12-22 17:39:52,000 INFO __main__: timeline {"event": "queued", "job": "b", "role": "tts"}
2026-12-22 17:40:00,000 INFO __main__: timeline {"event": "end", "job": "b", "state": "cancelled"}
"""


def test_a_log_becomes_rows_with_waits_loads_and_run_times():
    mesh, unload, load, speech = timeline.read(LOG.splitlines())
    assert (mesh.name, mesh.state) == ("max-mesh", "succeeded")
    assert mesh.waits == {"queued": 0, "dependency": 10, "resources ram": 2}
    assert (mesh.seconds("load"), mesh.seconds("run")) == (8, 30.5)
    assert (load.name, load.seconds("load"), load.state) == ("load image_to_3d", 8, "done")
    assert (unload.name, speech.name, speech.state) == ("unload agentic", "tts b", "cancelled")

    text = timeline.render([mesh, unload, load, speech], width=60)
    assert "17:39:00, 60 s" in text.splitlines()[0]
    row = next(line for line in text.splitlines() if line.startswith("max-mesh"))
    assert row.split("|")[1].startswith("." * 12 + "~" * 8 + "#" * 30)
    assert row.endswith("dependency 10s, resources ram 2s")
    assert timeline.render([]) == "No timeline in this log."


def test_every_job_records_its_steps_but_never_its_prompt(caplog):
    async def run() -> None:
        service = runtime()
        service.loop = asyncio.get_running_loop()
        service.start_scheduler()
        try:
            for bad in (False, True):
                service.facade.bad_output = bad
                service.submit(JobSpec.parse({"kind": "image", "priority": "blocking",
                                              "text": "secret portrait", "seed": 7}))
                await service.idle(2)
        finally:
            await finish(service)

    with caplog.at_level(logging.INFO):
        asyncio.run(run())
    lines = [f"2026-12-22 17:39:00,000 {r.getMessage()}" for r in caplog.records
             if r.getMessage().startswith(service_log.MARK)]
    good, bad = timeline.read(lines)
    assert (good.state, bad.state) == ("succeeded", "failed")
    for row in (good, bad):
        kinds = [kind for kind, _, _ in row.spans]
        assert (kinds[0], kinds[-2:]) == ("wait", ["load", "run"])
    assert "secret" not in "".join(lines)


def test_only_the_newest_service_logs_are_kept(monkeypatch, tmp_path):
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    folder = logs_dir()
    for index in range(25):
        (folder / f"service-20260101-0000{index:02}.log").touch()
    (folder / "other.log").touch()
    new = service_log.new_log_path()
    new.touch()
    kept = sorted(path.name for path in folder.glob("service-*.log"))
    assert len(kept) == service_log.KEEP_LOGS and new.name in kept
    assert kept[0] == "service-20260101-000006.log" and (folder / "other.log").exists()


def test_printing_the_newest_log(monkeypatch, tmp_path, capsys):
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    assert timeline.main([]) == 1
    (logs_dir() / "service-20261222-173900.log").write_text(LOG, encoding="utf-8")
    capsys.readouterr()
    assert timeline.main([]) == 0
    assert "max-mesh" in capsys.readouterr().out
