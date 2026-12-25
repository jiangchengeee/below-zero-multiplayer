#!/usr/bin/env python3
"""Fast real-process E2E for World roles, read-only enforcement and kicks."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import shutil
import subprocess
import tempfile
from pathlib import Path
from typing import Any

from world_restart_e2e import (
    SERVER_DIR,
    WorldClient,
    choose_port,
    start_server,
    stop_server,
    upload_base,
)


IDENTITIES = {
    "creator": "anon:00000000000000000000000000000001",
    "admin": "anon:00000000000000000000000000000002",
    "reader": "anon:00000000000000000000000000000003",
}


def connect(port: int, name: str, role: str) -> WorldClient:
    return WorldClient(
        host="127.0.0.1",
        port=port,
        name=name,
        identity=IDENTITIES[role],
    )


def wait_role(client: WorldClient, world_id: str, target: str,
              role: str, timeout: float = 5.0) -> None:
    message = client.wait_for(
        {"WORLD_MEMBER_UPDATED", "WORLD_ERROR"},
        timeout=timeout,
        predicate=lambda item: (
            item[0] == "WORLD_ERROR"
            or (item[0] == "WORLD_MEMBER_UPDATED"
                and item[1] == world_id
                and item[2] == target)
        ),
    )
    if message[0] != "WORLD_MEMBER_UPDATED" or message[3] != role:
        raise RuntimeError(f"{client.name}: unexpected role update {message}")


def member_roles(client: WorldClient, world_id: str) -> dict[str, tuple[str, bool]]:
    client.send("WORLD_MEMBERS_REQ", world_id)
    roles: dict[str, tuple[str, bool]] = {}
    while True:
        message = client.wait_for(
            {"WORLD_MEMBER", "WORLD_MEMBERS_END", "WORLD_ERROR"})
        if message[0] == "WORLD_ERROR":
            raise RuntimeError(f"{client.name}: list members failed {message[1:]}")
        if message[0] == "WORLD_MEMBERS_END":
            return roles
        roles[message[2]] = (message[3], message[4] == "1")


def run_scenario(binary: Path, work_dir: Path, port: int) -> dict[str, Any]:
    root = work_dir / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work_dir / "server-1.log")
    clients: list[WorldClient] = []
    world_id = ""
    try:
        creator = connect(port, "creator", "creator")
        admin = connect(port, "admin", "admin")
        reader = connect(port, "reader", "reader")
        clients = [creator, admin, reader]
        creator.send("WORLD_CREATE", "Role E2E", 4)
        created = creator.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"create failed: {created[1:]}")
        world_id = created[1]
        upload_base(creator, world_id, port, b"role-e2e-base")
        creator.send("WORLD_OPEN", world_id)
        creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        for client in (admin, reader):
            client.send("WORLD_JOIN", world_id)
            joined = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
            if joined[0] == "WORLD_ERROR":
                raise RuntimeError(f"{client.name}: join failed {joined[1:]}")

        initial = member_roles(creator, world_id)
        expected_initial = {
            IDENTITIES["creator"]: ("creator", True),
            IDENTITIES["admin"]: ("member", True),
            IDENTITIES["reader"]: ("member", True),
        }
        if initial != expected_initial:
            raise RuntimeError(f"initial roles={initial}")

        creator.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["admin"], "admin")
        for client in clients:
            wait_role(client, world_id, IDENTITIES["admin"], "admin")

        admin.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["reader"], "readonly")
        for client in clients:
            wait_role(client, world_id, IDENTITIES["reader"], "readonly")

        reader.send("LEASE_ACQUIRE", "reader-lease", "container:box", "transient", 3000)
        denied = reader.wait_for({"LEASE_GRANTED", "LEASE_DENIED"})
        if denied[:4] != ["LEASE_DENIED", "reader-lease", "container:box", "read_only"]:
            raise RuntimeError(f"readonly acquire was not denied: {denied}")
        reader.send("CONT_MOVE", "item", "box", "42")
        denied = reader.wait_for({"CONT_MOVE", "LEASE_DENIED", "WORLD_ERROR"})
        if denied[:4] != ["LEASE_DENIED", "mutation", "container:box", "read_only"]:
            raise RuntimeError(f"readonly mutation was not denied: {denied}")
        reader.send(
            "SIM_ACQUIRE", "reader-sim", "creature:fish-role",
            "transient", 3000)
        denied = reader.wait_for({"SIM_GRANTED", "SIM_DENIED"})
        if denied != ["SIM_DENIED", "reader-sim", "creature:fish-role", "read_only"]:
            raise RuntimeError(f"readonly simulation claim was not denied: {denied}")
        reader.send(
            "ENTITY_FIELDS", "seatrucktopology", "world", "delta", "bad")
        denied = reader.wait_for({"ENTITY_FIELDS", "LEASE_DENIED", "WORLD_ERROR"})
        if denied[:4] != [
                "LEASE_DENIED", "mutation", "seatrucktopology:world", "read_only"]:
            raise RuntimeError(f"readonly topology write was not denied: {denied}")
        reader.send("PLAYER_STATE", "MVoKSVZOCWl0ZW0JNDIK")
        denied = reader.wait_for({"WORLD_ERROR"})
        if denied != ["WORLD_ERROR", "player", "read_only"]:
            raise RuntimeError(f"readonly private state was not denied: {denied}")

        # Admin cannot create peers or touch the creator, but may kick ordinary
        # and read-only members.
        admin.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["reader"], "admin")
        forbidden = admin.wait_for({"WORLD_ERROR"})
        if forbidden[1:] != ["role", "forbidden"]:
            raise RuntimeError(f"admin promoted peer: {forbidden}")
        admin.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["creator"], "readonly")
        forbidden = admin.wait_for({"WORLD_ERROR"})
        if forbidden[1:] != ["role", "forbidden"]:
            raise RuntimeError(f"admin changed creator: {forbidden}")

        admin.send("WORLD_MEMBER_KICK", world_id, IDENTITIES["reader"])
        for client in (creator, admin, reader):
            wait_role(client, world_id, IDENTITIES["reader"], "blocked")
        reader.send("WORLD_JOIN", world_id)
        blocked = reader.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if blocked[1:] != ["join", "blocked"]:
            raise RuntimeError(f"blocked member rejoined: {blocked}")
        reader.send(
            "SIM_ACQUIRE", "blocked-sim", "creature:fish-role",
            "transient", 3000)
        denied = reader.wait_for({"SIM_GRANTED", "SIM_DENIED"})
        if denied != [
                "SIM_DENIED", "blocked-sim", "creature:fish-role",
                "not_in_session"]:
            raise RuntimeError(f"blocked member simulation claim was not denied: {denied}")

        creator.send("WORLD_MEMBER_UNBLOCK", world_id, IDENTITIES["reader"])
        unblocked = creator.wait_for(
            {"WORLD_MEMBER_UPDATED"},
            predicate=lambda item: item[2] == IDENTITIES["reader"],
        )
        if unblocked[3] != "unblocked":
            raise RuntimeError(f"unblock failed: {unblocked}")
        reader.send("WORLD_JOIN", world_id)
        rejoined = reader.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if rejoined[0] != "WORLD_OPENED":
            raise RuntimeError(f"unblocked member could not rejoin: {rejoined}")
        # Unblock restores access as a normal member; apply read-only again
        # before restart to verify the role itself is durable.
        creator.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["reader"], "readonly")
        for client in clients:
            wait_role(client, world_id, IDENTITIES["reader"], "readonly")

        creator.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["creator"], "readonly")
        forbidden = creator.wait_for({"WORLD_ERROR"})
        if forbidden[1:] != ["role", "forbidden"]:
            raise RuntimeError(f"creator changed own role: {forbidden}")

        creator.send("WORLD_CLOSE", world_id)
        closed = creator.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"close failed: {closed}")
    finally:
        for client in clients:
            client.close()
        stop_server(server)

    server = start_server(binary, root, port, work_dir / "server-2.log")
    reopened: list[WorldClient] = []
    try:
        creator = connect(port, "creator", "creator")
        admin = connect(port, "admin", "admin")
        reader = connect(port, "reader", "reader")
        reopened = [creator, admin, reader]
        reader.send("WORLD_OPEN", world_id)
        denied_open = reader.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if denied_open[1:] != ["open", "read_only_cannot_coordinate"]:
            raise RuntimeError(f"readonly opened empty world: {denied_open}")

        creator.send("WORLD_OPEN", world_id)
        creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        for client in (admin, reader):
            client.send("WORLD_JOIN", world_id)
            joined = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
            if joined[0] != "WORLD_OPENED":
                raise RuntimeError(f"reopen join failed: {joined}")
        persisted = member_roles(creator, world_id)
        expected = {
            IDENTITIES["creator"]: ("creator", True),
            IDENTITIES["admin"]: ("admin", True),
            IDENTITIES["reader"]: ("readonly", True),
        }
        if persisted != expected:
            raise RuntimeError(f"roles after restart={persisted}")

        admin.acquire_lease("container:role-box")
        admin.send("CONT_MOVE", "role-item", "role-box", "42")
        echo = admin.wait_for(
            {"CONT_MOVE", "LEASE_DENIED", "WORLD_ERROR"},
            predicate=lambda item: item[0] != "CONT_MOVE"
            or item[1] == str(admin.player_id),
        )
        if echo[0] != "CONT_MOVE":
            raise RuntimeError(f"admin mutation failed: {echo}")
        admin.release_lease("container:role-box")
        creator.send("WORLD_CLOSE", world_id)
        creator.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        manifest = json.loads((root / world_id / "manifest.json").read_text())
        if manifest.get("status") != "OFFLINE":
            raise RuntimeError(f"world did not checkpoint offline: {manifest}")
        return {
            "ok": True,
            "world_id": world_id,
            "roles_after_restart": persisted,
            "admin_mutation_revision": manifest["checkpoint_revision"],
        }
    finally:
        for client in reopened:
            client.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    parser.add_argument(
        "--record-dir", default=str(Path(__file__).resolve().parent.parent / "docs" / "acceptance"))
    args = parser.parse_args()
    work_dir = Path(tempfile.mkdtemp(prefix="bzm-members-e2e-"))
    binary = work_dir / "bzm-server"
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR,
            check=True,
        )
        report = run_scenario(binary, work_dir, choose_port())
        report["recorded_at"] = dt.datetime.now(dt.timezone.utc).isoformat()
        path = Path(args.record_dir)
        path.mkdir(parents=True, exist_ok=True)
        stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
        report_path = path / f"p1-members-{stamp}.json"
        report_path.write_text(
            json.dumps(report, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
        )
        print(json.dumps(report, ensure_ascii=False, indent=2))
        print(f"report: {report_path}", flush=True)
        return 0
    finally:
        if args.keep:
            print(f"kept test directory: {work_dir}", flush=True)
        else:
            shutil.rmtree(work_dir, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
