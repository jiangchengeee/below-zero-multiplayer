#!/usr/bin/env python3
"""启动本地服务器和两个游戏实例，自动跑一组容器同步端到端测试。

示例：
    python3 tools/run_container_e2e.py --scenario snapshot --slot slot0000
    python3 tools/run_container_e2e.py --scenario move --actor guest --slot slot0000

每次运行使用独立的 /tmp/bzm-e2e-* 结果目录。测试默认临时安装本次构建的
BelowZeroMultiplayer.dll，结束后恢复原插件；--keep-plugin 可保留新插件。
"""

from __future__ import annotations

import argparse
import base64
import csv
import errno
import json
import math
import os
import re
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

from plugin_build import PLUGIN_E2E_DLL, build_plugin

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "server"))
from world_restart_e2e import WorldClient, collect_restore  # noqa: E402


REPO = Path(__file__).resolve().parent.parent
PLUGIN_BUILT = PLUGIN_E2E_DLL
SERVER_DIR = REPO / "server-go"
IS_WINDOWS = os.name == "nt"
SERVER_BINARY_NAME = "bzm-server.exe" if IS_WINDOWS else "bzm-server"


def default_game_dir() -> Path:
    if IS_WINDOWS:
        program_files = Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"))
        common = program_files / "Steam" / "steamapps" / "common"
        candidates = (
            common / "SubnauticaZero",
            common / "Subnautica Below Zero",
        )
        return next((path for path in candidates if path.is_dir()), candidates[0])
    return Path.home() / "Library" / "Application Support" / "Steam" / "steamapps" / "common" / "SubnauticaZero"


def saved_games_dir(game_dir: Path) -> Path:
    if IS_WINDOWS:
        return (
            Path.home() / "AppData" / "LocalLow" / "Unknown Worlds"
            / "Subnautica Below Zero" / "SavedGames"
        )
    return game_dir / "SubnauticaZero.app" / "SNAppData" / "SavedGames"


def popen_kwargs() -> dict[str, Any]:
    if IS_WINDOWS:
        return {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP}
    return {"start_new_session": True}


PERSISTENT_SCENARIOS = frozenset({
    "persistent-world", "persistent-newgame", "persistent-handoff",
    "persistent-conflict", "persistent-playerstate", "persistent-ai",
    "persistent-seatruck", "persistent-seatruck-fault",
    "persistent-seatruck-passenger", "persistent-vehicle-entry", "persistent-seatruck-ride",
    "persistent-idle-physics",
    "persistent-machines",
    "persistent-machine-conflict", "persistent-machine-takeover",
    "persistent-machine-runtime", "persistent-machine-complete",
    "persistent-four-players",
    "persistent-resync-storm",
    "persistent-attack",
    "persistent-attack-missing",
    "persistent-conditional-base",
    "persistent-control-room",
})


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--scenario",
        choices=[
            "snapshot", "move", "battery", "runtime",
            "persistent-world", "persistent-newgame", "persistent-handoff",
            "persistent-conflict", "persistent-playerstate", "persistent-ai",
            "persistent-seatruck", "persistent-seatruck-fault",
            "persistent-seatruck-passenger",
            "persistent-vehicle-entry", "persistent-seatruck-ride",
            "persistent-idle-physics",
            "persistent-machines",
            "persistent-machine-conflict", "persistent-machine-takeover",
            "persistent-machine-runtime",
            "persistent-machine-complete",
            "persistent-four-players",
            "persistent-resync-storm",
            "persistent-attack",
            "persistent-attack-missing",
            "persistent-conditional-base",
            "persistent-control-room",
        ],
        default="snapshot",
    )
    parser.add_argument("--actor", choices=["host", "guest"], default="guest")
    parser.add_argument("--slot", default="slot0000", help="测试存档槽位（房主读取）")
    parser.add_argument("--port", type=int, default=0, help="0 = 自动选择空闲端口")
    parser.add_argument("--timeout", type=float, default=900.0, help="等待两份结果的秒数")
    parser.add_argument("--settle", type=float, default=6.0, help="双方进世界后的静置秒数")
    parser.add_argument("--handoff-loot", nargs="?", choices=("race", "guest-lease"), const="race",
                        help="换主前双端争抢同一件钛，核对背包、地面和容器")
    parser.add_argument("--third-picker", action="store_true", help="再启动一个独立 Unity 客机共同争抢")
    parser.add_argument("--interrupt-snapshot", action="store_true",
                        help="在客机容器与电池操作被暂存时终止原协调者")
    parser.add_argument("--after-action", type=float, default=4.0)
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument(
        "--kill-server", action="store_true",
        help="持久场景在重启前用 SIGKILL 终止 Go 服务端，验证崩溃恢复")
    parser.add_argument("--keep-plugin", action="store_true")
    parser.add_argument("--allow-running", action="store_true")
    parser.add_argument(
        "--role-only",
        choices=["host", "guest"],
        help="只启动一个客户端；配合 --external-host 做跨机器联调",
    )
    parser.add_argument(
        "--world-id",
        default="",
        help="跨机器 guest 使用的持久 World UID",
    )
    parser.add_argument(
        "--anonymous-identities",
        action="store_true",
        help="仅 E2E：禁用 Steam provider，每个角色用独立本机匿名 profile",
    )
    parser.add_argument(
        "--external-host", default="",
        help="使用已部署服务器而不是启动本地服务器，例如 8.148.11.139")
    parser.add_argument(
        "--transport",
        choices=("tcp", "kcp"),
        default="tcp",
        help="客户端传输方式；KCP 需要服务端以 both 或 kcp 监听",
    )
    parser.add_argument(
        "--game-dir",
        default=str(default_game_dir()),
    )
    parser.add_argument("--machine-animation", action="store_true",
                        help="Verify machine Animator states on the second client")
    parser.add_argument("--inject-module-gap", action="store_true", help="换驾时注入 4.85 米车厢间隙")
    parser.add_argument("--race-loot", action="store_true", help="双端同时拾取死亡掉落物，核对单一物主")
    parser.add_argument("--death-loss", action="store_true", help="仅在隔离双端乘车测试中验证真实死亡和掉物")
    parser.add_argument("--solo-launch", action="store_true", help="客机在水面建造独立主舱，经舱口申请驾驶权")
    parser.add_argument("--build-vehicle", action="store_true", help="双端新造主舱和储物车厢后换驾并重开")
    parser.add_argument("--ride-seconds", type=int, choices=range(4, 31), default=4, help="Seconds of native engine input per leg")
    parser.add_argument("--ride-rounds", type=int, choices=range(1, 5), default=1,
                        help="原版驾驶轮数，每轮房主和客机各开一程")
    parser.add_argument("--tilt-exit", action="store_true", help="核对第二程大倾角离座入水并保存双端画面")
    parser.add_argument("--return-leg", action="store_true", help="第二程使用倒车输入沿原路返回")
    parser.add_argument("--native-ride", action="store_true",
                        help="使用游戏原生移动输入测试驾驶、舱内走动、出舱和换驾")
    parser.add_argument("--inject-stale-cabin", action="store_true",
                        help="模拟迟加入时海蛟号已恢复但乘客仍在旧坐标")
    args = parser.parse_args()
    if args.inject_module_gap and not args.build_vehicle:
        parser.error("--inject-module-gap requires --build-vehicle")
    if args.race_loot and not args.death_loss:
        parser.error("--race-loot requires --death-loss")
    if (args.death_loss or args.inject_module_gap) and (not args.native_ride or args.external_host or args.role_only or args.scenario != "persistent-seatruck-ride"):
        parser.error("--death-loss/--inject-module-gap require isolated two-client native ride")
    if args.solo_launch and not args.build_vehicle:
        parser.error("--solo-launch requires --build-vehicle")
    if args.build_vehicle and (args.scenario != "persistent-seatruck-ride" or args.role_only or args.external_host):
        parser.error("--build-vehicle requires isolated two-client persistent-seatruck-ride")
    if args.third_picker and not args.handoff_loot:
        parser.error("--third-picker requires --handoff-loot")
    if args.handoff_loot and (not args.interrupt_snapshot or args.kill_server):
        parser.error("--handoff-loot requires --interrupt-snapshot and graceful server restart")
    if args.interrupt_snapshot and (args.scenario != "persistent-handoff"
                                    or args.actor != "guest" or args.role_only or args.external_host):
        parser.error("--interrupt-snapshot requires local persistent-handoff with guest actor")
    if args.machine_animation and (args.scenario != "persistent-machines" or args.role_only):
        parser.error("--machine-animation requires two clients and persistent-machines")
    if args.ride_rounds > 1 and (not args.native_ride or args.tilt_exit or args.role_only):
        parser.error("--ride-rounds requires two native drivers and normal in-cabin exits")
    if args.tilt_exit and (not args.native_ride or args.return_leg or args.ride_seconds != 30
                           or not args.build_vehicle or args.external_host or args.role_only or args.kill_server):
        parser.error("--tilt-exit requires local forward --build-vehicle --native-ride --ride-seconds 30")
    if (args.ride_seconds != 4 or args.return_leg) and not args.native_ride:
        parser.error("--ride-seconds and --return-leg require --native-ride")
    if (args.native_ride or args.inject_stale_cabin) and args.scenario != "persistent-seatruck-ride":
        parser.error("--native-ride 和 --inject-stale-cabin 仅适用于 persistent-seatruck-ride")
    # Internal launch flag only; the public two-client orchestrator always
    # launches guest. Dedicated single-host tools can construct their own args.
    args.single_client = args.role_only is not None
    if args.scenario == "persistent-attack":
        args.after_action = max(args.after_action, 12.0)
    elif args.scenario == "persistent-attack-missing":
        args.after_action = max(args.after_action, 18.0)
    elif args.scenario == "persistent-machine-conflict":
        args.after_action = max(args.after_action, 15.0)
    elif args.scenario == "persistent-machine-takeover":
        args.after_action = max(args.after_action, 12.0)
    elif args.scenario == "persistent-machine-runtime":
        args.after_action = max(args.after_action, 2.0)
    elif args.scenario == "persistent-machine-complete":
        args.after_action = max(args.after_action, 8.0)
    elif args.scenario == "persistent-four-players":
        args.after_action = max(args.after_action, 10.0)
    elif args.scenario == "persistent-resync-storm":
        args.after_action = max(args.after_action, 2.0)
    elif args.scenario == "persistent-conditional-base":
        args.settle = max(args.settle, 8.0)
        args.after_action = max(args.after_action, 12.0)
    elif args.scenario == "persistent-control-room":
        args.after_action = max(args.after_action, 10.0)
    return args


def choose_port(requested: int, *, udp: bool = False) -> int:
    if requested:
        return requested
    # Match the Go listener's wildcard bind. KCP shares the TCP port number.
    for _ in range(10):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
            sock.bind(("", 0))
            port = sock.getsockname()[1]
            if udp:
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
                    try:
                        probe.bind(("", port))
                    except OSError as exc:
                        if exc.errno == errno.EADDRINUSE:
                            continue
                        raise
            return port
    raise RuntimeError("没有找到 TCP 和 UDP 均可用的测试端口")


def wait_port(host: str, port: int, timeout: float = 8.0) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with socket.create_connection((host, port), timeout=1.0):
                return
        except OSError:
            time.sleep(0.1)
    raise RuntimeError(f"服务器 {host}:{port} 无法连接")


def wait_port_closed(host: str, port: int, timeout: float = 8.0) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with socket.create_connection((host, port), timeout=0.3):
                pass
        except OSError:
            return
        time.sleep(0.1)
    raise RuntimeError(f"旧服务器仍占用 {host}:{port}")


def run_checked(command: list[str], cwd: Path) -> None:
    print("+", " ".join(command), flush=True)
    subprocess.run(command, cwd=cwd, check=True)


def plugin_processes_running() -> bool:
    try:
        if IS_WINDOWS:
            return bool(list_game_pids())
        result = subprocess.run(
            ["pgrep", "-f", "Subnautica Below Zero"],
            capture_output=True,
            text=True,
            check=False,
        )
        return result.returncode == 0 and bool(result.stdout.strip())
    except OSError:
        return False


