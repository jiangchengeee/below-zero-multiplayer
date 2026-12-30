#!/usr/bin/env python3
"""Deterministic TCP line-fault acceptance for current P2 state."""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import tempfile
import time
from pathlib import Path

from fault_proxy import LineFaultProxy
from world_restart_e2e import (
    SERVER_DIR,
    WorldClient,
    choose_port,
    collect_restore,
    start_server,
    stop_server,
    upload_base,
)

TOPOLOGY_CHAIN = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
TOPOLOGY_SPLIT = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"


def enter_world(client: WorldClient, world_id: str, owner: bool) -> None:
    client.send("POS", "0", "0", "0", "0", "0")
    client.send("WORLD_OPEN" if owner else "WORLD_JOIN", world_id)
    opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if opened[0] == "WORLD_ERROR":
        raise RuntimeError(f"{client.name}: world entry failed {opened[1:]}")
    client.restore_and_enter(world_id)


def restore(
    client: WorldClient, world_id: str, timeout: float = 8.0,
):
    client.send("WORLD_RESTORE_REQ", world_id)
    return collect_restore(client, world_id, timeout)


def settle_proxy() -> None:
    time.sleep(0.15)


def field(message: list[str], name: str) -> str | None:
    for index in range(4, len(message) - 1, 2):
        if message[index] == name:
            return message[index + 1]
    return None


