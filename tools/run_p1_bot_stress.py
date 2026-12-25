#!/usr/bin/env python3
"""Multi-world protocol stress test with deterministic network faults.

One world still has the production four-member limit. To avoid changing that
semantic, 16 online clients are spread across four independent worlds. The
real Unity acceptance remains the adapter test; these protocol clients use the
same line protocol and exercise the real Go server, leases, journal,
checkpoints, reconnect and process restart.
"""

from __future__ import annotations

import argparse
import collections
import datetime as dt
import json
import os
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any


REPO = Path(__file__).resolve().parent.parent
SERVER_DIR = REPO / "server-go"
SERVER_PYTHON = REPO / "server"
sys.path.insert(0, str(SERVER_PYTHON))

from fault_proxy import (  # noqa: E402
    LineFaultPlan,
    TcpFaultProxy,
    fault_plan,
)
from world_restart_e2e import (  # noqa: E402
    RestoreState,
    WorldClient,
    choose_port,
    collect_restore,
    start_server,
    stop_server,
    upload_base,
)


BASE_BLOB = b"p1-protocol-bot-base-fixture"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--worlds", type=int, default=4)
    parser.add_argument("--bots-per-world", type=int, default=4)
    parser.add_argument("--duration", type=float, default=60.0)
    parser.add_argument("--mutation-interval", type=float, default=0.4)
    parser.add_argument("--position-interval", type=float, default=0.2)
    parser.add_argument("--timeout", type=float, default=20.0)
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--no-network-faults", action="store_true")
    parser.add_argument("--keep-work-dir", action="store_true")
    parser.add_argument(
        "--record-dir", default=str(REPO / "docs" / "acceptance"))
    return parser.parse_args()


def world_sizes(root: Path) -> dict[str, int]:
    totals = {"base": 0, "journal": 0, "checkpoint": 0, "total": 0}
    if not root.exists():
        return totals
    for path in root.rglob("*"):
        if not path.is_file():
            continue
        try:
            size = path.stat().st_size
        except OSError:
            continue
        totals["total"] += size
        if "journal" in path.parts:
            totals["journal"] += size
        elif "checkpoints" in path.parts:
            totals["checkpoint"] += size
        elif "base" in path.parts:
            totals["base"] += size
    return totals


class MetricsSampler:
    def __init__(self, server: subprocess.Popen[bytes], root: Path) -> None:
        self.server = server
        self.root = root
        self.samples: list[dict[str, Any]] = []
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._loop, daemon=True)

    def start(self) -> None:
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()
        self._thread.join(timeout=2)

    def _loop(self) -> None:
        started = time.monotonic()
        while not self._stop.is_set():
            rss_kb = cpu = 0.0
            if self.server.poll() is None:
                try:
                    output = subprocess.check_output(
                        ["ps", "-o", "rss=,%cpu=", "-p", str(self.server.pid)],
                        text=True,
                    ).strip().split()
                    if len(output) >= 2:
                        rss_kb, cpu = float(output[0]), float(output[1])
                except (OSError, subprocess.SubprocessError, ValueError):
                    pass
            revisions: dict[str, int] = {}
            checkpoints: dict[str, int] = {}
            for manifest_path in sorted(self.root.glob("*/manifest.json")):
                try:
                    manifest = json.loads(manifest_path.read_text())
                    revisions[manifest.get("id", manifest_path.parent.name)] = int(
                        manifest.get("latest_revision", 0))
                    checkpoints[manifest.get("id", manifest_path.parent.name)] = int(
                        manifest.get("checkpoint_revision", 0))
                except (OSError, json.JSONDecodeError, ValueError):
                    continue
            self.samples.append({
                "at": round(time.monotonic() - started, 3),
                "rss_kb": rss_kb,
                "cpu_percent": cpu,
                "revisions": revisions,
                "checkpoints": checkpoints,
                "worlds": len(revisions),
                **world_sizes(self.root),
            })
            self._stop.wait(0.5)

    def summary(self) -> dict[str, Any]:
        if not self.samples:
            return {}

        def values(key: str) -> list[float]:
            return [float(sample[key]) for sample in self.samples]

        rss = values("rss_kb")
        cpu = values("cpu_percent")
        return {
            "samples": len(self.samples),
            "duration_seconds": self.samples[-1]["at"],
            "rss_mb_avg": round(sum(rss) / len(rss) / 1024, 2),
            "rss_mb_max": round(max(rss) / 1024, 2),
            "cpu_percent_avg": round(sum(cpu) / len(cpu), 2),
            "cpu_percent_max": round(max(cpu), 2),
            "worlds_max": max(int(sample["worlds"]) for sample in self.samples),
            "revision_sum_max": max(
                sum(sample["revisions"].values()) for sample in self.samples),
            "checkpoint_sum_max": max(
                sum(sample["checkpoints"].values()) for sample in self.samples),
            "world_bytes_max": max(int(sample["total"]) for sample in self.samples),
            "journal_bytes_max": max(
                int(sample["journal"]) for sample in self.samples),
            "checkpoint_bytes_max": max(
                int(sample["checkpoint"]) for sample in self.samples),
        }


