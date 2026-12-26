#!/usr/bin/env python3
"""Prefetch cached Steam client packages from the faster Akamai mirror.

The Windows bootstrapper can select a Fastly edge that is very slow from some
cloud regions while the identical packages are served quickly by Akamai.  This
helper writes only verified, content-addressed package files into Steam's cache;
it never edits Steam configuration or account data.
"""

from __future__ import annotations

import argparse
import concurrent.futures
import os
import re
import sys
import tempfile
import urllib.parse
import urllib.request
from dataclasses import dataclass
from pathlib import Path


MANIFEST_URL = "https://client-update.akamai.steamstatic.com/steam_client_win32"
PACKAGE_BASE_URL = "https://client-update.akamai.steamstatic.com/"
SECTION_RE = re.compile(r'"([^"]+)"\s*\{([^{}]*)\}', re.DOTALL)
LOG_PACKAGE_RE = re.compile(
    r"/([A-Za-z0-9_.-]+\.zip\.vz\.[0-9a-f]+_(\d+))",
)


@dataclass(frozen=True)
class Package:
    name: str
    filename: str
    size: int


def parse_packages(manifest: str) -> list[Package]:
    packages: list[Package] = []
    seen: set[str] = set()
    for match in SECTION_RE.finditer(manifest):
        section, body = match.groups()
        file_match = re.search(r'"file"\s+"([^"]+)"', body)
        if file_match is None:
            continue
        filename = file_match.group(1)
        compressed = re.search(r'"zipvz"\s+"([^"]+)"', body)
        if compressed is not None:
            filename = compressed.group(1)
            try:
                size = int(filename.rsplit("_", 1)[1])
            except (IndexError, ValueError):
                continue
        else:
            size_match = re.search(r'"size"\s+"(\d+)"', body)
            if size_match is None:
                continue
            size = int(size_match.group(1))
        if filename in seen:
            continue
        seen.add(filename)
        packages.append(Package(section, filename, size))
    return packages


def packages_from_bootstrap_log(path: Path) -> list[Package]:
    if not path.is_file():
        return []
    text = path.read_text(encoding="utf-8", errors="ignore")
    packages: list[Package] = []
    seen: set[str] = set()
    for filename, size_text in LOG_PACKAGE_RE.findall(text):
        if filename in seen:
            continue
        seen.add(filename)
        packages.append(Package("bootstrap_log", filename, int(size_text)))
    return packages


def download_package(package: Package, destination: Path) -> str:
    target = destination / package.filename
    if target.is_file() and target.stat().st_size == package.size:
        return f"已缓存 {package.filename}"
    url = urllib.parse.urljoin(PACKAGE_BASE_URL, package.filename)
    temp_path: Path | None = None
    try:
        with urllib.request.urlopen(url, timeout=30) as response:
            with tempfile.NamedTemporaryFile(
                dir=destination, prefix=".bzm-", suffix=".part",
                delete=False,
            ) as output:
                temp_path = Path(output.name)
                while True:
                    chunk = response.read(1024 * 1024)
                    if not chunk:
                        break
                    output.write(chunk)
        actual = temp_path.stat().st_size
        if actual != package.size:
            raise RuntimeError(
                f"{package.filename}: size {actual}, expected {package.size}")
        os.replace(temp_path, target)
        temp_path = None
        return f"已补齐 {package.filename} ({actual} bytes)"
    finally:
        if temp_path is not None:
            temp_path.unlink(missing_ok=True)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--package-dir",
        type=Path,
        default=Path(r"C:\Program Files (x86)\Steam\package"),
    )
    parser.add_argument(
        "--manifest",
        type=Path,
        help="use an already downloaded Steam manifest instead of the public one",
    )
    parser.add_argument(
        "--bootstrap-log",
        type=Path,
        default=Path(r"C:\Program Files (x86)\Steam\logs\bootstrap_log.txt"),
    )
    parser.add_argument("--workers", type=int, default=4)
    args = parser.parse_args()
    args.package_dir.mkdir(parents=True, exist_ok=True)

    manifest_path = args.manifest or (
        args.package_dir / "steam_client_win32.manifest"
    )
    if manifest_path.is_file():
        manifest = manifest_path.read_text(encoding="utf-8-sig")
        print(f"local manifest: {manifest_path}", flush=True)
    else:
        with urllib.request.urlopen(MANIFEST_URL, timeout=30) as response:
            manifest = response.read().decode("utf-8")
        print(f"public manifest: {MANIFEST_URL}", flush=True)
    packages = parse_packages(manifest)
    if not packages:
        raise RuntimeError("Steam manifest did not contain any packages")
    seen = {package.filename for package in packages}
    for package in packages_from_bootstrap_log(args.bootstrap_log):
        if package.filename not in seen:
            packages.append(package)
            seen.add(package.filename)
    print(f"Akamai package set: {len(packages)} packages", flush=True)

    failures = 0
    with concurrent.futures.ThreadPoolExecutor(
        max_workers=max(1, args.workers),
    ) as executor:
        futures = {
            executor.submit(download_package, package, args.package_dir): package
            for package in packages
        }
        for future in concurrent.futures.as_completed(futures):
            package = futures[future]
            try:
                print(future.result(), flush=True)
            except Exception as exc:
                failures += 1
                print(f"失败 {package.filename}: {exc}", file=sys.stderr, flush=True)
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