def run(binary: Path, work: Path, port: int) -> dict:
    root = work / "worlds"
    root.mkdir()
    server = start_server(
        binary, root, port, work / "server.log")
    proxies: list[LineFaultProxy] = []
    clients: list[WorldClient] = []
    try:
        host_proxy = LineFaultProxy(
            "127.0.0.1", port, "fault-host").start()
        guest_proxy = LineFaultProxy(
            "127.0.0.1", port, "fault-guest").start()
        observer_proxy = LineFaultProxy(
            "127.0.0.1", port, "fault-observer").start()
        proxies.extend((host_proxy, guest_proxy, observer_proxy))

        host = WorldClient(
            "127.0.0.1", host_proxy.port, "host",
            "anon:00000000000000000000000000000001",
        )
        guest = WorldClient(
            "127.0.0.1", guest_proxy.port, "guest",
            "anon:00000000000000000000000000000002",
        )
        observer = WorldClient(
            "127.0.0.1", observer_proxy.port, "observer",
            "anon:00000000000000000000000000000003",
        )
        clients.extend((host, guest, observer))

        host.send("WORLD_CREATE", "Fault World", 4)
        created = host.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"world create failed: {created[1:]}")
        world_id = created[1]
        upload_base(host, world_id, port, b"fault-base-save")
        enter_world(host, world_id, True)
        enter_world(guest, world_id, False)
        enter_world(observer, world_id, False)

        # Duplicate write + dropped broadcast + delayed stale owner message.
        machine = "basemachine:fault-machine"
        host.acquire_simulation(machine)
        host.acquire_lease(machine)
        host_proxy.add_rule(
            "c2s",
            "ENTITY_FIELDS basemachine fault-machine "
            "kind filtration water_time 100",
            "duplicate",
        )
        host.send(
            "ENTITY_FIELDS", "basemachine", "fault-machine",
            "kind", "filtration", "water_time", "100", "salt_time", "0",
        )
        settle_proxy()
        if host_proxy.stats()["duplicate"] < 1:
            raise RuntimeError(
                f"duplicate fault did not match host payload: "
                f"{host_proxy.stats()}")
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "basemachine"
                and message[3] == "fault-machine"
                and field(message, "water_time") == "100"
            ),
        )
        settle_proxy()
        duplicate_state = restore(observer, world_id)
        if duplicate_state.revision != 1:
            raise RuntimeError(
                "duplicate entity write changed revision more than once: "
                f"{duplicate_state.revision}")
        if (
            duplicate_state.durable_entities.get(
                "basemachine|fault-machine", {}).get("water_time")
            != "100"
        ):
            raise RuntimeError("seeded machine state did not materialize")

        host_proxy.add_rule(
            "c2s",
            "ENTITY_FIELDS basemachine fault-machine water_time 111",
            "delay",
            delay_seconds=2.0,
        )
        host.send(
            "ENTITY_FIELDS", "basemachine", "fault-machine",
            "water_time", "111",
        )
        host.release_simulation(machine)
        host.release_lease(machine)
        settle_proxy()
        guest.acquire_simulation(machine)
        guest.acquire_lease(machine, ttl_ms=10000)
        guest_proxy.add_rule(
            "s2c",
            "ENTITY_FIELDS 2 basemachine fault-machine water_time 222",
            "drop",
        )
        guest.send(
            "ENTITY_FIELDS", "basemachine", "fault-machine",
            "water_time", "222",
        )
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "basemachine"
                and message[3] == "fault-machine"
                and field(message, "water_time") == "222"
            ),
        )
        denied = host.wait_for(
            {"LEASE_DENIED"},
            timeout=5.0,
            predicate=lambda message: (
                len(message) >= 4
                and message[2] == machine
                and message[3] == "not_owned"
            ),
        )
        if denied[0] != "LEASE_DENIED":
            raise RuntimeError(f"delayed old machine write was not denied: {denied}")
        host.acquire_simulation(machine, expect_granted=False)
        host.acquire_lease(machine, expect_granted=False)

        # The dropped live delta is recovered from materialized server state.
        # The timer must commit water without a subsequent message or restore.
        manifest = root / world_id / "manifest.json"
        deadline = time.monotonic() + 4
        while json.loads(manifest.read_text())["latest_revision"] == 1 and time.monotonic() < deadline:
            time.sleep(0.02)
        if json.loads(manifest.read_text())["latest_revision"] != 2:
            raise RuntimeError("idle timer did not commit exactly one machine batch")
        guest.send(
            "ENTITY_FIELDS", "basemachine", "fault-machine",
            "salt_time", "1",
        )
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "basemachine"
                and message[3] == "fault-machine"
                and field(message, "salt_time") == "1"
            ),
        )
        machine_restore = restore(guest, world_id)
        if (
            machine_restore.durable_entities.get(
                "basemachine|fault-machine", {}).get("water_time")
            != "222"
        ):
            raise RuntimeError(
                "guest resync did not recover the dropped machine delta: "
                f"revision={machine_restore.revision} "
                f"entities={machine_restore.durable_entities}")
        if machine_restore.durable_entities["basemachine|fault-machine"].get("salt_time") != "1":
            raise RuntimeError("restore did not flush the next machine batch")
        if machine_restore.revision != 3:
            raise RuntimeError(
                f"machine mutations produced unexpected revision "
                f"{machine_restore.revision}")

        # Delayed stale topology update cannot overwrite the new lease owner.
        topology = "seatrucktopology:world"
        host.acquire_lease(topology)
        host.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_CHAIN,
        )
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "seatrucktopology"
                and field(message, "generation") == "1"
            ),
        )
        host.release_lease(topology)
        settle_proxy()

        guest.acquire_lease(topology)
        guest_proxy.add_rule(
            "c2s",
            "ENTITY_FIELDS seatrucktopology world delta " + TOPOLOGY_SPLIT,
            "delay",
            delay_seconds=1.5,
        )
        guest.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_SPLIT,
        )
        guest.release_lease(topology)
        settle_proxy()
        host.acquire_lease(topology)
        host.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", TOPOLOGY_SPLIT,
        )
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "seatrucktopology"
                and field(message, "generation") == "2"
            ),
        )
        guest.wait_for(
            {"LEASE_DENIED"},
            timeout=4.0,
            predicate=lambda message: (
                len(message) >= 4
                and message[2] == topology
                and message[3] == "not_owned"
            ),
        )
        guest.acquire_lease(topology, expect_granted=False)

        # Delayed old creature owner message is rejected after simulation
        # ownership moves to the guest.
        creature = "creature:fault-creature"
        host.acquire_simulation(creature)
        host.send(
            "ENTITY_FIELDS", "creature", "fault-creature",
            "health", "0.8", "maxhealth", "100", "dead", "0",
            "aggression", "0.4", "action", "idle",
        )
        host.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "creature"
                and message[3] == "fault-creature"
                and field(message, "health") == "0.8"
            ),
        )
        host_proxy.add_rule(
            "c2s",
            "CREATURE_PATCH stale fault-creature aggression 0.9",
            "delay",
            delay_seconds=1.5,
        )
        host.send(
            "CREATURE_PATCH", "stale", "fault-creature",
            "aggression", "0.9",
        )
        host.release_simulation(creature)
        settle_proxy()
        guest.acquire_simulation(creature)
        guest.send(
            "ENTITY_FIELDS", "creature", "fault-creature",
            "aggression", "0.1",
        )
        observer.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "creature"
                and message[3] == "fault-creature"
                and field(message, "aggression") == "0.1"
            ),
        )
        denied = host.wait_for({"CREATURE_RESULT"}, timeout=4.0)
        if denied != ["CREATURE_RESULT", "stale", "fault-creature", "simulation_not_owned"]:
            raise RuntimeError(f"stale creature owner denial mismatch: {denied}")
        host.acquire_simulation(creature, expect_granted=False)

        # Trigger the documented dirty-batch flush with the next real sample.
        time.sleep(2.2)
        guest.send(
            "ENTITY_FIELDS", "creature", "fault-creature",
            "health", "0.7",
        )
        observer.wait_for(
            {"ENTITY_FIELDS"},
            predicate=lambda message: (
                len(message) >= 6
                and message[2] == "creature"
                and message[3] == "fault-creature"
                and field(message, "health") == "0.7"
            ),
        )
        final = restore(observer, world_id)
        durable = final.durable_entities
        machine_fields = durable.get("basemachine|fault-machine", {})
        topology_fields = durable.get("seatrucktopology|world", {})
        creature_fields = durable.get("creature|fault-creature", {})
        if machine_fields.get("water_time") != "222":
            raise RuntimeError(f"final machine state diverged: {machine_fields}")
        if (
            topology_fields.get("generation") != "2"
            or topology_fields.get("snapshot") != TOPOLOGY_SPLIT
        ):
            raise RuntimeError(f"final topology state diverged: {topology_fields}")
        if creature_fields.get("aggression") != "0.1":
            raise RuntimeError(f"final creature state diverged: {creature_fields}")

        stats = {
            "host": host_proxy.stats(),
            "guest": guest_proxy.stats(),
            "observer": observer_proxy.stats(),
        }
        if stats["host"]["duplicate"] < 1 or stats["host"]["delay"] < 2:
            raise RuntimeError(f"expected host proxy faults did not fire: {stats}")
        if stats["guest"]["drop"] < 1 or stats["guest"]["delay"] < 1:
            raise RuntimeError(f"expected guest proxy faults did not fire: {stats}")

        return {
            "ok": True,
            "errors": [],
            "world_id": world_id,
            "revision": final.revision,
            "fault_stats": stats,
            "duplicate_revision": 1,
            "dropped_live_delta_recovered_by_resync": True,
            "final_state": {
                "machine": machine_fields,
                "topology": topology_fields,
                "creature": creature_fields,
            },
            "final_owners": {
                "machine": "guest",
                "topology": "host",
                "creature": "guest",
            },
        }
    finally:
        for client in clients:
            client.close()
        for proxy in proxies:
            proxy.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    work = Path(tempfile.mkdtemp(prefix="bzm-fault-"))
    binary = work / "bzm-server"
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True,
        )
        report = run(binary, work, choose_port())
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0 if report["ok"] else 1
    finally:
        if args.keep:
            print(f"kept test directory: {work}")
        else:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
