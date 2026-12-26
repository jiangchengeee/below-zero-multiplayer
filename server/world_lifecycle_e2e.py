#!/usr/bin/env python3
"""Real-process cleanup lifecycle E2E for lease, topology and simulation owners."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import shutil
import subprocess
import tempfile
import time
from pathlib import Path
from typing import Any

from world_restart_e2e import (
    SERVER_DIR,
    WorldClient,
    choose_port,
    collect_restore,
    start_server,
    stop_server,
    upload_base,
)


IDENTITIES = {
    "creator": "anon:00000000000000000000000000000021",
    "member": "anon:00000000000000000000000000000022",
}
MACHINE_UID = "basemachine:filtration:lifecycle"
MACHINE_ENTITY = "basemachine:" + MACHINE_UID
TOPOLOGY_CHAIN = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
TOPOLOGY_SPLIT = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"


def connect(port: int, name: str, role: str) -> WorldClient:
    return WorldClient(
        host="127.0.0.1",
        port=port,
        name=name,
        identity=IDENTITIES[role],
    )


def wait_member_update(
    client: WorldClient, world_id: str, target: str, role: str,
) -> None:
    message = client.wait_for(
        {"WORLD_MEMBER_UPDATED", "WORLD_ERROR"},
        predicate=lambda item: (
            item[0] == "WORLD_ERROR"
            or (item[0] == "WORLD_MEMBER_UPDATED"
                and item[1] == world_id and item[2] == target)
        ),
    )
    if message[0] != "WORLD_MEMBER_UPDATED" or message[3] != role:
        raise RuntimeError(f"{client.name}: unexpected role update {message}")


def room_info_ping(client: WorldClient) -> None:
    """Round-trip through the ordered TCP stream after ack-less releases."""
    client.send("ROOM_INFO")
    client.wait_for(
        {"ROOM_INFO_END", "ERROR"},
        predicate=lambda item: item[0] == "ROOM_INFO_END" or item[1:] == [
            "room_not_joined"],
    )


def renew_lease(client: WorldClient, entity: str) -> list[str]:
    client.lease_sequence += 1
    request_id = f"{client.name}-renew-{client.lease_sequence}"
    client.send("LEASE_RENEW", request_id, entity, 3000)
    response = client.wait_for(
        {"LEASE_GRANTED", "LEASE_DENIED"},
        predicate=lambda item: item[1] == request_id,
    )
    if response[0] != "LEASE_GRANTED":
        raise RuntimeError(f"{client.name}: lease renew failed {response}")
    return response


def renew_simulation(client: WorldClient, entity: str) -> list[str]:
    client.simulation_sequence += 1
    request_id = f"{client.name}-renew-{client.simulation_sequence}"
    client.send("SIM_RENEW", request_id, entity, 12000)
    response = client.wait_for(
        {"SIM_GRANTED", "SIM_DENIED"},
        predicate=lambda item: item[1] == request_id,
    )
    if response[0] != "SIM_GRANTED":
        raise RuntimeError(f"{client.name}: simulation renew failed {response}")
    return response


def create_world(creator: WorldClient, port: int) -> str:
    creator.send("WORLD_CREATE", "Lifecycle E2E", 4)
    created = creator.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
    if created[0] == "WORLD_ERROR":
        raise RuntimeError(f"create failed: {created[1:]}")
    world_id = created[1]
    upload_base(creator, world_id, port, f"lifecycle-base-{world_id}".encode())
    creator.send("WORLD_OPEN", world_id)
    opened = creator.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if opened[0] != "WORLD_OPENED":
        raise RuntimeError(f"open failed: {opened[1:]}")
    return world_id


def join_world(member: WorldClient, world_id: str) -> None:
    member.send("WORLD_JOIN", world_id)
    joined = member.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if joined[0] != "WORLD_OPENED":
        raise RuntimeError(f"{member.name}: join failed {joined[1:]}")


def readonly_and_kick_scenario(port: int) -> dict[str, Any]:
    creator = connect(port, "creator", "creator")
    member = connect(port, "member", "member")
    try:
        world_id = create_world(creator, port)
        join_world(member, world_id)
        sim_entity = "creature:fish-lifecycle-readonly"
        topology = "seatrucktopology:world"
        machine = "basemachine:basemachine:filtration:lifecycle-role"

        member.acquire_simulation(sim_entity)
        member.acquire_simulation(machine, kind="exclusive")
        creator.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == sim_entity
            and item[2] == str(member.player_id) and item[4] == "transient",
        )
        member.acquire_lease(topology)
        member.acquire_lease(machine)
        creator.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["member"], "readonly")
        released = creator.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == sim_entity and item[2] == "0",
        )
        creator.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == machine and item[2] == "0",
        )
        wait_member_update(creator, world_id, IDENTITIES["member"], "readonly")
        wait_member_update(member, world_id, IDENTITIES["member"], "readonly")
        if released[1] != sim_entity:
            raise RuntimeError(f"readonly simulation release = {released}")

        creator.acquire_simulation(sim_entity)
        creator.acquire_lease(topology)
        creator.acquire_simulation(machine, kind="exclusive")
        creator.acquire_lease(machine)
        denied_owner = member.acquire_simulation(
            machine, expect_granted=False)
        denied_lease = member.acquire_lease(machine, expect_granted=False)
        if denied_owner[3] != "read_only" or denied_lease[3] != "read_only":
            raise RuntimeError(
                f"readonly P2 denial mismatch: {denied_owner} {denied_lease}")
        creator.release_simulation(sim_entity)
        creator.release_lease(topology)
        creator.release_simulation(machine)
        creator.release_lease(machine)
        room_info_ping(creator)

        creator.send("WORLD_MEMBER_ROLE", world_id, IDENTITIES["member"], "member")
        wait_member_update(creator, world_id, IDENTITIES["member"], "member")
        wait_member_update(member, world_id, IDENTITIES["member"], "member")
        member.acquire_simulation(sim_entity)
        member.acquire_lease(topology)
        member.acquire_simulation(machine, kind="exclusive")
        member.acquire_lease(machine)
        creator.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == sim_entity
            and item[2] == str(member.player_id) and item[4] == "transient",
        )

        creator.send("WORLD_MEMBER_KICK", world_id, IDENTITIES["member"])
        creator.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == sim_entity and item[2] == "0",
        )
        creator.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == machine and item[2] == "0",
        )
        wait_member_update(creator, world_id, IDENTITIES["member"], "blocked")
        creator.acquire_simulation(sim_entity)
        creator.acquire_lease(topology)
        creator.acquire_simulation(machine, kind="exclusive")
        creator.acquire_lease(machine)
        creator.release_simulation(sim_entity)
        creator.release_lease(topology)
        creator.release_simulation(machine)
        creator.release_lease(machine)
        room_info_ping(creator)
        creator.send("WORLD_CLOSE", world_id)
        creator.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        return {
            "world_id": world_id,
            "readonly": {
                "simulation_released": True,
                "topology_released": True,
                "machine_owner_released": True,
                "readonly_owner_denied": True,
                "readonly_lease_denied": True,
                "later_acquirer_succeeded": True,
            },
            "kick": {
                "simulation_released": True,
                "topology_released": True,
                "machine_owner_released": True,
                "later_acquirer_succeeded": True,
            },
        }
    finally:
        creator.close()
        member.close()


def handoff_close_and_shutdown_scenario(
    port: int, binary: Path, server: subprocess.Popen[bytes],
) -> dict[str, Any]:
    root = Path(server._test_log.name).parent / "worlds"
    host = connect(port, "host", "creator")
    guest = connect(port, "guest", "member")
    reopen: WorldClient | None = None
    after_restart: WorldClient | None = None
    second_server = None
    try:
        world_id = create_world(host, port)
        join_world(guest, world_id)
        host_sim = "creature:fish-lifecycle-host"
        guest_sim = "creature:fish-lifecycle-guest"
        topology = "seatrucktopology:world"
        host_box = "container:lifecycle-host-box"

        host.acquire_simulation(host_sim)
        guest.acquire_simulation(guest_sim)
        guest.acquire_lease(topology)
        guest.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_CHAIN,
        )
        guest.wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_ERROR"
            or (item[2] == "seatrucktopology" and item[3] == "world"
                and item[5] == "1"),
        )
        host.acquire_lease(host_box)
        host.acquire_simulation(MACHINE_ENTITY, kind="exclusive")
        host.acquire_lease(MACHINE_ENTITY)
        host.send(
            "ENTITY_FIELDS", "basemachine", MACHINE_UID,
            "kind", "filtration", "water_time", "500", "salt_time", "100",
        )
        host.wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_ERROR"
            or (item[2] == "basemachine" and item[3] == MACHINE_UID),
        )

        host.close()
        coordinator = guest.wait_for(
            {"WORLD_COORDINATOR", "ROOM_DISSOLVED"},
            timeout=10,
        )
        if coordinator[0] != "WORLD_COORDINATOR":
            raise RuntimeError(f"handoff failed: {coordinator}")
        released = guest.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == host_sim and item[2] == "0",
        )
        if released[1] != host_sim:
            raise RuntimeError(f"departing simulation release = {released}")
        guest.wait_for(
            {"SIM_CHANGED"},
            predicate=lambda item: item[1] == MACHINE_ENTITY and item[2] == "0",
        )
        renewed_sim = renew_simulation(guest, guest_sim)
        renew_lease(guest, topology)
        guest.acquire_simulation(host_sim)
        guest.acquire_lease(host_box)
        guest.acquire_simulation(MACHINE_ENTITY, kind="exclusive")
        guest.acquire_lease(MACHINE_ENTITY)
        guest.send(
            "ENTITY_FIELDS", "basemachine", MACHINE_UID,
            "water_time", "499",
        )
        guest.wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_ERROR"
            or (item[2] == "basemachine" and item[3] == MACHINE_UID
                and "499" in item),
        )
        guest.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_SPLIT,
        )
        guest.wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            predicate=lambda item: item[0] == "WORLD_ERROR"
            or (item[2] == "seatrucktopology" and item[3] == "world"
                and item[5] == "2"),
        )
        guest.release_simulation(MACHINE_ENTITY)
        guest.release_lease(MACHINE_ENTITY)

        guest.send("WORLD_CLOSE", world_id)
        closed = guest.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"guest close failed: {closed}")
        guest.close()

        reopen = connect(port, "reopen", "creator")
        reopen.send("WORLD_OPEN", world_id)
        opened = reopen.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] != "WORLD_OPENED":
            raise RuntimeError(f"reopen after close failed: {opened[1:]}")
        reopen.send("POS", "0", "0", "0", "0", "0")
        reopen.send("WORLD_RESTORE_REQ", world_id)
        restored_after_close = collect_restore(reopen, world_id)
        machine_after_close = restored_after_close.durable_entities.get(
            "basemachine|" + MACHINE_UID, {})
        topology_after_close = restored_after_close.durable_entities.get(
            "seatrucktopology|world", {})
        if (
            machine_after_close.get("water_time") != "499"
            or topology_after_close.get("generation") != "2"
        ):
            raise RuntimeError(
                f"P2 restore after close mismatch: "
                f"machine={machine_after_close} topology={topology_after_close}")
        reopen.acquire_simulation(guest_sim)
        reopen.acquire_simulation(host_sim)
        reopen.acquire_lease(topology)
        reopen.acquire_simulation(MACHINE_ENTITY, kind="exclusive")
        reopen.acquire_lease(MACHINE_ENTITY)

        stop_server(server)
        exit_code = server.returncode
        manifest = json.loads((root / world_id / "manifest.json").read_text())
        if exit_code != 0 or manifest.get("status") != "OFFLINE":
            raise RuntimeError(
                f"graceful stop failed exit={exit_code} status={manifest.get('status')}")

        second_server = start_server(
            binary, root, port, Path(server._test_log.name).parent / "server-2.log")
        after_restart = connect(port, "after-stop", "creator")
        after_restart.send("WORLD_OPEN", world_id)
        opened = after_restart.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] != "WORLD_OPENED":
            raise RuntimeError(f"reopen after stop failed: {opened[1:]}")
        after_restart.send("POS", "0", "0", "0", "0", "0")
        after_restart.send("WORLD_RESTORE_REQ", world_id)
        restored_after_stop = collect_restore(after_restart, world_id)
        machine_after_stop = restored_after_stop.durable_entities.get(
            "basemachine|" + MACHINE_UID, {})
        topology_after_stop = restored_after_stop.durable_entities.get(
            "seatrucktopology|world", {})
        if (
            machine_after_stop.get("water_time") != "499"
            or topology_after_stop.get("generation") != "2"
        ):
            raise RuntimeError(
                f"P2 restore after stop mismatch: "
                f"machine={machine_after_stop} topology={topology_after_stop}")
        after_restart.acquire_simulation(guest_sim)
        after_restart.acquire_simulation(host_sim)
        after_restart.acquire_lease(topology)
        after_restart.acquire_simulation(MACHINE_ENTITY, kind="exclusive")
        after_restart.acquire_lease(MACHINE_ENTITY)
        after_restart.send("WORLD_CLOSE", world_id)
        closed = after_restart.wait_for({"WORLD_CLOSED", "WORLD_ERROR"})
        if closed[0] != "WORLD_CLOSED":
            raise RuntimeError(f"final close failed: {closed}")
        return {
            "world_id": world_id,
            "handoff": {
                "coordinator_player_id": int(coordinator[2]),
                "departing_simulation_released": True,
                "survivor_simulation_renewed": renewed_sim[4],
                "survivor_topology_renewed": True,
                "departing_lease_reacquired": True,
                "departing_machine_owner_released": True,
                "survivor_advanced_machine_and_topology": True,
                "p2_state_restored_after_close": True,
            },
            "close": {
                "immediate_reacquire_simulations": 2,
                "immediate_reacquire_topology": True,
            },
            "graceful_shutdown": {
                "exit_code": exit_code,
                "manifest_status": manifest.get("status"),
                "reacquired_after_restart": True,
                "p2_state_restored_after_stop": True,
            },
        }
    finally:
        host.close()
        guest.close()
        if reopen is not None:
            reopen.close()
        if after_restart is not None:
            after_restart.close()
        if second_server is not None:
            stop_server(second_server)


def run_scenario(binary: Path, work_dir: Path, port: int) -> dict[str, Any]:
    started = time.monotonic()
    root = work_dir / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work_dir / "server-1.log")
    try:
        readonly_kick = readonly_and_kick_scenario(port)
        lifecycle = handoff_close_and_shutdown_scenario(port, binary, server)
        return {
            "ok": True,
            "elapsed_seconds": round(time.monotonic() - started, 3),
            "readonly_and_kick": readonly_kick,
            "handoff_close_shutdown": lifecycle,
        }
    finally:
        if server.poll() is None:
            stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    parser.add_argument(
        "--record-dir",
        default=str(
            Path(__file__).resolve().parent.parent / "docs" / "acceptance"),
    )
    args = parser.parse_args()
    work_dir = Path(tempfile.mkdtemp(prefix="bzm-lifecycle-e2e-"))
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
        report_path = path / f"1.0-lifecycle-cleanup-{stamp}.json"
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
