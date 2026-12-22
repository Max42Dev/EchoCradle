"""GPU half of the animation chain, resident: the rig model and the motion models.

Runs under ``resident.py``: ``load`` puts SkinTokens (``rig_worker``) and MoMask
(``motion_worker``) on the GPU once; a job's argv starts with the step, ``rig`` or
``motion``, followed by that step's arguments. Jobs of several characters take turns
here while their Blender steps run side by side in processes of their own.
"""
from __future__ import annotations

import argparse
from pathlib import Path
from typing import Any

import motion_worker
import rig_worker

STEPS = {"rig": rig_worker, "motion": motion_worker}


def load_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    for name in ("rig-checkout", "rig-checkpoint", "motion-checkout", "motion-models"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    return parser.parse_args(argv)


def job_args(argv: list[str]) -> argparse.Namespace:
    args = STEPS[argv[0]].job_args(argv[1:])
    args.step = argv[0]
    return args


def load(args: argparse.Namespace) -> dict[str, Any]:
    # Motion first: the rig library needs its own checkout as the working directory later.
    motion = motion_worker.load(args.motion_checkout, args.motion_models)
    return {"motion": motion, "rig": rig_worker.load(args.rig_checkout, args.rig_checkpoint)}


def run(state: dict[str, Any], args: argparse.Namespace) -> dict[str, Any]:
    return STEPS[args.step].run(state[args.step], args)
