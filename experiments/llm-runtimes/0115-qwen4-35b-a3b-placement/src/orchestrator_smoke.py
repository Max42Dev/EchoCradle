"""Load Qwen4 through the orchestrator's TextHost with the resolved split and smoke it."""
from __future__ import annotations

import ctypes
import subprocess
import time

from orchestrator.catalog import Catalog
from orchestrator.deployment import RuntimeAssets
from orchestrator.hosts.text import TextHost
from orchestrator.runtimes import RuntimeCatalog
from orchestrator.store import ModelStore


class _Mem(ctypes.Structure):
    _fields_ = [("dwLength", ctypes.c_ulong), ("dwMemoryLoad", ctypes.c_ulong),
                ("ullTotalPhys", ctypes.c_ulonglong), ("ullAvailPhys", ctypes.c_ulonglong),
                ("a", ctypes.c_ulonglong), ("b", ctypes.c_ulonglong), ("c", ctypes.c_ulonglong),
                ("d", ctypes.c_ulonglong), ("e", ctypes.c_ulonglong)]


def avail_gib() -> float:
    m = _Mem(); m.dwLength = ctypes.sizeof(m)
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(m))
    return m.ullAvailPhys / 2**30


def vram_gib() -> float:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                         capture_output=True, text=True).stdout
    return int(out.strip().splitlines()[0]) / 1024


model = Catalog.default().get("qwen4-35b-a3b-ud-q4kxl")
store = ModelStore()
runtime = RuntimeCatalog.default().get("llama.cpp")
installed = store.installed(model)
host = TextHost(runtime=runtime, binary_dir=RuntimeAssets(store, RuntimeCatalog.default()).path(runtime),
                context=model.params["context"], provision_on_load=False, main_gpu=0,
                placement=model.placement, vram_budget_gib=15.38)
print("plan", model.placement.plan(15.38))
before_ram, before_vram = avail_gib(), vram_gib()
t = time.time()
host.load(installed)
print(f"load {time.time() - t:.1f}s  vram +{vram_gib() - before_vram:.2f} GiB  "
      f"avail RAM {before_ram:.2f} -> {avail_gib():.2f} GiB")
try:
    for reasoning in ("off", "high"):
        t = time.time()
        reply = host.chat([{"role": "user", "content": "What is 17 + 21? Answer with the number."}],
                          max_tokens=2048, reasoning=reasoning)
        print(f"reasoning={reasoning}: {reply!r} in {time.time() - t:.1f}s")
    print(f"avail RAM after chats {avail_gib():.2f} GiB, vram used {vram_gib():.2f} GiB")
finally:
    host.unload()
