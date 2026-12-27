#!/usr/bin/env python3
"""Public-server smoke for the old-UI persistent room policy."""

from __future__ import annotations

import argparse
import base64
import datetime as dt
import json
import secrets
from pathlib import Path

from world_restart_e2e import WorldClient, upload_base


def list_rooms(client: WorldClient, query: str = "") -> list[list[str]]:
    client.send("WORLD_LIST", query)
    rows: list[list[str]] = []
    while True:
        message = client.wait_for({"WORLD_ITEM", "WORLD_LIST_END", "WORLD_ERROR"})
        if message[0] == "WORLD_ERROR":
            raise RuntimeError(f"list failed: {message}")
        if message[0] == "WORLD_LIST_END":
            return rows
        rows.append(message)


def run(host: str, port: int) -> dict:
    token = secrets.token_hex(12)
    creator = WorldClient(host, port, "policy-creator", "anon:" + secrets.token_hex(16))
    player = WorldClient(host, port, "policy-player", "anon:" + secrets.token_hex(16))
    public_id = ""
    private_id = ""
    try:
        creator.send("WORLD_CREATE", "Policy " + token[:6], 4, "apply", "1")
        created = creator.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] != "WORLD_CREATED" or created[5:] != ["apply", "1"]:
            raise RuntimeError(f"public create failed: {created}")
        public_id = created[1]

        creator.send("WORLD_CREATE", "Private " + token[:6], 4, "open", "0")
        created = creator.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] != "WORLD_CREATED":
            raise RuntimeError(f"private create failed: {created}")
        private_id = created[1]

        if list_rooms(player):
            raise RuntimeError("unprepared worlds leaked into the lobby")
        for hidden_id in (public_id, private_id):
            if list_rooms(player, hidden_id):
                raise RuntimeError(
                    f"unprepared world was found by exact UID: {hidden_id}")

        icon_b64 = base64.b64encode(
            (Path(__file__).resolve().parent.parent / "assets" / "bzm_newgame.jpg")
            .read_bytes()
        ).decode()
        creator.send(
            "WORLD_IMPORT_META", public_id, "生存  ·  17 小时 26 分钟  ·  Test",
            "SavedSeatruck,SavedSnowfox", icon_b64, "PolicyHost")
        upload_base(creator, public_id, port, ("policy-" + token).encode(), tcp_host=host)
        creator.send("WORLD_OPEN", public_id)
        if creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})[0] != "WORLD_OPENED":
            raise RuntimeError("public open failed")
        if list_rooms(player) or list_rooms(player, public_id):
            raise RuntimeError("ACTIVE world became visible before host INWORLD")
        player.send("WORLD_JOIN", public_id)
        not_ready = player.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if not_ready != ["WORLD_ERROR", "join", "room_not_ready"]:
            raise RuntimeError(f"early join was not rejected: {not_ready}")

        creator.send("INWORLD")
        empty_ids = [row[1] for row in list_rooms(player)]
        if public_id not in empty_ids or private_id in empty_ids:
            raise RuntimeError("ready public/private lobby visibility mismatch")
        detail_row = list_rooms(player, public_id)[0]
        if detail_row[15] != "1" or detail_row[16] != creator.identity \
                or detail_row[17] != "生存  ·  17 小时 26 分钟  ·  Test" \
                or detail_row[18] != "SavedSeatruck,SavedSnowfox" \
                or detail_row[19] != "1" or detail_row[20] != "PolicyHost":
            raise RuntimeError(f"world detail metadata mismatch: {detail_row}")
        player.send("WORLD_ICON_REQ", public_id)
        icon = player.wait_for({"WORLD_ICON", "WORLD_ERROR"})
        if icon != ["WORLD_ICON", public_id, icon_b64]:
            raise RuntimeError("world screenshot preview mismatch")

        player.send("WORLD_MEMBERS_REQ", public_id)
        preview = player.wait_for({"WORLD_MEMBER", "WORLD_ERROR"})
        if preview[0] != "WORLD_MEMBER" or preview[2] != creator.identity \
                or preview[3] != "creator":
            raise RuntimeError(f"member preview mismatch: {preview}")
        player.wait_for({"WORLD_MEMBERS_END", "WORLD_ERROR"})

        player.send("WORLD_JOIN", public_id)
        pending = player.wait_for({"WORLD_JOIN_PENDING", "WORLD_OPENED", "WORLD_ERROR"})
        if pending != ["WORLD_JOIN_PENDING", public_id]:
            raise RuntimeError(f"apply mode did not queue a request: {pending}")
        applicant = creator.wait_for(
            {"WORLD_APPLICANT"},
            predicate=lambda item: item[2] == player.identity,
        )
        creator.send("WORLD_MEMBER_APPROVE", public_id, player.identity)
        decided = creator.wait_for({"WORLD_APPLICANT_DECIDED", "WORLD_ERROR"})
        if decided[0] != "WORLD_APPLICANT_DECIDED" or decided[3] != "accepted":
            raise RuntimeError(f"approve failed: {decided}")
        accepted = player.wait_for({"WORLD_JOIN_ACCEPTED", "WORLD_ERROR"})
        if accepted[0] != "WORLD_JOIN_ACCEPTED":
            raise RuntimeError(f"acceptance notice failed: {accepted}")
        player.send("WORLD_JOIN", public_id)
        if player.wait_for({"WORLD_OPENED", "WORLD_ERROR"})[0] != "WORLD_OPENED":
            raise RuntimeError("approved member could not join")

        creator.send("WORLD_MEMBER_KICK", public_id, player.identity)
        creator.wait_for(
            {"WORLD_MEMBER_UPDATED", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_MEMBER_UPDATED"
            and item[1] == public_id and item[2] == player.identity and item[3] == "kicked",
        )
        kicked = player.wait_for(
            {"WORLD_MEMBER_UPDATED", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_MEMBER_UPDATED"
            and item[3] == "kicked",
        )
        if kicked[2] != player.identity:
            raise RuntimeError(f"kicked notice mismatch: {kicked}")

        player.send("WORLD_JOIN", public_id)
        if player.wait_for({"WORLD_JOIN_PENDING", "WORLD_ERROR"})[0] != "WORLD_JOIN_PENDING":
            raise RuntimeError("kicked player was not able to apply again")
        creator.wait_for(
            {"WORLD_APPLICANT"},
            predicate=lambda item: item[2] == player.identity,
        )
        creator.send("WORLD_MEMBER_REJECT", public_id, player.identity)
        creator.wait_for(
            {"WORLD_APPLICANT_DECIDED", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_APPLICANT_DECIDED"
            and item[3] == "rejected",
        )
        player.wait_for(
            {"WORLD_JOIN_REJECTED", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_JOIN_REJECTED",
        )

        creator.send("WORLD_CLOSE", public_id)
        if creator.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})[0] != "WORLD_CLOSED":
            raise RuntimeError("close failed")
        creator.send("WORLD_DELETE", public_id)
        if creator.wait_for({"WORLD_DELETED", "WORLD_ERROR"})[0] != "WORLD_DELETED":
            raise RuntimeError("public cleanup failed")
        creator.send("WORLD_DELETE", private_id)
        if creator.wait_for({"WORLD_DELETED", "WORLD_ERROR"})[0] != "WORLD_DELETED":
            raise RuntimeError("private cleanup failed")
        return {
            "ok": True,
            "host": host,
            "port": port,
            "public_world": public_id,
            "private_world": private_id,
            "unprepared_hidden_from_lobby_and_uid": True,
            "early_join_rejected_until_inworld": True,
            "public_visible_only_after_inworld": True,
            "private_hidden_in_empty_lobby": True,
            "detail_metadata_and_member_preview": True,
            "save_screenshot_preview": True,
            "apply_pending_approve_reject": True,
            "approved_join": True,
            "creator_kick_and_reapply": True,
            "temporary_worlds_deleted": True,
            "recorded_at": dt.datetime.now(dt.timezone.utc).isoformat(),
        }
    finally:
        creator.close()
        player.close()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="8.148.11.139")
    parser.add_argument("--port", type=int, default=7888)
    args = parser.parse_args()
    print(json.dumps(run(args.host, args.port), ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