def list_game_pids() -> list[int]:
    if not IS_WINDOWS:
        return []
    try:
        result = subprocess.run(
            ["tasklist", "/FI", "IMAGENAME eq SubnauticaZero.exe", "/FO", "CSV", "/NH"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
    except OSError:
        return []
    pids: list[int] = []
    for row in csv.reader(result.stdout.splitlines()):
        if len(row) < 2 or row[0].lower() != "subnauticazero.exe":
            continue
        try:
            pids.append(int(row[1]))
        except ValueError:
            continue
    return pids


class WindowsGameProcess:
    """Track the real game process after Steam relaunches the executable."""

    def __init__(self, pid: int, log_file: Any):
        self.pid = pid
        self._bzm_log_file = log_file
        self._last_seen_at = time.monotonic()
        self._missing_grace_seconds = 90.0

    def poll(self) -> int | None:
        pids = list_game_pids()
        if not pids:
            if time.monotonic() - self._last_seen_at < self._missing_grace_seconds:
                return None
            return 0
        self._last_seen_at = time.monotonic()
        # Steam can show a custom-argument confirmation and replace the
        # bootstrap process with the real Unity process after approval.
        # Treat the role as alive while either generation is present and
        # update the tracked PID for later cleanup.
        if self.pid not in pids:
            self.pid = max(pids)
        return None

    def terminate(self) -> None:
        for pid in list_game_pids() or [self.pid]:
            subprocess.run(
                ["taskkill", "/PID", str(pid), "/T", "/F"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                check=False,
            )

    kill = terminate

    def wait(self, timeout: float | None = None) -> int:
        deadline = (
            time.monotonic() + timeout
            if timeout is not None else float("inf")
        )
        while self.poll() is None and time.monotonic() < deadline:
            time.sleep(0.2)
        return 0


def install_plugin(game_dir: Path, run_dir: Path) -> tuple[Path, Path | None]:
    plugin_dir = game_dir / "BepInEx" / "plugins"
    plugin_dir.mkdir(parents=True, exist_ok=True)
    target = plugin_dir / "BelowZeroMultiplayer.dll"
    backup: Path | None = None
    if target.exists():
        backup = run_dir / "BelowZeroMultiplayer.dll.backup"
        shutil.copy2(target, backup)
    shutil.copy2(PLUGIN_BUILT, target)
    return target, backup


def restore_plugin(target: Path, backup: Path | None, keep: bool) -> None:
    if keep:
        return
    try:
        if backup is not None:
            shutil.copy2(backup, target)
        elif target.exists():
            target.unlink()
    except OSError as exc:
        print(f"警告：恢复插件失败：{exc}", file=sys.stderr)


def launch_game(
    game_dir: Path,
    run_dir: Path,
    role: str,
    args: argparse.Namespace,
    server_host: str,
    port: int,
) -> subprocess.Popen[bytes]:
    if IS_WINDOWS:
        launcher = game_dir / "SubnauticaZero.exe"
        command = [
            str(launcher),
            "-screen-width", "960",
            "-screen-height", "600",
            "-screen-fullscreen", "0",
        ]
    else:
        launcher = game_dir / "run_bepinex.sh"
        command = [
            str(launcher),
            "-screen-width", "960",
            "-screen-height", "600",
            "-screen-fullscreen", "0",
        ]
    if not IS_WINDOWS:
        command.extend(["-logFile", str(run_dir / f"unity-{role}.log")])
    if not launcher.exists():
        raise RuntimeError(f"找不到游戏启动器 {launcher}")

    env = os.environ.copy()
    persistent = args.scenario in PERSISTENT_SCENARIOS
    if args.scenario == "persistent-newgame":
        action = "runtime" if role == "host" else "none"
        action_actor = "host"
    elif args.scenario == "persistent-conflict":
        action = "leasehold" if role == "host" else "move" if role == "guest" else "none"
        action_actor = role
    elif args.scenario == "persistent-playerstate":
        action = "oxygen" if role == "guest" else "none"
        action_actor = "guest"
    elif args.scenario == "persistent-seatruck":
        action = "seatruckcycle" if role == "guest" else "none"
        action_actor = "guest"
    elif args.scenario == "persistent-seatruck-fault":
        action = "seatruckfault" if role == "guest" else "none"
        action_actor = "guest"
    elif args.scenario == "persistent-seatruck-passenger":
        action = "seatruckpassengercycle" if role == "guest" else "none"
        action_actor = "guest"
    elif args.scenario == "persistent-seatruck-ride":
        action = "truckride"
        action_actor = role
    elif args.scenario == "persistent-vehicle-entry":
        action = (
            "vehicleentryhold" if role == "host"
            else "vehicleentrydeny" if role == "guest"
            else "none"
        )
        action_actor = role
    elif args.scenario == "persistent-idle-physics":
        action = (
            "vehiclerestingphysics" if role == "host" else "none"
        )
        action_actor = "host"
    elif args.scenario == "persistent-machines":
        if args.single_client:
            action = "machinecraft" if role == "host" else "none"
            action_actor = "host"
        else:
            action = "machinecraft" if role == "guest" else "none"
            action_actor = "guest"
    elif args.scenario == "persistent-machine-conflict":
        action = "machinecraft" if role == "guest" else (
            "machineconflict" if role == "host" else "none")
        action_actor = role
    elif args.scenario == "persistent-machine-takeover":
        action = "machinecraft" if role == "guest" else (
            "machinetakeover" if role == "host" else "none")
        action_actor = role
    elif args.scenario == "persistent-machine-runtime":
        action = "machineruntimecycle" if role == "host" else (
            "machineruntimefollow" if role == "guest" else "none")
        action_actor = role
    elif args.scenario == "persistent-machine-complete":
        action = (
            "machinecomplete" if role == "guest"
            else "machineobserve" if role == "host"
            else "none"
        )
        action_actor = role
    elif args.scenario == "persistent-four-players":
        action = "machinecraft" if role == "guest" else "none"
        action_actor = "guest"
    elif args.scenario == "persistent-resync-storm":
        action = "resyncstorm" if role == "guest" else "none"
        action_actor = "guest"
    elif args.scenario == "persistent-attack":
        action = "attack"
        action_actor = "both"
    elif args.scenario == "persistent-attack-missing":
        action = (
            "creaturemissingtarget"
            if role in ("host", "guest") else "none"
        )
        action_actor = "both"
    elif args.scenario == "persistent-conditional-base":
        action = "baseconditional" if role == "host" else "none"
        action_actor = "host"
    elif args.scenario == "persistent-control-room":
        action = "controlroom" if role == "host" else "none"
        action_actor = "host"
    else:
        action = (
            "move" if args.scenario in {"persistent-world", "persistent-handoff"}
            and role == "guest"
            else args.scenario if args.scenario in {"move", "battery", "runtime"} and args.actor == role
            else "none"
        )
        action_actor = args.actor
    env.pop("BZM_E2E_IDENTITY", None)
    env.pop("BZM_E2E_DISABLE_STEAM", None)
    env.pop("BZM_PROFILE", None)
    env.update({
        "BZM_E2E_ROLE": role,
        "BZM_E2E_DIR": str(run_dir),
        "BZM_E2E_SCENARIO": args.scenario,
        "BZM_E2E_ACTION": action,
        "BZM_E2E_ACTOR": action_actor,
        "BZM_E2E_ROOM_NAME": "BZM E2E",
        "BZM_E2E_SLOT": args.slot,
        "BZM_E2E_SETTLE": str(args.settle),
        "BZM_E2E_AFTER_ACTION": str(args.after_action),
        "BZM_E2E_TIMEOUT": str(max(30.0, args.timeout - 20.0)),
        "BZM_E2E_SINGLE": "1" if args.single_client else "",
        "BZM_E2E_SERVER_HOST": server_host,
        "BZM_E2E_SERVER_PORT": str(port),
        "BZM_E2E_TRANSPORT": args.transport,
    })
    if args.anonymous_identities or role == "member2":
        profile_role = "guest" if role == "reopen" else role
        env["BZM_E2E_DISABLE_STEAM"] = "1"
        env["BZM_PROFILE"] = f"bzm-e2e-{os.getpid()}-{profile_role}"
    else:
        env["BZM_E2E_IDENTITY"] = (
            "steam:76561199684220342" if role == "host"
            else "steam:76561199684220343"
        )
    stdout_path = run_dir / f"game-{role}.log"
    stdout_file = stdout_path.open("wb")
    if IS_WINDOWS:
        # Steam relaunches the game through its already-running client, which
        # does not inherit the environment supplied to the first executable.
        # Restart Steam with this role's environment so the relaunched game
        # receives BZM_E2E_*.
        subprocess.run(
            ["taskkill", "/IM", "steam.exe", "/F", "/T"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            check=False,
        )
        time.sleep(1.0)
        steam = (
            Path(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"))
            / "Steam" / "steam.exe"
        )
        if steam.is_file():
            subprocess.Popen(
                [str(steam), "-silent"],
                cwd=steam.parent,
                env=env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                **popen_kwargs(),
            )
            time.sleep(8.0)
    existing_game_pids = set(list_game_pids()) if IS_WINDOWS else set()
    process = subprocess.Popen(
        command,
        cwd=game_dir,
        env=env,
        stdout=stdout_file,
        stderr=subprocess.STDOUT,
        **popen_kwargs(),
    )
    process._bzm_log_file = stdout_file  # type: ignore[attr-defined]
    if IS_WINDOWS:
        deadline = time.monotonic() + 40.0
        real_pid: int | None = None
        candidate_since: dict[int, float] = {}
        while time.monotonic() < deadline:
            now = time.monotonic()
            new_pids = {
                pid for pid in list_game_pids()
                if pid not in existing_game_pids
            }
            for pid in new_pids:
                candidate_since.setdefault(pid, now)
            for pid in list(candidate_since):
                if pid not in new_pids:
                    del candidate_since[pid]
            stable_pids = [
                pid for pid, since in candidate_since.items()
                if now - since >= 2.0
            ]
            if stable_pids:
                real_pid = max(stable_pids)
                break
            time.sleep(0.5)
        if real_pid is None:
            for pid in list_game_pids():
                if pid not in existing_game_pids:
                    subprocess.run(
                        ["taskkill", "/PID", str(pid), "/T", "/F"],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                        check=False,
                    )
            stdout_file.close()
            raise RuntimeError(f"{role} 的实际 Unity 游戏进程没有出现")
        stdout_file.close()
        process = WindowsGameProcess(real_pid, stdout_file)
        print(f"启动 {role}: pid={process.pid} log={stdout_path}", flush=True)
        return process
    print(f"启动 {role}: pid={process.pid} log={stdout_path}", flush=True)
    return process


def stop_process(process: subprocess.Popen[bytes] | None) -> None:
    if process is None:
        return
    if process.poll() is None:
        if IS_WINDOWS:
            try:
                process.terminate()
                process.wait(timeout=8)
            except (OSError, subprocess.TimeoutExpired):
                try:
                    process.kill()
                    process.wait(timeout=5)
                except (OSError, subprocess.TimeoutExpired):
                    pass
            log_file = getattr(process, "_bzm_log_file", None)
            if log_file is not None:
                log_file.close()
            return
        try:
            os.killpg(process.pid, signal.SIGTERM)
        except OSError:
            try:
                process.terminate()
            except OSError:
                pass
        try:
            process.wait(timeout=8)
        except subprocess.TimeoutExpired:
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


def kill_process(process: subprocess.Popen[bytes] | None) -> None:
    if process is None:
        return
    if process.poll() is None:
        if IS_WINDOWS:
            try:
                process.kill()
                process.wait(timeout=5)
            except (OSError, subprocess.TimeoutExpired):
                pass
            log_file = getattr(process, "_bzm_log_file", None)
            if log_file is not None:
                log_file.close()
            return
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


def read_json(path: Path) -> dict[str, Any] | None:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return None


def preserve_bepinex_log(game_dir: Path, run_dir: Path, role: str) -> None:
    source = game_dir / "BepInEx" / "LogOutput.log"
    target = run_dir / f"bepinex-{role}.log"
    try:
        if source.exists():
            shutil.copy2(source, target)
    except OSError as exc:
        print(f"警告：保存 {role} BepInEx 日志失败：{exc}", file=sys.stderr)


def cleanup_stale_process_saves(game_dir: Path) -> int:
    """Remove only bzm_p<pid>_* directories whose test PID no longer exists."""
    saved = saved_games_dir(game_dir)
    removed = 0
    if not saved.is_dir():
        return 0
    for entry in saved.iterdir():
        match = re.fullmatch(r"bzm_p(\d+)_.*", entry.name)
        if entry.is_dir() and match:
            pid = int(match.group(1))
            try:
                os.kill(pid, 0)
                continue
            except ProcessLookupError:
                pass
            except PermissionError:
                continue
            shutil.rmtree(entry, ignore_errors=True)
            if not entry.exists():
                removed += 1
    return removed


def snapshot_new_game_slots(game_dir: Path) -> set[str]:
    """Record existing numbered saves before a New Game regression starts."""
    saved = saved_games_dir(game_dir)
    if not saved.is_dir():
        return set()
    return {
        entry.name for entry in saved.iterdir()
        if entry.is_dir() and re.fullmatch(r"slot\d+", entry.name)
    }


def cleanup_created_new_game_slots(
    game_dir: Path, baseline: set[str],
) -> int:
    """Remove numbered slots created only by this New Game test run."""
    saved = saved_games_dir(game_dir)
    if not saved.is_dir():
        return 0
    removed = 0
    for entry in saved.iterdir():
        if (
            entry.is_dir()
            and entry.name not in baseline
            and re.fullmatch(r"slot\d+", entry.name)
        ):
            shutil.rmtree(entry, ignore_errors=True)
            if not entry.exists():
                removed += 1
    return removed


def canonical_containers(report: dict[str, Any]) -> dict[str, dict[str, tuple[int, str]]]:
    result: dict[str, dict[str, tuple[int, str]]] = {}
    for container in report.get("containers", []):
        result[container["uid"]] = {
            item["uid"]: (int(item["tech"]), str(item.get("slot", "")))
            for item in container.get("items", [])
        }
    return result


def canonical_energy(report: dict[str, Any]) -> dict[str, tuple[str, int, int]]:
    result: dict[str, tuple[str, int, int]] = {}
    for slot in report.get("energy", []):
        key = f"{slot['owner']}|{slot['index']}"
        result[key] = (
            str(slot.get("battery", "")),
            int(slot.get("tech", -1)),
            round(float(slot.get("charge", 0.0)) * 1000),
        )
    return result


def check_conflict_trace(run_dir: Path) -> list[str]:
    traces = list(run_dir.glob("sync-*-guest.log"))
    if len(traces) != 1:
        return ["缺少唯一的 guest 分进程同步日志"]
    events = re.findall(r"stage=(\w+) reason=(\S+)", traces[0].read_text(encoding="utf-8"))
    errors = []
    for stage in ("sent", "begin", "completed"):
        if [reason for event, reason in events if event == stage] != ["entry"]:
            errors.append(f"guest 全量恢复 {stage} 应仅发生在首次入场")
    requests = sorted(reason for event, reason in events if event == "repair_request")
    received = sorted(reason for event, reason in events if event == "repair_received")
    if not requests or requests != received or not any(uid.startswith("container:") for uid in requests):
        errors.append("guest 容器冲突缺少对应 UID 的完整局部回读")
    if any(event in {"repair_failed", "requested", "suppressed"} for event, _ in events):
        errors.append("guest 局部回读失败或触发了额外全量请求")
    return errors


def check_exit_checkpoint(run_dir: Path, identity: str, phase: str) -> list[str]:
    try:
        cab = (run_dir / "ride-parked.txt").read_text().splitlines()[0]
        checkpoint = max((run_dir / "worlds").glob("*/checkpoints/checkpoint-*.json"))
        entities = json.loads(checkpoint.read_text())["snapshot"]["entities"]
        encoded = entities["playerstate:" + identity]["payload"]["payload"]
        rows = base64.urlsafe_b64decode(encoded + "===").decode().splitlines()
        beds = [row.split("\t")[4:] for row in rows if row.startswith("RESPAWN\t")]
        if (rows.count("CABIN_EXIT") != 1 or beds != [["1", cab]]
                or any(row.startswith("CABIN\t") for row in rows)):
            return [phase + " 检查点未保留车旁游泳状态和同车复活点"]
    except (OSError, ValueError, IndexError, TypeError, KeyError) as exc:
        return [f"{phase} 车旁存档核对失败 {exc}"]
    return []


def tilt_exit_errors(run_dir: Path) -> list[str]:
    errors = []
    before = run_dir / "ride-guest-before-exit.txt"
    if not before.exists() or not before.read_text().startswith("walkable=False attached=True attack=False "):
        errors.append("离座前未复现大倾角、已连接且未被攻击的车况")
    for side in ("host", "guest"):
        for frame in range(3):
            shot = run_dir / f"tilt-{side}-{frame}.png"
            if shot.is_file():
                with shot.open("rb") as stream:
                    if stream.read(8) == b"\x89PNG\r\n\x1a\n":
                        continue
            errors.append(f"缺少有效大倾角离座画面 {shot.name}")
    return errors


def compare_ride_events(args: argparse.Namespace, run_dir: Path, world_root: Path) -> list[str]:
    """Check native ride subscenarios against both live clients and disk."""
    errors = []
    if args.tilt_exit:
        errors.extend(tilt_exit_errors(run_dir))
    if args.inject_module_gap:
        trace = (run_dir / "unity-host.log").read_text(errors="replace")
        injected = trace.find("BZM-E2E injected module gap")
        if injected < 0 or not (run_dir / "joint-host.txt").exists():
            errors.append("换驾时车厢错位未触发或没有校正")
    if args.death_loss:
        try:
            ids = (run_dir / "loss.txt").read_text().splitlines()
            if not ids or len(ids)!=len(set(ids)):
                errors.append("死亡掉落编号为空或重复")
            for side in (("host", "guest") if args.race_loot else ("host", "guest", "reopen")):
                if (run_dir / f"loss-{side}.txt").read_text() != f"unique={len(ids)}":
                    errors.append(f"{side} 掉落物不一致")
            if args.race_loot:
                for side in ("host", "guest"):
                    trace = (run_dir / f"unity-{side}.log").read_text(errors="replace")
                    if "stage=sent reason=repair_unavailable" in trace:
                        errors.append(f"{side} 物品竞争触发全量回读")
                counts = [int((run_dir / f"pickup-{side}.txt").read_text()) for side in ("host", "guest", "reopen")]
                if sum(counts[:2]) != 1 or counts[2] != counts[1]:
                    errors.append(f"拾取归属不一致 {counts}")
            snapshot = json.loads(sorted(world_root.glob("*/checkpoints/checkpoint-*.json"))[-1].read_text())["snapshot"]["entities"]
            for uid in ids:
                claimed = args.race_loot and uid == ids[0]
                dropped = snapshot["entity:worlditem:"+uid]["payload"]
                if dropped["present"] == claimed or (not claimed and dropped["fields"]["kind"]!="drop"):
                    errors.append("掉落物未持久化")
                owners = 0
                for key, record in snapshot.items():
                    if key.startswith("playerstate:"):
                        raw = base64.urlsafe_b64decode(record["payload"]["payload"] + "===")
                        owners += sum(row.startswith((b"INV\t"+uid.encode()+b"\t", b"EQUIP\t"+uid.encode()+b"\t")) for row in raw.splitlines())
                if owners != int(claimed):
                    errors.append("掉落物持久化归属错误")
        except (OSError, IndexError, KeyError, TypeError, ValueError) as exc:
            errors.append(f"死亡掉落检查失败 {exc}")
    if args.build_vehicle:
        for side in ("host","guest","reopen"):
            if args.solo_launch and not (run_dir / f"solo-{side}.txt").exists():
                errors.append(f"{side} 未验证客机独立主舱下水")
            report = run_dir / f"built-{side}.txt"
            if not report.exists() or report.read_text() != "unique connected":
                errors.append(f"{side} 未验证新造车辆和连接关系")

    return errors


def compare_parked_checkpoint(parked: Path, checkpoint: Path) -> list[str]:
    try:
        uid, *pose = parked.read_text().splitlines()
        snapshot = json.loads(checkpoint.read_text())["snapshot"]
        cab = snapshot["entities"]["entity:vehicle:" + uid]["payload"]
        fields = cab["fields"]
        saved = [float(fields[k]) for k in ("x", "y", "z", "qx", "qy", "qz", "qw")]
        expected = list(map(float, pose))
        if not cab["present"] or len(expected) != 7 or not all(map(math.isfinite, saved + expected)):
            return ["停车位姿缺失或无效"]
        # q and -q represent the same orientation.
        angle_error = min(math.dist(saved[3:], [sign * q for q in expected[3:]])
                          for sign in (-1, 1))
        if math.dist(saved[:3], expected[:3]) > 0.05 or angle_error > 0.005:
            return ["停机检查点与离座后主舱位姿不一致"]
    except (OSError, KeyError, TypeError, ValueError) as exc:
        return [f"停车检查点读取失败 {exc}"]
    return []


def replay_filtration_outputs(run_dir: Path, expected: dict, player_id: int, speed: str = "1") -> list[str]:
    errors = []
    seen = {uid for items in expected.values() for uid in items}
    last = {}
    # The restart boundary includes outputs committed after the two reports
    # but before shutdown. Require a matching receipt from the producing role.
    for role in ("host", "guest", "reopen"):
        trace = run_dir / f"filter-{role}.log"
        if not trace.exists():
            continue
        lines = trace.read_text(encoding="utf-8").splitlines()
        marker = next((i for i, line in enumerate(lines) if line.endswith("container-snapshot")), None)
        if role == "reopen":
            lines = lines[:marker]
            sender = player_id
        else:
            if marker is None:
                continue
            lines = lines[marker + 1:]
            if not any("spawn box=" in line for line in lines):
                continue
            sender = json.loads((run_dir / f"result-{role}.json").read_text())["player_id"]
        if not any("spawn box=" in line for line in lines):
            continue
        log = run_dir / f"world-{role}.log"
        if not log.exists():
            errors.append(f"{role} 滤水机产出缺少容器回执日志")
            continue
        world = log.read_text(encoding="utf-8", errors="replace")
        accepted = set(re.findall(
            rf"收到 CONT_MOVE sender={sender} item=(\S+) container=(\S+)", world))
        for line in lines:
            spawn = re.search(r"spawn box=(\S+) uid=(\S+) tech=(\d+)", line)
            if not spawn:
                continue
            box, uid, tech = spawn.groups()
            stamp = re.match(r"(\d+):(\d+):(\d+)", line)
            if stamp and speed == "1":
                h, m, sec = map(int, stamp.groups())
                now = h * 3600 + m * 60 + sec
                key = (box, tech)
                if key in last and (now - last[key]) % 86400 < 60:
                    errors.append(f"正常速度下滤水机一分钟内重复产出 {box}/{tech}")
                last[key] = now
            if uid in seen or box not in expected or (uid, box) not in accepted:
                errors.append(f"滤水机产物重复、容器未知或缺少服务器回执 {box}/{uid}")
                continue
            seen.add(uid)
            expected[box][uid] = (int(tech), "")
    return errors


def compare_reports(
    host: dict[str, Any],
    guest: dict[str, Any],
    *,
    compare_time: bool = True,
    compare_runtime_state: bool = True,
    compare_containers: bool = True,
    reopen_dir: Path | None = None,
    compare_energy: bool = True,
) -> list[str]:
    errors: list[str] = []
    if not host.get("ok"):
        errors.append(f"host 失败：{host.get('error')}")
    if not guest.get("ok"):
        errors.append(f"guest 失败：{guest.get('error')}")
    if host.get("room_id") != guest.get("room_id"):
        errors.append("双方 room_id 不同")

    if compare_containers:
        host_state = canonical_containers(host)
        guest_state = canonical_containers(guest)
        if reopen_dir is not None:
            clock = guest.get("runtime", {}).get("time", {}).get("world", "")
            errors.extend(replay_filtration_outputs(
                reopen_dir, host_state, guest["player_id"], clock.split("|")[-1]))
        for role, report_data in (("host", host), ("guest", guest)):
            for container in report_data.get("containers", []):
                seen: set[str] = set()
                for item in container.get("items", []):
                    uid = item.get("uid", "")
                    if uid in seen:
                        errors.append(
                            f"{role} 容器 {container['uid']} 出现重复物品 {uid}")
                    seen.add(uid)
        all_uids = sorted(set(host_state) | set(guest_state))
        for uid in all_uids:
            if uid not in host_state:
                errors.append(f"guest 独有容器 {uid}")
            elif uid not in guest_state:
                errors.append(f"host 独有容器 {uid}")
            elif host_state[uid] != guest_state[uid]:
                errors.append(f"容器 {uid} 内容不一致")

    if compare_energy:
        for role, report_data in (("host", host), ("guest", guest)):
            installed: dict[str, str] = {}
            for slot in report_data.get("energy", []):
                battery = str(slot.get("battery", ""))
                if not battery:
                    continue
                location = f"{slot['owner']}|{slot['index']}"
                previous = installed.get(battery)
                if previous is not None:
                    errors.append(
                        f"{role} 电池 {battery} 同时出现在 {previous} 和 {location}")
                installed[battery] = location

        host_energy = canonical_energy(host)
        guest_energy = canonical_energy(guest)
        for key in sorted(set(host_energy) | set(guest_energy)):
            if key not in host_energy:
                errors.append(f"guest 独有电池槽 {key}")
            elif key not in guest_energy:
                errors.append(f"host 独有电池槽 {key}")
            elif host_energy[key] != guest_energy[key]:
                errors.append(f"电池槽 {key} 状态不一致")
    if compare_runtime_state:
        errors.extend(compare_runtime(host, guest, compare_time=compare_time))
    return errors


def compare_runtime(
    host: dict[str, Any], guest: dict[str, Any], *, compare_time: bool = True
) -> list[str]:
    host_runtime = host.get("runtime")
    guest_runtime = guest.get("runtime")
    if not isinstance(host_runtime, dict) or not isinstance(guest_runtime, dict):
        return []
    errors: list[str] = []

    for name in ("known_tech", "story_goals", "pda_log", "encyclopedia"):
        h = host_runtime.get(name, {})
        g = guest_runtime.get(name, {})
        if h != g:
            errors.append(
                f"剧情集合 {name} 不一致：host={len(h)} guest={len(g)}")

    h_time = str(host_runtime.get("time", {}).get("world", "")).split("|")
    g_time = str(guest_runtime.get("time", {}).get("world", "")).split("|")
    if compare_time and len(h_time) >= 1 and len(g_time) >= 1:
        try:
            if abs(float(h_time[0]) - float(g_time[0])) > 3.0:
                errors.append("昼夜时间差超过 3 秒")
        except ValueError:
            pass

    h_bases = host_runtime.get("base", {})
    g_bases = guest_runtime.get("base", {})
    if set(h_bases) != set(g_bases):
        errors.append("已加载基地集合不一致")
    for uid in sorted(set(h_bases) & set(g_bases)):
        hp, gp = h_bases[uid].split("|"), g_bases[uid].split("|")
        if len(hp) < 5 or len(gp) < 5:
            continue
        try:
            max_power = max(float(hp[1]), 1.0)
            if abs(float(hp[0]) - float(gp[0])) > max(2.0, max_power * 0.03):
                errors.append(f"基地 {uid} 电力不一致")
            if abs(float(hp[2]) - float(gp[2])) > 0.03:
                errors.append(f"基地 {uid} 耐久不一致")
            if abs(float(hp[3]) - float(gp[3])) > 0.15:
                errors.append(f"基地 {uid} 结构强度不一致")
            if hp[4] != gp[4]:
                errors.append(f"基地 {uid} 漏水状态不一致")
        except ValueError:
            errors.append(f"基地 {uid} 状态格式无效")

    h_creatures = host_runtime.get("creatures", {})
    g_creatures = guest_runtime.get("creatures", {})
    for uid in sorted(set(h_creatures) & set(g_creatures)):
        hp, gp = h_creatures[uid].split("|"), g_creatures[uid].split("|")
        if len(hp) < 3 or len(gp) < 3:
            continue
        if hp[2] != gp[2]:
            errors.append(f"生物 {uid} 存活状态不一致")
            continue
        try:
            h_max, g_max = max(float(hp[1]), 1.0), max(float(gp[1]), 1.0)
            if abs(float(hp[0]) / h_max - float(gp[0]) / g_max) > 0.2:
                errors.append(f"生物 {uid} 血量不一致")
        except ValueError:
            pass

    h_fires = host_runtime.get("fires", {})
    g_fires = guest_runtime.get("fires", {})
    if set(h_fires) != set(g_fires):
        errors.append("已加载火点集合不一致")
    for key in sorted(set(h_fires) & set(g_fires)):
        hp, gp = h_fires[key].split("|"), g_fires[key].split("|")
        if len(hp) < 2 or len(gp) < 2:
            continue
        if hp[1] != gp[1]:
            errors.append(f"火点 {key} 熄灭状态不一致")
            continue
        try:
            if abs(float(hp[0]) - float(gp[0])) > 0.1:
                errors.append(f"火点 {key} 强度不一致")
        except ValueError:
            pass
    return errors


def durable_entity_fields(report: dict[str, Any]) -> dict[str, dict[str, str]]:
    result: dict[str, dict[str, str]] = {}
    for entity in report.get("durable_entities", []):
        key = f"{entity.get('kind', '')}:{entity.get('uid', '')}"
        result[key] = {
            str(name): str(value)
            for name, value in entity.get("fields", {}).items()
        }
    return result


def compare_simulation_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    reports = {"host": host, "guest": guest, "reopen": reopen}
    if guest is None or reopen is None:
        return ["真实 AI 验收缺少 guest 或 reopen 报告"]

    owners_by_role: dict[str, dict[str, int]] = {}
    for role, report in reports.items():
        if report is None:
            continue
        owners: dict[str, int] = {}
        for row in report.get("simulation_ownership", []):
            entity = str(row.get("entity", ""))
            player_id = int(row.get("player_id", 0))
            if not entity or player_id <= 0:
                errors.append(f"{role} 模拟权记录无效: {row}")
                continue
            if entity in owners and owners[entity] != player_id:
                errors.append(f"{role} 对 {entity} 同时记录了多个 owner")
            owners[entity] = player_id
        owners_by_role[role] = owners

    host_owners = owners_by_role.get("host", {})
    guest_owners = owners_by_role.get("guest", {})
    for entity in sorted(set(host_owners) & set(guest_owners)):
        if host_owners[entity] != guest_owners[entity]:
            errors.append(
                f"host/guest 对 {entity} 的模拟权理解不一致: "
                f"{host_owners[entity]} != {guest_owners[entity]}")

    guest_report = guest
    guest_local = {
        str(row.get("entity", ""))
        for row in guest_report.get("simulation_ownership", [])
        if row.get("local") is True
        and str(row.get("entity", "")).startswith("creature:")
    }
    if not guest_local:
        errors.append("非协调者 guest 没有获得任何真实 creature 模拟权")
    guest_fields = durable_entity_fields(guest_report)
    guest_posed = {
        entity for entity in guest_local
        if all(field in guest_fields.get(entity, {})
               for field in ("x", "y", "z", "qx", "qy", "qz", "qw"))
    }
    if guest_local and not guest_posed:
        errors.append("guest 持有模拟权但没有捕获任何完整 creature 位姿")
    semantic = {
        entity for entity in guest_local
        if any(field in guest_fields.get(entity, {})
               for field in ("action", "target_kind", "home_x"))
    }
    if guest_local and not semantic:
        errors.append("guest 持有的 creature 没有 B-lite 语义字段")

    host_fields = durable_entity_fields(host or {})
    duplicate_pose = sorted(
        entity for entity in guest_posed
        if all(field in host_fields.get(entity, {})
               for field in ("x", "y", "z", "qx", "qy", "qz", "qw"))
    )
    if duplicate_pose:
        errors.append(
            f"同一 creature 同时被 host/guest 本地模拟: {duplicate_pose[:5]}")

    reopen_local = {
        str(row.get("entity", ""))
        for row in reopen.get("simulation_ownership", [])
        if row.get("local") is True
        and str(row.get("entity", "")).startswith("creature:")
    }
    reopen_fields = durable_entity_fields(reopen)
    reopen_posed = {
        entity for entity in reopen_local
        if all(field in reopen_fields.get(entity, {})
               for field in ("x", "y", "z", "qx", "qy", "qz", "qw"))
    }
    if not reopen_local or not reopen_posed:
        errors.append("Go/Unity 重启后没有重新获得并发布 creature 模拟结果")
    return errors


def decode_topology_text(encoded: str) -> list[str]:
    padded = encoded + "=" * (-len(encoded) % 4)
    return base64.urlsafe_b64decode(padded).decode("utf-8").splitlines()


def compare_seatruck_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
    allow_driver_ownership: bool = False,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["SeaTruck 验收缺少 host/guest/reopen 报告"]
    action_result = str(guest.get("action_result", ""))
    if "detach=" not in action_result or "attach=" not in action_result:
        errors.append("guest 没有完成真实 SeaTruck 拆分再拼接动作")
    snapshots = {
        "host": str(host.get("seatruck_topology", "")),
        "guest": str(guest.get("seatruck_topology", "")),
        "reopen": str(reopen.get("seatruck_topology", "")),
    }
    if not snapshots["guest"]:
        errors.append("SeaTruck 权威拓扑为空")
    if len(set(snapshots.values())) != 1:
        errors.append(f"host/guest/reopen SeaTruck 拓扑不一致: {snapshots}")
    generations = {
        role: int(report.get("seatruck_topology_generation", 0))
        for role, report in (
            ("host", host), ("guest", guest), ("reopen", reopen))
    }
    if len(set(generations.values())) != 1 or generations["guest"] < 3:
        errors.append(f"SeaTruck 拓扑 generation 未收敛: {generations}")
    if snapshots["guest"]:
        try:
            lines = decode_topology_text(snapshots["guest"])
        except Exception as exc:
            errors.append(f"SeaTruck 权威拓扑无法解码: {exc}")
        else:
            if not lines or lines[0] != "2":
                errors.append("SeaTruck 权威拓扑版本不是 2")
            groups = {line.split("\t")[-1] for line in lines[1:] if line}
            if not any(group.startswith("main:") for group in groups):
                errors.append("SeaTruck 拓扑缺少主舱组")
            if any(group.startswith("mod:") for group in groups):
                errors.append("SeaTruck 重新拼接后仍残留独立模块组")
            if len(groups) != 1:
                errors.append(f"SeaTruck 重新拼接后分组未合并: {groups}")
            attached_modules = {
                parts[1]
                for line in lines[1:]
                if line
                for parts in [line.split("\t")]
                if len(parts) == 6
                and parts[2] != "main"
                and parts[5].startswith("main:")
            }
            for role, report in (
                ("host", host), ("guest", guest), ("reopen", reopen)
            ):
                fields = durable_entity_fields(report)
                for uid in sorted(attached_modules):
                    vehicle = fields.get("vehicle:" + uid, {})
                    if any(field in vehicle for field in (
                        "x", "y", "z", "qx", "qy", "qz", "qw"
                    )):
                        errors.append(
                            f"{role} 给连接中的 SeaTruck 模块独立上报了位置: {uid}"
                        )
    if not allow_driver_ownership:
        for role, report in (
            ("host", host), ("guest", guest), ("reopen", reopen)
        ):
            drivers = [
                str(row.get("entity", ""))
                for row in report.get("simulation_ownership", [])
                if row.get("local") is True
                and str(row.get("entity", "")).startswith("vehicle:")
            ]
            if drivers:
                errors.append(
                    f"{role} 未坐进驾驶位却取得了载具模拟权: {drivers[:5]}"
                )
    return errors


def parse_vehicle_entry_result(raw: str) -> dict[str, str]:
    result: dict[str, str] = {}
    for part in str(raw).split(";"):
        if "=" in part:
            name, value = part.split("=", 1)
            result[name] = value
    return result


def compare_vehicle_entry_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    """Verify Nitrox-style pre-entry gating with the real Unity patches.

    The host stays seated beyond the old 12-second transient TTL without
    renewing. The guest's native steering-wheel action must then be denied
    before Unity enters piloting mode.
    """
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["驾驶入口验收缺少 host/guest/reopen 报告"]

    host_result = parse_vehicle_entry_result(
        str(host.get("action_result", "")))
    guest_result = parse_vehicle_entry_result(
        str(guest.get("action_result", "")))
    if host_result.get("piloted") != "1":
        errors.append(f"host 未进入并保持驾驶位: {host.get('action_result')!r}")
    if guest_result.get("piloted") != "0":
        errors.append(
            f"guest 被拒绝后仍进入驾驶位: {guest.get('action_result')!r}")
    if host_result.get("uid", "") and (
        host_result.get("uid") != guest_result.get("uid")
    ):
        errors.append(
            f"host/guest 尝试的不是同一辆海蛟号: "
            f"{host_result.get('uid')!r} != {guest_result.get('uid')!r}")
    try:
        held = float(host_result.get("held", "0"))
    except ValueError:
        held = 0.0
    if held < 13.5:
        errors.append(f"host 保持驾驶位不足 13.5 秒: {held}")
    if int(guest_result.get("denials", "0")) < 1:
        errors.append("guest 原版入口没有收到 SIM_DENIED")
    if int(host.get("vehicle_entry_denials", 0)) != 0:
        errors.append("host 正常驾驶却收到了驾驶入口拒绝")
    if int(guest.get("vehicle_entry_denials", 0)) < 1:
        errors.append("guest 报告缺少入口拒绝计数")

    for role, report in (
        ("host", host), ("guest", guest), ("reopen", reopen)
    ):
        local_drivers = [
            row for row in report.get("simulation_ownership", [])
            if row.get("local") is True
            and str(row.get("entity", "")).startswith("vehicle:")
        ]
        if role == "host":
            if len(local_drivers) != 1:
                errors.append(
                    f"host 应且只应独占一辆车，实际: {local_drivers}")
            elif local_drivers[0].get("kind") != "exclusive":
                errors.append(
                    f"host 驾驶权不是 exclusive: {local_drivers[0]}")
        elif local_drivers:
            errors.append(
                f"{role} 没有驾驶却取得载具模拟权: {local_drivers[:5]}")
    return errors


def compare_spawn_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    """Reject a guest/reopen spawn that fell away from the host's start.

    The game's new-game start is on land while an imported save may start in
    water, so the absolute coordinates are save-specific. The multiplayer
    invariant is that every entrant lands at the same saved start position
    instead of being sent to an unrelated story checkpoint and dropping out.
    """
    errors: list[str] = []
    reports = {"host": host, "guest": guest, "reopen": reopen}
    positions: dict[str, list[float]] = {}
    for role, report in reports.items():
        raw = (report or {}).get("player_position")
        if not isinstance(raw, list) or len(raw) != 3:
            errors.append(f"{role} 缺少出生坐标")
            continue
        try:
            position = [float(raw[0]), float(raw[1]), float(raw[2])]
        except (TypeError, ValueError):
            errors.append(f"{role} 出生坐标不是数字")
            continue
        if not all(math.isfinite(value) for value in position):
            errors.append(f"{role} 出生坐标包含非有限值")
            continue
        positions[role] = position
    host_position = positions.get("host")
    if host_position is None:
        return errors
    for role in ("guest", "reopen"):
        position = positions.get(role)
        if position is None:
            continue
        distance = math.sqrt(sum(
            (position[index] - host_position[index]) ** 2
            for index in range(3)
        ))
        if distance > 10.0:
            errors.append(
                f"{role} 出生点离房主 {distance:.2f} 米，疑似被传送到错误位置"
            )
    return errors


def compare_idle_physics_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["静止/脱离物理验收缺少 host/guest/reopen 报告"]
    raw = str(host.get("action_result", ""))
    match = re.fullmatch(
        r"seaTruck_idle=([0-9.]+)\|exosuit=([^|]+)\|drop=([0-9.]+)",
        raw,
    )
    if match is None:
        return errors + [f"静止/脱离物理结果格式无效: {raw!r}"]
    idle = float(match.group(1))
    uid = match.group(2)
    drop = float(match.group(3))
    if idle > 0.5:
        errors.append(f"无人海蛟号静置漂移 {idle:.3f} 米")
    if drop < 0.2:
        errors.append(f"脱离后的无人海虾号下沉不足: {drop:.3f} 米")
    for role, report in (("host", host), ("guest", guest), ("reopen", reopen)):
        fields = durable_entity_fields(report).get(
            "vehicle:" + uid, {})
        if fields.get("docked") != "0":
            errors.append(
                f"{role} 未收到海虾号脱离后的 docked=0: {fields}")
    return errors


def compare_seatruck_fault_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["SeaTruck 故障验收缺少 host/guest/reopen 报告"]
    snapshots = {
        "host": str(host.get("seatruck_topology", "")),
        "guest": str(guest.get("seatruck_topology", "")),
        "reopen": str(reopen.get("seatruck_topology", "")),
    }
    if not snapshots["guest"] or len(set(snapshots.values())) != 1:
        errors.append(f"故障后权威拓扑未收敛: {snapshots}")
    generations = {
        int(report.get("seatruck_topology_generation", 0))
        for report in (host, guest, reopen)
    }
    if generations != {2}:
        errors.append(f"故障后 generation={generations}, 期望 2")
    groups = {
        int(report.get("seatruck_topology_groups", 0))
        for report in (host, guest, reopen)
    }
    if groups != {2}:
        errors.append(f"故障后分组={groups}, 期望 2")
    if int(guest.get("seatruck_rollback_successes", 0)) < 1:
        errors.append("guest 未观察到拓扑应用失败后的本地回滚")
    if not guest.get("action_result"):
        errors.append("guest 未触发真实 SeaTruck 拓扑动作")
    return errors


def parse_passenger_snapshot(raw: str) -> dict[str, str]:
    result: dict[str, str] = {}
    for part in raw.split(";"):
        if "=" in part:
            key, value = part.split("=", 1)
            result[key] = value
    return result


def compare_seatruck_passenger_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors = compare_seatruck_acceptance(
        host, guest, reopen, allow_driver_ownership=True)
    if guest is None:
        return errors + ["缺少乘客 guest 报告"]
    raw = str(guest.get("action_result", ""))
    match = re.search(
        r"before=(count=\d+;head=[^|]*;same=[01])"
        r"\|split=(count=\d+;head=[^|]*;same=[01])"
        r"\|after=(count=\d+;head=[^|]*;same=[01])",
        raw,
    )
    if match is None:
        return errors + [f"乘客传播结果格式无效: {raw!r}"]
    before = parse_passenger_snapshot(match.group(1))
    split = parse_passenger_snapshot(match.group(2))
    after = parse_passenger_snapshot(match.group(3))
    expected = 0
    if guest.get("seatruck_topology"):
        try:
            expected = len(decode_topology_text(
                str(guest["seatruck_topology"]))) - 1
        except Exception as exc:
            errors.append(f"无法计算最终 SeaTruck 段数: {exc}")
    if expected <= 0:
        errors.append("最终 SeaTruck 段数为 0")
    if int(before.get("count", 0)) != expected or before.get("same") != "1":
        errors.append(f"进入时乘客未传播到整条链: {before}, expected={expected}")
    split_count = int(split.get("count", 0))
    if not 0 < split_count < expected or split.get("same") != "1":
        errors.append(f"拆链后乘客传播越出当前链: {split}, expected<{expected}")
    if int(after.get("count", 0)) != expected or after.get("same") != "1":
        errors.append(f"重新拼接后乘客未恢复整链传播: {after}, expected={expected}")
    if after.get("head") != before.get("head"):
        errors.append(
            f"重新拼接后链头漂移: {before.get('head')} -> {after.get('head')}")
    return errors


def base_geometry_map(
    report: dict[str, Any],
) -> dict[str, tuple[tuple[int, ...], tuple[int, ...], tuple[tuple[Any, ...], ...]]]:
    result = {}
    for base in report.get("base_geometry", []):
        key = str(base.get("key", ""))
        if not key:
            continue
        result[key] = (
            tuple(int(v) for v in base.get("shape", [])),
            tuple(int(v) for v in base.get("offset", [])),
            tuple(tuple(cell) for cell in base.get("cells", [])),
        )
    return result


def durable_fields_by_kind(
    report: dict[str, Any], kind: str
) -> list[tuple[str, dict[str, str]]]:
    rows = []
    for entity in report.get("durable_entities", []):
        if entity.get("kind") != kind:
            continue
        rows.append((
            str(entity.get("uid", "")),
            {str(k): str(v) for k, v in entity.get("fields", {}).items()},
        ))
    return rows


def container_category_counts(report: dict[str, Any]) -> dict[str, int]:
    counts: dict[str, int] = {}
    for row in report.get("container_audit", []):
        kind = str(row.get("kind", "unknown"))
        counts[kind] = counts.get(kind, 0) + 1
    return counts


def compare_conditional_base_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["条件基地验收缺少 host/guest/reopen 报告"]
    reports = {"host": host, "guest": guest, "reopen": reopen}
    action = str(host.get("action_result", ""))
    if ("bay=base:" not in action or "|bay_kind=moonpool" not in action
            or "|after=1" not in action):
        errors.append(f"host 未完成真实月池对接: {action!r}")
    truck_match = re.search(r"\|truck=([^|]+)", action)
    expected_cabin = truck_match.group(1) if truck_match else ""
    bay_match = re.search(r"\|bay_uid=([^|]+)", action)
    expected_bay = bay_match.group(1) if bay_match else ""
    if not expected_cabin:
        errors.append(f"host 月池对接结果缺少海蛟号主舱 UID: {action!r}")
    if not expected_bay:
        errors.append(f"host 月池对接结果缺少月池停靠舱 UID: {action!r}")

    geometries = {
        role: base_geometry_map(report)
        for role, report in reports.items()
    }
    if geometries["host"] != geometries["guest"]:
        errors.append("host/guest 基地几何不一致")
    if geometries["guest"] != geometries["reopen"]:
        errors.append("重启后基地几何未恢复一致")

    moonpool_bases_by_role = {}
    docked_trucks_by_role = {}
    for role, report in reports.items():
        audit = report.get("conditional_audit", {})
        if int(audit.get("docking_bays", 0)) <= 0:
            errors.append(f"{role} 没有活动的月池 VehicleDockingBay")
        moonpool_bases = {
            key for key, base in geometries[role].items()
            if any(
                len(cell) > 3 and int(cell[3]) in {7, 19}
                for cell in base[2]
            )
        }
        moonpool_bases_by_role[role] = moonpool_bases
        if not moonpool_bases:
            errors.append(f"{role} 没有包含 Moonpool(7/19) 的基地几何")

        docked = {
            uid for uid, fields in durable_fields_by_kind(report, "vehicle")
            if fields.get("class") == "seatruck"
            and fields.get("docked") == "1"
            and (not expected_bay
                 or fields.get("dock_bay") == expected_bay)
        }
        docked_trucks_by_role[role] = docked
        if not docked:
            errors.append(f"{role} 没有 docked=1 的海蛟号")
    if not (
        moonpool_bases_by_role["host"]
        == moonpool_bases_by_role["guest"]
        == moonpool_bases_by_role["reopen"]
    ):
        errors.append(
            f"三端月池基地集合不一致: {moonpool_bases_by_role}")
    if not (
        docked_trucks_by_role["host"]
        == docked_trucks_by_role["guest"]
        == docked_trucks_by_role["reopen"]
    ):
        errors.append(
            f"三端月池停靠海蛟号集合不一致: {docked_trucks_by_role}")
    if expected_cabin:
        for role, docked in docked_trucks_by_role.items():
            if docked != {expected_cabin}:
                errors.append(
                    f"{role} 目标月池 {expected_bay} 应只停海蛟号主舱 "
                    f"{expected_cabin}，"
                    f"实际为 {docked}")

    runtimes = {
        role: dict(durable_fields_by_kind(report, "baseruntime"))
        for role, report in reports.items()
    }
    expected_bases = moonpool_bases_by_role["host"]
    for uid in sorted(expected_bases):
        fields = {role: runtimes[role].get(uid) for role in reports}
        if any(value is None for value in fields.values()):
            errors.append(f"基地 {uid} 缺少 baseruntime")
            continue
        host_fields = fields["host"] or {}
        for role in ("guest", "reopen"):
            other = fields[role] or {}
            for key in ("leaking",):
                if other.get(key) != host_fields.get(key):
                    errors.append(f"{role} 基地 {uid} {key} 不一致")
            try:
                max_power = max(float(host_fields.get("maxpower", "1")), 1.0)
                if abs(
                    float(other.get("power", "nan"))
                    - float(host_fields.get("power", "nan"))
                ) > max(2.0, max_power * 0.03):
                    errors.append(f"{role} 基地 {uid} 电力不一致")
                for key, tolerance in (("health", 0.03), ("hull", 0.15)):
                    if abs(
                        float(other.get(key, "nan"))
                        - float(host_fields.get(key, "nan"))
                    ) > tolerance:
                        errors.append(f"{role} 基地 {uid} {key} 不一致")
            except ValueError:
                errors.append(f"基地 {uid} baseruntime 数值无效")

    topologies = {
        role: str(report.get("seatruck_topology", ""))
        for role, report in reports.items()
    }
    if not topologies["host"] or len(set(topologies.values())) != 1:
        errors.append(f"月池对接后 SeaTruck 拓扑未收敛: {topologies}")
    topology_groups = {
        role: int(report.get("seatruck_topology_groups", 0))
        for role, report in reports.items()
    }
    if (
        len(set(topology_groups.values())) != 1
        or next(iter(topology_groups.values())) < 2
    ):
        errors.append(
            f"普通月池停靠后车厢应自动脱开为至少两组: {topology_groups}")

    audit_counts = {
        role: container_category_counts(report)
        for role, report in reports.items()
    }
    if not (
        audit_counts["host"]
        == audit_counts["guest"]
        == audit_counts["reopen"]
    ):
        errors.append(f"特殊容器分类计数不一致: {audit_counts}")
    for role, counts in audit_counts.items():
        if counts.get("missing", 0) > 0:
            errors.append(f"{role} 有 {counts['missing']} 个共享容器无法解析类型")
        if sum(counts.values()) < 30:
            errors.append(f"{role} 共享容器样本不足: {counts}")
        if not any(counts.get(kind, 0) > 0 for kind in (
            "exosuit", "seatruck", "seatruck_storage_module"
        )):
            errors.append(f"{role} 载具/模块库存样本缺失: {counts}")
        if not any(counts.get(kind, 0) > 0 for kind in (
            "storage_container", "filtration_machine", "bio_reactor",
            "nuclear_reactor", "fabricator", "planter",
        )):
            errors.append(f"{role} 基地特殊容器样本缺失: {counts}")
    return errors


def compare_control_room_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["控制室验收缺少 host/guest/reopen 报告"]
    reports = {"host": host, "guest": guest, "reopen": reopen}
    action = str(host.get("action_result", ""))
    match = re.search(r"(?:^|\|)base=([^|]+)", action)
    base_uid = match.group(1) if match else ""
    if not base_uid or "|cell_type=11|" not in action or "|set=1" not in action:
        errors.append(f"host 没有通过原版 Base.SetCell 建成控制室: {action!r}")
    geometries = {
        role: base_geometry_map(report)
        for role, report in reports.items()
    }
    if geometries["host"] != geometries["guest"]:
        errors.append("host/guest 控制室基地几何不一致")
    if geometries["guest"] != geometries["reopen"]:
        errors.append("重启后控制室基地几何不一致")
    runtimes = {
        role: dict(durable_fields_by_kind(report, "baseruntime"))
        for role, report in reports.items()
    }
    for role, report in reports.items():
        control_bases = {
            str(key)
            for key in report.get("conditional_audit", {}).get(
                "control_room_bases", [])
        }
        if base_uid and base_uid not in control_bases:
            errors.append(f"{role} 没有活动的 BaseControlRoom: {control_bases}")
        base = geometries[role].get(base_uid)
        if base is None:
            errors.append(f"{role} 缺少控制室基地 {base_uid} 的几何")
            continue
        cell_types = {int(cell[3]) for cell in base[2] if len(cell) > 3}
        if 11 not in cell_types:
            errors.append(f"{role} 基地几何没有 ControlRoom CellType 11")
        if base_uid not in runtimes[role]:
            errors.append(f"{role} 缺少控制室基地 baseruntime")
    host_fields = runtimes["host"].get(base_uid)
    if host_fields:
        for role in ("guest", "reopen"):
            fields = runtimes[role].get(base_uid)
            if not fields:
                continue
            if fields.get("leaking") != host_fields.get("leaking"):
                errors.append(f"{role} 控制室基地漏水状态不一致")
            try:
                max_power = max(float(host_fields.get("maxpower", "1")), 1.0)
                if abs(
                    float(fields.get("power", "nan"))
                    - float(host_fields.get("power", "nan"))
                ) > max(2.0, max_power * 0.03):
                    errors.append(f"{role} 控制室基地电力不一致")
                for key, tolerance in (("health", 0.03), ("hull", 0.15)):
                    if abs(
                        float(fields.get(key, "nan"))
                        - float(host_fields.get(key, "nan"))
                    ) > tolerance:
                        errors.append(f"{role} 控制室基地 {key} 不一致")
            except ValueError:
                errors.append("控制室基地 runtime 数值无效")
    return errors


def machine_entities(report: dict[str, Any]) -> dict[str, dict[str, str]]:
    result: dict[str, dict[str, str]] = {}
    for entity in report.get("durable_entities", []):
        if entity.get("kind") != "basemachine":
            continue
        result[str(entity.get("uid", ""))] = {
            str(name): str(value)
            for name, value in entity.get("fields", {}).items()
        }
    return result


def compare_machine_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["基地机器验收缺少 host/guest/reopen 报告"]
    if not guest.get("action_result"):
        errors.append("guest 没有开始真实制造机配方")
    host_machines = machine_entities(host)
    guest_machines = machine_entities(guest)
    reopen_machines = machine_entities(reopen)
    if not guest_machines:
        errors.append("真实基地没有捕获任何 basemachine")
        return errors
    running_guest = {
        uid: fields for uid, fields in guest_machines.items()
        if fields.get("kind") == "fabricator"
        and fields.get("recipe", "-1") != "-1"
        and fields.get("in_progress") == "1"
    }
    if not running_guest:
        errors.append("guest 制造机没有进入 in_progress=1 的配方状态")
        return errors
    for uid, guest_fields in running_guest.items():
        for role, other in (
            ("host", host_machines), ("reopen", reopen_machines)
        ):
            fields = other.get(uid)
            if fields is None:
                errors.append(f"{role} 缺少运行中的制造机 {uid}")
                continue
            for key in ("kind", "recipe", "in_progress",
                        "craft_duration", "num_crafted"):
                if fields.get(key) != guest_fields.get(key):
                    errors.append(
                        f"{role} 制造机 {uid} {key} 不一致: "
                        f"{fields.get(key)!r} != {guest_fields.get(key)!r}")
            try:
                left = float(fields.get("progress", "nan"))
                right = float(guest_fields.get("progress", "nan"))
                if not (left == left and right == right and abs(left - right) <= 0.25):
                    errors.append(
                        f"{role} 制造机 {uid} 进度分叉: {left} vs {right}")
            except ValueError:
                errors.append(f"{role} 制造机 {uid} 进度格式无效")
    return errors


def machine_owner(
    report: dict[str, Any], entity: str
) -> dict[str, Any] | None:
    for row in report.get("simulation_ownership", []):
        if row.get("entity") == entity:
            return row
    return None


def parse_machine_action(raw: Any) -> tuple[str, str, str] | None:
    parts = str(raw or "").split("|")
    if len(parts) != 3 or not parts[0] or not parts[1] or not parts[2]:
        return None
    return parts[0], parts[1], parts[2]


def compare_machine_takeover_acceptance(
    scenario: str,
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["制造机接管验收缺少 host/guest/reopen 报告"]
    plan = parse_machine_action(guest.get("action_result"))
    if plan is None:
        return ["guest 没有启动有效的制造机配方"]
    uid, recipe, duration = plan
    entity = f"basemachine:{uid}"
    machines = {
        "host": machine_entities(host),
        "guest": machine_entities(guest),
        "reopen": machine_entities(reopen),
    }
    for role, values in machines.items():
        if uid not in values:
            errors.append(f"{role} 缺少目标制造机 {uid}")
    if errors:
        return errors

    host_fields = machines["host"][uid]
    guest_fields = machines["guest"][uid]
    reopen_fields = machines["reopen"][uid]

    def is_reset_terminal(fields: dict[str, str]) -> bool:
        return (
            fields.get("recipe") == "-1"
            and fields.get("in_progress") == "0"
        )

    for role, fields in (
        ("host", host_fields), ("guest", guest_fields),
        ("reopen", reopen_fields),
    ):
        reset = is_reset_terminal(fields)
        if fields.get("recipe") != recipe and not reset:
            errors.append(
                f"{role} 制造机配方不一致: {fields.get('recipe')!r} != {recipe!r}")
        if reset:
            continue
        try:
            actual_duration = float(fields.get("craft_duration", "nan"))
            expected_duration = float(duration)
        except ValueError:
            errors.append(f"{role} 制造机时长格式无效")
        else:
            if not (
                actual_duration == actual_duration
                and expected_duration == expected_duration
                and abs(actual_duration - expected_duration) <= 0.25
            ):
                errors.append(
                    f"{role} 制造机时长不一致: "
                    f"{actual_duration} vs {expected_duration}")

    guest_owner = machine_owner(guest, entity)
    host_owner = machine_owner(host, entity)
    if host_owner is None or host_owner.get("local") is not True:
        errors.append("host 没有成为制造机最终本地 owner")
    if scenario == "persistent-machine-takeover":
        if guest_owner is None or guest_owner.get("local") is not True:
            errors.append("guest 断线前没有取得制造机本地 owner")
        if not str(host.get("action_result", "")).startswith("takeover="):
            errors.append("host 没有记录真实制造机接管")
        try:
            before = float(guest_fields.get("progress", "nan"))
            after = (
                1.0 if is_reset_terminal(host_fields)
                else float(host_fields.get("progress", "nan"))
            )
            reopened = (
                1.0 if is_reset_terminal(reopen_fields)
                else float(reopen_fields.get("progress", "nan"))
            )
        except ValueError:
            errors.append("制造机接管进度格式无效")
        else:
            if not (before == before and after == after and reopened == reopened):
                errors.append("制造机接管进度不是有限数值")
            elif after < 0.98 or after <= before + 0.25:
                errors.append(
                    f"新 owner 没有从剩余进度继续到完成: {before} -> {after}")
            elif abs(reopened - after) > 0.1:
                errors.append(f"重启前制造机进度分叉: {after} vs {reopened}")
        if host_fields.get("in_progress") != "0":
            errors.append("接管后的制造机没有完成")
        if reopen_fields.get("in_progress") != "0":
            errors.append("重启后制造机完成状态丢失")
    else:
        if not str(host.get("action_result", "")).startswith("preempt="):
            errors.append("host 没有记录同机制造竞争")
        if guest_owner is None or guest_owner.get("local") is not False:
            errors.append("被抢占的 guest 仍保留本地制造机 owner")
        if int(guest.get("machine_blocked_updates", 0)) <= 0:
            errors.append("被抢占的 guest 没有停止本地制造推进")
        if int(host.get("machine_blocked_updates", 0)) != 0:
            errors.append("新 owner 的原版制造推进被错误阻塞")
        if host_fields.get("in_progress") != "0":
            errors.append("竞争后的制造机没有由新 owner 完成")
        if reopen_fields.get("in_progress") != "0":
            errors.append("重启后竞争制造状态没有保持完成")

    for key in ("in_progress", "num_crafted"):
        if host_fields.get(key) != reopen_fields.get(key):
            errors.append(
                f"重启后制造机 {key} 不一致: "
                f"{host_fields.get(key)!r} != {reopen_fields.get(key)!r}")
    return errors


def parse_attack_snapshot(raw: Any) -> dict[str, str]:
    result: dict[str, str] = {}
    for part in str(raw or "").split(";"):
        if "=" not in part:
            continue
        key, value = part.split("=", 1)
        result[key.strip()] = value.strip()
    return result


def compare_machine_runtime_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["机器运行态验收缺少 host/guest/reopen 报告"]
    host_machines = machine_entities(host)
    guest_machines = machine_entities(guest)
    reopen_machines = machine_entities(reopen)
    kinds = {
        fields.get("kind")
        for fields in host_machines.values()
    }
    for required in ("filtration", "bioreactor", "nuclearreactor"):
        if required not in kinds:
            errors.append(f"高激活存档缺少 {required}")
    for uid, host_fields in host_machines.items():
        fields = guest_machines.get(uid)
        if fields is None:
            errors.append(f"guest 缺少机器 {uid}")
            continue
        kind = host_fields.get("kind")
        if fields.get("kind") != kind:
            errors.append(f"机器 {uid} kind 不一致")
            continue
        if kind in {"filtration", "bioreactor", "nuclearreactor"}:
            owner = "basemachine:" + uid
            candidates = (
                machine_owner(host, owner), machine_owner(guest, owner))
            local = [
                row for row in candidates
                if row is not None and row.get("local") is True
            ]
            if len(local) != 1:
                errors.append(f"机器 {uid} 最终本地 owner 数={len(local)}")
        for key, tolerance in (
            ("water_time", 3.0), ("salt_time", 3.0), ("consume", 3.0),
        ):
            if key not in host_fields or key not in fields:
                continue
            try:
                left = float(host_fields[key])
                right = float(fields[key])
            except ValueError:
                errors.append(f"机器 {uid} {key} 格式无效")
                continue
            if abs(left - right) > tolerance:
                errors.append(
                    f"机器 {uid} {key} 两端分叉: {left} vs {right}")
        reopened = reopen_machines.get(uid)
        if reopened is not None and reopened.get("kind") != kind:
            errors.append(f"重启后机器 {uid} kind 不一致")
    for role, report in (("host", host), ("guest", guest)):
        for field in (
            "filtration_blocked_updates",
            "bio_reactor_blocked_updates",
            "nuclear_reactor_blocked_updates",
        ):
            if int(report.get(field, 0)) <= 0:
                errors.append(f"{role} 没有拦截原生 {field}")
    before = str(host.get("machine_runtime_before", ""))
    after = str(host.get("machine_runtime_after", ""))
    if not before or not after or before == after:
        errors.append("owner 切换前后没有捕获到机器运行态变化")
    if "owner-switch" not in str(host.get("action_result", "")):
        errors.append("host 没有完成 owner 释放与切换")
    return errors


def compare_resync_storm_acceptance(
    guest: dict[str, Any] | None,
) -> list[str]:
    if guest is None:
        return ["重同步风暴验收缺少 guest 报告"]
    values: dict[str, int] = {}
    for part in str(guest.get("action_result", "")).split(";"):
        if "=" not in part:
            continue
        key, raw = part.split("=", 1)
        try:
            values[key] = int(raw)
        except ValueError:
            return [f"重同步计数格式无效: {part!r}"]
    errors: list[str] = []
    if values.get("requested") != 1:
        errors.append(f"重同步请求未被合并: {values}")
    if values.get("sent") != 1:
        errors.append(f"重同步发送次数不是 1: {values}")
    if values.get("completed") != 1:
        errors.append(f"重同步完成次数不是 1: {values}")
    if values.get("suppressed", 0) < 199:
        errors.append(f"重同步抑制次数不足: {values}")
    return errors


def parse_damage_probe(raw: Any) -> tuple[float, float]:
    parts = str(raw or "").split("|")
    if len(parts) != 2:
        raise ValueError(f"invalid damage_probe: {raw!r}")
    return float(parts[0]), float(parts[1])


def compare_attack_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None:
        return ["攻击验收缺少 host 或 guest 报告"]
    host_uid = str(host.get("attack_uid", ""))
    guest_uid = str(guest.get("attack_uid", ""))
    owner_role = str(host.get("attack_owner_role", ""))
    if not host_uid or host_uid != guest_uid:
        errors.append(f"host/guest 攻击 UID 不一致: {host_uid!r} != {guest_uid!r}")
    if owner_role not in ("host", "guest"):
        errors.append(f"攻击 owner 角色无效: {owner_role!r}")

    reports = {"host": host, "guest": guest}
    snapshots: dict[str, tuple[dict[str, str], dict[str, str]]] = {}
    for role, report in reports.items():
        before = parse_attack_snapshot(report.get("attack_before"))
        after = parse_attack_snapshot(report.get("attack_after"))
        snapshots[role] = (before, after)
        if not before or not after:
            errors.append(f"{role} 缺少攻击前后诊断快照")

    owner = reports.get(owner_role)
    follower = reports.get("guest" if owner_role == "host" else "host")
    if owner is None or follower is None:
        return errors + ["无法从攻击 owner 角色定位 host/guest 报告"]

    ob, oa = snapshots[owner_role]
    fb, fa = snapshots["guest" if owner_role == "host" else "host"]
    try:
        owner_local = int(oa.get("local_owner", "0"))
        owner_allowed = int(oa.get("allowed_damage", "0"))
        owner_probe_before, owner_probe_after = parse_damage_probe(
            owner.get("action_result", "").split(";damage_probe=", 1)[1]
            if ";damage_probe=" in str(owner.get("action_result", "")) else ""
        )
        follower_local = int(fa.get("local_owner", "1"))
        follower_allowed = int(fa.get("allowed_damage", "0"))
        follower_probe_before, follower_probe_after = parse_damage_probe(
            follower.get("action_result", "").split(";damage_probe=", 1)[1]
            if ";damage_probe=" in str(follower.get("action_result", "")) else ""
        )
        follower_gates = sum(
            int(fa.get(name, "0"))
            for name in (
                "blocked_scan", "blocked_choose", "blocked_start",
                "blocked_entry", "blocked_damage",
            )
        )
        follower_blocked_damage = int(fa.get("blocked_damage", "0"))
    except ValueError as exc:
        return errors + [f"攻击诊断字段格式错误: {exc}"]

    if owner_local != 1 or owner_allowed < 1:
        errors.append(
            f"攻击 owner 未通过真实 TakeDamage: local={owner_local} "
            f"allowed_damage={owner_allowed}"
        )
    if not (owner_probe_after == owner_probe_after
            and owner_probe_before == owner_probe_before
            and owner_probe_after < owner_probe_before):
        errors.append(
            f"攻击 owner 探针血量未下降: "
            f"{owner_probe_before} -> {owner_probe_after}"
        )
    if follower_local != 0 or follower_allowed != 0:
        errors.append(
            f"follower 获得攻击权限: local={follower_local} "
            f"allowed_damage={follower_allowed}"
        )
    if not (follower_probe_after == follower_probe_after
            and follower_probe_before == follower_probe_before
            and abs(follower_probe_after - follower_probe_before) < 0.001):
        errors.append(
            f"follower 探针血量发生变化: "
            f"{follower_probe_before} -> {follower_probe_after}"
        )
    if follower_gates < 1 or follower_blocked_damage < 1:
        errors.append(
            f"follower 防护未覆盖真实入口和最终伤害: gates={follower_gates} "
            f"blocked_damage={follower_blocked_damage}"
        )
    if follower.get("attack_prepare") == "follower_started":
        errors.append("follower 强制攻击意外启动")
    return errors


def compare_attack_missing_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["失效目标验收缺少 host/guest/reopen 报告"]

    host_snapshot = parse_attack_snapshot(host.get("action_result"))
    guest_snapshot = parse_attack_snapshot(guest.get("action_result"))
    host_uid = host_snapshot.get("uid", "")
    guest_uid = guest_snapshot.get("uid", "")
    if not host_uid or host_uid != guest_uid:
        errors.append(
            f"host/guest 失效目标 UID 不一致: {host_uid!r} != {guest_uid!r}")
    if host_snapshot.get("source") != "host":
        errors.append("host 没有记录失效目标发布前的捕获")
    if host_snapshot.get("injected") != "1":
        errors.append("host 没有成功注入已销毁的目标")
    if host_snapshot.get("released") != "1":
        errors.append("host 没有释放失效目标的 simulation owner")
    if guest_snapshot.get("source") != "guest":
        errors.append("guest 没有记录接管后的安全降级状态")
    if guest_snapshot.get("owner") != "guest":
        errors.append("失效目标没有转移到 guest owner")

    expected = {
        "target_kind": "none",
        "target_uid": "",
        "target_locked": "0",
        "aggression": "0",
    }
    for role, snapshot in (("host", host_snapshot), ("guest", guest_snapshot)):
        for key, value in expected.items():
            if snapshot.get(key) != value:
                errors.append(
                    f"{role} 失效目标没有安全降级 {key}: "
                    f"{snapshot.get(key)!r} != {value!r}")

    reopen_fields = durable_entity_fields(reopen).get(
        "creature:" + host_uid, {})
    for key, value in expected.items():
        if reopen_fields.get(key) != value:
            errors.append(
                f"重启后 creature 失效目标字段丢失 {key}: "
                f"{reopen_fields.get(key)!r} != {value!r}")
    return errors


def decode_player_state(raw: Any) -> dict[str, Any]:
    encoded = str(raw or "")
    padded = encoded + "=" * (-len(encoded) % 4)
    text = base64.urlsafe_b64decode(padded).decode("utf-8")
    inventory: dict[int, int] = {}
    equipment: list[tuple[str, int, str]] = []
    quick: dict[int, str] = {}
    for line in text.splitlines():
        parts = line.split("\t")
        if not parts:
            continue
        if parts[0] == "INV" and len(parts) == 3:
            tech = int(parts[2])
            inventory[tech] = inventory.get(tech, 0) + 1
        elif parts[0] == "EQUIP" and len(parts) == 4:
            equipment.append((parts[1], int(parts[2]), parts[3]))
        elif parts[0] == "QUICK" and len(parts) == 3:
            quick[int(parts[1])] = parts[2]
        elif line == "":
            continue
    return {
        "inventory": {str(key): value for key, value in sorted(inventory.items())},
        "equipment": sorted(equipment),
        "quick": quick,
    }


def action_result_fields(raw: Any) -> dict[str, str]:
    fields: dict[str, str] = {}
    for part in str(raw or "").split("|"):
        if "=" in part:
            key, value = part.split("=", 1)
            fields[key] = value
    return fields


def compare_machine_complete_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
) -> list[str]:
    errors: list[str] = []
    if host is None or guest is None or reopen is None:
        return ["制造闭环验收缺少 host/guest/reopen 报告"]
    raw_action = str(guest.get("action_result", ""))
    fields = action_result_fields(raw_action)
    if not raw_action.startswith("complete|"):
        return [f"guest 制造闭环未完成: {guest.get('action_result')!r}"]
    uid = fields.get("uid", "")
    product = fields.get("product", "")
    if not uid or not fields.get("recipe") or not product:
        return [f"制造闭环缺少 UID/配方/产物: {fields}"]
    try:
        product_before = int(fields["product_before"])
        product_amount = int(fields["product_amount"])
        product_after = int(fields["product_after"])
        total_before = int(fields["total_before"])
        total_after = int(fields["total_after"])
        recipe_tech = int(fields["recipe_id"])
    except (KeyError, ValueError):
        return [f"制造闭环数量字段无效: {fields}"]
    if product_amount <= 0:
        errors.append(f"产物数量无效: {product_amount}")
    if product_after != product_before + product_amount:
        errors.append(
            f"产物数量不是单次增加 {product_amount}: "
            f"{product_before} -> {product_after}")

    ingredients: list[tuple[int, int, int, int]] = []
    try:
        for item in fields.get("ingredients", "").split(","):
            if not item:
                continue
            tech, need, before, after = (int(value) for value in item.split(":"))
            ingredients.append((tech, need, before, after))
    except ValueError:
        return errors + [f"材料字段无效: {fields.get('ingredients')!r}"]
    if not ingredients:
        errors.append("制造闭环没有记录材料")
    for tech, need, before, after in ingredients:
        if need <= 0 or before - after != need:
            errors.append(
                f"材料 {tech} 不是恰好扣除一次: "
                f"need={need} before={before} after={after}")

    try:
        before_state = decode_player_state(fields.get("before_state"))
        after_state = decode_player_state(fields.get("after_state"))
        guest_state = decode_player_state(guest.get("player_state"))
        reopen_state = decode_player_state(reopen.get("player_state"))
        host_before = decode_player_state(
            action_result_fields(host.get("action_result")).get("before_state"))
        host_after = decode_player_state(host.get("player_state"))
    except (ValueError, UnicodeDecodeError):
        return errors + ["制造闭环玩家状态无法解码"]

    before_inventory = {
        int(key): value for key, value in before_state["inventory"].items()}
    after_inventory = {
        int(key): value for key, value in after_state["inventory"].items()}
    expected_inventory = dict(before_inventory)
    for tech, need, _, _ in ingredients:
        expected_inventory[tech] = expected_inventory.get(tech, 0) - need
        if expected_inventory[tech] <= 0:
            expected_inventory.pop(tech, None)
    expected_inventory[recipe_tech] = (
        expected_inventory.get(recipe_tech, 0) + product_amount)
    if expected_inventory != after_inventory:
        errors.append(
            "制造前后库存差异不等于“材料一次扣除 + 产物一次增加”: "
            f"expected={expected_inventory} actual={after_inventory}")
    if sum(before_inventory.values()) != total_before:
        errors.append(
            f"制造前总数不一致: {sum(before_inventory.values())} != {total_before}")
    if sum(after_inventory.values()) != total_after:
        errors.append(
            f"制造后总数不一致: {sum(after_inventory.values())} != {total_after}")
    if before_state["equipment"] != after_state["equipment"]:
        errors.append("制造前后装备集合发生变化")
    if before_state["quick"] != after_state["quick"]:
        errors.append("制造前后快捷栏发生变化")

    if (
        guest_state["inventory"] != reopen_state["inventory"]
        or guest_state["equipment"] != reopen_state["equipment"]
        or guest_state["quick"] != reopen_state["quick"]
    ):
        errors.append("guest 库存/装备/快捷栏重启后不一致")

    relevant = [recipe_tech]
    relevant.extend(tech for tech, _, _, _ in ingredients)
    host_before_inventory = {
        int(key): value for key, value in host_before["inventory"].items()}
    host_after_inventory = {
        int(key): value for key, value in host_after["inventory"].items()}
    for tech in sorted(set(relevant)):
        if host_before_inventory.get(tech, 0) != host_after_inventory.get(tech, 0):
            errors.append(
                f"非制造者 host 的相关库存被改动 tech={tech}: "
                f"{host_before_inventory.get(tech, 0)} -> "
                f"{host_after_inventory.get(tech, 0)}")
    if host_before["equipment"] != host_after["equipment"]:
        errors.append("非制造者 host 的装备集合发生变化")
    if host_before["quick"] != host_after["quick"]:
        errors.append("非制造者 host 的快捷栏发生变化")

    machine_maps = [
        machine_entities(report) for report in (host, guest, reopen)
    ]
    durable_uid = uid
    for role, machines in zip(("host", "guest", "reopen"), machine_maps):
        machine_fields = machines.get(durable_uid)
        if machine_fields is None:
            errors.append(f"{role} 缺少制造机 {durable_uid}")
            continue
        if (
            machine_fields.get("recipe") != "-1"
            or machine_fields.get("in_progress") != "0"
        ):
            errors.append(
                f"{role} 制造机最终未回到清理态: {machine_fields}")

    worlditem_sets = [
        sorted(
            str(entity.get("uid", ""))
            for entity in report.get("durable_entities", [])
            if entity.get("kind") == "worlditem")
        for report in (host, guest, reopen)
    ]
    if worlditem_sets[0] != worlditem_sets[1] or worlditem_sets[1] != worlditem_sets[2]:
        errors.append(f"三端 worlditem 集合不一致: {worlditem_sets}")
    if fields.get("worlditems", "") != str(len(worlditem_sets[1])):
        errors.append(
            f"制造动作 worlditem 计数不一致: "
            f"{fields.get('worlditems')} != {len(worlditem_sets[1])}")
    return errors


INT01_TOPOLOGY_CHAIN = (
    "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
)
INT01_TOPOLOGY_SPLIT = (
    "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"
)
INT01_TOPOLOGY_RECHAIN = (
    "MgpECW1vZDpCClMJQQltYWluCS0JQgltYWluOkEKUwlCCXN0b3JhZ2UJQQktCW1haW46QQo"
)


def wire_field(message: list[str], name: str) -> str:
    for index in range(4, len(message) - 1, 2):
        if message[index] == name:
            return message[index + 1]
    return ""


def enter_four_player_world(
    client: WorldClient, world_id: str, x: int,
) -> None:
    client.send("POS", str(x), "0", "0", "0", "0")
    client.send("WORLD_JOIN", world_id)
    opened = client.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
    if opened[0] == "WORLD_ERROR":
        raise RuntimeError(f"{client.name}: world join failed {opened[1:]}")
    client.send("WORLD_RESTORE_REQ", world_id)
    restored = collect_restore(client, world_id)
    client.send("INWORLD")
    # Store the initial restore on the client for the topology bot.
    client._bzm_restore = restored  # type: ignore[attr-defined]


def run_four_player_bots(
    port: int, world_id: str, run_dir: Path,
) -> list[dict[str, Any]]:
    joined = threading.Barrier(3)
    start = threading.Barrier(3)
    results: dict[str, dict[str, Any]] = {}
    errors: list[str] = []
    threads: list[threading.Thread] = []

    def worker(name: str, identity: str, x: int, action: Any) -> None:
        client: WorldClient | None = None
        try:
            client = WorldClient(
                "127.0.0.1", port, name, identity)
            enter_four_player_world(client, world_id, x)
            joined.wait(timeout=30)
            start.wait(timeout=80)
            results[name] = action(client)
        except Exception as exc:  # noqa: BLE001 - reported in evidence
            errors.append(f"{name}: {type(exc).__name__}: {exc}")
            joined.abort()
            start.abort()
        finally:
            if client is not None:
                client.close()

    def machine_bot(client: WorldClient) -> dict[str, Any]:
        entity = "basemachine:int01-machine-a"
        client.acquire_simulation(entity)
        client.acquire_lease(entity, ttl_ms=30000)
        for index in range(20):
            water = 100 + index
            client.send(
                "ENTITY_FIELDS", "basemachine", "int01-machine-a",
                "kind", "filtration", "water_time", str(water),
                "salt_time", str(200 + index),
            )
            client.send(
                "LEASE_RENEW", f"{client.name}-lr-{index}",
                entity, "30000",
            )
            client.send(
                "SIM_RENEW", f"{client.name}-sr-{index}",
                entity, "12000",
            )
            time.sleep(0.1)
        time.sleep(2.2)
        client.send(
            "ENTITY_FIELDS", "basemachine", "int01-machine-a",
            "salt_time", "220",
        )
        time.sleep(0.2)
        client.send("WORLD_RESTORE_REQ", world_id)
        restored = collect_restore(client, world_id)
        fields = restored.durable_entities.get(
            "basemachine|int01-machine-a", {})
        if fields.get("water_time") != "119":
            raise RuntimeError(f"machine bot final state {fields}")
        return {
            "name": client.name,
            "identity": client.identity,
            "player_id": client.player_id,
            "region": [500, 0, 0],
            "final_revision": restored.revision,
            "machine": fields,
        }

    def topology_creature_bot(client: WorldClient) -> dict[str, Any]:
        creature = "creature:int01-creature-b"
        topology = "seatrucktopology:world"
        client.acquire_simulation(creature)
        client.acquire_lease(creature, ttl_ms=30000)
        client.acquire_lease(topology, ttl_ms=30000)
        client.send(
            "ENTITY_FIELDS", "creature", "int01-creature-b",
            "health", "0.8", "maxhealth", "100", "dead", "0",
            "aggression", "0.5", "action", "idle",
            "home_x", "-500", "home_y", "-5", "home_z", "0",
        )
        topology_fields = (
            client._bzm_restore.durable_entities.get(  # type: ignore[attr-defined]
                "seatrucktopology|world", {})
        )
        before_generation = int(
            topology_fields.get("generation", "0"))
        snapshot = topology_fields.get("snapshot", "")
        if snapshot == INT01_TOPOLOGY_SPLIT:
            first, second = INT01_TOPOLOGY_RECHAIN, INT01_TOPOLOGY_SPLIT
        elif snapshot in {INT01_TOPOLOGY_CHAIN, INT01_TOPOLOGY_RECHAIN}:
            first, second = INT01_TOPOLOGY_SPLIT, INT01_TOPOLOGY_RECHAIN
        else:
            first, second = INT01_TOPOLOGY_CHAIN, INT01_TOPOLOGY_SPLIT
        client.send(
            "ENTITY_FIELDS", "seatrucktopology", "world",
            "delta", first,
        )
        client.wait_for(
            {"ENTITY_FIELDS", "WORLD_ERROR"},
            timeout=8.0,
            predicate=lambda message: message[0] == "WORLD_ERROR"
            or (
                message[2] == "seatrucktopology"
                and message[3] == "world"
                and wire_field(message, "generation")
                == str(before_generation + 1)
            ),
        )
        for index in range(20):
            health = f"{0.8 - index * 0.005:.3f}"
            client.send(
                "ENTITY_FIELDS", "creature", "int01-creature-b",
                "health", health,
            )
            client.send(
                "LEASE_RENEW", f"{client.name}-lrc-{index}",
                creature, "30000",
            )
            client.send(
                "LEASE_RENEW", f"{client.name}-lrt-{index}",
                topology, "30000",
            )
            client.send(
                "SIM_RENEW", f"{client.name}-sr-{index}",
                creature, "12000",
            )
            if index == 10:
                client.send(
                    "ENTITY_FIELDS", "seatrucktopology", "world",
                    "delta", second,
                )
                client.wait_for(
                    {"ENTITY_FIELDS", "WORLD_ERROR"},
                    timeout=8.0,
                    predicate=lambda message: message[0] == "WORLD_ERROR"
                    or (
                        message[2] == "seatrucktopology"
                        and message[3] == "world"
                        and wire_field(message, "generation")
                        == str(before_generation + 2)
                    ),
                )
            time.sleep(0.1)
        time.sleep(3.0)
        client.send(
            "ENTITY_FIELDS", "creature", "int01-creature-b",
            "health", "0.700", "aggression", "0.48",
        )
        time.sleep(0.5)
        client.send("WORLD_RESTORE_REQ", world_id)
        restored = collect_restore(client, world_id)
        creature_fields = restored.durable_entities.get(
            "creature|int01-creature-b", {})
        final_topology = restored.durable_entities.get(
            "seatrucktopology|world", {})
        if creature_fields.get("health") != "0.700":
            raise RuntimeError(f"creature bot final state {creature_fields}")
        if final_topology.get("generation") != str(before_generation + 2):
            raise RuntimeError(
                f"topology bot final state {final_topology}")
        return {
            "name": client.name,
            "identity": client.identity,
            "player_id": client.player_id,
            "region": [-500, 0, 0],
            "final_revision": restored.revision,
            "creature": creature_fields,
            "topology": final_topology,
        }

    definitions = (
        (
            "int01-member2",
            "anon:33333333333333333333333333333333",
            500, machine_bot,
        ),
        (
            "int01-member3",
            "anon:44444444444444444444444444444444",
            -500, topology_creature_bot,
        ),
    )
    for name, identity, x, action in definitions:
        thread = threading.Thread(
            target=worker,
            args=(name, identity, x, action),
            name=name,
            daemon=True,
        )
        thread.start()
        threads.append(thread)
    try:
        joined.wait(timeout=30)
        plan_path = run_dir / "machine-plan.txt"
        deadline = time.monotonic() + 80.0
        while time.monotonic() < deadline and not plan_path.exists():
            time.sleep(0.05)
        if not plan_path.exists():
            joined.abort()
            start.abort()
            raise RuntimeError("Unity guest did not start the fabricator")
        start.wait(timeout=10)
    except threading.BrokenBarrierError as exc:
        joined.abort()
        start.abort()
        errors.append(f"bot barrier failed: {exc}")
    except Exception as exc:  # noqa: BLE001 - reported in evidence
        joined.abort()
        start.abort()
        errors.append(f"bot coordinator: {type(exc).__name__}: {exc}")
    finally:
        for thread in threads:
            thread.join(timeout=30)
    if errors:
        raise RuntimeError("; ".join(errors))
    if len(results) != len(definitions):
        raise RuntimeError(f"four-player bots incomplete: {results.keys()}")
    return [results[name] for name, _, _, _ in definitions]


def compare_four_player_acceptance(
    host: dict[str, Any] | None,
    guest: dict[str, Any] | None,
    reopen: dict[str, Any] | None,
    bots: list[dict[str, Any]] | None,
) -> list[str]:
    if host is None or guest is None or reopen is None:
        return ["四端同场验收缺少 host/guest/reopen 报告"]
    if bots is None or len(bots) != 2:
        return ["四端同场验收缺少两个真实协议客户端报告"]
    errors: list[str] = []
    if not host.get("ok") or not guest.get("ok") or not reopen.get("ok"):
        errors.append("四端同场中有 Unity 报告失败")
    if not str(guest.get("action_result", "")):
        errors.append("真实 guest 没有启动制造机配方")

    bot_ids = {int(bot.get("player_id", 0)) for bot in bots}
    unity_ids = {
        int(report.get("player_id", 0)) for report in (host, guest)}
    if len(bot_ids) != 2 or 0 in bot_ids or bot_ids & unity_ids:
        errors.append(
            f"四端身份不唯一: unity={unity_ids} bots={bot_ids}")

    machine_bot = next(
        (bot for bot in bots if bot.get("name") == "int01-member2"), None)
    topology_bot = next(
        (bot for bot in bots if bot.get("name") == "int01-member3"), None)
    if machine_bot is None or topology_bot is None:
        return errors + ["四端协议成员名称不完整"]
    if machine_bot.get("region") != [500, 0, 0]:
        errors.append(f"机器成员没有在远区激活: {machine_bot.get('region')}")
    if topology_bot.get("region") != [-500, 0, 0]:
        errors.append(
            f"拓扑/Creature 成员没有在远区激活: "
            f"{topology_bot.get('region')}")
    machine_fields = machine_bot.get("machine", {})
    if (
        machine_fields.get("kind") != "filtration"
        or machine_fields.get("water_time") != "119"
    ):
        errors.append(f"远区机器最终状态不一致: {machine_fields}")
    creature_fields = topology_bot.get("creature", {})
    if (
        creature_fields.get("health") != "0.700"
        or creature_fields.get("aggression") != "0.48"
    ):
        errors.append(f"远区 Creature 最终状态不一致: {creature_fields}")
    topology_fields = topology_bot.get("topology", {})
    try:
        if int(topology_fields.get("generation", "0")) < 2:
            errors.append(f"SeaTruck 拓扑没有推进: {topology_fields}")
    except ValueError:
        errors.append(f"SeaTruck topology generation 无效: {topology_fields}")

    owners_by_role: dict[str, dict[str, int]] = {}
    local_counts: dict[str, int] = {}
    for role, report in (("host", host), ("guest", guest)):
        owners: dict[str, int] = {}
        for row in report.get("simulation_ownership", []):
            entity = str(row.get("entity", ""))
            player_id = int(row.get("player_id", 0))
            if not entity or player_id <= 0:
                continue
            if entity in owners and owners[entity] != player_id:
                errors.append(f"{role} 对 {entity} 记录了多个 owner")
            owners[entity] = player_id
            if row.get("local") is True:
                local_counts[entity] = local_counts.get(entity, 0) + 1
        owners_by_role[role] = owners
    for entity in sorted(
        set(owners_by_role["host"]) & set(owners_by_role["guest"])
    ):
        if owners_by_role["host"][entity] != owners_by_role["guest"][entity]:
            errors.append(
                f"host/guest 对 {entity} 的 owner 不一致: "
                f"{owners_by_role['host'][entity]} vs "
                f"{owners_by_role['guest'][entity]}")
    duplicates = sorted(
        entity for entity, count in local_counts.items() if count > 1)
    if duplicates:
        errors.append(f"同一实体在两个 Unity 同时本地拥有: {duplicates[:5]}")

    expected_owners = {
        "basemachine:int01-machine-a": int(machine_bot["player_id"]),
        "creature:int01-creature-b": int(topology_bot["player_id"]),
        "seatrucktopology:world": int(topology_bot["player_id"]),
    }
    for entity, expected in expected_owners.items():
        for role in ("host", "guest"):
            actual = owners_by_role[role].get(entity)
            # Reports can be emitted after the short-lived protocol member
            # closed; a stale observation must agree, while absence is okay
            # once the server released that member.
            if actual is not None and actual != expected:
                errors.append(
                    f"{role} 未收敛到 {entity} owner={expected}: {actual}")
    return errors


def tail(path: Path, lines: int = 60) -> str:
    try:
        content = path.read_text(encoding="utf-8", errors="replace").splitlines()
        return "\n".join(content[-lines:])
    except OSError:
        return ""


def machine_animation_errors(run_dir: Path) -> list[str]:
    def read(name: str) -> str:
        path = run_dir / name
        return path.read_text(errors="replace").strip() if path.is_file() else ""

    errors = []
    for i, (opened, working) in enumerate(((True, False), (True, True), (False, False)), 1):
        expected = f"devices=8 panels=4 open={opened} working={working} native=idle"
        if read(f"fx-seen{i}.txt") != expected:
            errors.append(f"远端设备状态未通过第 {i} 步")
    for role in ("host", "guest"):
        log = read(f"unity-{role}.log")
        for cell in ("Battery", "PrecursorIonBattery", "PowerCell", "PrecursorIonPowerCell"):
            if f"BZM-E2E FX slot checked {cell}" not in log:
                errors.append(f"{role} 缺少 {cell} 装卸验证")
    for i, expected in enumerate((
            "held=Knife knife=True seaglide=False leftTarget=False",
            "view_knife_swipe1", "view_knife_swipe2",
            "held=Seaglide knife=False seaglide=True leftTarget=True",
            "held=HeatBlade knife=True seaglide=False leftTarget=False",
            "held= knife=False seaglide=False leftTarget=False")):
        if read(f"grip-{i}.txt") != expected:
            errors.append(f"握姿或挥刀动作未通过第 {i} 步")
    for i, progress in enumerate(("0.25", "0.80")):
        expected = " ".join(f"{tech}@{progress}" for tech in ("Battery", "HeatBlade", "SeaTruck", "Exosuit", "SeaTruckStorageModule", "Hoverbike"))
        if read(f"print-{i}.txt") != expected:
            errors.append(f"打印及建造材质进度未通过第 {i} 步")
    if read("print-2.txt") != "cleared":
        errors.append("建造结束后未清理预览")
    for tech in ("Battery", "HeatBlade", "SeaTruck", "Exosuit", "SeaTruckStorageModule", "Hoverbike"):
        shots = [run_dir / f"{tech}-{i}-45.png" for i in range(2)]
        if not all(p.is_file() and p.stat().st_size > 512 for p in shots):
            errors.append(f"未保存两阶段建造画面 {tech}")
        elif shots[0].read_bytes() == shots[1].read_bytes():
            errors.append(f"两阶段建造画面完全相同 {tech}")
    for i, action in enumerate(("Scanner", "Welder", "LaserCutter", "Reach", "Eat", "Drink", "Heal")):
        if read(f"action-{i}.txt") != action:
            errors.append(f"远端特效或动作缺失 {action}")
    for tech in ("SeaTruck", "Exosuit", "SeaTruckStorageModule"):
        if read(f"bots-{tech}.txt") != "4":
            errors.append(f"建造机器人数量不正确 {tech}")
    if read("bots-Hoverbike.txt") != "0":
        errors.append("雪狐号平台不应启动移动载具建造台的机器人")
    if not read("life-death.txt") or read("life-reset.txt") != "standing":
        errors.append("死亡片段或复活复位未通过")
    for i, item in enumerate(("Battery", "Battery", "HeatBlade", "cleared")):
        if read(f"batch-{i}.txt") != item:
            errors.append(f"车载连续打印第 {i} 步未通过")
    return errors


def motion_latency(run_dir: Path) -> dict:
    """Match sampled ENT packets from two local clients on the same system clock."""
    logs = {}
    for role in ("host", "guest"):
        path = run_dir / f"unity-{role}.log"
        logs[role] = path.read_text(errors="replace") if path.exists() else ""
    results = {}
    for sender, receiver in (("host", "guest"), ("guest", "host")):
        sent = {(pid, seq): int(t) for pid, seq, t in re.findall(
            r"BZM-MOVE tx id=(\d+) seq=(\d+) utc=(\d+)", logs[sender])}
        samples = []
        for pid, seq, rx, applied in re.findall(
                r"BZM-MOVE rx id=(\d+) seq=(\d+) utc=(\d+) applied=(\d+)", logs[receiver]):
            tx = sent.pop((pid, seq), None)
            if tx is not None and tx <= int(rx) <= int(applied):
                samples.append((int(rx)-tx, int(applied)-int(rx), int(applied)-tx))
        row = {"matched": len(samples)}
        for name, values in zip(("to_receive", "main_queue", "to_handler"), zip(*samples)):
            ordered = sorted(values)
            row[name + "_ms"] = {f"p{pct}": round(ordered[math.ceil(len(ordered)*pct/100)-1] / 10000, 3)
                                 for pct in (50, 95, 100)}
        results[sender] = row
    return results


def loot_inventory_owner(entities: dict, uid: str) -> str:
    if entities["entity:worlditem:" + uid]["payload"]["present"]:
        raise ValueError("争抢物品仍在地面")
    owners = []
    for key, record in entities.items():
        payload = record["payload"]
        if key.startswith("playerstate:"):
            raw = base64.urlsafe_b64decode(payload["payload"] + "===")
            for row in raw.splitlines():
                if row.startswith((b"INV\t" + uid.encode() + b"\t",
                                   b"EQUIP\t" + uid.encode() + b"\t")):
                    owners.append(key.removeprefix("playerstate:"))
        elif key.startswith("container:") and any(
            item["item_uid"] == uid for item in payload.get("items") or []
        ):
            raise ValueError("存档容器中仍有争抢物品")
    if len(owners) != 1:
        raise ValueError("争抢物品没有唯一背包归属")
    return owners[0]


def record_loot_checkpoint(run_dir: Path, role: str, guest: dict, third: dict | None = None) -> None:
    uid = (run_dir / "loss.txt").read_text().strip()
    try:
        latest = max((run_dir / "worlds").glob("*/checkpoints/checkpoint-*.json"))
        entities = json.loads(latest.read_text())["snapshot"]["entities"]
        owner = loot_inventory_owner(entities, uid)
        creator = json.loads((latest.parent.parent / "manifest.json").read_text())["creator"]
        identities = {creator: "host", guest["identity"]: "guest"}
        if third:
            identities[third["identity"]] = "member2"
        if len(identities) != (3 if third else 2) or owner not in identities:
            raise ValueError("争抢物品归属与参与者身份不符")
        result = identities[owner]
    except (OSError, ValueError, KeyError, TypeError) as exc:
        result = f"检查点校验失败 {exc}"
    (run_dir / f"owner-{role}.txt").write_text(result)


def handoff_loot_errors(run_dir: Path, guest: dict, reopen: dict | None, third: dict | None = None) -> list[str]:
    errors = []
    try:
        uid = (run_dir / "loss.txt").read_text().strip()
        if not uid or not reopen or guest["identity"] != reopen["identity"]:
            return ["争抢物品或客机重开身份不一致"]
        sides = ["host", "guest"]
        if (run_dir / "third-picker").exists():
            if not third or not third.get("ok") or third.get("world_id") != guest.get("world_id"):
                return ["第三个拾取端没有成功完成同世界换主"]
            sides.append("member2")
            if any(uid in items for items in canonical_containers(third).values()):
                errors.append("第三个拾取端仍看到容器副本")
        for side in sides:
            if not (run_dir / f"attempt-{side}.txt").exists():
                errors.append(f"{side} 没有实际拾取")
        owners = []
        for role, report in (("guest", guest), ("reopen", reopen)):
            if any(uid in items for items in canonical_containers(report).values()):
                errors.append("争抢物品还在共享容器中")
            owner = (run_dir / f"owner-{role}.txt").read_text()
            owners.append(owner)
            count = int((run_dir / f"pickup-{role}.txt").read_text())
            if owner not in sides:
                errors.append(role + " " + owner)
            elif count != int(owner == "guest"):
                errors.append(role + " 背包与检查点归属不符")
        if third and int((run_dir / "pickup-member2.txt").read_text()) != int(owners[0] == "member2"):
            errors.append("第三个拾取端背包与检查点归属不符")
        if owners[0] != owners[1]:
            errors.append("争抢物品的重开归属改变")
        if (run_dir / "handoff-loot").read_text() == "guest-lease":
            trace = (run_dir / "unity-guest.log").read_text(errors="replace")
            if "test hold granted: worlditem:" + uid not in trace or owners[0] != "guest":
                errors.append("客机持有拾取权限时未获得物品")
    except (OSError, ValueError, KeyError, TypeError) as exc:
        errors.append(f"换主拾取证据不完整 {exc}")
    return errors


def handoff_errors(run_dir: Path, guest: dict, reopen: dict | None,
                   interrupted: bool, *, check_server: bool = True) -> list[str]:
    errors = []
    client = (run_dir / "unity-guest.log").read_text(errors="replace")
    if "已接管持久世界协调者" not in client:
        errors.append("客机未确认接管")
    if check_server:
        trace = (run_dir / "server.log").read_text(errors="replace")
        if "协调者交接" not in trace:
            errors.append("服务器没有实际交接")
    move = guest.get("action_result", "").split(",")
    if len(move) != 3 or not all(move) or move[1] == move[2]:
        return errors + ["没有从源容器移动物品"]
    if interrupted:
        uid, charge = (run_dir / "handoff-cell.txt").read_text().strip().split("|")
        if "mutation 被拒绝" in client:
            errors.append("交接期间合法操作被拒绝")
    for role, report in (("guest", guest), ("reopen", reopen)):
        if not report or not report.get("ok"):
            errors.append(role + " 没有成功报告")
            continue
        owners = [box for box, items in canonical_containers(report).items() if move[0] in items]
        if owners != [move[2]]:
            errors.append(role + " 物品未唯一落入目标容器")
        if interrupted:
            cells = [x for x in report["energy"] if x["battery"] == uid]
            if len(cells) != 1 or abs(cells[0]["charge"] - float(charge)) > 0.01:
                errors.append(role + " 未保留交接期间的电池电量")
    return errors


def main() -> int:
    args = parse_args()
    persistent = args.scenario in PERSISTENT_SCENARIOS
    game_dir = Path(args.game_dir).expanduser()
    if plugin_processes_running() and not args.allow_running:
        print("检测到 SubnauticaZero 已在运行；先关闭旧实例，或传 --allow-running。", file=sys.stderr)
        return 2

    server_host = args.external_host or "127.0.0.1"
    port = args.port or (7888 if args.external_host else 0)
    run_dir = Path(tempfile.mkdtemp(prefix="bzm-e2e-"))
    if args.inject_module_gap:
        (run_dir / "inject-module-gap").touch()
    if args.race_loot:
        (run_dir / "race-loot").touch()
    if args.death_loss:
        (run_dir / "death-loss").touch()
    if args.build_vehicle:
        (run_dir / "build-vehicle").touch()
        if args.solo_launch:
            (run_dir / "solo-launch").touch()
    if args.third_picker:
        (run_dir / "third-picker").touch()
    if args.handoff_loot:
        (run_dir / "handoff-loot").write_text(args.handoff_loot)
    if args.interrupt_snapshot:
        (run_dir / "interrupt-snapshot").touch()
    if args.machine_animation:
        (run_dir / "machine-animation").touch()
    if args.native_ride:
        (run_dir / "native-ride").write_text(str(args.ride_seconds))
        if args.ride_rounds > 1:
            (run_dir / "ride-rounds").write_text(str(args.ride_rounds))
        if args.tilt_exit:
            (run_dir / "tilt-exit").touch()
        if args.return_leg:
            (run_dir / "return-leg").touch()
    if args.inject_stale_cabin:
        (run_dir / "inject-stale-cabin").touch()
    server_binary = run_dir / SERVER_BINARY_NAME
    server_process: subprocess.Popen[bytes] | None = None
    host_process: subprocess.Popen[bytes] | None = None
    guest_process: subprocess.Popen[bytes] | None = None
    third_process = None
    third_report = None
    third_result = run_dir / "result-member2.json"
    reopen_process: subprocess.Popen[bytes] | None = None
    four_player_bots: list[dict[str, Any]] | None = None
    plugin_target: Path | None = None
    plugin_backup: Path | None = None
    anonymous_profiles = [
        game_dir / "BepInEx" / "config"
        / f"bzm-identity-bzm-e2e-{os.getpid()}-{role}.json"
        for role in ("host", "guest", "member2")
    ]
    new_game_slot_baseline = (
        snapshot_new_game_slots(game_dir)
        if args.scenario == "persistent-newgame" and not args.allow_running
        else set()
    )

    try:
        if not args.skip_build:
            if not args.external_host:
                run_checked(["go", "build", "-o", str(server_binary), "./cmd/bzm-server"], SERVER_DIR)
            build_plugin(e2e=True)
        elif not args.external_host:
            built_server = SERVER_DIR / SERVER_BINARY_NAME
            if not built_server.exists():
                raise RuntimeError(
                    f"--skip-build 需要先构建 server-go/{SERVER_BINARY_NAME}")
            shutil.copy2(built_server, server_binary)
        if not PLUGIN_BUILT.exists():
            raise RuntimeError(f"找不到插件构建产物 {PLUGIN_BUILT}")

        plugin_target, plugin_backup = install_plugin(game_dir, run_dir)
        if args.external_host:
            wait_port(server_host, port, timeout=15.0)
            print(f"使用外部服务器：{server_host}:{port}", flush=True)
        else:
            server_log = (run_dir / "server.log").open("wb")
            server_network = "both" if args.transport == "kcp" else "tcp"
            port = choose_port(port, udp=server_network == "both")
            server_command = [
                str(server_binary), "-port", str(port),
                "-net", server_network,
            ]
            world_root = run_dir / "worlds"
            if persistent:
                world_root.mkdir()
                server_command.extend(["-world-root", str(world_root)])
            server_process = subprocess.Popen(
                server_command,
                cwd=run_dir,
                stdout=server_log,
                stderr=subprocess.STDOUT,
                **popen_kwargs(),
            )
            server_process._bzm_log_file = server_log  # type: ignore[attr-defined]
            wait_port(server_host, port)

        if args.role_only:
            if args.role_only == "guest":
                if not args.world_id:
                    raise RuntimeError("跨机器 guest 需要 --world-id")
                (run_dir / "world.txt").write_text(
                    args.world_id.strip(), encoding="utf-8")
            role_process = launch_game(
                game_dir, run_dir, args.role_only, args, server_host, port)
            if args.role_only == "host":
                host_process = role_process
                world_file = run_dir / (
                    "world.txt" if persistent else "room.txt")
                deadline = time.monotonic() + 180.0
                while time.monotonic() < deadline and not world_file.exists():
                    if role_process.poll() is not None:
                        raise RuntimeError("host 游戏进程提前退出")
                    time.sleep(0.5)
                if world_file.exists():
                    print(
                        f"跨机器标识：{world_file.read_text().strip()}",
                        flush=True,
                    )
            else:
                guest_process = role_process
            result_path = run_dir / f"result-{args.role_only}.json"
            deadline = time.monotonic() + args.timeout + 60.0
            while time.monotonic() < deadline and not result_path.exists():
                if role_process.poll() is not None:
                    raise RuntimeError(f"{args.role_only} 游戏进程提前退出")
                time.sleep(0.5)
            preserve_bepinex_log(game_dir, run_dir, args.role_only)
            report = read_json(result_path)
            summary = {
                "ok": bool(report and report.get("ok")),
                "scenario": args.scenario,
                "role": args.role_only,
                "server": f"{server_host}:{port}",
                "transport": args.transport,
                "report": report,
                "run_dir": str(run_dir),
            }
            (run_dir / "summary.json").write_text(
                json.dumps(summary, ensure_ascii=False, indent=2),
                encoding="utf-8",
            )
            print(f"结果：{'通过' if summary['ok'] else '失败'}")
            print(f"报告：{run_dir / 'summary.json'}")
            return 0 if summary["ok"] else 1

        host_process = launch_game(game_dir, run_dir, "host", args, server_host, port)
        room_file = run_dir / ("world.txt" if persistent else "room.txt")
        host_ready = run_dir / "ready-host.txt"
        host_warmup_until = 0.0
        deadline = time.monotonic() + min(args.timeout, 180.0)
        while time.monotonic() < deadline:
            ready = room_file.exists() and (
                not persistent or host_ready.exists())
            if ready and persistent and host_warmup_until == 0.0:
                # Keep the first Unity instance foreground briefly after the
                # restore handshake so its scene streaming can finish before
                # the guest takes focus.
                host_warmup_until = time.monotonic() + 15.0
                print("host 已恢复，等待场景流式加载完成…", flush=True)
            if ready and (not persistent
                          or time.monotonic() >= host_warmup_until):
                break
            if host_process.poll() is not None:
                raise RuntimeError("房主游戏进程提前退出")
            time.sleep(0.5)
        if not room_file.exists() or (
            persistent and not host_ready.exists()
        ):
            raise RuntimeError("等待房主准备世界超时")
        preserve_bepinex_log(game_dir, run_dir, "host")
        print(f"房主已建房：{room_file.read_text().strip()}", flush=True)

        guest_process = launch_game(
            game_dir, run_dir, "guest", args, server_host, port)
        if args.scenario == "persistent-four-players":
            guest_ready = run_dir / "ready-guest.txt"
            ready_deadline = time.monotonic() + args.timeout + 60.0
            while (
                time.monotonic() < ready_deadline
                and not guest_ready.exists()
            ):
                if guest_process.poll() is not None:
                    raise RuntimeError("四端场景的 guest 提前退出")
                time.sleep(0.5)
            if not guest_ready.exists():
                raise RuntimeError("等待 guest 进入世界以启动四端同场超时")
            four_player_bots = run_four_player_bots(
                port,
                (run_dir / "world.txt").read_text(
                    encoding="utf-8").strip(),
                run_dir,
            )
        if args.scenario == "persistent-handoff":
            guest_ready = run_dir / "ready-guest.txt"
            ready_deadline = time.monotonic() + args.timeout + 60.0
            while time.monotonic() < ready_deadline and not guest_ready.exists():
                if guest_process.poll() is not None:
                    raise RuntimeError("成员游戏进程提前退出")
                time.sleep(0.5)
            if not guest_ready.exists():
                raise RuntimeError("等待成员进入世界以测试协调者交接超时")
            if args.third_picker:
                preserve_bepinex_log(game_dir, run_dir, "guest")
                third_process = launch_game(game_dir, run_dir, "member2", args, server_host, port)
                deadline = time.monotonic() + args.timeout
                while not (run_dir / "ready-member2.txt").exists():
                    if third_process.poll() is not None or third_result.exists() or time.monotonic() >= deadline:
                        raise RuntimeError("第三个拾取端未能进入世界")
                    time.sleep(0.5)
            if args.interrupt_snapshot:
                deadline = time.monotonic() + args.settle + 30
                while time.monotonic() < deadline:
                    trace = (run_dir / "server.log").read_text(errors="replace")
                    if all("开始快照 " + tag in trace for tag in ("handoff-box", "handoff-cell")):
                        (run_dir / "barriers-ready").touch()
                        if args.third_picker and not (run_dir / "attempt-member2.txt").exists():
                            time.sleep(0.1)
                            continue
                        if all("/" + op + " 被快照屏障暂存" in trace
                               for op in ("CONT_TAKE", "CONT_MOVE", "ENERGY_SET")):
                            break
                    time.sleep(0.1)
                else:
                    raise RuntimeError("未观察到容器与电池同时暂存")
            stopped_at = time.monotonic()
            stop_process(host_process)
            host_process = None
            print("已终止原协调者，等待 guest 接管并发布权威基线", flush=True)
            if not args.external_host:
                # Allow five seconds beyond the gameplay heartbeat deadline for
                # process teardown, checkpointing and delivery to Unity.
                while time.monotonic() - stopped_at < 25:
                    if "已接管持久世界协调者" in (run_dir / "unity-guest.log").read_text(errors="replace"):
                        elapsed = time.monotonic() - stopped_at
                        (run_dir / "handoff-seconds.txt").write_text(f"{elapsed:.3f}")
                        break
                    time.sleep(0.1)
                else:
                    raise RuntimeError("房主进程终止后 25 秒内没有收到真实接管通知")
        host_result = run_dir / "result-host.json"
        guest_result = run_dir / "result-guest.json"
        deadline = time.monotonic() + args.timeout + 60.0
        next_status = 0.0
        takeover = args.scenario == "persistent-machine-takeover"
        takeover_guest_killed = False
        while time.monotonic() < deadline:
            if takeover and guest_result.exists() and not takeover_guest_killed:
                print("已取得制造机会话结果，强制断开 owner 验证接管", flush=True)
                stop_process(guest_process)
                guest_process = None
                takeover_guest_killed = True
            results_ready = (
                host_result.exists() and takeover_guest_killed
                if takeover else
                guest_result.exists() and (
                    args.scenario == "persistent-handoff"
                    or host_result.exists())
            )
            if third_process is not None and not third_result.exists():
                if third_process.poll() is not None:
                    raise RuntimeError("第三个拾取端提前退出")
                results_ready = False
            if results_ready:
                break
            if host_process is not None and host_process.poll() is not None and not host_result.exists():
                raise RuntimeError("房主游戏进程提前退出")
            if guest_process is not None and guest_process.poll() is not None and not guest_result.exists():
                raise RuntimeError("成员游戏进程提前退出")
            if time.monotonic() >= next_status:
                states = [
                    f"host={host_result.exists()}",
                    f"guest={guest_result.exists()}",
                ]
                if takeover:
                    states.append(f"guest_killed={takeover_guest_killed}")
                print("等待结果：" + " ".join(states), flush=True)
                next_status = time.monotonic() + 10.0
            time.sleep(0.5)

        host_report = read_json(host_result)
        guest_report = read_json(guest_result)
        reopen_report = None
        parking_errors = []
        if persistent and guest_report and (
            args.scenario == "persistent-handoff" or host_report
        ):
            if third_process is not None:
                third_report = read_json(third_result)
                preserve_bepinex_log(game_dir, run_dir, "member2")
                stop_process(third_process)
                third_process = None
            # Stop both clients, restart the durable server on the same root,
            # then launch one fresh Unity process to verify actual restoration.
            if not args.third_picker:
                preserve_bepinex_log(game_dir, run_dir, "guest")
            stop_process(guest_process)
            guest_process = None
            if host_process is not None:
                stop_process(host_process)
                host_process = None
            if args.kill_server:
                kill_process(server_process)
            else:
                stop_process(server_process)
            server_process = None
            wait_port_closed(server_host, port)
            if args.handoff_loot:
                record_loot_checkpoint(run_dir, "guest", guest_report, third_report)

            if args.scenario == "persistent-seatruck-ride" and not args.kill_server:
                checkpoints = sorted(world_root.glob("*/checkpoints/checkpoint-*.json"))
                parking_errors = (compare_parked_checkpoint(
                    run_dir / "ride-parked.txt", checkpoints[-1])
                    if checkpoints else ["海蛟号停机后没有生成检查点"])
            if args.tilt_exit:
                parking_errors.extend(check_exit_checkpoint(run_dir, guest_report["identity"], "guest"))
            restart_log = (run_dir / "server-restart.log").open("wb")
            server_process = subprocess.Popen(
                server_command,
                cwd=run_dir,
                stdout=restart_log,
                stderr=subprocess.STDOUT,
                **popen_kwargs(),
            )
            server_process._bzm_log_file = restart_log  # type: ignore[attr-defined]
            wait_port(server_host, port)
            if server_process.poll() is not None:
                raise RuntimeError(
                    f"重启后的服务器提前退出；见 {run_dir / 'server-restart.log'}")
            reopen_process = launch_game(
                game_dir, run_dir, "reopen", args, server_host, port)
            reopen_result = run_dir / "result-reopen.json"
            reopen_deadline = time.monotonic() + args.timeout + 60.0
            while time.monotonic() < reopen_deadline:
                if reopen_result.exists():
                    break
                if reopen_process.poll() is not None:
                    raise RuntimeError("重启后的 Unity 实例提前退出")
                time.sleep(0.5)
            reopen_report = read_json(reopen_result)
            preserve_bepinex_log(game_dir, run_dir, "reopen")
            stop_process(reopen_process)
            reopen_process = None
            if args.handoff_loot or args.tilt_exit:
                stop_process(server_process)
                server_process = None
                wait_port_closed(server_host, port)
                if args.tilt_exit:
                    parking_errors.extend(check_exit_checkpoint(run_dir, guest_report["identity"], "reopen"))
                    if not reopen_report or reopen_report.get("identity") != guest_report["identity"]:
                        parking_errors.append("车旁恢复未复用客机身份")
                else:
                    record_loot_checkpoint(run_dir, "reopen", guest_report, third_report)

        if guest_report is None or (
            host_report is None and args.scenario != "persistent-handoff"
        ):
            errors = ["等待游戏内结果超时"]
        else:
            errors = []
            if args.scenario == "persistent-handoff":
                errors.extend(handoff_errors(
                    run_dir, guest_report, reopen_report, args.interrupt_snapshot,
                    check_server=not args.external_host))
                if args.handoff_loot:
                    errors.extend(handoff_loot_errors(run_dir, guest_report, reopen_report, third_report))
            else:
                errors.extend(compare_reports(
                    host_report,
                    guest_report,
                    compare_runtime_state=not persistent,
                    compare_energy=(
                        args.scenario not in {
                            "persistent-seatruck-passenger",
                            "persistent-conditional-base",
                        }),
                    compare_containers=(
                        args.scenario not in {
                            "persistent-machine-conflict",
                            "persistent-machine-takeover",
                        }),
                ))
            if persistent:
                if args.scenario == "persistent-newgame" and not host_report.get("action_result"):
                    errors.append("新游戏导出的 World 没有执行真实 runtime 状态变更")
                if args.scenario == "persistent-conflict":
                    errors.extend(check_conflict_trace(run_dir))
                    if int(host_report.get("lease_denials", 0)) != 0:
                        errors.append("host 持有时不应收到 lease denial")
                    if int(guest_report.get("lease_denials", 0)) < 1:
                        errors.append("guest 没有触发真实 LEASE_DENIED 重同步")
                    if not host_report.get("action_result"):
                        errors.append("host 没有成功持有真实容器租约")
                if reopen_report is None:
                    errors.append("重启后 Unity 实例没有写出 result-reopen.json")
                else:
                    # A fresh session is allowed to advance clock while the
                    # save loads; compare durable object/progress state here.
                    errors.extend(compare_reports(
                        guest_report,
                        reopen_report,
                        reopen_dir=run_dir,
                        compare_time=False,
                        compare_runtime_state=False,
                        compare_energy=(
                            args.scenario not in {
                                "persistent-seatruck-passenger",
                                "persistent-conditional-base",
                            }),
                        # These scenarios isolate their requested capability
                        # from native filtration output covered by GAM-08.
                        compare_containers=(
                            args.scenario not in {
                                "persistent-seatruck",
                                "persistent-machine-conflict",
                                "persistent-machine-takeover",
                            "persistent-machine-runtime",
                            }),
                    ))
                    if guest_report.get("world_id") != reopen_report.get("world_id"):
                        errors.append("重启前后 world_id 不一致")
                    if args.scenario == "persistent-ai":
                        errors.extend(compare_simulation_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-attack":
                        errors.extend(compare_attack_acceptance(
                            host_report, guest_report))
                        for role in ("host", "guest"):
                            log_path = run_dir / f"bepinex-{role}.log"
                            log_text = (
                                log_path.read_text(encoding="utf-8", errors="replace")
                                if log_path.exists() else ""
                            )
                            if "BZM: Harmony Trigger 钩子已挂" not in log_text:
                                errors.append(f"{role} BepInEx 日志缺少 Harmony 挂载确认")
                            if "Patching exception" in log_text:
                                errors.append(f"{role} BepInEx 日志包含 Patching exception")
                    if args.scenario == "persistent-attack-missing":
                        errors.extend(compare_attack_missing_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-seatruck":
                        errors.extend(compare_seatruck_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-seatruck-fault":
                        errors.extend(compare_seatruck_fault_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-seatruck-passenger":
                        errors.extend(compare_seatruck_passenger_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-seatruck-ride":
                        errors.extend(parking_errors)
                        errors.extend(compare_ride_events(args, run_dir, world_root))
                        if args.native_ride:
                            reports = list(run_dir.glob("ride-*-report-*.txt"))
                            if (not (run_dir / "native-exit.txt").exists()
                                    or not (run_dir / "native-reentry.txt").exists()
                                    or not (run_dir / "native-respawn.txt").exists() or len(reports) != 4 * args.ride_rounds
                                    or any("native=True" not in f.read_text() for f in reports)):
                                errors.append("原生驾驶、走动或出舱未完成")
                        late = run_dir / "late-guest.txt"
                        row = late.read_text() if late.exists() else ""
                        match = re.match(r"inside=True distance=([0-9.]+) bed=([0-9.]+)", row)
                        protection = re.search(r"held=(\d+) fallSpeed=([0-9.]+)", row)
                        if args.inject_stale_cabin and (not protection or int(protection[1]) < 1
                                                        or float(protection[2]) > 0.5):
                            errors.append("出生前未阻止角色下坠 " + row)
                        if args.inject_stale_cabin and not (run_dir / "stale-cabin.txt").exists():
                            errors.append("迟加入错位注入未执行")
                        if (not match or float(match[1]) > 32 or float(match[2]) > 2
                                or "underwater=False" not in row):
                            errors.append("客机迟加入未在海蛟号复活点落地 " + row)
                        for report in (host_report, guest_report, reopen_report):
                            if report.get("action_result") != "rode-and-drove":
                                errors.append(f"{report.get('role')} 未完成乘车和换驾")
                    if args.scenario == "persistent-vehicle-entry":
                        errors.extend(compare_vehicle_entry_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-idle-physics":
                        errors.extend(compare_idle_physics_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario in {
                        "persistent-world",
                        "persistent-newgame",
                    }:
                        errors.extend(compare_spawn_acceptance(
                            host_report, guest_report, reopen_report))
                        for role, sample in (("guest", guest_report), ("reopen", reopen_report)):
                            if not (sample and sample.get("runtime") and host_report.get("runtime")):
                                errors.append(f"{role} 缺少进度快照")
                                continue
                            errors.extend(f"{role} {error}" for error in compare_runtime(
                                host_report, sample, compare_time=False))
                    if args.scenario == "persistent-world":
                        for role, report in (
                            ("host", host_report),
                            ("guest", guest_report),
                            ("reopen", reopen_report),
                        ):
                            drift = float(
                                (report or {}).get("vehicle_idle_drift", 0.0))
                            if drift > 0.5:
                                errors.append(
                                    f"{role} 无人载具在静置期间漂移 {drift:.2f} 米")
                    if args.scenario == "persistent-conditional-base":
                        errors.extend(compare_conditional_base_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-control-room":
                        errors.extend(compare_control_room_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-machines":
                        if args.machine_animation:
                            errors.extend(machine_animation_errors(run_dir))
                        errors.extend(compare_machine_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario in {
                        "persistent-machine-conflict",
                        "persistent-machine-takeover",
                    }:
                        errors.extend(compare_machine_takeover_acceptance(
                            args.scenario, host_report, guest_report,
                            reopen_report))
                    if args.scenario == "persistent-machine-runtime":
                        errors.extend(compare_machine_runtime_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-resync-storm":
                        errors.extend(compare_resync_storm_acceptance(
                            guest_report))
                    if args.scenario == "persistent-machine-complete":
                        errors.extend(compare_machine_complete_acceptance(
                            host_report, guest_report, reopen_report))
                    if args.scenario == "persistent-four-players":
                        errors.extend(compare_four_player_acceptance(
                            host_report, guest_report, reopen_report,
                            four_player_bots))
            if args.anonymous_identities:
                for report_name, report in (
                    ("host", host_report),
                    ("guest", guest_report),
                    ("reopen", reopen_report),
                ):
                    if report is None:
                        continue
                    identity = str(report.get("identity", ""))
                    if not re.fullmatch(r"anon:[0-9a-f]{32}", identity):
                        errors.append(f"{report_name} 未使用规范匿名身份: {identity!r}")
                    if report.get("identity_source") != "local":
                        errors.append(
                            f"{report_name} 身份来源不是本机匿名: "
                            f"{report.get('identity_source')!r}"
                        )
                    if report.get("identity_outcome") != (
                        "Loaded" if report_name == "reopen" else "Created"
                    ):
                        errors.append(
                            f"{report_name} 匿名文件结果异常: "
                            f"{report.get('identity_outcome')!r}"
                        )
                if host_report and guest_report:
                    if host_report.get("identity") == guest_report.get("identity"):
                        errors.append("host/guest 匿名 profile 发生了身份碰撞")
                if guest_report and reopen_report:
                    if guest_report.get("identity") != reopen_report.get("identity"):
                        errors.append("reopen 没有复用 guest 的匿名身份")

        summary = {
            "ok": not errors,
            "errors": errors,
            "scenario": args.scenario,
            "actor": args.actor,
            "port": port,
            "server_host": server_host,
            "transport": args.transport,
            "external_server": bool(args.external_host),
            "anonymous_identities": bool(args.anonymous_identities),
            "slot": args.slot,
            "run_dir": str(run_dir),
            "host": host_report,
            "guest": guest_report,
            "member2": third_report,
            "reopen": reopen_report,
            "four_player_bots": four_player_bots,
        }
        if args.native_ride and args.transport == "kcp":
            summary["motion_latency"] = motion_latency(run_dir)
        (run_dir / "summary.json").write_text(
            json.dumps(summary, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
        )

        print("\n结果：" + ("通过" if not errors else "失败"))
        for error in errors:
            print(" -", error)
        print("报告：" + str(run_dir / "summary.json"))
        if errors:
            names = ["game-host.log", "game-guest.log"]
            if not args.external_host:
                names.insert(0, "server.log")
            for name in names:
                content = tail(run_dir / name)
                if content:
                    print(f"\n--- {name} ---\n{content}")
            return 1
        return 0
    finally:
        stop_process(reopen_process)
        stop_process(third_process)
        stop_process(guest_process)
        stop_process(host_process)
        stop_process(server_process)
        removed_new_game_slots = (
            cleanup_created_new_game_slots(
                game_dir, new_game_slot_baseline)
            if args.scenario == "persistent-newgame"
            and not args.allow_running
            else 0
        )
        removed_saves = cleanup_stale_process_saves(game_dir)
        if removed_new_game_slots:
            print(
                f"已清理 {removed_new_game_slots} 个本轮新游戏测试生成的临时存档",
                flush=True,
            )
        if removed_saves:
            print(f"已清理 {removed_saves} 个已退出 PID 的临时测试存档", flush=True)
        if plugin_target is not None:
            restore_plugin(plugin_target, plugin_backup, args.keep_plugin)
        for profile_file in anonymous_profiles:
            try:
                if profile_file.exists():
                    profile_file.unlink()
                for backup in profile_file.parent.glob(profile_file.name + ".corrupt-*"):
                    backup.unlink()
            except OSError:
                pass


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except KeyboardInterrupt:
        print("\n已中断；游戏进程和临时插件会由清理逻辑恢复。", file=sys.stderr)
        raise SystemExit(130)
