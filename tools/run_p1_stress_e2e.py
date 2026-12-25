#!/usr/bin/env python3
"""Four-player real Unity stress/fault run with recorded resource metrics."""

from __future__ import annotations

import argparse
import base64
import collections
import datetime as dt
import json
import os
import platform
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import Any

from run_container_e2e import (
    PLUGIN_BUILT,
    PLUGIN_PROJECT,
    SERVER_DIR,
    choose_port,
    compare_reports,
    install_plugin,
    plugin_processes_running,
    restore_plugin,
    run_checked,
    stop_process,
    tail,
    wait_port,
)


REPO = Path(__file__).resolve().parent.parent
ROLES = ("host", "guest", "member2", "member3")
IDENTITIES = {
    "host": "steam:76561199684220342",
    "guest": "steam:76561199684220343",
    "member2": "steam:76561199684220344",
    "member3": "steam:76561199684220345",
    "reopen": "steam:76561199684220344",
}
ACTIONS = {
    "host": "runtime",
    "guest": "move",
    "member2": "battery",
    "member3": "none",
}


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--allow-running", action="store_true")
    parser.add_argument("--timeout", type=float, default=900.0)
    parser.add_argument("--settle", type=float, default=30.0)
    parser.add_argument(
        "--game-dir",
        default=str(
            Path.home()
            / "Library/Application Support/Steam/steamapps/common/SubnauticaZero"
        ),
    )
    parser.add_argument(
        "--record-dir", default=str(REPO / "docs" / "acceptance"))
    return parser.parse_args()


def launch_game(
    game_dir: Path,
    run_dir: Path,
    role: str,
    label: str,
    port: int,
    timeout: float,
    settle: float,
) -> subprocess.Popen[bytes]:
    env = os.environ.copy()
    env.pop("BZM_PROFILE", None)
    env.update(
        {
            "BZM_E2E_ROLE": role,
            "BZM_E2E_DIR": str(run_dir),
            "BZM_E2E_SCENARIO": "persistent-p1",
            "BZM_E2E_ACTION": ACTIONS.get(role, "none"),
            "BZM_E2E_ACTOR": role,
            "BZM_E2E_ROOM_NAME": "BZM P1 Four Player",
            "BZM_E2E_SLOT": "slot0000",
            "BZM_E2E_SETTLE": str(settle),
            "BZM_E2E_AFTER_ACTION": "4",
            "BZM_E2E_TIMEOUT": str(max(60.0, timeout - 20.0)),
            "BZM_E2E_SERVER_HOST": "127.0.0.1",
            "BZM_E2E_SERVER_PORT": str(port),
            "BZM_E2E_IDENTITY": IDENTITIES[role],
        }
    )
    log_path = run_dir / f"game-{label}.log"
    log_file = log_path.open("wb")
    process = subprocess.Popen(
        [
            str(game_dir / "run_bepinex.sh"),
            "-screen-width", "960",
            "-screen-height", "600",
            "-screen-fullscreen", "0",
        ],
        cwd=game_dir,
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=log_file,
        stderr=subprocess.STDOUT,
        start_new_session=True,
    )
    process._bzm_log_file = log_file  # type: ignore[attr-defined]
    process._bzm_log_path = log_path  # type: ignore[attr-defined]
    print(f"启动 {label}: pid={process.pid}", flush=True)
    return process


def wait_file(path: Path, process: subprocess.Popen[bytes],
              timeout: float, label: str) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if path.exists():
            return
        if process.poll() is not None:
            raise RuntimeError(f"{label} 提前退出；见 {process._bzm_log_path}")  # type: ignore[attr-defined]
        time.sleep(0.4)
    raise RuntimeError(f"等待 {label} 超时：{path}")


def world_sizes(root: Path) -> dict[str, int]:
    totals = {"base": 0, "journal": 0, "checkpoint": 0, "total": 0}
    if not root.exists():
        return totals
    for path in root.rglob("*"):
        if not path.is_file():
            continue
        size = path.stat().st_size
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
            rss_kb = 0.0
            cpu = 0.0
            if self.server.poll() is None:
                try:
                    output = subprocess.check_output(
                        ["ps", "-o", "rss=,%cpu=", "-p", str(self.server.pid)],
                        text=True,
                    ).strip().split()
                    if len(output) >= 2:
                        rss_kb = float(output[0])
                        cpu = float(output[1])
                except (OSError, subprocess.SubprocessError, ValueError):
                    pass
            sizes = world_sizes(self.root)
            revision = checkpoint = 0
            status = ""
            manifests = list(self.root.glob("*/manifest.json"))
            if manifests:
                try:
                    manifest = json.loads(manifests[0].read_text())
                    revision = int(manifest.get("latest_revision", 0))
                    checkpoint = int(manifest.get("checkpoint_revision", 0))
                    status = str(manifest.get("status", ""))
                except (OSError, json.JSONDecodeError, ValueError):
                    pass
            self.samples.append(
                {
                    "at": round(time.monotonic() - started, 3),
                    "rss_kb": rss_kb,
                    "cpu_percent": cpu,
                    "revision": revision,
                    "checkpoint_revision": checkpoint,
                    "status": status,
                    **sizes,
                }
            )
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
            "revision_max": max(int(sample["revision"]) for sample in self.samples),
            "checkpoint_max": max(
                int(sample["checkpoint_revision"]) for sample in self.samples),
            "world_bytes_max": max(int(sample["total"]) for sample in self.samples),
            "journal_bytes_max": max(
                int(sample["journal"]) for sample in self.samples),
            "checkpoint_bytes_max": max(
                int(sample["checkpoint"]) for sample in self.samples),
        }