def bot_identity(world_index: int, bot_index: int) -> str:
    # Keep overflow/world-join test identities disjoint from every live bot.
    value = world_index * 8 + bot_index + 1
    return f"anon:{value:032x}"


@dataclass
class BotResult:
    world_index: int
    bot_index: int
    identity: str
    name: str
    item_at: str = ""
    mutations_acknowledged: int = 0
    mutations_attempted: int = 0
    reconnects: int = 0
    restores: int = 0
    reconnect_events: list[str] = field(default_factory=list)

    def as_dict(self) -> dict[str, Any]:
        return {
            "world_index": self.world_index,
            "bot_index": self.bot_index,
            "identity": self.identity,
            "name": self.name,
            "item_at": self.item_at,
            "mutations_acknowledged": self.mutations_acknowledged,
            "mutations_attempted": self.mutations_attempted,
            "reconnects": self.reconnects,
            "restores": self.restores,
            "reconnect_events": self.reconnect_events,
        }


class BotRuntime:
    def __init__(
        self,
        proxy: TcpFaultProxy,
        proxy_port: int,
        world_id: str,
        world_index: int,
        bot_index: int,
        client: WorldClient,
        mutation_interval: float,
        position_interval: float,
        network_faults: bool,
    ) -> None:
        self.proxy = proxy
        self.proxy_port = proxy_port
        self.world_id = world_id
        self.world_index = world_index
        self.bot_index = bot_index
        self.client = client
        self.mutation_interval = mutation_interval
        self.position_interval = position_interval
        self.network_faults = network_faults
        self.source = f"bot-{bot_index}-a"
        self.destination = f"bot-{bot_index}-b"
        self.item = f"item-w{world_index}-b{bot_index}"
        self.result = BotResult(
            world_index=world_index,
            bot_index=bot_index,
            identity=client.identity,
            name=client.name,
            item_at=self.source,
        )
        self.stop_event = threading.Event()
        self.thread = threading.Thread(
            target=self._run,
            name=f"bot-w{world_index}-{bot_index}",
            daemon=True,
        )
        self.lease_sequence = 0

    @property
    def player_id(self) -> int:
        return self.client.player_id

    def _local_port(self) -> int:
        return int(self.client.connection.sock.getsockname()[1])

    def arm_faults(self) -> None:
        if not self.network_faults:
            self.proxy.arm(self._local_port())
            return
        if self.bot_index == 0:
            upstream = fault_plan(
                {"POS"},
                delay=0.004,
                jitter=0.004,
                drop_every=11,
                duplicate_every=17,
                reorder_every=7,
                reorder_timeout=0.35,
                disconnect_after=25,
            )
            downstream = fault_plan(
                {"POS"},
                delay=0.002,
                jitter=0.002,
                duplicate_every=19,
            )
        elif self.bot_index % 2:
            upstream = fault_plan(
                {"POS", "CONT_MOVE"},
                delay=0.003,
                jitter=0.003,
                duplicate_every=13,
                reorder_every=9,
                reorder_timeout=0.35,
            )
            downstream = fault_plan(
                {"POS", "CONT_MOVE"},
                delay=0.002,
                jitter=0.002,
                duplicate_every=17,
            )
        else:
            upstream = fault_plan(
                {"POS"},
                delay=0.003,
                jitter=0.003,
                duplicate_every=13,
                reorder_every=11,
                reorder_timeout=0.35,
            )
            downstream = fault_plan(
                {"CONT_MOVE"},
                delay=0.003,
                jitter=0.003,
                duplicate_every=7,
            )
        self.proxy.arm(self._local_port(), upstream, downstream)

    def start(self) -> None:
        self.arm_faults()
        self.thread.start()

    def stop(self) -> None:
        self.stop_event.set()
        self.thread.join(timeout=max(5.0, self.client_timeout * 2))

    client_timeout = 8.0

    def _send_position(self, sequence: int) -> None:
        x = self.world_index * 1000.0 + self.bot_index * 12.0 + (sequence % 5) * 0.1
        self.client.send(
            "POS", self.player_id, f"{x:.1f}", "0.0", "0.0", "0.0")

    def _acquire(self, entity: str) -> None:
        self.lease_sequence += 1
        request_id = f"w{self.world_index}-b{self.bot_index}-{self.lease_sequence}"
        self.client.send("LEASE_ACQUIRE", request_id, entity, "transient", 3000)
        response = self.client.wait_for(
            {"LEASE_GRANTED", "LEASE_DENIED"},
            timeout=self.client_timeout,
            predicate=lambda message: message[1] == request_id,
        )
        if response[0] == "LEASE_DENIED":
            raise RuntimeError(f"lease denied for {entity}: {response[3]}")

    def _mutate(self) -> None:
        target = self.destination if self.result.item_at == self.source else self.source
        self.result.mutations_attempted += 1
        self._acquire(f"container:{self.source}")
        self._acquire(f"container:{self.destination}")
        try:
            self.client.send("CONT_MOVE", self.item, target, "42")
            self.client.wait_for(
                {"CONT_MOVE"},
                timeout=self.client_timeout,
                predicate=lambda message: (
                    len(message) >= 5
                    and message[1] == str(self.player_id)
                    and message[2] == self.item
                    and message[3] == target
                ),
            )
            self.result.mutations_acknowledged += 1
            self.result.item_at = target
        finally:
            self.client.send("LEASE_RELEASE", f"container:{self.source}")
            self.client.send("LEASE_RELEASE", f"container:{self.destination}")

    def _consume(self, state: RestoreState, timeout: float) -> None:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for index, message in enumerate(self.client.pending):
                if message[0].startswith("WORLD_RESTORE_"):
                    self.client.pending.pop(index)
                    if state.consume(message):
                        return
                    break
            else:
                incoming = self.client.connection.read_line(
                    max(0.05, deadline - time.monotonic()))
                if incoming is None:
                    continue
                self.client.pending.append(incoming)
        raise RuntimeError("timed out during reconnect restore")

    def _reconcile_item(self, restored: RestoreState) -> None:
        in_source = any(
            item[0] == self.item for item in restored.container_items(self.source))
        in_destination = any(
            item[0] == self.item
            for item in restored.container_items(self.destination))
        if in_source == in_destination:
            raise RuntimeError(
                f"item {self.item} missing or duplicated after reconnect")
        self.result.item_at = self.source if in_source else self.destination

    def _reconnect(self) -> None:
        self.client.close()
        self.client = WorldClient(
            host="127.0.0.1",
            port=self.proxy_port,
            name=self.result.name,
            identity=self.result.identity,
        )
        self.client.send("WORLD_JOIN", self.world_id)
        opened = self.client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] == "WORLD_ERROR":
            raise RuntimeError(f"rejoin failed: {opened[1:]}")
        self._send_position(0)
        self.client.send("WORLD_RESTORE_REQ", self.world_id)
        restored = RestoreState()
        self._consume(restored, self.client_timeout)
        self._reconcile_item(restored)
        self.result.reconnects += 1
        self.result.restores += 1
        self.arm_faults()

    def _pump(self, timeout: float) -> None:
        incoming = self.client.connection.read_line(timeout)
        if incoming is not None:
            self.client.pending.append(incoming)

    def _run(self) -> None:
        next_position = 0.0
        next_mutation = time.monotonic() + self.mutation_interval
        position_sequence = 0
        while not self.stop_event.is_set():
            try:
                now = time.monotonic()
                if now >= next_position:
                    self._send_position(position_sequence)
                    position_sequence += 1
                    next_position = now + self.position_interval
                if now >= next_mutation:
                    self._mutate()
                    next_mutation = time.monotonic() + self.mutation_interval
                self._pump(0.04)
            except (OSError, RuntimeError, KeyError, ValueError) as exc:
                if self.stop_event.is_set():
                    break
                self.result.reconnect_events.append(f"reconnect: {exc}")
                try:
                    self._reconnect()
                    next_position = time.monotonic() + self.position_interval
                    next_mutation = time.monotonic() + self.mutation_interval
                except Exception as reconnect_error:  # noqa: BLE001
                    self.result.reconnect_events.append(
                        f"reconnect failed: {reconnect_error}")
                    self.stop_event.wait(0.2)

    def close(self) -> None:
        self.stop()
        self.client.close()


