"""Only the long prompts of the suite, on a running server: python src/long.py [chars ...]."""

import sys

import bench

for chars in map(int, sys.argv[1:] or ["36000"]):
    try:
        bench.Suite().long_prompt(f"long_{chars}", chars)
    except Exception as error:  # noqa: BLE001 - a crash is a result
        print(chars, type(error).__name__, error)
