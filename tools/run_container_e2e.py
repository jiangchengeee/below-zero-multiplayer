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
import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any


REPO = Path(__file__).resolve().parent.parent
PLUGIN_PROJECT = REPO / "src" / "BelowZeroMultiplayer" / "BelowZeroMultiplayer.csproj"
PLUGIN_BUILT = REPO / "src" / "BelowZeroMultiplayer" / "bin" / "Release" / "BelowZeroMultiplayer.dll"
SERVER_DIR = REPO / "server-go"


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--scenario", choices=["snapshot", "move", "battery"], default="snapshot")
    parser.add_argument("--actor", choices=["host", "guest"], default="guest")
    parser.add_argument("--slot", default="slot0000", help="测试存档槽位（房主读取）")
    parser.add_argument("--port", type=int, default=0, help="0 = 自动选择空闲端口")
    parser.add_argument("--timeout", type=float, default=900.0, help="等待两份结果的秒数")
    parser.add_argument("--settle", type=float, default=6.0, help="双方进世界后的静置秒数")
    parser.add_argument("--after-action", type=float, default=4.0)
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--keep-plugin", action="store_true")
    parser.add_argument("--allow-running", action="store_true")
    parser.add_argument(
        "--external-host", default="",
        help="使用已部署服务器而不是启动本地服务器，例如 8.148.11.139")
    parser.add_argument(
        "--game-dir",
        default=str(Path.home() / "Library/Application Support/Steam/steamapps/common/SubnauticaZero"),
    )
    return parser.parse_args()


def choose_port(requested: int) -> int:
    if requested:
        return requested
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def wait_port(host: str, port: int, timeout: float = 8.0) -> None:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with socket.create_connection((host, port), timeout=1.0):
                return
        except OSError:
            time.sleep(0.1)
    raise RuntimeError(f"服务器 {host}:{port} 无法连接")


def run_checked(command: list[str], cwd: Path) -> None:
    print("+", " ".join(command), flush=True)
    subprocess.run(command, cwd=cwd, check=True)


def plugin_processes_running() -> bool:
    try:
        result = subprocess.run(
            ["pgrep", "-f", "Subnautica Below Zero"],
            capture_output=True,
            text=True,
            check=False,
        )
        return result.returncode == 0 and bool(result.stdout.strip())
    except OSError:
        return False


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
    run_script = game_dir / "run_bepinex.sh"
    if not run_script.exists():
        raise RuntimeError(f"找不到 {run_script}")

    env = os.environ.copy()
    env.update({
        "BZM_E2E_ROLE": role,
        "BZM_E2E_DIR": str(run_dir),
        "BZM_E2E_SCENARIO": args.scenario,
        "BZM_E2E_ACTION": (
            args.scenario if args.scenario in {"move", "battery"} and args.actor == role
            else "none"
        ),
        "BZM_E2E_ACTOR": args.actor,
        "BZM_E2E_ROOM_NAME": "BZM E2E",
        "BZM_E2E_SLOT": args.slot,
        "BZM_E2E_SETTLE": str(args.settle),
        "BZM_E2E_AFTER_ACTION": str(args.after_action),
        "BZM_E2E_TIMEOUT": str(max(30.0, args.timeout - 20.0)),
        "BZM_E2E_SERVER_HOST": server_host,
        "BZM_E2E_SERVER_PORT": str(port),
    })
    stdout_path = run_dir / f"game-{role}.log"
    stdout_file = stdout_path.open("wb")
    process = subprocess.Popen(
        [
            str(run_script),
            "-screen-width", "960",
            "-screen-height", "600",
            "-screen-fullscreen", "0",
        ],
        cwd=game_dir,
        env=env,
        stdout=stdout_file,
        stderr=subprocess.STDOUT,
        start_new_session=True,
    )
    process._bzm_log_file = stdout_file  # type: ignore[attr-defined]
    print(f"启动 {role}: pid={process.pid} log={stdout_path}", flush=True)
    return process


def stop_process(process: subprocess.Popen[bytes] | None) -> None:
    if process is None:
        return
    if process.poll() is None:
        try:
            os.killpg(process.pid, signal.SIGTERM)
        except OSError:
            pass
        try:
            process.wait(timeout=8)
        except subprocess.TimeoutExpired:
            try:
                os.killpg(process.pid, signal.SIGKILL)
            except OSError:
                pass
    log_file = getattr(process, "_bzm_log_file", None)
    if log_file is not None:
        log_file.close()


def read_json(path: Path) -> dict[str, Any] | None:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return None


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


