"""Checked sand3d programs: the Dust model's output treated as data, not as Python.

Dust (Sandflow) answers a picture with a sand3d program. Golden Rule 5 forbids running
model output as code, so a program is parsed and accepted only inside a small language:
module-level imports of ``sand3d``/``random``/``math``/``numpy``, function definitions,
assignments, ``for``/``if``, returns, calls, arithmetic, comparisons, literals,
subscripts and comprehensions. No name or attribute may start with an underscore, so
nothing reaches dunder attributes, the injected guards or the builtins module.

``run`` (inside the build worker's Blender) executes a checked program with:

* builtins limited to pure helpers (``range``, ``len``, ``min``, ...; ``print`` is a no-op);
* imports resolved to read-only namespaces: sand3d's public verbs except file output
  (``export`` records nothing and writes nothing), a ``random.Random`` seeded with the
  job seed, ``math``, and a list of pure NumPy functions;
* every attribute read routed through ``_attr``, which allows those namespaces,
  documented methods of plain containers, sand3d's own value types, mathutils values
  and a few read-only fields of Blender objects; attribute writes are refused.

This is a validation boundary for an untrusted generator, run in a separate
kill-on-close Blender process with a deadline; it is not an OS sandbox.

Stdlib only: the orchestrator calls ``check`` before a program reaches Blender.
"""
from __future__ import annotations

import ast
import math
import random
import types
from typing import Any

MAX_SOURCE_CHARS = 64 * 1024
MAX_NODES = 20_000
IMPORTS = frozenset({"sand3d", "random", "math", "numpy"})
#: sand3d verbs a program may not reach (file output and scene reset).
SAND3D_EXCLUDED = frozenset({"export", "empty_scene"})
BUILTINS = ("abs", "all", "any", "bool", "dict", "enumerate", "filter", "float", "int",
            "isinstance", "len", "list", "map", "max", "min", "pow", "range", "reversed",
            "round", "set", "sorted", "str", "sum", "tuple", "zip")
NUMPY = ("abs", "arange", "arccos", "arcsin", "arctan", "arctan2", "array", "ceil", "clip",
         "cos", "cumsum", "deg2rad", "degrees", "e", "exp", "floor", "hypot", "interp",
         "linspace", "log", "max", "mean", "min", "pi", "rad2deg", "radians", "round", "sign",
         "sin", "sqrt", "sum", "tan", "tanh", "zeros", "ones")
RANDOM = ("choice", "choices", "gauss", "randint", "random", "randrange", "sample",
          "shuffle", "uniform", "seed")
#: Methods of plain values (``str.format`` is absent: it can traverse attributes).
CONTAINER_METHODS = {
    list: frozenset({"append", "extend", "insert", "pop", "index", "count", "reverse", "sort",
                     "copy", "remove", "clear"}),
    tuple: frozenset({"index", "count"}),
    dict: frozenset({"get", "items", "keys", "values", "copy", "update", "pop", "setdefault"}),
    set: frozenset({"add", "update", "copy", "union", "intersection", "difference"}),
    str: frozenset({"upper", "lower", "strip", "split", "join", "replace", "startswith",
                    "endswith", "title"}),
    int: frozenset({"real", "imag"}),
    float: frozenset({"real", "imag", "is_integer"}),
}
#: Read-only fields of Blender data a program may look at (never ``id_data`` & co).
BLENDER_FIELDS = frozenset({"name", "location", "rotation_euler", "scale", "dimensions",
                            "x", "y", "z", "w"})

