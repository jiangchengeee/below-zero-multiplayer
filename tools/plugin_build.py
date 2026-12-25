#!/usr/bin/env python3
"""Build the production or explicitly enabled E2E plugin artifact."""

from __future__ import annotations

import argparse
import subprocess
from pathlib import Path


REPO = Path(__file__).resolve().parent.parent
PLUGIN_PROJECT = (
    REPO / "src" / "BelowZeroMultiplayer" / "BelowZeroMultiplayer.csproj"
)
PLUGIN_PRODUCTION_DLL = (
    REPO / "src" / "BelowZeroMultiplayer" / "bin" / "Release"
    / "BelowZeroMultiplayer.dll"
)
PLUGIN_E2E_DLL = (
    REPO / "src" / "BelowZeroMultiplayer" / "bin" / "E2E"
    / "BelowZeroMultiplayer.dll"
)


def build_plugin(
    e2e: bool = False, output_dir: Path | None = None,
) -> Path:
    """Build with warnings as errors and return the resulting plugin DLL.

    E2E is a separate output directory and compilation symbol so a test run
    never leaves automation hooks in the production Release artifact.
    """
    output = output_dir or (
        PLUGIN_E2E_DLL.parent if e2e else PLUGIN_PRODUCTION_DLL.parent
    )
    output.mkdir(parents=True, exist_ok=True)
    command = [
        "dotnet", "build", str(PLUGIN_PROJECT),
        "-c", "Release",
        "-p:TreatWarningsAsErrors=true",
        "-p:BzmE2E=" + ("true" if e2e else "false"),
        "-o", str(output),
    ]
    print("+", " ".join(command), flush=True)
    subprocess.run(command, cwd=REPO, check=True)
    dll = output / "BelowZeroMultiplayer.dll"
    if not dll.exists():
        raise RuntimeError(f"plugin build did not produce {dll}")
    return dll


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--e2e", action="store_true",
        help="build the isolated automation flavor into bin/E2E",
    )
    parser.add_argument("--output", type=Path, default=None)
    args = parser.parse_args()
    dll = build_plugin(e2e=args.e2e, output_dir=args.output)
    print(dll)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