@dataclass
class WorldFixture:
    index: int
    world_id: str
    host: WorldClient
    bots: list[BotRuntime]
    container_uids: list[str]

    def expected_containers(self) -> dict[str, list[list[Any]]]:
        result: dict[str, list[list[Any]]] = {}
        for bot in self.bots:
            source = bot.source
            destination = bot.destination
            item = [bot.item, 42, ""]
            result[source] = [item] if bot.result.item_at == source else []
            result[destination] = [item] if bot.result.item_at == destination else []
        return {key: result[key] for key in sorted(result)}


def connect_client(
    port: int, name: str, identity: str,
) -> WorldClient:
    return WorldClient(
        host="127.0.0.1", port=port, name=name, identity=identity)


def create_worlds(
    args: argparse.Namespace,
    proxy_port: int,
    backend_port: int,
    proxy: TcpFaultProxy,
    errors: list[str],
) -> tuple[list[WorldFixture], int]:
    worlds: list[WorldFixture] = []
    capacity_denials = 0
    for world_index in range(args.worlds):
        host_identity = bot_identity(world_index, 0)
        host = connect_client(
            proxy_port, f"w{world_index}-b0", host_identity)
        host.send("WORLD_CREATE", f"P1 bot world {world_index}", args.bots_per_world)
        created = host.wait_for({"WORLD_CREATED", "WORLD_ERROR"})
        if created[0] == "WORLD_ERROR":
            raise RuntimeError(f"create world {world_index}: {created[1:]}")
        world_id = created[1]
        upload_base(host, world_id, backend_port, BASE_BLOB)
        host.send("WORLD_OPEN", world_id)
        opened = host.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        if opened[0] == "WORLD_ERROR" or opened[2] != "ACTIVE":
            raise RuntimeError(f"open world {world_id}: {opened[1:]}")
        host.send("POS", host.player_id, "0", "0", "0", "0")
        host.send("WORLD_RESTORE_REQ", world_id)
        collect_restore(host, world_id)

        clients = [host]
        for bot_index in range(1, args.bots_per_world):
            client = connect_client(
                proxy_port,
                f"w{world_index}-b{bot_index}",
                bot_identity(world_index, bot_index),
            )
            client.send("WORLD_JOIN", world_id)
            joined = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
            if joined[0] == "WORLD_ERROR" or joined[2] != "ACTIVE":
                raise RuntimeError(
                    f"join world {world_id} bot {bot_index}: {joined[1:]}")
            client.send(
                "POS", client.player_id,
                str(world_index * 1000 + bot_index * 12), "0", "0", "0")
            client.send("WORLD_RESTORE_REQ", world_id)
            collect_restore(client, world_id)
            clients.append(client)

        # The limit is a World membership invariant. A fifth client must be
        # rejected without changing the four live members.
        extra = connect_client(
            proxy_port,
            f"w{world_index}-overflow",
            bot_identity(world_index, 4),
        )
        extra.send("WORLD_JOIN", world_id)
        denied = extra.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
        extra.close()
        if denied[0] != "WORLD_ERROR":
            errors.append(f"world {world_id} accepted a fifth member")
        else:
            capacity_denials += 1

        runtimes: list[BotRuntime] = []
        container_uids: list[str] = []
        for bot_index, client in enumerate(clients):
            runtime = BotRuntime(
                proxy=proxy,
                proxy_port=proxy_port,
                world_id=world_id,
                world_index=world_index,
                bot_index=bot_index,
                client=client,
                mutation_interval=args.mutation_interval,
                position_interval=args.position_interval,
                network_faults=not args.no_network_faults,
            )
            runtimes.append(runtime)
            container_uids.extend([runtime.source, runtime.destination])
        worlds.append(WorldFixture(
            index=world_index,
            world_id=world_id,
            host=host,
            bots=runtimes,
            container_uids=container_uids,
        ))
    return worlds, capacity_denials


