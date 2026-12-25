#!/usr/bin/env python3
"""Four-client physical-region P1 acceptance with real Unity instances."""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any

from run_container_e2e import (
    PLUGIN_BUILT,
    PLUGIN_PROJECT,
    SERVER_DIR,
    choose_port,
    install_plugin,
    plugin_processes_running,
    restore_plugin,
    run_checked,
    stop_process,
    tail,
    wait_port,
    wait_port_closed,
)
from run_p1_stress_e2e import MetricsSampler


REPO = Path(__file__).resolve().parent.parent
ROLES = ("host", "guest", "member2", "member3")
IDENTITIES = {
    "host": "steam:76561199684220342",
    "guest": "steam:76561199684220343",
    "member2": "steam:76561199684220344",
    "member3": "steam:76561199684220345",
    "reopen": "steam:76561199684220342",
}


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--timeout", type=float, default=900.0)
    parser.add_argument("--settle", type=float, default=5.0)
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--keep-plugin", action="store_true")
    parser.add_argument("--keep-work-dir", action="store_true")
    parser.add_argument("--verbose-server", action="store_true")
    parser.add_argument("--skip-reopen", action="store_true")
    parser.add_argument("--allow-running", action="store_true")
    parser.add_argument(
        "--record-dir", default=str(REPO / "docs" / "acceptance"))
    parser.add_argument(
        "--game-dir",
        default=str(
            Path.home()
            / "Library/Application Support/Steam/steamapps/common/SubnauticaZero"
        ),
    )
    return parser.parse_args()


def launch_game(
    game_dir: Path,
    run_dir: Path,
    role: str,
    port: int,
    timeout: float,
    settle: float,
) -> subprocess.Popen[bytes]:
    env = os.environ.copy()
    env.pop("BZM_PROFILE", None)
    env.update({
        "BZM_E2E_ROLE": role,
        "BZM_E2E_DIR": str(run_dir),
        "BZM_E2E_SCENARIO": "persistent-spatial",
        "BZM_E2E_ACTION": "none",
        "BZM_E2E_ACTOR": "none",
        "BZM_E2E_ROOM_NAME": "BZM P1 Spatial",
        "BZM_E2E_SLOT": "slot0000",
        "BZM_E2E_SETTLE": str(settle),
        "BZM_E2E_AFTER_ACTION": "2",
        "BZM_E2E_TIMEOUT": str(max(90.0, timeout - 30.0)),
        "BZM_E2E_SERVER_HOST": "127.0.0.1",
        "BZM_E2E_SERVER_PORT": str(port),
        "BZM_E2E_IDENTITY": IDENTITIES[role],
    })
    log_path = run_dir / f"game-{role}.log"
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
    print(f"启动 {role}: pid={process.pid}", flush=True)
    return process


def wait_file(
    path: Path,
    process: subprocess.Popen[bytes],
    timeout: float,
    label: str,
) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if path.exists() and path.stat().st_size > 0:
            return
        if process.poll() is not None:
            raise RuntimeError(
                f"{label} 提前退出；见 {path.parent / ('game-' + label + '.log')}")
        time.sleep(0.4)
    raise RuntimeError(f"等待 {label} 超时：{path}")


def world_sizes(root: Path) -> dict[str, int]:
    totals = {"base": 0, "journal": 0, "checkpoint": 0, "total": 0}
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


def read_report(path: Path) -> dict[str, Any] | None:
    try:
        return json.loads(path.read_text())
    except (OSError, json.JSONDecodeError):
        return None


def distance(a: list[float], b: list[float]) -> float:
    return sum((x - y) ** 2 for x, y in zip(a, b)) ** 0.5


def validate_reports(
    reports: dict[str, dict[str, Any]],
    expected_roles: tuple[str, ...],
) -> list[str]:
    errors: list[str] = []
    world_ids = {
        str(report.get("world_id", "")) for report in reports.values()
    }
    if len(world_ids) != 1 or "" in world_ids:
        errors.append(f"World ID 不一致: {sorted(world_ids)}")
    targets = reports.get("host", {}).get("spatial_targets", [])
    if len(targets) != 4:
        errors.append(f"四区域计划数量不是 4: {len(targets)}")
        return errors
    uids = {target.get("uid") for target in targets}
    if len(uids) != 4:
        errors.append("四区域计划复用了同一个容器 UID")
    for role in expected_roles:
        report = reports.get(role)
        if not report:
            errors.append(f"{role} 缺少报告")
            continue
        if not report.get("ok"):
            errors.append(f"{role} driver 失败: {report.get('error')}")
        if not report.get("action_result"):
            errors.append(f"{role} 没有执行真实容器搬运")
        if not report.get("spatial_cross_region_checked"):
            errors.append(f"{role} 没有验证跨区域 materialized 恢复")

    original = [reports.get(role) for role in ROLES]
    if all(original):
        for role, report in zip(ROLES, original):
            assert report is not None
            messages = int(report.get("spatial_isolation_messages", -1))
            if messages < 1:
                errors.append(f"{role} 没收到自己的容器 mutation 回显")
            role_index = ROLES.index(role)
            # The report is captured after each client visits the next region;
            # compare position with that final visit, not its first teleport.
            visit_index = (role_index + 1) % len(ROLES)
            target = targets[visit_index] if visit_index < len(targets) else {}
            pos = report.get("player_position")
            expected_pos = target.get("position")
            if not pos or not expected_pos:
                errors.append(f"{role} 缺少玩家或目标坐标")
            elif distance(pos, expected_pos) > 8.0:
                errors.append(
                    f"{role} 玩家位置偏离目标: {pos} != {expected_pos}")

    reopen = reports.get("reopen")
    if reopen:
        checks = reopen.get("spatial_checks", [])
        if len(checks) < 4:
            errors.append(f"reopen 只验证 {len(checks)} 个区域")
        if not reopen.get("spatial_cross_region_checked"):
            errors.append("reopen 未完成四区域恢复")
    return errors


