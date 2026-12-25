#!/usr/bin/env python3
"""100 persistent-world open/mutate/close cycles with real process restarts."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import shutil
import subprocess
import tempfile
import time
from pathlib import Path

from world_restart_e2e import (
    SERVER_DIR,
    WorldClient,
    choose_port,
    collect_restore,
    start_server,
    stop_server,
    upload_base,
)


def run(binary: Path, work: Path, port: int, cycles: int) -> dict:
    root = work / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work / "server-0.log")
    client = WorldClient("127.0.0.1", port, "cycle", "anon:77777777777777777777777777777777")
    mistakes = []
    restarts = 0
    expected = "box-a"
    started = time.monotonic()
    try:
        client.send("WORLD_CREATE", "Cycle World", 2)
        created = client.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(created)
        world_id = created[1]
        upload_base(client, world_id, port, b"cycle-base")
        for cycle in range(cycles):
            client.send("WORLD_OPEN", world_id)
            opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
            if opened[0] == "WORLD_ERROR":
                raise RuntimeError(f"cycle {cycle}: {opened}")
            client.send("POS", client.player_id, "0", "0", "0", "0")
            client.send("WORLD_RESTORE_REQ", world_id)
            collect_restore(client, world_id)
            source, destination = (
                ("box-a", "box-b") if expected == "box-a"
                else ("box-b", "box-a")
            )
            client.acquire_lease("container:" + source)
            client.acquire_lease("container:" + destination)
            client.send("CONT_MOVE", "cycle-item", destination, "42")
            echo = client.wait_for(
                {"CONT_MOVE", "LEASE_DENIED", "WORLD_ERROR"},
                predicate=lambda m: m[0] != "CONT_MOVE"
                or m[1] == str(client.player_id),
            )
            if echo[0] != "CONT_MOVE":
                raise RuntimeError(f"cycle {cycle}: {echo}")
            client.release_lease("container:" + source)
            client.release_lease("container:" + destination)
            expected = destination
            client.send("WORLD_CLOSE", world_id)
            closed = client.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
            if closed[0] != "WORLD_CLOSED":
                raise RuntimeError(f"cycle {cycle}: {closed}")
            if (cycle + 1) % 10 == 0:
                client.close()
                stop_server(server)
                server = start_server(
                    binary, root, port, work / f"server-{cycle + 1}.log")
                client = WorldClient(
                    "127.0.0.1", port, "cycle",
                    "anon:77777777777777777777777777777777")
                restarts += 1
        client.send("WORLD_OPEN", world_id)
        opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] != "WORLD_OPENED":
            raise RuntimeError(opened)
        client.send("WORLD_RESTORE_REQ", world_id)
        state = collect_restore(client, world_id)
        items_a = state.container_items("box-a")
        items_b = state.container_items("box-b")
        actual = "box-a" if any(x[0] == "cycle-item" for x in items_a) else (
            "box-b" if any(x[0] == "cycle-item" for x in items_b) else "")
        if actual != expected:
            mistakes.append(f"final item={actual}, expected={expected}")
        client.send("WORLD_CLOSE", world_id)
        client.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        manifest = json.loads((root / world_id / "manifest.json").read_text())
        sizes = {
            "manifest": (root / world_id / "manifest.json").stat().st_size,
            "journal": sum(p.stat().st_size for p in (root / world_id / "journal").glob("*")),
            "checkpoint": sum(
                p.stat().st_size for p in (root / world_id / "checkpoints").glob("*")),
        }
        return {
            "ok": not mistakes,
            "cycles": cycles,
            "restarts": restarts,
            "duration_seconds": round(time.monotonic() - started, 3),
            "world_id": world_id,
            "expected_container": expected,
            "actual_container": actual,
            "revision": manifest["latest_revision"],
            "checkpoint_revision": manifest["checkpoint_revision"],
            "bytes": sizes,
            "errors": mistakes,
        }
    finally:
        client.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cycles", type=int, default=100)
    parser.add_argument("--keep", action="store_true")
    parser.add_argument(
        "--record-dir",
        default=str(Path(__file__).resolve().parent.parent / "docs" / "acceptance"))
    args = parser.parse_args()
    work = Path(tempfile.mkdtemp(prefix="bzm-cycle-"))
    binary = work / "bzm-server"
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True)
        report = run(binary, work, choose_port(), args.cycles)
        now = dt.datetime.now(dt.timezone.utc)
        report["recorded_at"] = now.isoformat()
        out = Path(args.record_dir)
        out.mkdir(parents=True, exist_ok=True)
        path = out / f"p2-cycle-{now.strftime('%Y%m%dT%H%M%SZ')}.json"
        path.write_text(json.dumps(report, indent=2) + "\n")
        print(json.dumps(report, indent=2))
        print(f"report: {path}")
        return 0 if report["ok"] else 1
    finally:
        if args.keep:
            print(f"kept: {work}")
        else:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