def compare_reports(host: dict[str, Any], guest: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if not host.get("ok"):
        errors.append(f"host 失败：{host.get('error')}")
    if not guest.get("ok"):
        errors.append(f"guest 失败：{guest.get('error')}")
    if host.get("room_id") != guest.get("room_id"):
        errors.append("双方 room_id 不同")

    host_state = canonical_containers(host)
    guest_state = canonical_containers(guest)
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
    return errors


def tail(path: Path, lines: int = 60) -> str:
    try:
        content = path.read_text(encoding="utf-8", errors="replace").splitlines()
        return "\n".join(content[-lines:])
    except OSError:
        return ""


def main() -> int:
    args = parse_args()
    game_dir = Path(args.game_dir).expanduser()
    if plugin_processes_running() and not args.allow_running:
        print("检测到 SubnauticaZero 已在运行；先关闭旧实例，或传 --allow-running。", file=sys.stderr)
        return 2

    server_host = args.external_host or "127.0.0.1"
    port = args.port or (7888 if args.external_host else 0)
    port = choose_port(port)
    run_dir = Path(tempfile.mkdtemp(prefix="bzm-e2e-"))
    server_binary = run_dir / "bzm-server"
    server_process: subprocess.Popen[bytes] | None = None
    host_process: subprocess.Popen[bytes] | None = None
    guest_process: subprocess.Popen[bytes] | None = None
    plugin_target: Path | None = None
    plugin_backup: Path | None = None

    try:
        if not args.skip_build:
            if not args.external_host:
                run_checked(["go", "build", "-o", str(server_binary), "./cmd/bzm-server"], SERVER_DIR)
            run_checked(["dotnet", "build", "-c", "Release"], PLUGIN_PROJECT.parent)
        elif not args.external_host:
            built_server = SERVER_DIR / "bzm-server"
            if not built_server.exists():
                raise RuntimeError("--skip-build 需要先构建 server-go/bzm-server")
            shutil.copy2(built_server, server_binary)
        if not PLUGIN_BUILT.exists():
            raise RuntimeError(f"找不到插件构建产物 {PLUGIN_BUILT}")

        plugin_target, plugin_backup = install_plugin(game_dir, run_dir)
        if args.external_host:
            wait_port(server_host, port, timeout=15.0)
            print(f"使用外部服务器：{server_host}:{port}", flush=True)
        else:
            server_log = (run_dir / "server.log").open("wb")
            server_process = subprocess.Popen(
                [str(server_binary), "-port", str(port), "-net", "tcp"],
                cwd=run_dir,
                stdout=server_log,
                stderr=subprocess.STDOUT,
            )
            wait_port(server_host, port)

        host_process = launch_game(game_dir, run_dir, "host", args, server_host, port)
        room_file = run_dir / "room.txt"
        deadline = time.monotonic() + min(args.timeout, 180.0)
        while time.monotonic() < deadline and not room_file.exists():
            if host_process.poll() is not None:
                raise RuntimeError("房主游戏进程提前退出")
            time.sleep(0.5)
        if not room_file.exists():
            raise RuntimeError("等待房主建房超时")
        print(f"房主已建房：{room_file.read_text().strip()}", flush=True)

        guest_process = launch_game(game_dir, run_dir, "guest", args, server_host, port)
        host_result = run_dir / "result-host.json"
        guest_result = run_dir / "result-guest.json"
        deadline = time.monotonic() + args.timeout + 60.0
        next_status = 0.0
        while time.monotonic() < deadline:
            if host_result.exists() and guest_result.exists():
                break
            if host_process.poll() is not None and not host_result.exists():
                raise RuntimeError("房主游戏进程提前退出")
            if guest_process.poll() is not None and not guest_result.exists():
                raise RuntimeError("成员游戏进程提前退出")
            if time.monotonic() >= next_status:
                states = [
                    f"host={host_result.exists()}",
                    f"guest={guest_result.exists()}",
                ]
                print("等待结果：" + " ".join(states), flush=True)
                next_status = time.monotonic() + 10.0
            time.sleep(0.5)

        host_report = read_json(host_result)
        guest_report = read_json(guest_result)
        if host_report is None or guest_report is None:
            errors = ["等待游戏内结果超时"]
        else:
            errors = compare_reports(host_report, guest_report)

        summary = {
            "ok": not errors,
            "errors": errors,
            "scenario": args.scenario,
            "actor": args.actor,
            "port": port,
            "server_host": server_host,
            "external_server": bool(args.external_host),
            "slot": args.slot,
            "run_dir": str(run_dir),
            "host": host_report,
            "guest": guest_report,
        }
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
        stop_process(guest_process)
        stop_process(host_process)
        stop_process(server_process)
        if plugin_target is not None:
            restore_plugin(plugin_target, plugin_backup, args.keep_plugin)


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except KeyboardInterrupt:
        print("\n已中断；游戏进程和临时插件会由清理逻辑恢复。", file=sys.stderr)
        raise SystemExit(130)
