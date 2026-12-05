"""Does llama-server b13007 bound thinking per request? (Qwen4, orchestrator flags)

    python src/budget_probe.py

Sends a reasoning-heavy prompt with reasoning low/high and each candidate request
field (``thinking_budget_tokens``, ``reasoning_budget_tokens``) at a small budget,
and records reasoning tokens, answer, finish reason and latency.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from probe import HIGH, MMPROJ, OFF, PORT, QWEN, RESULTS, Server, post  # noqa: E402

LOW = {**HIGH, "chat_template_kwargs": {"reasoning_effort": "low", "enable_thinking": True}}
PROMPT = [{"role": "user", "content": "How many integers n with 1 <= n <= 60 make n*n + n + 41 "
                                      "a prime number? Answer with one number."}]


def run(name: str, params: dict, **extra: object) -> dict:
    response = post("/v1/chat/completions", {"messages": PROMPT, "max_tokens": 1500,
                                             **params, **extra})
    if "choices" not in response:
        return {"name": name, **response}
    message = response["choices"][0]["message"]
    usage = response.get("usage", {})
    result = {"name": name, "finish": response["choices"][0].get("finish_reason"),
              "completion_tokens": usage.get("completion_tokens"),
              "reasoning_chars": len(message.get("reasoning_content") or ""),
              "content": (message.get("content") or "")[:200],
              "wall_s": response.get("_wall_s")}
    print(json.dumps(result), flush=True)
    return result


def main() -> None:
    RESULTS.mkdir(exist_ok=True)
    command = ["-m", str(QWEN), "--port", str(PORT), "-ngl", "99", "-c", "32768", "-np", "1",
               "--reasoning-format", "deepseek", "--cache-ram", "1024", "--ctx-checkpoints",
               "8", "--host", "127.0.0.1", "--jinja", "--fit", "off", "--n-cpu-moe", "20",
               "--override-tensor", "per_layer_token_embd=CPU", "--mmproj", str(MMPROJ),
               "--image-max-tokens", "2048"]
    rows = []
    with Server(command, RESULTS / "budget.log") as server:
        server.wait_healthy()
        rows.append(run("off", OFF))
        for mode, params in (("low", LOW), ("high", HIGH)):
            rows.append(run(f"{mode}", params))
            rows.append(run(f"{mode}_thinking_budget_256", params, thinking_budget_tokens=256))
            rows.append(run(f"{mode}_reasoning_budget_256", params, reasoning_budget_tokens=256))
            rows.append(run(f"{mode}_reasoning_budget_256_msg", params,
                            reasoning_budget_tokens=256,
                            reasoning_budget_message=" Budget reached; answer now."))
    (RESULTS / "budget.json").write_text(json.dumps(rows, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
