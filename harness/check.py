#!/usr/bin/env python3
"""Read-only checks for repository guidance. Never import or run E2E drivers."""

import ast
import json
from pathlib import Path
import re
import sys
from urllib.parse import unquote, urlsplit


ROOT = Path(__file__).resolve().parent.parent
DOCUMENTS = (
    "AGENTS.md", "README.md", "harness/README.md", "harness/hard-rules.md",
    "harness/commands.md", "docs/README.md", "docs/acceptance/README.md",
    "docs/15-持久世界开工执行计划.md", "docs/16-AI交接-当前阻塞与接手路线.md",
)
# Archived manifests describe older builds. Compare working sources only.
PROTOCOL = {
    "server-go/internal/proto/message.go": r"^\s*ProtocolVersion\s*=\s*(\d+)",
    "src/BelowZeroMultiplayer/Net.cs": r"^\s*public const int ProtocolVersion\s*=\s*(\d+)",
    "server/world_restart_e2e.py": r"^PROTOCOL_VERSION\s*=\s*(\d+)",
    "server/protocol_version_e2e.py": r'^PROTOCOL_VERSION\s*=\s*"(\d+)"',
    "tools/generate_release_manifest.py": r'^\s*"protocol_version":\s*(\d+)',
}


def check_links(path: Path, content: str) -> list[str]:
    errors = []
    for number, line in enumerate(content.splitlines(), 1):
        for target in re.findall(r"\]\(([^)]+)\)", line):
            url = urlsplit(target)
            if url.scheme or url.netloc or not url.path:
                continue
            if not (path.parent / unquote(url.path)).exists():
                errors.append(f"{path}:{number}: broken link: {target}")
    return errors


def scenario_names(driver: Path) -> set[str]:
    tree = ast.parse(driver.read_text(encoding="utf-8"), filename=str(driver))
    for call in ast.walk(tree):
        if isinstance(call, ast.Call) and call.args and isinstance(call.args[0], ast.Constant):
            if call.args[0].value == "--scenario":
                for arg in call.keywords:
                    if arg.arg == "choices":
                        return set(ast.literal_eval(arg.value))
    raise ValueError(f"{driver}: --scenario choices missing")


def check_commands(root: Path, content: str, scenarios: set[str]) -> list[str]:
    errors = []
    section = ""
    for number, line in enumerate(content.splitlines(), 1):
        if line.startswith("## "):
            section = line[3:].strip()
        location = f"harness/commands.md:{number}"
        for relative in re.findall(r"\b(?:server|tools|harness)/[\w.-]+\.py\b|\b(?:src|tests)/[\w./-]+\.csproj\b", line.replace("\\", "/")):
            if not (root / relative).is_file():
                errors.append(f"{location}: missing command target: {relative}")
        for scenario in re.findall(r"--scenario[ =]+([\w-]+)", line):
            if scenario not in scenarios:
                errors.append(f"{location}: unknown Unity scenario: {scenario}")
        if section != "公网验收" and re.search(r"public_\w+_smoke\.py|--restart-ssh", line):
            errors.append(f"{location}: keep remote smoke tests in 公网验收")
    return errors


def check_protocol(root: Path) -> list[str]:
    versions = {}
    for relative, pattern in PROTOCOL.items():
        matches = re.findall(pattern, (root / relative).read_text(encoding="utf-8"), re.M)
        if len(matches) != 1:
            return [f"{relative}: cannot identify one protocol version"]
        versions[relative] = matches[0]
    if len(set(versions.values())) != 1:
        return [f"protocol mismatch: {versions}"]
    return []


def check(root: Path) -> list[str]:
    errors = []
    for relative in DOCUMENTS:
        path = root / relative
        if not path.is_file():
            errors.append(f"missing: {relative}")
            continue
        content = path.read_text(encoding="utf-8")
        if not content.strip():
            errors.append(f"empty: {relative}")
        errors.extend(check_links(path, content))
        if relative == "harness/commands.md":
            scenarios = scenario_names(root / "tools/run_container_e2e.py")
            errors.extend(check_commands(root, content, scenarios))

    for release in ("1.0.0", "1.0.1"):
        path = root / f"docs/release/{release}-manifest.json"
        data = json.loads(path.read_text(encoding="utf-8"))
        if not isinstance(data, dict) or data.get("release") != release or not data.get("artifacts"):
            errors.append(f"{path}: invalid manifest release or missing artifacts")
    errors.extend(check_protocol(root))
    return errors


def main() -> int:
    try:
        errors = check(ROOT)
    except (OSError, SyntaxError, ValueError) as exc:
        print(f"harness: {exc}", file=sys.stderr)
        return 1
    for error in errors:
        print(error, file=sys.stderr)
    if errors:
        return 1
    print("harness OK: entry points, links, commands, Unity scenarios, manifests and protocol constants")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
