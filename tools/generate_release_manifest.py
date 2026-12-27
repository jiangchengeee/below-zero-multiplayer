#!/usr/bin/env python3
"""Build 1.0.0 artifacts and write a reproducible release manifest."""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import re
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
VERSION = "1.0.1"
MANIFEST = ROOT / "docs" / "release" / "1.0.1-manifest.json"
SKIP_DIRS = {
    ".git", ".idea", ".vs", "__pycache__", "bin", "obj", "outputs",
}
SKIP_FILES = {"githubtoken.md"}


def digest(path: Path) -> tuple[str, int]:
    sha = hashlib.sha256()
    size = 0
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            sha.update(chunk)
            size += len(chunk)
    return sha.hexdigest(), size


def run(command: list[str], cwd: Path = ROOT,
        env: dict[str, str] | None = None) -> str:
    completed = subprocess.run(
        command,
        cwd=cwd,
        env=env,
        check=True,
        capture_output=True,
        text=True,
    )
    return completed.stdout.strip()


def source_tree() -> dict:
    entries: list[tuple[str, str]] = []
    total_bytes = 0
    for directory, names, files in os.walk(ROOT):
        names[:] = sorted(
            name for name in names if name not in SKIP_DIRS)
        path_dir = Path(directory)
        for name in sorted(files):
            if name in SKIP_FILES:
                continue
            path = path_dir / name
            if path == MANIFEST:
                continue
            relative = path.relative_to(ROOT).as_posix()
            if path.suffix in {".dll", ".exe", ".pdb"}:
                continue
            sha, size = digest(path)
            entries.append((relative, sha))
            total_bytes += size
    combined = hashlib.sha256()
    for relative, sha in entries:
        combined.update(relative.encode())
        combined.update(b"\0")
        combined.update(sha.encode())
        combined.update(b"\n")
    return {
        "digest_sha256": combined.hexdigest(),
        "file_count": len(entries),
        "uncompressed_bytes": total_bytes,
        "excluded": [
            "build caches and binaries",
            "outputs/",
            "githubtoken.md (local secret)",
            "this manifest",
        ],
    }


