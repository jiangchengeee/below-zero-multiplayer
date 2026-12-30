#!/usr/bin/env python3
"""Real-process E2E for lobby policy, applications, creator kick and persistence."""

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
    "first": "anon:00000000000000000000000000000002",
    "second": "anon:00000000000000000000000000000003",
    "third": "anon:00000000000000000000000000000004",
}


def connect(port: int, name: str, role: str) -> WorldClient:
    return WorldClient(
        host="127.0.0.1",
        port=port,
        name=name,
        identity=IDENTITIES[role],
    )


def create_world(
    creator: WorldClient, name: str, max_players: int, join_mode: str, public: bool,
) -> str:
    creator.send(
        "WORLD_CREATE", name, max_players, join_mode, "1" if public else "0")
    created = creator.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
    if created[0] != "WORLD_CREATED":
        raise RuntimeError(f"create failed: {created}")
    if created[4] != str(max_players) or created[5] != join_mode \
            or created[6] != ("1" if public else "0"):
        raise RuntimeError(f"created policy mismatch: {created}")
    return created[1]


def lobby(client: WorldClient, query: str = "", *, mine: bool = False) -> list[list[str]]:
    if mine:
        client.send("WORLD_LIST", "", "mine")
    else:
        client.send("WORLD_LIST", query)
    items: list[list[str]] = []
    while True:
        message = client.wait_for({"WORLD_ITEM", "WORLD_LIST_END", "WORLD_ERROR"})
        if message[0] == "WORLD_ERROR":
            raise RuntimeError(f"{client.name}: lobby failed {message[1:]}")
        if message[0] == "WORLD_LIST_END":
            return items
        items.append(message)


def check_private_search(creator: WorldClient, outsider: WorldClient, world_id: str) -> None:
    creator.send("WORLD_OPEN", world_id)
    if creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})[0] != "WORLD_OPENED":
        raise RuntimeError("private world open failed")
    creator.restore_and_enter(world_id)
    if any(row[1] == world_id for row in lobby(outsider)):
        raise RuntimeError("ready private world leaked into public lobby")
    rows = lobby(outsider, world_id)
    if len(rows) != 1 or rows[0][1] != world_id or rows[0][13] != "":
        raise RuntimeError(f"ready private exact search mismatch: {rows}")
    creator.send("WORLD_CLOSE", world_id)
    if creator.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})[0] != "WORLD_CLOSED":
        raise RuntimeError("private world close failed")
    if lobby(outsider, world_id):
        raise RuntimeError("offline private world visible by UID")


def members(
    client: WorldClient, world_id: str,
) -> tuple[dict[str, tuple[str, bool]], list[str]]:
    client.send("WORLD_MEMBERS_REQ", world_id)
    result: dict[str, tuple[str, bool]] = {}
    applicants: list[str] = []
    while True:
        message = client.wait_for({
            "WORLD_MEMBER", "WORLD_APPLICANT", "WORLD_MEMBERS_END", "WORLD_ERROR",
        })
        if message[0] == "WORLD_ERROR":
            raise RuntimeError(f"{client.name}: members failed {message[1:]}")
        if message[0] == "WORLD_MEMBERS_END":
            return result, applicants
        if message[0] == "WORLD_APPLICANT":
            applicants.append(message[2])
        else:
            result[message[2]] = (message[3], message[4] == "1")


def leave_and_wait(client: WorldClient) -> None:
    client.send("ROOM_LEAVE")
    client.send("ROOM_INFO")
    # ROOM_DISSOLVED can arrive before the reply to ROOM_INFO.
    reply = client.wait_for({"ROOM_INFO_END", "ERROR"})
    if reply != ["ERROR", "room_not_joined"]:
        raise RuntimeError(f"{client.name}: still in room after leave: {reply}")