def personal_inventory_signature(payload: str) -> list[str]:
    try:
        raw = base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4))
        return [
            line for line in raw.decode().splitlines()
            if line.startswith(("INV\t", "EQUIP\t", "QUICK\t"))
        ]
    except Exception:
        return []


def base_signature(report: dict[str, Any]) -> list[Any]:
    return [
        (item.get("key"), item.get("shape"), item.get("cells"))
        for item in report.get("base_geometry", [])
    ]


def battery_topology(report: dict[str, Any]) -> dict[str, tuple[str, int]]:
    result: dict[str, tuple[str, int]] = {}
    for slot in report.get("energy", []):
        key = f"{slot.get('owner')}|{slot.get('index')}"
        result[key] = (str(slot.get("battery", "")), int(slot.get("tech", -1)))
    return result


def compare_materialized_reports(
    baseline: dict[str, Any], reopened: dict[str, Any]) -> tuple[list[str], dict[str, float]]:
    errors: list[str] = []
    for error in compare_reports(
            baseline, reopened, compare_time=False, compare_runtime_state=False):
        if error.startswith("电池槽 ") and error.endswith("状态不一致"):
            continue
        errors.append(error)
    before = battery_topology(baseline)
    after = battery_topology(reopened)
    if before != after:
        errors.append("reopen 后电池槽 UID/TechType 拓扑不一致")
    before_charge = {
        f"{slot.get('owner')}|{slot.get('index')}": float(slot.get("charge", 0))
        for slot in baseline.get("energy", [])
    }
    drift: dict[str, float] = {}
    for slot in reopened.get("energy", []):
        key = f"{slot.get('owner')}|{slot.get('index')}"
        if key in before_charge:
            drift[key] = round(float(slot.get("charge", 0)) - before_charge[key], 6)
    return errors, drift


def kill_hard(process: subprocess.Popen[bytes] | None) -> None:
    if process is None:
        return
    if process.poll() is None:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except OSError:
            try:
                process.kill()
            except OSError:
                pass
    try:
        process.wait(timeout=5)
    except subprocess.TimeoutExpired:
        pass
    log_file = getattr(process, "_bzm_log_file", None)
    if log_file is not None:
        log_file.close()


