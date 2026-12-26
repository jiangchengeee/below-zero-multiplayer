#!/usr/bin/env python3
"""Measure Go server CPU/RSS with 16 real connections and current P2 traffic."""

from __future__ import annotations

import argparse
import collections
import datetime as dt
import json
import shutil
import subprocess
import tempfile
import threading
import time
import urllib.parse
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
TOPOLOGY_RECHAIN = "MgpECW1vZDpCClMJQQltYWluCS0JQgltYWluOkEKUwlCCXN0b3JhZ2UJQQktCW1haW46QQo"


class TrafficCounter:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.values: dict[str, dict[str, int]] = collections.defaultdict(
            lambda: {"messages": 0, "payload_bytes": 0})

    def record(self, message: list[str]) -> None:
        category = classify_message(message)
        encoded_size = len(message[0]) + 1
        for arg in message[1:]:
            encoded_size += len(urllib.parse.quote(str(arg), safe="")) + 1
        with self.lock:
            self.values[category]["messages"] += 1
            self.values[category]["payload_bytes"] += encoded_size

    def snapshot(self, elapsed: float, connections: int) -> dict:
        result = {}
        for category, values in sorted(self.values.items()):
            result[category] = {
                "messages": values["messages"],
                "payload_bytes": values["payload_bytes"],
                "messages_per_connection_second": round(
                    values["messages"] / elapsed / connections, 3),
                "bytes_per_connection_second": round(
                    values["payload_bytes"] / elapsed / connections, 1),
            }
        return result


def classify_message(message: list[str]) -> str:
    kind = message[0] if message else ""
    if kind.startswith(("SIM_", "LEASE_")):
        return "simulation_lease"
    if kind == "POS" or kind.startswith(("REMOTE_", "PLAYER_")):
        return "player_position"
    if kind.startswith("CONT_") or kind == "CONT_MOVE":
        return "container"
    if kind == "ENTITY_FIELDS" and len(message) >= 3:
        entity = message[2]
        if entity == "basemachine":
            return "machine_entity"
        if entity == "creature":
            return "creature_entity"
        if entity == "seatrucktopology":
            return "seatruck_topology"
        return "other_entity"
    return "other"


def drain(
    client: WorldClient, stop: threading.Event, traffic: TrafficCounter,
) -> None:
    while not stop.is_set():
        message = client.connection.read_line(0.1)
        if message is not None:
            traffic.record(message)


def join(client: WorldClient, world_id: str, owner: bool) -> None:
    client.send("POS", "0", "0", "0", "0", "0")
    client.send("WORLD_OPEN" if owner else "WORLD_JOIN", world_id)
    opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if opened[0] == "WORLD_ERROR":
        raise RuntimeError(f"{client.name}: world entry failed {opened[1:]}")
    client.send("WORLD_RESTORE_REQ", world_id)
    collect_restore(client, world_id)
    client.send("INWORLD")


def process_sample(pid: int) -> tuple[float, float]:
    result = subprocess.run(
        ["ps", "-o", "rss=,%cpu=", "-p", str(pid)],
        capture_output=True, text=True, check=True)
    parts = result.stdout.strip().split()
    if len(parts) < 2:
        raise RuntimeError(f"ps returned no sample for {pid}: {result.stdout!r}")
    return float(parts[0]) / 1024.0, float(parts[1])


