"""Text-only LLM-to-LLM interviews through the current production service.

The player is topic-guided, not an unconstrained role simulator. Invalid player
facts contaminate a case rather than silently counting against the interviewer.
No audio imports, provisioning, inference-output execution, or LLM judging.
"""

from __future__ import annotations

import argparse
from collections import Counter
from collections.abc import Mapping
from dataclasses import fields, is_dataclass
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import time
from typing import Any

import jsonschema

from comparison_prompts import SCENARIOS
from orchestrator.catalog import Catalog
from orchestrator.client import ServiceClient
from orchestrator.hosts.text import TextHost
from orchestrator.store import ModelStore

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools"))
from probe_interview_tools import InterviewTools  # noqa: E402

PLAYER_ID = "granite-4.2-8b-q4km"
MODEL_IDS = (PLAYER_ID, "k2-horizon-7b-q4km")
PLAYER_PROMPT = Path(__file__).with_name("quality_player_prompt.txt")
PLAYER_SCHEMA = {
    "type": "object", "properties": {"reply": {"type": "string", "minLength": 1}},
    "required": ["reply"], "additionalProperties": False,
}


def plain(value: Any) -> Any:
    """Detach immutable public result snapshots without losing evidence."""
    if is_dataclass(value) and not isinstance(value, type):
        return {f.name: plain(getattr(value, f.name)) for f in fields(value)}
    if isinstance(value, Mapping):
        return {key: plain(item) for key, item in value.items()}
    if isinstance(value, (list, tuple)):
        return [plain(item) for item in value]
    return value


def save(path: Path, data: Any) -> None:
    path.write_text(json.dumps(plain(data), indent=2, ensure_ascii=False) + "\n",
                    encoding="utf-8")


def checks(recorded: dict[str, str], facts: dict[str, str], keywords: list[str]) -> dict:
    style = recorded.get("style", "").casefold()
    return {
        "username": recorded.get("username", "").casefold() == facts["username"].casefold(),
        "ai_name": recorded.get("ai_name", "").casefold() == facts["ai_name"].casefold(),
        "style_details": all(word.casefold() in style for word in keywords),
        "style_verbatim": recorded.get("style", "") == facts["style"],
    }


def player_turn(
    host: TextHost, dialogue: list[dict], facts: dict[str, str], topic: str, seed: int,
) -> tuple[str, dict]:
    # A quoted transcript avoids inversion of assistant/user identity in the simulator.
    messages = [
        {"role": "system", "content": PLAYER_PROMPT.read_text(encoding="utf-8")},
        {"role": "user", "content": json.dumps({
            "human_facts": facts, "topic_to_answer": topic, "dialogue": dialogue,
        }, ensure_ascii=False)},
    ]
    payload = host._payload(messages, max_tokens=256, temperature=0.4)
    payload.update(seed=seed, response_format={"type": "json_schema", "json_schema": {
        "name": "player", "schema": PLAYER_SCHEMA, "strict": True,
    }})
    response = host._post("/v1/chat/completions", payload)
    evidence = {"request": payload, "response": response, "valid": False}
    try:
        choice = response["choices"][0]
        data = json.loads(choice["message"]["content"])
        jsonschema.validate(data, PLAYER_SCHEMA)
        reply = data["reply"].strip()
        required = {"username": f"My name is {facts['username']}",
                    "ai_name": f"Your name is {facts['ai_name']}", "style": facts["style"]}
        valid = choice.get("finish_reason") != "length" and (
            required[topic].casefold() in reply.casefold()
            and f"my name is {facts['ai_name']}".casefold() not in reply.casefold()
            and "echocradle" not in reply.casefold()
        )
        for pattern, field in ((r"my name is ([\w-]+)", "username"),
                               (r"your name is ([\w-]+)", "ai_name")):
            for name in re.findall(pattern, reply, flags=re.IGNORECASE):
                valid = valid and name.casefold() == facts[field].casefold()
        if topic != "style" and any(w in reply.casefold() for w in ("world", "style", "setting")):
            valid = valid and facts["style"].casefold() in reply.casefold()
        evidence.update(valid=valid, reply=reply, topic=topic)
        return reply, evidence
    except (KeyError, IndexError, TypeError, ValueError, jsonschema.ValidationError) as exc:
        evidence["error"] = str(exc)
        return "", evidence


