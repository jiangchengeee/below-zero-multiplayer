#!/usr/bin/env python3
"""Public-server TCP world lifecycle smoke with a post-close service restart."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import secrets
import socket
import subprocess
import time

from world_restart_e2e import (
    WorldClient,
    collect_restore,
    upload_base,
)


def wait_port(host: str, port: int, timeout: float = 15.0) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with socket.create_connection((host, port), timeout=1):
                return
        except OSError:
            time.sleep(0.2)
    raise RuntimeError(f"{host}:{port} did not reopen")


def run(host: str, port: int, restart_ssh: str) -> dict:
    token = secrets.token_hex(16)
    host_client = WorldClient(
        host, port, "smoke-host", "anon:" + token)
    guest_client: WorldClient | None = None
    reopen: WorldClient | None = None
    try:
        host_client.send(
            "WORLD_CREATE", "RC smoke " + token[:8], 4)
        created = host_client.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"create failed: {created[1:]}")
        world_id = created[1]
        upload_base(
            host_client, world_id, port, ("smoke-" + token).encode(),
            tcp_host=host)
        host_client.send("WORLD_OPEN", world_id)
        opened = host_client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] == "WORLD_ERROR":
            raise RuntimeError(f"open failed: {opened[1:]}")
        host_client.send("POS", "0", "0", "0", "0", "0")
        host_client.send("WORLD_RESTORE_REQ", world_id)
        collect_restore(host_client, world_id)
        host_client.send("INWORLD")

        guest_client = WorldClient(
            host, port, "smoke-guest", "anon:" + secrets.token_hex(16))
        guest_client.send("POS", "0", "0", "0", "0", "0")
        guest_client.send("WORLD_JOIN", world_id)
        joined = guest_client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if joined[0] == "WORLD_ERROR":
            raise RuntimeError(f"join failed: {joined[1:]}")
        guest_client.send("WORLD_RESTORE_REQ", world_id)
        collect_restore(guest_client, world_id)
        guest_client.send("INWORLD")

        machine_uid = "public-smoke-filter"
        machine = "basemachine:" + machine_uid
        guest_client.acquire_simulation(machine)
        guest_client.acquire_lease(machine)
        guest_client.send(
            "ENTITY_FIELDS", "basemachine", machine_uid,
            "kind", "filtration", "water_time", "547", "salt_time", "126",
        )
        echo = guest_client.wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or message[2] == "basemachine" and message[3] == machine_uid,
        )
        if echo[0] == "WORLD_ERROR":
            raise RuntimeError(f"machine mutation failed: {echo}")
        guest_client.release_lease(machine)
        guest_client.release_simulation(machine)

        host_client.send("WORLD_CLOSE", world_id)
        closed = host_client.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"close failed: {closed}")
        guest_client.close()
        guest_client = None
        host_client.close()
        host_client = None

        subprocess.run(
            ["ssh", "-o", "BatchMode=yes", restart_ssh,
             "systemctl restart bzm-server"],
            check=True)
        wait_port(host, port)

        reopen = WorldClient(
            host, port, "smoke-reopen", "anon:" + token)
        reopen.send("WORLD_OPEN", world_id)
        opened = reopen.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] == "WORLD_ERROR":
            raise RuntimeError(f"reopen failed: {opened[1:]}")
        reopen.send("POS", "0", "0", "0", "0", "0")
        reopen.send("WORLD_RESTORE_REQ", world_id)
        restored = collect_restore(reopen, world_id)
        machine_fields = restored.durable_entities.get(
            "basemachine|" + machine_uid)
        if machine_fields != {
            "kind": "filtration", "salt_time": "126", "water_time": "547",
        }:
            raise RuntimeError(f"restored machine mismatch: {machine_fields}")
        reopen.send("WORLD_CLOSE", world_id)
        reopen.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        reopen.send("WORLD_DELETE", world_id)
        deleted = reopen.wait_for({"WORLD_DELETED", "WORLD_ERROR"})
        if deleted[0] != "WORLD_DELETED":
            raise RuntimeError(f"cleanup failed: {deleted}")
        return {
            "ok": True,
            "host": host,
            "port": port,
            "world_id": world_id,
            "created": True,
            "imported": True,
            "guest_joined": True,
            "p2_machine_mutated": True,
            "closed_before_restart": True,
            "restored_after_restart": True,
            "temporary_world_deleted": True,
            "recorded_at": dt.datetime.now(dt.timezone.utc).isoformat(),
        }
    finally:
        for client in (reopen, guest_client, host_client):
            if client is not None:
                client.close()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="8.148.11.139")
    parser.add_argument("--port", type=int, default=7888)
    parser.add_argument("--restart-ssh", default="root@8.148.11.139")
    args = parser.parse_args()
    print(json.dumps(run(args.host, args.port, args.restart_ssh), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