def go_dependencies() -> list[dict[str, str]]:
    result: list[dict[str, str]] = []
    for line in (ROOT / "server-go" / "go.mod").read_text().splitlines():
        match = re.match(r"\s*([^\s]+)\s+(v[^\s]+)", line)
        if match and not line.lstrip().startswith(("module", "go ")):
            result.append({
                "name": match.group(1),
                "version": match.group(2),
            })
    return result


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--output", type=Path, default=MANIFEST)
    parser.add_argument(
        "--skip-build", action="store_true",
        help="hash existing build outputs instead of rebuilding")
    args = parser.parse_args()

    plugin_cs = (
        ROOT / "src" / "BelowZeroMultiplayer" / "Plugin.cs"
    ).read_text(encoding="utf-8")
    version_match = re.search(
        r'public const string Version = "([^"]+)"', plugin_cs)
    if version_match is None or version_match.group(1) != VERSION:
        raise RuntimeError(
            f"plugin version mismatch: {version_match.group(1)}")

    artifact_paths = {
        "client_plugin": (
            ROOT / "src" / "BelowZeroMultiplayer" / "bin" / "Release"
            / "BelowZeroMultiplayer.dll"),
        "server_macos_amd64": (
            ROOT / "server-go" / "bzm-server-darwin-amd64"),
        "server_linux_amd64": ROOT / "server-go" / "bzm-server-linux-amd64",
        "server_windows_amd64": (
            ROOT / "server-go" / "bzm-server-windows-amd64.exe"),
    }
    with tempfile.TemporaryDirectory(prefix="bzm-manifest-") as temp_name:
        temp = Path(temp_name)
        if not args.skip_build:
            # Never let incremental bin/obj from an E2E or older source state
            # leak into the production artifact hash.
            run([
                "dotnet", "clean",
                "src/BelowZeroMultiplayer/BelowZeroMultiplayer.csproj",
                "-c", "Release",
                "--nologo",
            ])
            run([
                "dotnet", "build",
                "src/BelowZeroMultiplayer/BelowZeroMultiplayer.csproj",
                "-c", "Release",
                "-p:TreatWarningsAsErrors=true",
                "-p:BzmE2E=false",
                "--nologo",
            ])
            for name, target, goos in (
                (
                    "server_macos_amd64",
                    temp / "bzm-server-darwin-amd64",
                    "darwin",
                ),
                (
                    "server_linux_amd64",
                    temp / "bzm-server-linux-amd64",
                    "linux",
                ),
                (
                    "server_windows_amd64",
                    temp / "bzm-server-windows-amd64.exe",
                    "windows",
                ),
            ):
                env = os.environ.copy()
                env.update({
                    "GOOS": goos,
                    "GOARCH": "amd64",
                    "CGO_ENABLED": "0",
                })
                run([
                    "go", "build", "-trimpath", "-buildvcs=false",
                    "-ldflags", f"-s -w -X main.version={VERSION}",
                    "-o", str(target),
                    "./cmd/bzm-server",
                ], cwd=ROOT / "server-go", env=env)
            built = {
                "client_plugin": (
                    ROOT / "src" / "BelowZeroMultiplayer" / "bin"
                    / "Release" / "BelowZeroMultiplayer.dll"),
                "server_macos_amd64": temp / "bzm-server-darwin-amd64",
                "server_linux_amd64": temp / "bzm-server-linux-amd64",
                "server_windows_amd64": (
                    temp / "bzm-server-windows-amd64.exe"),
            }
        else:
            built = artifact_paths

        artifacts = {}
        for name, path in built.items():
            if not path.is_file():
                raise RuntimeError(f"missing release artifact: {path}")
            sha, size = digest(path)
            artifacts[name] = {
                "file": path.name,
                "bytes": size,
                "sha256": sha,
            }

    distribution_files = {}
    for relative in (
        "LICENSE",
        "THIRD_PARTY_NOTICES.md",
        "README.md",
        "deploy/systemd/bzm-server.service",
        "docs/玩法与身份手册.md",
        "docs/1.0兼容矩阵.md",
        "docs/1.0.0-release-notes.md",
    ):
        path = ROOT / relative
        if path.is_file():
            sha, size = digest(path)
            distribution_files[relative] = {
                "bytes": size,
                "sha256": sha,
            }

    manifest = {
        "schema_version": 1,
        "release": VERSION,
        "protocol_version": 2,
        "license": "GPL-3.0-only",
        "generated_at": dt.datetime.now(
            dt.timezone.utc).replace(microsecond=0).isoformat(),
        "artifacts": artifacts,
        "distribution_files": distribution_files,
        "source_tree": source_tree(),
        "dependencies": {
            "client": {
                "target_framework": ".NET Framework 4.7.2",
                "loader": "BepInEx 5 x64 (user supplied)",
                "patching": "Harmony 2.x via BepInEx",
                "game": "Subnautica: Below Zero (Steam; not redistributed)",
            },
            "server": {
                "language": run(["go", "version"]),
                "go_modules": go_dependencies(),
            },
            "tooling": {
                "dotnet_sdk": run(["dotnet", "--version"]),
                "python": run(["python3", "--version"]),
            },
        },
        "verification": [
            "go test -race ./... && go vet ./...",
            "dotnet build ... -p:TreatWarningsAsErrors=true -p:BzmE2E=false",
            "dotnet test tests/WorldSync.Core.Tests/WorldSync.Core.Tests.csproj -c Release",
            "python3 tools/audit_release_surface.py",
        ],
        "acceptance_index": "docs/acceptance/README.md",
        "scope_notes": [
            "Windows Server 2022 host/server and Windows Unity client were verified on a real GPU instance, including macOS↔Windows TCP and public KCP.",
            "1.0.1 makes driver-held vehicle authority sticky and derives attached SeaTruck segment poses from the main cab.",
            "See the compatibility matrix for verified platform combinations and explicit non-goals.",
        ],
    }
    output: Path = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    print(json.dumps(manifest["artifacts"], ensure_ascii=False, indent=2))
    print(f"manifest: {output}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