def load_all_containers(client: WorldClient, uids: list[str]) -> RestoreState:
    state = collect_restore(client, "verify")
    client.send("ENTITY_LOADED", "container", *uids)
    for uid in uids:
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            for index, message in enumerate(client.pending):
                if (message[0] == "WORLD_RESTORE_CONTAINER"
                        and message[3] == uid):
                    client.pending.pop(index)
                    state.consume(message)
                    break
            else:
                incoming = client.connection.read_line(0.2)
                if incoming is not None:
                    client.pending.append(incoming)
                continue
            break
        else:
            raise RuntimeError(f"timed out waiting for container restore {uid}")
    return state


def verify_worlds(
    args: argparse.Namespace,
    backend_port: int,
    worlds: list[WorldFixture],
) -> list[dict[str, Any]]:
    reports: list[dict[str, Any]] = []
    for fixture in worlds:
        client = connect_client(
            backend_port,
            f"verify-w{fixture.index}",
            fixture.host.identity,
        )
        try:
            client.send("WORLD_OPEN", fixture.world_id)
            opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
            if opened[0] == "WORLD_ERROR":
                raise RuntimeError(f"verify open {fixture.world_id}: {opened[1:]}")
            client.send("POS", client.player_id, "0", "0", "0", "0")
            client.send("WORLD_RESTORE_REQ", fixture.world_id)
            restored = load_all_containers(client, fixture.container_uids)
            actual = {
                uid: [list(item) for item in restored.container_items(uid)]
                for uid in sorted(fixture.container_uids)
            }
            expected = fixture.expected_containers()
            if actual != expected:
                raise RuntimeError(
                    f"world {fixture.world_id} containers differ: "
                    f"actual={actual} expected={expected}")
            reports.append({
                "world_id": fixture.world_id,
                "revision": restored.revision,
                "containers": actual,
            })
        finally:
            client.close()
    return reports