def run_case(
    client: ServiceClient, player: TextHost, config: dict, scenario: dict, seed: int,
    max_turns: int, path: Path,
) -> dict:
    facts = {"username": scenario["name"], "style": scenario["style"],
             "ai_name": scenario["ai_name"]}
    registry = InterviewTools(config)
    history: list[dict] = []
    dialogue: list[dict] = []
    report: dict[str, Any] = {
        "facts": facts, "turns": [], "player_turns": [], "error": None,
        "contaminated": False,
    }
    start = time.monotonic()
    try:
        for turn in range(max_turns):
            request = registry.messages(history[-2 * config["generation"]["historyPairs"]:])
            before = dict(registry.recorded)
            t0 = time.monotonic()
            result = client.stream_chat_with_tools(
                request, registry, max_tokens=config["generation"]["maxTokens"],
                temperature=config["generation"]["temperature"], timeout=120,
            )
            report["turns"].append({
                "request": request, "result": plain(result), "before": before,
                "recorded": dict(registry.recorded), "seconds": time.monotonic() - t0,
            })
            save(path, report)
            history.append({"role": "assistant", "content": result.text})
            dialogue.append({"speaker": "companion", "text": result.text})
            if result.state != "succeeded":
                raise RuntimeError(f"Interviewer terminal state: {result.state}")
            # Supply all three topics before stopping: hallucinated completion
            # must not prevent the actual player from speaking their preferences.
            if (turn >= 3 and not registry.missing()) or turn + 1 == max_turns:
                break
            topic = ("username", "style", "ai_name")[turn] if turn < 3 else registry.missing()[0]
            reply, evidence = player_turn(player, dialogue, facts, topic, seed + turn)
            report["player_turns"].append(evidence)
            if not evidence["valid"]:
                report["contaminated"] = True
                break
            history.append({"role": "user", "content": reply})
            dialogue.append({"speaker": "human", "text": reply})
    except Exception as exc:
        report["error"] = {"type": type(exc).__name__, "message": str(exc)}
    report.update(recorded=registry.recorded, dialogue=dialogue,
                  seconds=time.monotonic() - start, complete=not registry.missing(),
                  checks=checks(registry.recorded, facts, scenario["keywords"]))
    report["passed"] = (report["complete"] and not report["contaminated"]
                        and report["error"] is None
                        and all(report["checks"][k] for k in ("username", "ai_name", "style_details")))
    texts = [t["result"]["text"] for t in report["turns"]]
    report["exact_repeats"] = sum(n - 1 for text, n in Counter(texts).items() if text)
    save(path, report)
    return report


def aggregate(cases: list[dict]) -> dict:
    valid = [c for c in cases if not c["contaminated"] and c["error"] is None]
    return {
        "attempts": len(cases), "valid": len(valid),
        "contaminated": sum(c["contaminated"] for c in cases),
        "errors": sum(c["error"] is not None for c in cases),
        "complete": sum(c["complete"] for c in valid),
        "passed": sum(c["passed"] for c in valid),
        "checks": {k: sum(c["checks"][k] for c in valid)
                   for k in ("username", "ai_name", "style_details", "style_verbatim")},
        "tool_calls": sum(len(t["result"]["calls"]) for c in cases for t in c["turns"]),
        "exact_repeats": sum(c["exact_repeats"] for c in cases),
        "assistant_turns": sum(len(c["turns"]) for c in cases),
        "seconds": sum(c["seconds"] for c in cases),
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--cases", type=int, default=10)
    parser.add_argument("--repeats", type=int, default=1)
    parser.add_argument("--max-turns", type=int, default=8)
    args = parser.parse_args()
    if not 1 <= args.cases <= len(SCENARIOS) or args.repeats < 1 or args.max_turns < 2:
        parser.error("Invalid case/repetition/turn count")
    args.out.mkdir(parents=True, exist_ok=True)
    if any(args.out.iterdir()):
        parser.error("Output directory must be empty")
    config_path = ROOT / "Unity/Assets/Data/Interview.json"
    config = json.loads(config_path.read_text(encoding="utf-8"))
    catalog, store = Catalog.default(), ModelStore()
    for model_id in MODEL_IDS:
        if store.installed(catalog.get(model_id)) is None:
            parser.error(f"Model not cached: {model_id}; downloads are forbidden")
    player_model = store.installed(catalog.get(PLAYER_ID))
    assert player_model is not None
    player = TextHost(port=8081)
    if not any(player.binary_dir.rglob(player.runtime.executable)):
        parser.error("Runtime not cached; downloads are forbidden")
    summary: dict[str, Any] = {
        "audio": False, "player_model": PLAYER_ID, "player_policy": "LLM topic-guided",
        "runtime": player.runtime.version, "generation": config["generation"],
        "context": 4096, "interviewer_seed": "not exposed by service",
        "git_commit": subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip(),
        "production_config_sha256": hashlib.sha256(config_path.read_bytes()).hexdigest(),
        "player_prompt_sha256": hashlib.sha256(PLAYER_PROMPT.read_bytes()).hexdigest(),
        "model_descriptors": {m: catalog.get(m).to_dict() for m in MODEL_IDS},
        "models": {},
    }
    try:
        player.load(player_model)
        for repeat in range(args.repeats):
            for model_id in MODEL_IDS if repeat % 2 == 0 else MODEL_IDS[::-1]:
                with ServiceClient.start_owned(profile="text", text_model=model_id) as client:
                    summary.setdefault("capabilities", {})[model_id] = plain(client.capabilities())
                    cases = summary["models"].setdefault(model_id, {"cases": []})["cases"]
                    for index, scenario in enumerate(SCENARIOS[:args.cases]):
                        path = args.out / f"{model_id}_r{repeat + 1}_{index + 1:02d}.json"
                        case = run_case(client, player, config, scenario,
                                        7100 + repeat * 10000 + index * 100,
                                        args.max_turns, path)
                        cases.append(case)
                        summary["models"][model_id]["aggregate"] = aggregate(cases)
                        save(args.out / "summary.json", summary)
                        print(f"{model_id} r{repeat + 1} case{index + 1}: "
                              f"passed={case['passed']} contaminated={case['contaminated']} "
                              f"checks={case['checks']} turns={len(case['turns'])}", flush=True)
    finally:
        player.unload()
        save(args.out / "summary.json", summary)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())