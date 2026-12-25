#!/usr/bin/env python3
"""Protocol-level spatial isolation check using explicit ENTITY_LOADED sets."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import shutil
import subprocess
import sys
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


def identity(index: int) -> str:
    return f"anon:{index:032x}"


def create_members(port: int) -> tuple[str, list[WorldClient]]:
    clients = [WorldClient("127.0.0.1", port, f"p{i}", identity(i + 1))
               for i in range(4)]
    host = clients[0]
    host.send("WORLD_CREATE", "Spatial Routing", 4)
    created = host.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
    if created[0] == "WORLD_ERROR":
        raise RuntimeError(f"create failed: {created}")
    world_id = created[1]
    upload_base(host, world_id, port, b"spatial-routing")
    host.send("WORLD_OPEN", world_id)
    host.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    for client in clients[1:]:
        client.send("WORLD_JOIN", world_id)
        joined = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if joined[0] == "WORLD_ERROR":
            raise RuntimeError(f"join failed: {joined}")
    for index, client in enumerate(clients):
        client.send("POS", client.player_id, str(index * 500), "0", "0", "0")
        client.send("WORLD_RESTORE_REQ", world_id)
        collect_restore(client, world_id)
    return world_id, clients


def seed(host: WorldClient) -> None:
    host.send("CONT_SYNC_BEGIN", "spatial-seed")
    host.wait_for({"CONT_SYNC_BEGIN"})
    for region in range(4):
        source = f"region-{region}-source"
        host.send("CONT_SYNC", source, "spatial-seed", 0, 1,
                  f"item-{region}", 43, "")
    host.send("CONT_SYNC_END", "spatial-seed")
    time.sleep(0.3)


def run_scenario(binary: Path, work_dir: Path, port: int) -> dict:
    root = work_dir / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work_dir / "server.log")
    clients: list[WorldClient] = []
    world_id = ""
    try:
        world_id, clients = create_members(port)
        seed(clients[0])
        for region, client in enumerate(clients):
            client.send(
                "ENTITY_LOADED", "container",
                f"region-{region}-source", f"region-{region}-destination")
        time.sleep(0.3)
        for region, client in enumerate(clients):
            client.acquire_lease(f"container:region-{region}-source")
            client.acquire_lease(f"container:region-{region}-destination")
            client.send(
                "CONT_MOVE", f"item-{region}",
                f"region-{region}-destination", "43")
            echo = client.wait_for(
                {"CONT_MOVE", "LEASE_DENIED", "WORLD_ERROR"},
                predicate=lambda message, client=client: (
                    message[0] != "CONT_MOVE"
                    or message[1] == str(client.player_id)
                ),
            )
            if echo[0] != "CONT_MOVE":
                raise RuntimeError(f"region {region} move failed: {echo}")
            client.release_lease(f"container:region-{region}-source")
            client.release_lease(f"container:region-{region}-destination")
        time.sleep(0.5)
        received = []
        for client in clients:
            while True:
                message = client.connection.read_line(0.05)
                if message is None:
                    break
                if message[0] == "CONT_MOVE":
                    client.pending.append(message)
            foreign = [m for m in client.pending if m[0] == "CONT_MOVE"
                       and m[1] != str(client.player_id)]
            received.append({
                "player_id": client.player_id,
                # wait_for consumed the required sender echo above.
                "own_moves": 1,
                "foreign_moves": len(foreign),
            })
        if any(row["own_moves"] != 1 or row["foreign_moves"] != 0
               for row in received):
            raise RuntimeError(f"spatial routing mismatch: {received}")
        clients[0].send("WORLD_CLOSE", world_id)
        closed = clients[0].wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"close failed: {closed}")
    finally:
        for client in clients:
            client.close()
        stop_server(server)
    return {
        "ok": True,
        "world_id": world_id,
        "routing": received,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    parser.add_argument(
        "--record-dir",
        default=str(Path(__file__).resolve().parent.parent / "docs" / "acceptance"))
    args = parser.parse_args()
    work = Path(tempfile.mkdtemp(prefix="bzm-spatial-protocol-"))
    binary = work / "bzm-server"
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True)
        report = run_scenario(binary, work, choose_port())
        now = dt.datetime.now(dt.timezone.utc)
        report["recorded_at"] = now.isoformat()
        out = Path(args.record_dir)
        out.mkdir(parents=True, exist_ok=True)
        path = out / f"p1-spatial-protocol-{now.strftime('%Y%m%dT%H%M%SZ')}.json"
        path.write_text(json.dumps(report, indent=2) + "\n")
        print(json.dumps(report, indent=2))
        print(f"report: {path}")
        return 0
    finally:
        if args.keep:
            print(f"kept: {work}")
        else:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