def count_log_errors(log_path: Path) -> dict[str, int]:
    text = log_path.read_text(errors="replace") if log_path.exists() else ""
    return {
        "state_write_failures": text.count("state_write_failed"),
        "lease_denials": text.count("[租约] deny"),
        "handoffs": text.count("协调者"),
        "panics": text.count("panic:"),
    }


def write_report(
    args: argparse.Namespace,
    report: dict[str, Any],
) -> Path:
    directory = Path(args.record_dir)
    directory.mkdir(parents=True, exist_ok=True)
    timestamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    status = "passed" if report.get("ok") else "failed"
    path = directory / f"p1-bot-{status}-{timestamp}.json"
    path.write_text(
        json.dumps(report, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    return path


def main() -> int:
    args = parse_args()
    if args.worlds < 2 or args.bots_per_world < 2 or args.bots_per_world > 4:
        print("worlds 至少 2，bots-per-world 只能是 2..4", file=sys.stderr)
        return 2
    if args.worlds * args.bots_per_world < 8:
        print("P1 规模测试至少要 8 个在线机器人", file=sys.stderr)
        return 2

    run_dir = Path(tempfile.mkdtemp(prefix="bzm-p1-bot-"))
    world_root = run_dir / "worlds"
    world_root.mkdir()
    backend_port = choose_port()
    proxy = TcpFaultProxy("127.0.0.1", 0, "127.0.0.1", backend_port)
    backend: subprocess.Popen[bytes] | None = None
    sampler: MetricsSampler | None = None
    worlds: list[WorldFixture] = []
    errors: list[str] = []
    started = time.monotonic()
    report: dict[str, Any] = {
        "ok": False,
        "test": "p1-multi-world-protocol-bots",
        "network_faults": not args.no_network_faults,
        "world_limit": args.bots_per_world,
    }

    try:
        binary = run_dir / "bzm-server"
        if args.skip_build and (SERVER_DIR / "bzm-server").exists():
            shutil.copy2(SERVER_DIR / "bzm-server", binary)
        else:
            subprocess.run(
                ["go", "build", "-o", str(binary), "./cmd/bzm-server"],
                cwd=SERVER_DIR, check=True)
        backend = start_server(
            binary, world_root, backend_port, run_dir / "server.log")
        proxy.start()
        sampler = MetricsSampler(backend, world_root)
        sampler.start()
        worlds, capacity_denials = create_worlds(
            args, proxy.address[1], backend_port, proxy, errors)
        report["capacity_denials"] = capacity_denials
        report["worlds_created"] = len(worlds)

        for fixture in worlds:
            for bot in fixture.bots:
                bot.start()
        report["timings"] = {"ready": round(time.monotonic() - started, 2)}
        deadline = time.monotonic() + args.duration
        while time.monotonic() < deadline and errors == []:
            if backend.poll() is not None:
                errors.append("Go server exited during stress run")
                break
            time.sleep(0.2)
        report["timings"]["stress_finished"] = round(
            time.monotonic() - started, 2)

        for fixture in worlds:
            for bot in fixture.bots:
                bot.close()
        report["metrics"] = sampler.summary()
        sampler.stop()
        sampler = None
        stop_server(backend)
        backend = None

        backend = start_server(
            binary, world_root, backend_port, run_dir / "server-restart.log")
        verified = verify_worlds(args, backend_port, worlds)
        report["verified_worlds"] = verified
        log_metrics = count_log_errors(run_dir / "server.log")
        report["server_log"] = log_metrics
        if log_metrics["state_write_failures"]:
            errors.append(
                f"server logged {log_metrics['state_write_failures']} state write failures")
        if log_metrics["panics"]:
            errors.append("server log contains panic")

        bot_reports = [bot.result.as_dict() for world in worlds for bot in world.bots]
        report["bots"] = bot_reports
        report["fault_proxy"] = proxy.stats.as_dict()
        report["ok"] = not errors
        report["errors"] = errors
    except Exception as exc:  # noqa: BLE001
        errors.append(f"{type(exc).__name__}: {exc}")
        report["errors"] = errors
        report["bots"] = [
            bot.result.as_dict()
            for fixture in worlds for bot in fixture.bots
        ]
    finally:
        for fixture in worlds:
            for bot in fixture.bots:
                try:
                    bot.close()
                except Exception:  # noqa: BLE001
                    pass
        if sampler is not None:
            sampler.stop()
            metrics = sampler.summary()
            report.setdefault("metrics", metrics)
        if backend is not None:
            stop_server(backend)
        proxy.close()
        report["duration_seconds"] = round(time.monotonic() - started, 2)
        report["work_dir"] = str(run_dir)
        report_path = write_report(args, report)
        report["report_path"] = str(report_path)
        print(json.dumps(report, ensure_ascii=False, indent=2))

    if args.keep_work_dir:
        print(f"kept test directory: {run_dir}", file=sys.stderr)
    else:
        shutil.rmtree(run_dir, ignore_errors=True)
    return 0 if report.get("ok") else 1


if __name__ == "__main__":
    raise SystemExit(main())