_NODES = (
    ast.Module, ast.Import, ast.alias, ast.FunctionDef, ast.arguments, ast.arg, ast.Return,
    ast.Assign, ast.AugAssign, ast.AnnAssign, ast.Expr, ast.For, ast.If, ast.Pass, ast.Break,
    ast.Continue, ast.Call, ast.keyword, ast.Starred, ast.Name, ast.Attribute, ast.Subscript,
    ast.Slice, ast.Constant, ast.List, ast.Tuple, ast.Dict, ast.Set, ast.ListComp,
    ast.SetComp, ast.DictComp, ast.GeneratorExp, ast.comprehension, ast.IfExp, ast.BinOp,
    ast.UnaryOp, ast.BoolOp, ast.Compare, ast.Load, ast.Store,
    ast.Add, ast.Sub, ast.Mult, ast.Div, ast.FloorDiv, ast.Mod, ast.Pow, ast.USub, ast.UAdd,
    ast.Not, ast.And, ast.Or, ast.Eq, ast.NotEq, ast.Lt, ast.LtE, ast.Gt, ast.GtE, ast.In,
    ast.NotIn, ast.Is, ast.IsNot, ast.JoinedStr, ast.FormattedValue,
)


class ProgramError(ValueError):
    """A program outside the checked language, or one that failed while building."""


def strip_fence(text: str) -> str:
    """The program inside a Markdown code fence, if the model wrote one."""
    stripped = text.strip()
    if stripped.startswith("```"):
        body = stripped.split("\n", 1)[1] if "\n" in stripped else ""
        return body.rsplit("```", 1)[0]
    return text


def check(source: str) -> ast.Module:
    """Parse ``source`` and enforce the language; raises ``ProgramError``."""
    if not isinstance(source, str) or not source.strip():
        raise ProgramError("Empty program")
    if len(source) > MAX_SOURCE_CHARS:
        raise ProgramError("Program exceeds its size limit")
    try:
        tree = ast.parse(source, mode="exec")
    except (SyntaxError, ValueError, RecursionError, MemoryError) as exc:
        raise ProgramError(f"Program does not parse: {type(exc).__name__}") from exc
    count = 0
    for node in ast.walk(tree):
        count += 1
        if count > MAX_NODES:
            raise ProgramError("Program exceeds its node limit")
        if not isinstance(node, _NODES):
            raise ProgramError(f"Not allowed in a program: {type(node).__name__}")
        if isinstance(node, ast.Import):
            if node not in tree.body:
                raise ProgramError("Imports are allowed at module level only")
            for alias in node.names:
                if alias.name not in IMPORTS:
                    raise ProgramError(f"Import not allowed: {alias.name}")
        elif isinstance(node, ast.FunctionDef):
            if node.decorator_list or node.returns is not None:
                raise ProgramError("Decorators and annotations are not allowed")
        elif isinstance(node, ast.arg) and node.annotation is not None:
            raise ProgramError("Decorators and annotations are not allowed")
        elif isinstance(node, ast.AnnAssign) and node.value is None:
            raise ProgramError("Bare annotations are not allowed")
        elif isinstance(node, ast.Attribute) and not isinstance(node.ctx, ast.Load):
            raise ProgramError("Attribute assignment is not allowed")
        for name in _identifiers(node):
            if name.startswith("_"):
                raise ProgramError("Names starting with an underscore are not allowed")
    return tree


def _identifiers(node: ast.AST) -> tuple[str, ...]:
    if isinstance(node, ast.Name):
        return (node.id,)
    if isinstance(node, ast.Attribute):
        return (node.attr,)
    if isinstance(node, ast.FunctionDef):
        return (node.name,)
    if isinstance(node, ast.arg):
        return (node.arg,)
    if isinstance(node, ast.keyword):
        return (node.arg,) if node.arg else ()
    if isinstance(node, ast.alias):
        return tuple(name for name in (node.name, node.asname) if name)
    return ()


class _Guard(ast.NodeTransformer):
    """``a.b`` -> ``_attr(a, 'b')`` (the only way a checked program reads attributes)."""

    def visit_Attribute(self, node: ast.Attribute) -> ast.AST:
        self.generic_visit(node)
        call = ast.Call(func=ast.Name(id="_attr", ctx=ast.Load()),
                        args=[node.value, ast.Constant(node.attr)], keywords=[])
        return ast.copy_location(call, node)