def wait_update(client: WorldClient, world_id: str, target: str, role: str) -> None:
    message = client.wait_for(
        {"WORLD_MEMBER_UPDATED", "WORLD_ERROR"},
        predicate=lambda item: (
            item[0] == "WORLD_ERROR"
            or (item[0] == "WORLD_MEMBER_UPDATED"
                and item[1] == world_id and item[2] == target)
        ),
    )
    if message[0] != "WORLD_MEMBER_UPDATED" or message[3] != role:
        raise RuntimeError(f"{client.name}: expected {role}, got {message}")


def run_scenario(binary: Path, work_dir: Path, port: int) -> dict[str, Any]:
    root = work_dir / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work_dir / "server-1.log")
    clients: list[WorldClient] = []
    public_id = ""
    private_id = ""
    direct_id = ""
    try:
        creator = connect(port, "creator", "creator")
        first = connect(port, "first", "first")
        second = connect(port, "second", "second")
        third = connect(port, "third", "third")
        clients = [creator, first, second, third]

        public_id = create_world(creator, "Policy Public", 4, "apply", True)
        private_id = create_world(creator, "Policy Private", 4, "open", False)
        if lobby(second) or lobby(second, public_id) or lobby(second, private_id):
            raise RuntimeError("unprepared worlds are discoverable")
        own_ids = {row[1] for row in lobby(creator, mine=True)}
        if own_ids != {public_id, private_id}:
            raise RuntimeError(f"creator management list mismatch: {own_ids}")
        upload_base(creator, private_id, port, b"private-e2e-base")
        check_private_search(creator, second, private_id)
        upload_base(creator, public_id, port, b"policy-e2e-base")
        creator.send("WORLD_OPEN", public_id)
        opened = creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] != "WORLD_OPENED":
            raise RuntimeError(f"open failed: {opened}")

        if lobby(second) or lobby(second, public_id):
            raise RuntimeError("active world visible before coordinator INWORLD")
        second.send("WORLD_JOIN", public_id)
        early = second.wait_for({"WORLD_JOIN_PENDING", "WORLD_OPENED", "WORLD_ERROR"})
        if early != ["WORLD_ERROR", "join", "room_not_ready"]:
            raise RuntimeError(f"early join should fail before approval: {early}")
        creator.restore_and_enter(public_id)
        visible = lobby(second)
        visible_ids = [item[1] for item in visible]
        if public_id not in visible_ids or private_id in visible_ids:
            raise RuntimeError(f"public lobby visibility mismatch: {visible_ids}")
        if lobby(second, "world_missing1234"):
            raise RuntimeError("missing exact UID returned lobby rows")
        own_ids = [item[1] for item in lobby(creator, mine=True)]
        if public_id not in own_ids or private_id not in own_ids:
            raise RuntimeError(f"creator cannot see own private world: {own_ids}")
        public_item = next(item for item in visible if item[1] == public_id)
        if public_item[11:14] != ["apply", "1", ""]:
            raise RuntimeError(f"public item policy/access mismatch: {public_item}")

        first.send("WORLD_JOIN", public_id)
        pending = first.wait_for({"WORLD_JOIN_PENDING", "WORLD_OPENED", "WORLD_ERROR"})
        if pending != ["WORLD_JOIN_PENDING", public_id]:
            raise RuntimeError(f"application was not pending: {pending}")
        applicant = creator.wait_for(
            {"WORLD_APPLICANT"},
            predicate=lambda item: item[1] == public_id
            and item[2] == IDENTITIES["first"],
        )
        if applicant[2] != IDENTITIES["first"]:
            raise RuntimeError(f"creator applicant notice mismatch: {applicant}")

        preview_members, preview_applications = members(first, public_id)
        if preview_members != {IDENTITIES["creator"]: ("creator", True)} \
                or preview_applications:
            raise RuntimeError(
                f"pending applicant preview mismatch: "
                f"{preview_members} {preview_applications}")
        second.send("WORLD_MEMBER_APPROVE", public_id, IDENTITIES["first"])
        forbidden = second.wait_for({"WORLD_ERROR"})
        if forbidden != ["WORLD_ERROR", "approve", "not_creator"]:
            raise RuntimeError(f"non-creator approved application: {forbidden}")

        creator.send("WORLD_MEMBER_APPROVE", public_id, IDENTITIES["first"])
        decided = creator.wait_for({
            "WORLD_APPLICANT_DECIDED", "WORLD_ERROR",
        })
        if decided != [
                "WORLD_APPLICANT_DECIDED", public_id, IDENTITIES["first"], "accepted"]:
            raise RuntimeError(f"approval acknowledgement mismatch: {decided}")
        accepted = first.wait_for({"WORLD_JOIN_ACCEPTED", "WORLD_ERROR"})
        if accepted != ["WORLD_JOIN_ACCEPTED", public_id]:
            raise RuntimeError(f"applicant acceptance mismatch: {accepted}")
        wait_update(creator, public_id, IDENTITIES["first"], "member")
        first.send("WORLD_JOIN", public_id)
        opened = first.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] != "WORLD_OPENED":
            raise RuntimeError(f"approved applicant could not join: {opened}")

        second.send("WORLD_JOIN", public_id)
        if second.wait_for({"WORLD_JOIN_PENDING", "WORLD_ERROR"})[0] != "WORLD_JOIN_PENDING":
            raise RuntimeError("second application was not pending")
        creator.wait_for(
            {"WORLD_APPLICANT"},
            predicate=lambda item: item[2] == IDENTITIES["second"],
        )
        creator.send("WORLD_MEMBER_REJECT", public_id, IDENTITIES["second"])
        rejected_ack = creator.wait_for({"WORLD_APPLICANT_DECIDED", "WORLD_ERROR"})
        if rejected_ack != [
                "WORLD_APPLICANT_DECIDED", public_id, IDENTITIES["second"], "rejected"]:
            raise RuntimeError(f"rejection ack mismatch: {rejected_ack}")
        rejected = second.wait_for({"WORLD_JOIN_REJECTED", "WORLD_ERROR"})
        if rejected != ["WORLD_JOIN_REJECTED", public_id]:
            raise RuntimeError(f"applicant rejection mismatch: {rejected}")

        third.send("WORLD_JOIN", public_id)
        if third.wait_for({"WORLD_JOIN_PENDING", "WORLD_ERROR"})[0] != "WORLD_JOIN_PENDING":
            raise RuntimeError("third application was not pending")
        creator.wait_for(
            {"WORLD_APPLICANT"},
            predicate=lambda item: item[2] == IDENTITIES["third"],
        )
        listed_members, pending_applicants = members(creator, public_id)
        if listed_members != {
            IDENTITIES["creator"]: ("creator", True),
            IDENTITIES["first"]: ("member", True),
        } or pending_applicants != [IDENTITIES["third"]]:
            raise RuntimeError(
                f"member/application list mismatch: {listed_members} {pending_applicants}")

        leave_and_wait(first)
        leave_and_wait(creator)

        direct_id = create_world(creator, "Direct Full", 2, "open", True)
        upload_base(creator, direct_id, port, b"direct-full-base")
        creator.send("WORLD_OPEN", direct_id)
        if creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})[0] != "WORLD_OPENED":
            raise RuntimeError("direct world open failed")
        creator.restore_and_enter(direct_id)
        second.send("WORLD_JOIN", direct_id)
        if second.wait_for({"WORLD_OPENED", "WORLD_ERROR"})[0] != "WORLD_OPENED":
            raise RuntimeError("direct join did not become a member immediately")
        third.send("WORLD_JOIN", direct_id)
        full = third.wait_for({"WORLD_ERROR"})
        if full != ["WORLD_ERROR", "join", "session_full"]:
            raise RuntimeError(f"full direct join mismatch: {full}")

        creator.pending.clear()
        second.pending.clear()
        creator.send("WORLD_MEMBER_KICK", direct_id, IDENTITIES["second"])
        kicked_creator = creator.wait_for({
            "ROOM_LEFT", "WORLD_MEMBER_UPDATED", "WORLD_ERROR",
        })
        if kicked_creator[0] == "ROOM_LEFT":
            kicked_creator = creator.wait_for({"WORLD_MEMBER_UPDATED", "WORLD_ERROR"})
        if kicked_creator != [
                "WORLD_MEMBER_UPDATED", direct_id, IDENTITIES["second"], "kicked"]:
            raise RuntimeError(f"kick update mismatch: {kicked_creator}")
        kicked_member = second.wait_for({"WORLD_MEMBER_UPDATED", "WORLD_ERROR"})
        if kicked_member != [
                "WORLD_MEMBER_UPDATED", direct_id, IDENTITIES["second"], "kicked"]:
            raise RuntimeError(f"kicked client notice mismatch: {kicked_member}")
        second.send("WORLD_JOIN", direct_id)
        rejoined = second.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if rejoined[0] != "WORLD_OPENED":
            raise RuntimeError(f"kicked member could not cleanly rejoin: {rejoined}")
        creator.send("WORLD_CLOSE", direct_id)
        if creator.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})[0] != "WORLD_CLOSED":
            raise RuntimeError("direct world close failed")
    finally:
        for client in clients:
            client.close()
        stop_server(server)

    server = start_server(binary, root, port, work_dir / "server-2.log")
    reopened: list[WorldClient] = []
    try:
        creator = connect(port, "creator-2", "creator")
        first = connect(port, "first-2", "first")
        second = connect(port, "second-2", "second")
        third = connect(port, "third-2", "third")
        reopened = [creator, first, second, third]

        if lobby(second) or lobby(second, public_id) or lobby(second, private_id):
            raise RuntimeError("offline worlds are discoverable after restart")
        check_private_search(creator, second, private_id)

        persisted_members, persisted_applications = members(creator, public_id)
        if persisted_members != {
            IDENTITIES["creator"]: ("creator", True),
            IDENTITIES["first"]: ("member", True),
        } or persisted_applications != [IDENTITIES["third"]]:
            raise RuntimeError(
                f"restart membership/application mismatch: "
                f"{persisted_members} {persisted_applications}")

        creator.send("WORLD_OPEN", public_id)
        if creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})[0] != "WORLD_OPENED":
            raise RuntimeError("persisted apply world reopen failed")
        creator.restore_and_enter(public_id)
        if [row[1] for row in lobby(second)] != [public_id]:
            raise RuntimeError("reopened public world missing after INWORLD")
        creator.send("WORLD_MEMBER_APPROVE", public_id, IDENTITIES["third"])
        accepted = creator.wait_for({"WORLD_APPLICANT_DECIDED", "WORLD_ERROR"})
        if accepted[0] != "WORLD_APPLICANT_DECIDED" or accepted[3] != "accepted":
            raise RuntimeError(f"persisted application approval failed: {accepted}")
        third.send("WORLD_JOIN", public_id)
        if third.wait_for({"WORLD_OPENED", "WORLD_ERROR"})[0] != "WORLD_OPENED":
            raise RuntimeError("persisted approved member could not join")
        creator.send("WORLD_CLOSE", public_id)
        if creator.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})[0] != "WORLD_CLOSED":
            raise RuntimeError("persisted apply world close failed")

        manifest = json.loads((root / public_id / "manifest.json").read_text())
        if manifest.get("join_mode") != "apply" or manifest.get("public") is not True:
            raise RuntimeError(f"manifest policy not persisted: {manifest}")
        return {
            "ok": True,
            "world_id": public_id,
            "private_world_id": private_id,
            "direct_world_id": direct_id,
            "hidden_before_inworld": True,
            "early_join_rejected": True,
            "mine_includes_unprepared": True,
            "public_lobby_visible": True,
            "private_lobby_hidden": True,
            "exact_uid_search": True,
            "apply_pending_approve_reject": True,
            "direct_join_and_full": True,
            "creator_kick_and_rejoin": True,
            "policy_and_applications_persisted": True,
        }
    finally:
        for client in reopened:
            client.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    parser.add_argument(
        "--record-dir",
        default=str(Path(__file__).resolve().parent.parent / "docs" / "acceptance"),
    )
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
        report_path = path / f"1.0-room-policy-{stamp}.json"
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
