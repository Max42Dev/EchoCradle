"""Dust programs, run as written: Dust is trusted (user decision, 2026-12-21).

Dust (Sandflow) answers a picture with a sand3d program. ``run`` executes it in the
build worker's Blender as ordinary Python, with no checking or restricted namespace.
Two things keep builds usable: ``random`` and NumPy's global generator are seeded with
the job seed (same picture and seed, same object), and sand3d's ``export`` is a no-op,
because the worker writes the scene-mesh contract GLB itself. A program that only
defines functions builds with the first one (the form Dust's model card shows).
"""
from __future__ import annotations

import ast
import random
import sys
from typing import Any


def strip_fence(text: str) -> str:
    """The program inside a Markdown code fence, if the model wrote one."""
    stripped = text.strip()
    if stripped.startswith("```"):
        body = stripped.split("\n", 1)[1] if "\n" in stripped else ""
        return body.rsplit("```", 1)[0]
    return text


def _entry(tree: ast.Module) -> ast.Module:
    """Programs that only define functions build with the first one."""
    defs = [node.name for node in tree.body if isinstance(node, ast.FunctionDef)]
    builds = any(isinstance(child, ast.Call) for node in tree.body
                 if not isinstance(node, (ast.FunctionDef, ast.Import, ast.ImportFrom))
                 for child in ast.walk(node))
    if defs and not builds:
        tree.body.append(ast.Expr(ast.Call(func=ast.Name(id=defs[0], ctx=ast.Load()),
                                           args=[], keywords=[])))
    return ast.fix_missing_locations(tree)


def run(source: str, *, sand3d: Any, seed: int, numpy: Any = None) -> None:
    """Execute a Dust program against ``sand3d`` (the job's fresh import)."""
    code = compile(_entry(ast.parse(source, "program.py")), "program.py", "exec")
    random.seed(seed)
    if numpy is not None:
        numpy.random.seed(seed % 2 ** 32)
    sand3d.export = lambda *args, **kwargs: None  # The worker exports the contract GLB.
    previous = sys.modules.get("sand3d")
    sys.modules["sand3d"] = sand3d
    try:
        exec(code, {"__name__": "__main__"})
    finally:
        if previous is None:
            sys.modules.pop("sand3d", None)
        else:
            sys.modules["sand3d"] = previous
