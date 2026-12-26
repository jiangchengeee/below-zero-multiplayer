#!/usr/bin/env python3
"""Validate the slim harness entry points and their canonical documents."""

from pathlib import Path
import sys


ROOT = Path(__file__).resolve().parent.parent
REQUIRED = (
    "harness/README.md",
    "harness/hard-rules.md",
    "harness/commands.md",
    "docs/README.md",
    "docs/15-持久世界开工执行计划.md",
    "docs/release/1.0.0-manifest.json",
)


def main() -> int:
    missing = [relative for relative in REQUIRED if not (ROOT / relative).is_file()]
    if missing:
        for relative in missing:
            print(f"missing: {relative}", file=sys.stderr)
        return 1
    print("harness OK: slim rules and canonical entry points are present")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
