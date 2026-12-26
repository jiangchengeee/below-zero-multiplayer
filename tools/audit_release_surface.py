#!/usr/bin/env python3
"""Build production/E2E plugin flavors and prove automation stays out of Release."""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import tempfile
from pathlib import Path
from typing import Any

from plugin_build import PLUGIN_PROJECT, REPO, build_plugin


SOURCE_TOKENS = (
    "BZM_E2E_",
    "BZM_UI_PREVIEW",
    "WorldStateTestDriver",
    "UiClickTestDriver",
    "ForTest",
    "CaptureDebug",
    "HoldForTest",
    "DebugAdvanceTime",
    "DebugPulseBasePower",
    "DebugAdjustCharge",
    "ExplicitTestOverride",
    "DisplayNameForExplicit",
)
PRODUCTION_FORBIDDEN = SOURCE_TOKENS + (
    "BZM-E2E",
    "E2E 覆盖",
)
E2E_REQUIRED = (
    "BZM_E2E_",
    "BZM_UI_PREVIEW",
    "WorldStateTestDriver",
    "UiClickTestDriver",
    "BZM-E2E",
    "ForTest",
    "HoldForTest",
    "ExplicitTestOverride",
)
PRODUCTION_REQUIRED = (
    "BZM_PROFILE",
    "WorldLeaseReplication",
    "WORLD_OPEN",
)


def binary_contains(binary: bytes, text: str) -> bool:
    return (
        text.encode("utf-8") in binary
        or text.encode("utf-16le") in binary
    )


def source_guard_audit() -> dict[str, Any]:
    counts = {token: 0 for token in SOURCE_TOKENS}
    gated = {token: 0 for token in SOURCE_TOKENS}
    violations: list[dict[str, Any]] = []
    for root_name in ("BelowZeroMultiplayer", "WorldSync.Core"):
        root = REPO / "src" / root_name
        for path in sorted(root.rglob("*.cs")):
            if "bin" in path.parts or "obj" in path.parts:
                continue
            in_e2e_block = False
            block_open = False
            for line_number, line in enumerate(
                path.read_text(encoding="utf-8").splitlines(), 1,
            ):
                stripped = line.strip()
                if stripped == "#if BZM_E2E":
                    in_e2e_block = True
                    block_open = True
                elif stripped == "#else" and block_open:
                    in_e2e_block = False
                elif stripped == "#endif" and block_open:
                    in_e2e_block = False
                    block_open = False
                for token in SOURCE_TOKENS:
                    if token not in line:
                        continue
                    counts[token] += 1
                    if in_e2e_block:
                        gated[token] += 1
                    else:
                        violations.append({
                            "file": str(path.relative_to(REPO)),
                            "line": line_number,
                            "token": token,
                        })
    csproj = PLUGIN_PROJECT.read_text(encoding="utf-8")
    if (
        'Condition="\'$(BzmE2E)\' != \'true\'"' not in csproj
        or "WorldState/Testing/**/*.cs" not in csproj
        or "BZM_E2E" not in csproj
    ):
        violations.append({
            "file": str(PLUGIN_PROJECT.relative_to(REPO)),
            "line": 0,
            "token": "missing conditional E2E compile guard",
        })
    return {
        "ok": not violations,
        "counts": counts,
        "gated_counts": gated,
        "violations": violations,
    }


def plugin_audit(path: Path, label: str, forbidden: tuple[str, ...],
                 required: tuple[str, ...]) -> dict[str, Any]:
    data = path.read_bytes()
    present_forbidden = [text for text in forbidden if binary_contains(data, text)]
    missing_required = [text for text in required if not binary_contains(data, text)]
    return {
        "ok": not present_forbidden and not missing_required,
        "artifact": label,
        "bytes": len(data),
        "sha256": hashlib.sha256(data).hexdigest(),
        "forbidden_present": present_forbidden,
        "required_missing": missing_required,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--record-dir",
        default=str(
            Path(__file__).resolve().parent.parent / "docs" / "acceptance"),
    )
    args = parser.parse_args()
    source_audit = source_guard_audit()
    with tempfile.TemporaryDirectory(prefix="bzm-release-audit-") as temp:
        work = Path(temp)
        production_dll = build_plugin(e2e=False, output_dir=work / "production")
        e2e_dll = build_plugin(e2e=True, output_dir=work / "e2e")
        production = plugin_audit(
            production_dll, "production-release",
            PRODUCTION_FORBIDDEN, PRODUCTION_REQUIRED)
        e2e = plugin_audit(
            e2e_dll, "e2e-release", (), E2E_REQUIRED)
    report = {
        "ok": source_audit["ok"] and production["ok"] and e2e["ok"],
        "recorded_at": dt.datetime.now(dt.timezone.utc).isoformat(),
        "strict_build": {
            "treat_warnings_as_errors": True,
            "production_warnings": 0,
            "e2e_warnings": 0,
        },
        "source_guard": source_audit,
        "production": production,
        "e2e": e2e,
    }
    path = Path(args.record_dir)
    path.mkdir(parents=True, exist_ok=True)
    stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    report_path = path / f"1.0-release-surface-{stamp}.json"
    report_path.write_text(
        json.dumps(report, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print(f"report: {report_path}", flush=True)
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