def main() -> int:
    args = parse_args()
    game_dir = Path(args.game_dir).expanduser()
    if plugin_processes_running() and not args.allow_running:
        print("检测到 SubnauticaZero 已在运行；先关闭旧实例。", file=sys.stderr)
        return 2

    run_dir = Path(tempfile.mkdtemp(prefix="bzm-p1-stress-"))
    world_root = run_dir / "worlds"
    world_root.mkdir()
    port = choose_port(0)
    processes: dict[str, subprocess.Popen[bytes]] = {}
    plugin_target: Path | None = None
    plugin_backup: Path | None = None
    server: subprocess.Popen[bytes] | None = None
    sampler: MetricsSampler | None = None
    errors: list[str] = []
    timings: dict[str, float] = {}
    started = time.monotonic()

    try:
        if args.skip_build:
            server_binary = SERVER_DIR / "bzm-server"
            if not server_binary.exists():
                raise RuntimeError("--skip-build 需要先构建 server-go/bzm-server")
            shutil.copy2(server_binary, run_dir / "bzm-server")
        else:
            run_checked(
                ["go", "build", "-o", str(run_dir / "bzm-server"),
                 "./cmd/bzm-server"], SERVER_DIR)
            run_checked(["dotnet", "build", "-c", "Release"],
                        PLUGIN_PROJECT.parent)
        if not PLUGIN_BUILT.exists():
            raise RuntimeError(f"找不到插件 {PLUGIN_BUILT}")
        plugin_target, plugin_backup = install_plugin(game_dir, run_dir)

        def start_server(log_name: str) -> subprocess.Popen[bytes]:
            log_file = (run_dir / log_name).open("ab")
            process = subprocess.Popen(
                [str(run_dir / "bzm-server"), "-port", str(port),
                 "-net", "tcp", "-world-root", str(world_root)],
                cwd=run_dir,
                stdout=log_file,
                stderr=subprocess.STDOUT,
                start_new_session=True,
            )
            process._bzm_log_file = log_file  # type: ignore[attr-defined]
            wait_port("127.0.0.1", port)
            return process

        server = start_server("server.log")
        sampler = MetricsSampler(server, world_root)
        sampler.start()

        host = launch_game(game_dir, run_dir, "host", "host", port,
                           args.timeout, args.settle)
        processes["host"] = host
        wait_file(run_dir / "world.txt", host, 240, "host world")
        wait_file(run_dir / "ready-host.txt", host, 240, "host ready")
        timings["host_ready"] = round(time.monotonic() - started, 2)

        guest = launch_game(game_dir, run_dir, "guest", "guest", port,
                            args.timeout, args.settle)
        processes["guest"] = guest
        wait_file(run_dir / "ready-guest.txt", guest, 240, "guest ready")
        timings["guest_ready"] = round(time.monotonic() - started, 2)

        member2 = launch_game(game_dir, run_dir, "member2", "member2", port,
                              args.timeout, args.settle)
        member3 = launch_game(game_dir, run_dir, "member3", "member3", port,
                              args.timeout, args.settle)
        processes["member2"] = member2
        processes["member3"] = member3
        for role in ("member2", "member3"):
            wait_file(run_dir / f"ready-{role}.txt", processes[role],
                      240, f"{role} ready")
        timings["four_ready"] = round(time.monotonic() - started, 2)

        for role in ROLES:
            wait_file(run_dir / f"result-{role}.json", processes[role],
                      args.timeout, f"{role} result")
        phase1 = {
            role: json.loads((run_dir / f"result-{role}.json").read_text())
            for role in ROLES
        }
        timings["phase1_complete"] = round(time.monotonic() - started, 2)
        for role in ROLES:
            if not phase1[role].get("ok"):
                errors.append(f"{role} report failed: {phase1[role].get('error')}")
        phase1_battery_drift: dict[str, dict[str, float]] = {}
        for role in ("guest", "member2", "member3"):
            compared, drift = compare_materialized_reports(
                phase1["host"], phase1[role])
            errors.extend(f"{role}: {item}" for item in compared)
            phase1_battery_drift[role] = drift
        if base_signature(phase1["host"]) != base_signature(phase1["guest"]):
            errors.append("host/guest 结构化基地不一致")

        # Abrupt member disconnect followed by same-identity reconnect.
        shutil.copy2(run_dir / "result-member3.json",
                     run_dir / "result-member3-phase1.json")
        stop_process(processes.pop("member3"))
        time.sleep(2.0)
        member3_reconnect = launch_game(
            game_dir, run_dir, "member3", "member3-reconnect",
            port, args.timeout, 6.0)
        processes["member3"] = member3_reconnect
        wait_file(run_dir / "result-member3.json", member3_reconnect,
                  args.timeout, "member3 reconnect")
        reconnect_report = json.loads(
            (run_dir / "result-member3.json").read_text())
        timings["member3_reconnected"] = round(time.monotonic() - started, 2)
        reconnect_errors, reconnect_drift = compare_materialized_reports(
            phase1["member3"], reconnect_report)
        errors.extend(f"reconnect: {item}" for item in reconnect_errors)
        if personal_inventory_signature(
                phase1["member3"].get("player_state", "")) != personal_inventory_signature(
                    reconnect_report.get("player_state", "")):
            errors.append("member3 重连后个人库存/装备/快捷栏不一致")

        # Coordinator loss with three healthy peers.
        stop_process(processes.pop("host"))
        handoff_seen = False
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            content = (run_dir / "server.log").read_text(
                encoding="utf-8", errors="replace")
            if "协调者交接" in content:
                handoff_seen = True
                break
            time.sleep(0.25)
        if not handoff_seen:
            errors.append("host 断开后未观察到协调者交接")
        timings["handoff"] = round(time.monotonic() - started, 2)
        time.sleep(3.0)
        for role in ("guest", "member2", "member3"):
            if processes[role].poll() is not None:
                errors.append(f"handoff 后 {role} 提前退出")

        # Hard-kill the Go process. Only fsynced journal/checkpoint survive.
        if sampler is not None:
            sampler.stop()
        kill_hard(server)
        server = None
        for role in list(processes):
            stop_process(processes.pop(role))
        timings["server_sigkill"] = round(time.monotonic() - started, 2)

        server = start_server("server-restart.log")
        reopen = launch_game(
            game_dir, run_dir, "reopen", "reopen", port,
            args.timeout, 6.0)
        processes["reopen"] = reopen
        wait_file(run_dir / "result-reopen.json", reopen,
                  args.timeout, "reopen")
        reopen_report = json.loads((run_dir / "result-reopen.json").read_text())
        timings["reopen_complete"] = round(time.monotonic() - started, 2)
        if not reopen_report.get("ok"):
            errors.append(f"reopen failed: {reopen_report.get('error')}")
        reopen_errors, charge_drift = compare_materialized_reports(
            phase1["guest"], reopen_report)
        errors.extend(f"reopen: {item}" for item in reopen_errors)
        if reopen_report.get("world_id") != phase1["guest"].get("world_id"):
            errors.append("reopen world_id 改变了")
        if base_signature(reopen_report) != base_signature(phase1["guest"]):
            errors.append("reopen 后结构化基地不一致")

        stop_process(processes.pop("reopen"))

        server_log = (run_dir / "server.log").read_text(
            encoding="utf-8", errors="replace")
        restart_log = (run_dir / "server-restart.log").read_text(
            encoding="utf-8", errors="replace")
        combined_log = server_log + "\n" + restart_log
        checks = {
            "four_clients_online": all(report.get("identity_source") == "explicit"
                                      for report in phase1.values()),
            "handoff_seen": handoff_seen,
            "server_sigkill_recovered": not reopen_errors
                and reopen_report.get("world_id") == phase1["guest"].get("world_id"),
            "private_inventory_reused": personal_inventory_signature(
                phase1["member3"].get("player_state", "")) ==
                personal_inventory_signature(reconnect_report.get("player_state", "")),
            "zero_personal_uid_overlap_host_guest": not (
                set(personal_inventory_signature(phase1["host"].get("player_state", "")))
                & set(personal_inventory_signature(phase1["guest"].get("player_state", "")))),
        }
        event_counts = {
            "connections": combined_log.count("[连接]"),
            "logins": combined_log.count("[上线]"),
            "handoffs": combined_log.count("协调者交接"),
            "lease_denials": combined_log.count("[租约] deny"),
            "state_failures": combined_log.count("写入失败"),
            "server_errors": combined_log.count("[错误]"),
            "graceful_stop_lines": combined_log.count("已安全停止"),
        }
        elapsed = round(time.monotonic() - started, 2)
        acceptance = {
            "scenario": "p1-four-player-fault-stress",
            "timestamp_utc": dt.datetime.now(dt.timezone.utc).isoformat(),
            "platform": platform.platform(),
            "commit": subprocess.check_output(
                ["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip(),
            "ok": not errors,
            "errors": errors,
            "elapsed_seconds": elapsed,
            "timings_seconds": timings,
            "checks": checks,
            "event_counts": event_counts,
            "metrics": sampler.summary() if sampler is not None else {},
            "phase1_battery_charge_drift": phase1_battery_drift,
            "reconnect_battery_charge_drift": reconnect_drift,
            "reopen_battery_charge_drift": charge_drift,
            "world_id": phase1["host"].get("world_id"),
            "phase1_counts": {
                role: {
                    "containers": len(report.get("containers", [])),
                    "energy": len(report.get("energy", [])),
                    "base_cells": sum(
                        len(item.get("cells", []))
                        for item in report.get("base_geometry", [])),
                    "durable": dict(collections.Counter(
                        item.get("kind")
                        for item in report.get("durable_entities", []))),
                }
                for role, report in phase1.items()
            },
            "run_dir": str(run_dir),
        }
        record_dir = Path(args.record_dir)
        record_dir.mkdir(parents=True, exist_ok=True)
        stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
        record_path = record_dir / f"p1-stress-{stamp}.json"
        record_path.write_text(
            json.dumps(acceptance, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8")
        print(json.dumps(acceptance, ensure_ascii=False, indent=2))
        print(f"验收数据：{record_path}")
        return 0 if not errors else 1
    except Exception as exc:
        errors.append(str(exc))
        print(f"P1 stress failed: {exc}", file=sys.stderr)
        for name in ("server.log", "server-restart.log", "game-host.log",
                     "game-guest.log", "game-member2.log", "game-member3.log",
                     "game-reopen.log"):
            content = tail(run_dir / name, 40)
            if content:
                print(f"\n--- {name} ---\n{content}", file=sys.stderr)
        return 1
    finally:
        if sampler is not None:
            sampler.stop()
        for process in list(processes.values()):
            stop_process(process)
        stop_process(server)
        if plugin_target is not None:
            restore_plugin(plugin_target, plugin_backup, False)


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except KeyboardInterrupt:
        print("\n已中断；会清理进程、插件恢复和记录。", file=sys.stderr)
        raise SystemExit(130)