def condensed_report(report: dict[str, Any] | None) -> dict[str, Any] | None:
    if report is None:
        return None
    keep = (
        "ok", "error", "role", "world_id", "player_id", "action_result",
        "container_mutation_messages", "spatial_isolation_messages",
        "spatial_cross_region_checked", "spatial_targets", "spatial_checks",
        "player_position", "lease_denials",
    )
    return {key: report.get(key) for key in keep}


def log_counts(path: Path) -> dict[str, int]:
    text = path.read_text(errors="replace") if path.exists() else ""
    return {
        "state_write_failures": text.count("state_write_failed"),
        "panics": text.count("panic:"),
        "handoffs": text.count("协调者交接"),
        "connections": text.count("[连接]"),
    }


def verify_checkpoint_actions(
    world_root: Path,
    reports: dict[str, dict[str, Any] | None],
) -> list[str]:
    world_id = str((reports.get("host") or {}).get("world_id", ""))
    checkpoints = sorted(
        (world_root / world_id / "checkpoints").glob("checkpoint-*.json"))
    if not checkpoints:
        return ["server 没有生成分散动作 checkpoint"]
    envelope = json.loads(checkpoints[-1].read_text())
    entities = envelope.get("snapshot", {}).get("entities", {})
    containers: dict[str, set[str]] = {}
    for key, value in entities.items():
        if value.get("kind") != "container.snapshot":
            continue
        containers[key] = {
            str(item.get("item_uid", ""))
            for item in value.get("payload", {}).get("items", [])
        }
    errors: list[str] = []
    for role in ROLES:
        raw = str((reports.get(role) or {}).get("action_result", ""))
        parts = raw.split(",")
        if len(parts) < 3:
            errors.append(f"{role} action_result 无法解析")
            continue
        item_uid, destination_uid = parts[0], parts[2]
        if item_uid not in containers.get("container:" + destination_uid, set()):
            errors.append(
                f"{role} mutation 未进入 server checkpoint: "
                f"{item_uid} -> {destination_uid}")
    return errors