def run(
    binary: Path, work: Path, port: int, duration: float,
    worlds: int = 4, clients_per_world: int = 4,
    faults: bool = False,
) -> dict:
    root = work / "worlds"
    root.mkdir()
    server = start_server(binary, root, port, work / "server.log")
    clients: list[WorldClient] = []
    proxies: list[LineFaultProxy] = []
    client_proxies: dict[int, LineFaultProxy] = {}
    proxy_seeds: list[tuple[LineFaultProxy, int]] = []
    reader_stop = threading.Event()
    readers: list[threading.Thread] = []
    sent = 0
    traffic = TrafficCounter()
    try:
        def make_client(name: str, identity: str, seed: int) -> WorldClient:
            client_port = port
            if faults:
                proxy = LineFaultProxy(
                    "127.0.0.1", port, name + "-fault").start()
                proxies.append(proxy)
                proxy_seeds.append((proxy, seed))
                client_port = proxy.port
            client = WorldClient(
                "127.0.0.1", client_port, name, identity)
            if faults:
                client_proxies[id(client)] = proxies[-1]
            return client

        world_ids: list[str] = []
        connection_index = 0
        for world_index in range(worlds):
            identity = f"anon:{connection_index + 1:032x}"
            creator = make_client(
                f"w{world_index}-c0", identity, connection_index)
            clients.append(creator)
            connection_index += 1
            creator.send("WORLD_CREATE", f"Load World {world_index}", 4)
            created = creator.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
            if created[0] == "WORLD_ERROR":
                raise RuntimeError(f"create failed: {created[1:]}")
            world_id = created[1]
            world_ids.append(world_id)
            upload_base(
                creator, world_id, port, f"load-base-{world_index}".encode())
            join(creator, world_id, True)
            for client_index in range(1, clients_per_world):
                identity = f"anon:{connection_index + 1:032x}"
                member = make_client(
                    f"w{world_index}-c{client_index}",
                    identity, connection_index)
                clients.append(member)
                connection_index += 1
                join(member, world_id, False)

        topology_owners: list[WorldClient] = []
        containers: list[tuple[WorldClient, str, str, str]] = []
        for world_index, world_id in enumerate(world_ids):
            creator = clients[world_index * clients_per_world]
            creator.acquire_lease("seatrucktopology:world")
            creator.send(
                "ENTITY_FIELDS", "seatrucktopology", "world",
                "delta", TOPOLOGY_CHAIN,
            )
            creator.wait_for(
                {"ENTITY_FIELDS", "WORLD_ERROR"},
                predicate=lambda message: message[0] == "WORLD_ERROR"
                or (message[2] == "seatrucktopology"
                    and message[3] == "world" and message[5] == "1"),
            )
            topology_owners.append(creator)
            source = f"load-box-a-{world_index}"
            destination = f"load-box-b-{world_index}"
            item = f"load-item-{world_index}"
            creator.acquire_lease("container:" + source)
            creator.acquire_lease("container:" + destination)
            generation = f"load-container-{world_index}"
            creator.send("CONT_SYNC_BEGIN", generation)
            creator.wait_for(
                {"CONT_SYNC_BEGIN", "WORLD_ERROR"},
                predicate=lambda message: message[0] == "WORLD_ERROR"
                or message[2] == generation,
            )
            creator.send(
                "CONT_SYNC", source, generation, 0, 1, item, 42, "",
            )
            creator.wait_for(
                {"CONT_SYNC", "WORLD_ERROR"},
                predicate=lambda message: message[0] == "WORLD_ERROR"
                or message[2] == source,
            )
            creator.send(
                "CONT_SYNC", destination, generation, 0, 1,
                f"load-filler-{world_index}", 43, "",
            )
            creator.wait_for(
                {"CONT_SYNC", "WORLD_ERROR"},
                predicate=lambda message: message[0] == "WORLD_ERROR"
                or message[2] == destination,
            )
            creator.send("CONT_SYNC_END", generation)
            containers.append((creator, item, source, destination))

        owned: list[tuple[WorldClient, str, str]] = []
        for index, client in enumerate(clients):
            machine_uid = f"basemachine:filtration:load-{index}"
            machine = "basemachine:" + machine_uid
            creature = f"creature:load-{index}"
            client.acquire_simulation(machine)
            client.acquire_lease(machine)
            client.send(
                "ENTITY_FIELDS", "basemachine", machine_uid,
                "kind", "filtration", "water_time", "500", "salt_time", "200",
            )
            client.acquire_simulation(creature)
            client.acquire_lease(creature)
            client.send(
                "ENTITY_FIELDS", "creature", f"load-{index}",
                "health", "0.8", "maxhealth", "100", "dead", "0",
                "aggression", "0.25", "action", "idle",
                "home_x", "0", "home_y", "-5", "home_z", "0",
            )
            owned.append((client, machine, f"basemachine:{machine_uid}"))

        if faults:
            # Enable faults only after setup so initial ownership still
            # establishes deterministically. Seeds make fault counts
            # reproducible without changing the soak workload.
            for proxy, seed in proxy_seeds:
                proxy.add_rule(
                    "c2s", "ENTITY_FIELDS basemachine", "duplicate",
                    triggers=24, probability=0.0015, seed=seed * 10 + 1)
                proxy.add_rule(
                    "c2s", "ENTITY_FIELDS creature", "delay",
                    triggers=12, probability=0.002, delay_seconds=0.03,
                    seed=seed * 10 + 2)
                proxy.add_rule(
                    "c2s", "ENTITY_FIELDS seatrucktopology", "drop",
                    triggers=4, probability=0.08, seed=seed * 10 + 3)
                proxy.add_rule(
                    "c2s", "POS ", "drop",
                    triggers=40, probability=0.002, seed=seed * 10 + 4)
                proxy.add_rule(
                    "s2c", "ENTITY_FIELDS ", "drop",
                    triggers=20, probability=0.001, seed=seed * 10 + 5)
                proxy.add_rule(
                    "s2c", "ENTITY_FIELDS ", "duplicate",
                    triggers=10, probability=0.0007, seed=seed * 10 + 6)

        for client in clients:
            reader = threading.Thread(
                target=drain, args=(client, reader_stop, traffic),
                daemon=True)
            reader.start()
            readers.append(reader)

        rss_samples: list[float] = []
        cpu_samples: list[float] = []
        started = time.monotonic()
        next_sample = started
        next_second = started
        next_renew = started + 1.5
        tick = 0
        topology_generation = 1
        container_forward = True
        while time.monotonic() - started < duration:
            now = time.monotonic()
            if now >= next_sample:
                rss, cpu = process_sample(server.pid)
                rss_samples.append(rss)
                cpu_samples.append(cpu)
                next_sample = now + 0.5
            if now >= next_second:
                for index, client in enumerate(clients):
                    client.send(
                        "POS", str(index % 16), "0", str(tick % 10),
                        "0", "0")
                    sent += 1
                next_second = now + 0.5
            for index, (client, machine, _) in enumerate(owned):
                value = (tick * 0.25 + index) % 400.0
                client.send(
                    "ENTITY_FIELDS", "basemachine",
                    machine.removeprefix("basemachine:"),
                    "water_time", f"{value:.2f}",
                )
                sent += 1
                if tick % 2 == 0:
                    client.send(
                        "ENTITY_FIELDS", "creature", f"load-{index}",
                        "health", f"{0.4 + ((tick + index) % 50) * 0.01:.2f}",
                    )
                    sent += 1
            if tick % 20 == 0:
                for world_index, creator in enumerate(topology_owners):
                    topology_generation += 1
                    delta = (
                        TOPOLOGY_SPLIT
                        if topology_generation % 2 == 0
                        else TOPOLOGY_RECHAIN
                    )
                    creator.send(
                        "ENTITY_FIELDS", "seatrucktopology", "world",
                        "delta", delta,
                    )
                    sent += 1
                    client, item, source, destination = containers[world_index]
                    target = destination if container_forward else source
                    client.send("CONT_MOVE", item, target, 42)
                    sent += 1
                container_forward = not container_forward
            if now >= next_renew:
                for index, (client, machine, _) in enumerate(owned):
                    client.lease_sequence += 1
                    client.simulation_sequence += 1
                    client.send(
                        "LEASE_RENEW",
                        f"{client.name}-lr-{client.lease_sequence}",
                        machine, "3000",
                    )
                    client.send(
                        "LEASE_RENEW",
                        f"{client.name}-lr-{client.lease_sequence}-c",
                        f"creature:load-{index}", "3000",
                    )
                    client.send(
                        "SIM_RENEW",
                        f"{client.name}-sr-{client.simulation_sequence}",
                        machine, "12000",
                    )
                    client.send(
                        "SIM_RENEW",
                        f"{client.name}-sr-{client.simulation_sequence}-c",
                        f"creature:load-{index}", "12000",
                    )
                    sent += 4
                for world_index, creator in enumerate(topology_owners):
                    creator.lease_sequence += 1
                    creator.send(
                        "LEASE_RENEW",
                        f"{creator.name}-lr-{creator.lease_sequence}-t",
                        "seatrucktopology:world", "3000",
                    )
                    source = containers[world_index][2]
                    destination = containers[world_index][3]
                    creator.send(
                        "LEASE_RENEW",
                        f"{creator.name}-lr-{creator.lease_sequence}-a",
                        "container:" + source, "3000",
                    )
                    creator.send(
                        "LEASE_RENEW",
                        f"{creator.name}-lr-{creator.lease_sequence}-b",
                        "container:" + destination, "3000",
                    )
                    sent += 3
                next_renew = now + 1.5
            if server.poll() is not None:
                raise RuntimeError("server exited during load")
            tick += 1
            time.sleep(0.1)

        final_state: dict[str, dict] = {}
        if faults:
            reader_stop.set()
            for reader in readers:
                reader.join(timeout=1.0)

            machine_final: dict[int, str] = {}
            creature_final: dict[int, str] = {}
            topology_final: dict[str, str] = {}
            topology_before: dict[str, tuple[str, str]] = {}

            for world_index, world_id in enumerate(world_ids):
                creator = clients[world_index * clients_per_world]
                creator.send("WORLD_RESTORE_REQ", world_id)
                before_final = collect_restore(creator, world_id)
                snapshot = before_final.durable_entities.get(
                    "seatrucktopology|world", {}).get("snapshot")
                generation = before_final.durable_entities.get(
                    "seatrucktopology|world", {}).get("generation", "0")
                topology_before[world_id] = (generation, snapshot)
                # Each delta is valid only from its documented predecessor.
                topology_final[world_id] = (
                    TOPOLOGY_RECHAIN
                    if snapshot == TOPOLOGY_SPLIT
                    else TOPOLOGY_SPLIT
                )

            def renew_for_final() -> None:
                nonlocal sent
                for index, (client, machine, _) in enumerate(owned):
                    client.lease_sequence += 1
                    client.simulation_sequence += 1
                    client.send(
                        "LEASE_RENEW",
                        f"{client.name}-final-lr-{client.lease_sequence}",
                        machine, "10000",
                    )
                    client.send(
                        "SIM_RENEW",
                        f"{client.name}-final-sr-{client.simulation_sequence}",
                        machine, "12000",
                    )
                    client.send(
                        "LEASE_RENEW",
                        f"{client.name}-final-lrc-{client.lease_sequence}",
                        f"creature:load-{index}", "10000",
                    )
                    client.send(
                        "SIM_RENEW",
                        f"{client.name}-final-src-{client.simulation_sequence}",
                        f"creature:load-{index}", "12000",
                    )
                    sent += 4
                for world_index, creator in enumerate(topology_owners):
                    creator.lease_sequence += 1
                    creator.send(
                        "LEASE_RENEW",
                        f"{creator.name}-final-lrt-{creator.lease_sequence}",
                        "seatrucktopology:world", "10000",
                    )
                    sent += 1

            renew_for_final()
            for index, (client, machine, _) in enumerate(owned):
                world_index = index // clients_per_world
                machine_uid = machine.removeprefix("basemachine:")
                water = str(700 + index)
                health = f"{0.60 + (index % 20) * 0.01:.2f}"
                machine_final[index] = water
                creature_final[index] = health
                client_proxy = client_proxies[id(client)]
                machine_line = (
                    "ENTITY_FIELDS basemachine " + machine_uid
                    + " water_time " + water)
                creature_line = (
                    "ENTITY_FIELDS creature load-" + str(index)
                    + " health " + health)
                client_proxy.add_rule(
                    "c2s", machine_line, "pass", prepend=True)
                client_proxy.add_rule(
                    "c2s", creature_line, "pass", prepend=True)
                client.send(
                    "ENTITY_FIELDS", "basemachine", machine_uid,
                    "water_time", water,
                )
                client.send(
                    "ENTITY_FIELDS", "creature", f"load-{index}",
                    "health", health,
                )
                sent += 2

            for world_index, creator in enumerate(topology_owners):
                creator_proxy = client_proxies[id(creator)]
                final_delta = topology_final[world_ids[world_index]]
                topology_line = (
                    "ENTITY_FIELDS seatrucktopology world delta "
                    + final_delta)
                creator_proxy.add_rule(
                    "c2s", topology_line, "pass", prepend=True)
                creator.send(
                    "ENTITY_FIELDS", "seatrucktopology", "world",
                    "delta", final_delta,
                )
                client, item, source, destination = containers[world_index]
                client.send("CONT_MOVE", item, destination, 42)
                sent += 2

            # Cross the two-second dirty window, renew once more, then send a
            # new sample that flushes the exact final machine/creature pair.
            time.sleep(2.2)
            renew_for_final()
            for index, (client, machine, _) in enumerate(owned):
                machine_uid = machine.removeprefix("basemachine:")
                water = str(800 + index)
                health = f"{0.90 - (index % 20) * 0.01:.2f}"
                machine_final[index] = water
                creature_final[index] = health
                client_proxy = client_proxies[id(client)]
                machine_line = (
                    "ENTITY_FIELDS basemachine " + machine_uid
                    + " water_time " + water)
                creature_line = (
                    "ENTITY_FIELDS creature load-" + str(index)
                    + " health " + health)
                client_proxy.add_rule(
                    "c2s", machine_line, "pass", prepend=True)
                client_proxy.add_rule(
                    "c2s", creature_line, "pass", prepend=True)
                client.send(
                    "ENTITY_FIELDS", "basemachine", machine_uid,
                    "water_time", water,
                )
                client.send(
                    "ENTITY_FIELDS", "creature", f"load-{index}",
                    "health", health,
                )
                sent += 2
            time.sleep(0.5)

            for world_index, world_id in enumerate(world_ids):
                creator = clients[world_index * clients_per_world]
                creator.send("WORLD_RESTORE_REQ", world_id)
                restored = collect_restore(creator, world_id)
                world_result = {
                    "revision": restored.revision,
                    "machines": {},
                    "creatures": {},
                    "topology": {},
                    "container_ok": False,
                    "owners_ok": True,
                }
                for offset in range(clients_per_world):
                    index = world_index * clients_per_world + offset
                    client, machine, _ = owned[index]
                    durable_machine = (
                        "basemachine|" + machine.removeprefix("basemachine:"))
                    machine_fields = restored.durable_entities.get(
                        durable_machine, {})
                    expected_machine = machine_final[index]
                    if machine_fields.get("water_time") != expected_machine:
                        raise RuntimeError(
                            f"{client.name} final machine mismatch: "
                            f"{machine_fields.get('water_time')} != "
                            f"{expected_machine}")
                    creature_fields = restored.durable_entities.get(
                        f"creature|load-{index}", {})
                    expected_creature = creature_final[index]
                    if creature_fields.get("health") != expected_creature:
                        raise RuntimeError(
                            f"{client.name} final creature mismatch: "
                            f"{creature_fields.get('health')} != "
                            f"{expected_creature}")
                    world_result["machines"][durable_machine] = (
                        machine_fields.get("water_time"))
                    world_result["creatures"][f"creature|load-{index}"] = (
                        creature_fields.get("health"))

                topology_fields = restored.durable_entities.get(
                    "seatrucktopology|world", {})
                before_generation, before_snapshot = topology_before[world_id]
                final_snapshot = topology_fields.get("snapshot")
                final_generation = topology_fields.get("generation")
                if (
                    final_snapshot not in {
                        TOPOLOGY_CHAIN, TOPOLOGY_SPLIT, TOPOLOGY_RECHAIN}
                    or final_snapshot == before_snapshot
                    or final_generation != str(int(before_generation) + 1)
                ):
                    raise RuntimeError(
                        f"final topology mismatch: before={before_generation}/"
                        f"{before_snapshot} final={topology_fields}")
                world_result["topology"] = {
                    "generation_before": before_generation,
                    "generation": final_generation,
                    "snapshot_changed_once": True,
                }

                _, item, source, destination = containers[world_index]
                source_items = restored.container_items(source)
                destination_items = restored.container_items(destination)
                if (
                    any(entry[0] == item for entry in source_items)
                    or not any(entry[0] == item for entry in destination_items)
                ):
                    raise RuntimeError(
                        f"final container mismatch in {world_id}")
                world_result["container_ok"] = True

                # A different member must not steal live owners after all
                # successful final state has been restored.
                for offset in range(clients_per_world):
                    index = world_index * clients_per_world + offset
                    owner = owned[index][0]
                    contender = clients[
                        world_index * clients_per_world
                        + ((offset + 1) % clients_per_world)]
                    contender.acquire_simulation(
                        owned[index][1],
                        expect_granted=False,
                    )
                other = clients[world_index * clients_per_world + 1]
                other.acquire_lease(
                    "seatrucktopology:world", expect_granted=False)
                final_state[world_id] = world_result

        elapsed = time.monotonic() - started
        rss_peak = max(rss_samples)
        cpu_peak = max(cpu_samples)
        traffic_report = traffic.snapshot(elapsed, len(clients))
        required_traffic = {
            "machine_entity", "creature_entity", "simulation_lease",
            "seatruck_topology", "container",
        }
        result = {
            "ok": (
                rss_peak <= 64.0 and cpu_peak <= 30.0
                and required_traffic.issubset(traffic_report)
            ),
            "duration_seconds": round(elapsed, 3),
            "worlds": worlds,
            "connections": len(clients),
            "messages_sent": sent,
            "messages_per_second": round(sent / elapsed, 1),
            "rss_mib": {
                "average": round(sum(rss_samples) / len(rss_samples), 2),
                "peak": round(rss_peak, 2),
                "budget": 64.0,
            },
            "cpu_percent": {
                "average": round(sum(cpu_samples) / len(cpu_samples), 2),
                "peak": round(cpu_peak, 2),
                "budget": 30.0,
            },
            "samples": len(rss_samples),
            "server_to_client": traffic_report,
            "world_ids": world_ids,
            "recorded_at": dt.datetime.now(
                dt.timezone.utc).isoformat(),
        }
        if faults:
            result["fault_injection"] = {
                "clients_with_proxy": len(proxies),
                "rules": [
                    "drop/duplicate/delay across machine, creature, topology and POS",
                    "deterministic final pass rules followed by restore verification",
                ],
                "fault_counts": sum(
                    proxy.stats()["fired"] for proxy in proxies),
                "proxy_stats": [
                    {
                        "name": proxy.name,
                        **proxy.stats(),
                    }
                    for proxy in proxies
                ],
            }
            result["final_consistency"] = final_state
        return result
    finally:
        reader_stop.set()
        for reader in readers:
            reader.join(timeout=1.0)
        for client in clients:
            client.close()
        for proxy in proxies:
            proxy.close()
        stop_server(server)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--duration", type=float, default=20.0)
    parser.add_argument(
        "--faults", action="store_true",
        help="inject deterministic-seed TCP line faults and verify final state")
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    work = Path(tempfile.mkdtemp(prefix="bzm-load-"))
    binary = work / "bzm-server"
    try:
        subprocess.run(
            ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
            cwd=SERVER_DIR, check=True)
        report = run(
            binary, work, choose_port(), args.duration, faults=args.faults)
        print(json.dumps(report, indent=2))
        return 0 if report["ok"] else 1
    finally:
        if args.keep:
            print(f"kept test directory: {work}")
        else:
            shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