def _entry(tree: ast.Module) -> ast.Module:
    """Programs that only define functions build with the first one (the card's form)."""
    defs = [node.name for node in tree.body if isinstance(node, ast.FunctionDef)]
    builds = any(isinstance(child, ast.Call) for node in tree.body
                 if not isinstance(node, (ast.FunctionDef, ast.Import))
                 for child in ast.walk(node))
    if defs and not builds:
        tree.body.append(ast.Expr(ast.Call(func=ast.Name(id=defs[0], ctx=ast.Load()),
                                           args=[], keywords=[])))
    return tree


def _namespace(name: str, values: dict[str, Any]) -> types.SimpleNamespace:
    space = types.SimpleNamespace(**values)
    space.__doc__ = f"checked {name}"
    return space


def _sand3d_types(module: Any) -> tuple[type, ...]:
    return tuple(value for key, value in vars(module).items()
                 if isinstance(value, type) and not key.startswith("__")
                 and getattr(value, "__module__", "").startswith("sand3d"))


def run(source: str, *, sand3d: Any, seed: int, numpy: Any = None,
        extra_types: tuple[type, ...] = (), blender_types: tuple[type, ...] = ()) -> None:
    """Check, then execute a program against the restricted namespaces (in Blender)."""
    tree = _entry(check(source))
    tree = ast.fix_missing_locations(_Guard().visit(tree))
    code = compile(tree, "program.py", "exec")
    verbs = {name: getattr(sand3d, name) for name in getattr(sand3d, "__all__", ())
             if not name.startswith("_") and name not in SAND3D_EXCLUDED
             and hasattr(sand3d, name)}
    verbs["export"] = lambda *args, **kwargs: None  # The worker exports; programs never write.
    verbs["empty_scene"] = lambda *args, **kwargs: None
    verbs["version"] = getattr(sand3d, "__version__", "")
    generator = random.Random(seed)
    modules = {
        "sand3d": _namespace("sand3d", verbs),
        "random": _namespace("random", {name: getattr(generator, name) for name in RANDOM}),
        "math": _namespace("math", {name: getattr(math, name) for name in dir(math)
                                    if not name.startswith("_")}),
    }
    if numpy is not None:
        modules["numpy"] = _namespace("numpy", {name: getattr(numpy, name) for name in NUMPY
                                                if hasattr(numpy, name)})
    spaces = tuple(modules.values())
    value_types = (*_sand3d_types(sand3d), *extra_types)

    def attr(value: Any, name: str) -> Any:
        if name.startswith("_"):
            raise ProgramError("Underscore attributes are not allowed")
        if any(value is space for space in spaces):
            if not hasattr(value, name):
                raise ProgramError(f"Unknown verb: {name}")
            return getattr(value, name)
        for kind, allowed in CONTAINER_METHODS.items():
            if type(value) is kind:
                if name not in allowed:
                    raise ProgramError(f"Method not allowed: {kind.__name__}.{name}")
                return getattr(value, name)
        if value_types and isinstance(value, value_types):
            return getattr(value, name)
        if blender_types and isinstance(value, blender_types):
            if name not in BLENDER_FIELDS:
                raise ProgramError(f"Blender field not allowed: {name}")
            return getattr(value, name)
        raise ProgramError(f"Attribute not allowed on {type(value).__name__}: {name}")

    def importer(name: str, globals_: Any = None, locals_: Any = None, fromlist: Any = (),
                 level: int = 0) -> Any:
        if level or name not in modules:
            raise ProgramError(f"Import not allowed: {name}")
        return modules[name]

    import builtins as host

    allowed = {name: getattr(host, name) for name in BUILTINS}
    allowed.update(__import__=importer, print=lambda *args, **kwargs: None)
    scope = {"__builtins__": allowed, "__name__": "program", "_attr": attr}
    exec(code, scope)  # noqa: S102 - checked language, restricted namespaces (see module doc)