def write_record(args: argparse.Namespace, report: dict[str, Any]) -> Path:
    directory = Path(args.record_dir)
    directory.mkdir(parents=True, exist_ok=True)
    stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    status = "passed" if report.get("ok") else "failed"
    path = directory / f"p1-spatial-{status}-{stamp}.json"
    path.write_text(
        json.dumps(report, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    return path


def main() -> int:
    args = parse_args()
    game_dir = Path(args.game_dir).expanduser()
    if plugin_processes_running() and not args.allow_running:
        print("检测到 SubnauticaZero 已在运行；先关闭旧实例。", file=sys.stderr)
        return 2

    run_dir = Path(tempfile.mkdtemp(prefix="bzm-p1-spatial-"))
    world_root = run_dir / "worlds"
    world_root.mkdir()
    port = choose_port(0)
    processes: dict[str, subprocess.Popen[bytes]] = {}
    plugin_target: Path | None = None
    plugin_backup: Path | None = None
    server: subprocess.Popen[bytes] | None = None
    sampler: MetricsSampler | None = None
    errors: list[str] = []
    reports: dict[str, dict[str, Any] | None] = {}
    started = time.monotonic()
    report: dict[str, Any] = {
        "test": "p1-four-unity-physical-regions",
        "scenario": "persistent-spatial",
        "ok": False,
    }

    try:
        if args.skip_build:
            local_binary = SERVER_DIR / "bzm-server"
            if not local_binary.exists():
                raise RuntimeError("--skip-build 需要 server-go/bzm-server")
            shutil.copy2(local_binary, run_dir / "bzm-server")
        else:
            run_checked(
                ["go", "build", "-o", str(run_dir / "bzm-server"),
                 "./cmd/bzm-server"],
                SERVER_DIR,
            )
            run_checked(["dotnet", "build", "-c", "Release"],
                        PLUGIN_PROJECT.parent)
        if not PLUGIN_BUILT.exists():
            raise RuntimeError(f"找不到插件 {PLUGIN_BUILT}")
        plugin_target, plugin_backup = install_plugin(game_dir, run_dir)

        def start_server(log_name: str) -> subprocess.Popen[bytes]:
            log_file = (run_dir / log_name).open("ab")
            process = subprocess.Popen(
                [
                    str(run_dir / "bzm-server"),
                    "-port", str(port),
                    "-net", "tcp",
                    "-world-root", str(world_root),
                ] + (["-verbose"] if args.verbose_server else []),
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

        host = launch_game(
            game_dir, run_dir, "host", port, args.timeout, args.settle)
        processes["host"] = host
        wait_file(run_dir / "ready-host.txt", host, 300, "host")
        # Let the first Unity finish streaming and write its target catalog
        # after the other three instances take focus.
        print("host 已恢复，等待场景流式加载完成…", flush=True)
        time.sleep(15.0)
        guest = launch_game(
            game_dir, run_dir, "guest", port, args.timeout, args.settle)
        processes["guest"] = guest
        wait_file(run_dir / "ready-guest.txt", guest, 300, "guest")
        member2 = launch_game(
            game_dir, run_dir, "member2", port, args.timeout, args.settle)
        processes["member2"] = member2
        wait_file(run_dir / "ready-member2.txt", member2, 360, "member2")
        member3 = launch_game(
            game_dir, run_dir, "member3", port, args.timeout, args.settle)
        processes["member3"] = member3

        result_deadline = time.monotonic() + args.timeout + 120
        while time.monotonic() < result_deadline:
            if all((run_dir / f"result-{role}.json").exists() for role in ROLES):
                break
            for role in ROLES:
                process = processes[role]
                if process.poll() is not None and not (
                        run_dir / f"result-{role}.json").exists():
                    raise RuntimeError(f"{role} 提前退出")
            time.sleep(0.5)
        else:
            raise RuntimeError("等待四端分散结果超时")

        reports = {
            role: read_report(run_dir / f"result-{role}.json")
            for role in ROLES
        }
        errors.extend(validate_reports(
            {role: value for role, value in reports.items() if value},
            ROLES,
        ))

        for process in processes.values():
            stop_process(process)
        processes.clear()
        report["metrics"] = sampler.summary()
        sampler.stop()
        sampler = None
        stop_server_process = server
        stop_process(stop_server_process)
        server = None
        wait_port_closed("127.0.0.1", port)
        errors.extend(verify_checkpoint_actions(world_root, reports))
        if args.skip_reopen:
            report["reports"] = {
                role: condensed_report(value) for role, value in reports.items()
            }
            report["errors"] = errors
            report["ok"] = not errors
            report["duration_seconds"] = round(time.monotonic() - started, 2)
            return 0 if report.get("ok") else 1

        server = start_server("server-restart.log")
        reopen = launch_game(
            game_dir, run_dir, "reopen", port, args.timeout, args.settle)
        processes["reopen"] = reopen
        wait_file(run_dir / "result-reopen.json", reopen, args.timeout + 120,
                  "reopen")
        reports["reopen"] = read_report(run_dir / "result-reopen.json")
        errors.extend(validate_reports(
            {
                role: value
                for role, value in reports.items()
                if role in ("host", "guest", "reopen") and value
            },
            (),
        ))
        counts = log_counts(run_dir / "server.log")
        report["server_log"] = counts
        if counts["state_write_failures"]:
            errors.append(
                f"server 日志有 {counts['state_write_failures']} 次 state failure")
        if counts["panics"]:
            errors.append("server 日志出现 panic")

        report["reports"] = {
            role: condensed_report(value) for role, value in reports.items()
        }
        report["errors"] = errors
        report["ok"] = not errors
        report["duration_seconds"] = round(time.monotonic() - started, 2)
    except Exception as exc:  # noqa: BLE001
        errors.append(f"{type(exc).__name__}: {exc}")
        report["errors"] = errors
        report["reports"] = {
            role: condensed_report(value) for role, value in reports.items()
        }
        report["ok"] = False
        for name in ("server.log", "game-host.log", "game-guest.log",
                     "game-member2.log", "game-member3.log",
                     "game-reopen.log"):
            content = tail(run_dir / name, lines=35)
            if content:
                print(f"\n--- {name} ---\n{content}", file=sys.stderr)
    finally:
        for process in processes.values():
            stop_process(process)
        if sampler is not None:
            report["metrics"] = sampler.summary()
            sampler.stop()
        if server is not None:
            stop_process(server)
        if plugin_target is not None:
            restore_plugin(plugin_target, plugin_backup, args.keep_plugin)
        report["platform"] = platform.platform()
        report["work_dir"] = str(run_dir)
        record_path = write_record(args, report)
        report["record_path"] = str(record_path)
        print(json.dumps(report, ensure_ascii=False, indent=2))
        if args.keep_work_dir:
            print(f"kept test directory: {run_dir}", file=sys.stderr)
        else:
            shutil.rmtree(run_dir, ignore_errors=True)

    return 0 if report.get("ok") else 1


if __name__ == "__main__":
    raise SystemExit(main())
