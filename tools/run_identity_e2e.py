#!/usr/bin/env python3
"""Real Unity acceptance for the local anonymous identity lifecycle.

The test-only BZM_E2E_DISABLE_STEAM switch stubs only the Steam provider. All
production code still chooses the identity, loads/writes the JSON file and
connects through the normal Net/HELLO path.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any

from run_container_e2e import (
    IS_WINDOWS,
    PLUGIN_BUILT,
    SERVER_DIR,
    WindowsGameProcess,
    default_game_dir,
    install_plugin,
    list_game_pids,
    plugin_processes_running,
    popen_kwargs,
    restore_plugin,
    run_checked,
    stop_process,
    tail,
    wait_port,
)
from plugin_build import build_plugin


REPO = Path(__file__).resolve().parent.parent
ANONYMOUS_ID = re.compile(r"^anon:[0-9a-f]{32}$")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--allow-running", action="store_true")
    parser.add_argument("--timeout", type=float, default=90.0)
    parser.add_argument(
        "--game-dir",
        default=str(default_game_dir()),
    )
    return parser.parse_args()


def choose_port() -> int:
    import socket

    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def launch_game(
    game_dir: Path,
    run_dir: Path,
    label: str,
    port: int,
    timeout: float,
    profile: str = "",
) -> subprocess.Popen[bytes]:
    role_dir = run_dir / label
    role_dir.mkdir(parents=True)
    env = os.environ.copy()
    env.pop("BZM_E2E_IDENTITY", None)
    env.update(
        {
            "BZM_E2E_ROLE": "identity",
            "BZM_E2E_DIR": str(role_dir),
            "BZM_E2E_SCENARIO": "identity",
            "BZM_E2E_ACTION": "none",
            "BZM_E2E_TIMEOUT": str(timeout),
            "BZM_E2E_SERVER_HOST": "127.0.0.1",
            "BZM_E2E_SERVER_PORT": str(port),
            "BZM_E2E_DISABLE_STEAM": "1",
        }
    )
    if profile:
        env["BZM_PROFILE"] = profile
    else:
        env.pop("BZM_PROFILE", None)

    log_path = role_dir / "game.log"
    log_file = log_path.open("wb")
    command = [
        str(game_dir / (
            "SubnauticaZero.exe" if IS_WINDOWS else "run_bepinex.sh"
        )),
        "-screen-width",
        "960",
        "-screen-height",
        "600",
        "-screen-fullscreen",
        "0",
    ]
    if IS_WINDOWS:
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
        stdin=subprocess.DEVNULL,
        stdout=log_file,
        stderr=subprocess.STDOUT,
        **popen_kwargs(),
    )
    process._bzm_log_file = log_file  # type: ignore[attr-defined]
    process._bzm_result = role_dir / "result-identity.json"  # type: ignore[attr-defined]
    process._bzm_log_path = log_path  # type: ignore[attr-defined]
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
            log_file.close()
            raise RuntimeError(f"{label} 的实际 Unity 游戏进程没有出现")
        log_file.close()
        tracked = WindowsGameProcess(real_pid, log_file)
        tracked._bzm_result = role_dir / "result-identity.json"  # type: ignore[attr-defined]
        tracked._bzm_log_path = log_path  # type: ignore[attr-defined]
        process = tracked
    print(f"启动 {label} pid={process.pid}", flush=True)
    return process


def wait_result(
    process: subprocess.Popen[bytes], timeout: float
) -> dict[str, Any]:
    result_path: Path = process._bzm_result  # type: ignore[attr-defined]
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result_path.exists():
            return json.loads(result_path.read_text(encoding="utf-8"))
        if process.poll() is not None:
            raise RuntimeError(f"游戏提前退出：{process._bzm_log_path}")  # type: ignore[attr-defined]
        time.sleep(0.25)
    raise RuntimeError(f"等待身份结果超时：{process._bzm_log_path}")  # type: ignore[attr-defined]


def assert_identity(
    report: dict[str, Any],
    outcome: str,
    expected_file: Path,
    expected_identity: str = "",
) -> str:
    errors: list[str] = []
    if not report.get("ok"):
        errors.append(f"report.ok=false error={report.get('error')}")
    identity = report.get("identity", "")
    if not ANONYMOUS_ID.fullmatch(identity):
        errors.append(f"identity 格式错误：{identity!r}")
    if report.get("identity_source") != "local":
        errors.append(f"identity_source={report.get('identity_source')!r}")
    if report.get("identity_outcome") != outcome:
        errors.append(f"identity_outcome={report.get('identity_outcome')!r}, want {outcome}")
    reported_file = Path(report.get("identity_file", ""))
    if reported_file != expected_file:
        errors.append(f"identity_file={reported_file}, want {expected_file}")
    if expected_identity and identity != expected_identity:
        errors.append(f"identity={identity}, want {expected_identity}")
    if report.get("display_name") != "Explorer-" + identity[-4:].upper():
        errors.append(f"display_name={report.get('display_name')!r}")
    if int(report.get("player_id", 0)) <= 0:
        errors.append("没有完成 HELLO/WELCOME")
    if errors:
        raise RuntimeError("; ".join(errors))
    return identity


def read_identity_file(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


def main() -> int:
    args = parse_args()
    game_dir = Path(args.game_dir).expanduser()
    if plugin_processes_running() and not args.allow_running:
        print("检测到 SubnauticaZero 已在运行；先关闭旧实例。", file=sys.stderr)
        return 2

    run_dir = Path(tempfile.mkdtemp(prefix="bzm-identity-e2e-"))
    config_dir = game_dir / "BepInEx" / "config"
    default_file = config_dir / "bzm-identity.json"
    profile_file = config_dir / "bzm-identity-player2.json"
    test_targets = (default_file, profile_file)
    preexisting_artifacts = set(config_dir.glob("bzm-identity*.json*"))
    backups: dict[Path, Path] = {}
    for target in test_targets:
        if target.exists():
            backup = run_dir / ("before-" + target.name)
            shutil.copy2(target, backup)
            backups[target] = backup
            target.unlink()

    server_process: subprocess.Popen[bytes] | None = None
    game_process: subprocess.Popen[bytes] | None = None
    plugin_target: Path | None = None
    plugin_backup: Path | None = None
    reports: dict[str, Any] = {}
    try:
        if not args.skip_build:
            server_binary = run_dir / (
                "bzm-server.exe" if IS_WINDOWS else "bzm-server"
            )
            run_checked(["go", "build", "-o", str(server_binary), "./cmd/bzm-server"],
                        SERVER_DIR)
            build_plugin(e2e=True)
        else:
            server_binary = run_dir / (
                "bzm-server.exe" if IS_WINDOWS else "bzm-server"
            )
            built_server = SERVER_DIR / (
                "bzm-server.exe" if IS_WINDOWS else "bzm-server"
            )
            if not built_server.exists():
                raise RuntimeError("--skip-build 需要先构建 server-go/bzm-server")
            shutil.copy2(built_server, server_binary)
        if not PLUGIN_BUILT.exists():
            raise RuntimeError(f"找不到插件构建产物 {PLUGIN_BUILT}")

        plugin_target, plugin_backup = install_plugin(game_dir, run_dir)
        port = choose_port()
        server_log = (run_dir / "server.log").open("wb")
        server_process = subprocess.Popen(
            [str(server_binary), "-port", str(port), "-net", "tcp"],
            cwd=run_dir,
            stdout=server_log,
            stderr=subprocess.STDOUT,
            **popen_kwargs(),
        )
        server_process._bzm_log_file = server_log  # type: ignore[attr-defined]
        wait_port("127.0.0.1", port)

        def run_case(label: str, profile: str = "") -> dict[str, Any]:
            nonlocal game_process
            game_process = launch_game(
                game_dir, run_dir, label, port, args.timeout, profile)
            try:
                report = wait_result(game_process, args.timeout)
            except Exception:
                log = game_process._bzm_log_path  # type: ignore[attr-defined]
                print(tail(log, 80), file=sys.stderr)
                raise
            finally:
                stop_process(game_process)
                game_process = None
            reports[label] = report
            return report

        first = run_case("create")
        first_id = assert_identity(first, "Created", default_file)
        first_bytes = default_file.read_bytes()
        first_file = read_identity_file(default_file)
        if first_file.get("identity") != first_id or first_file.get("version") != 1:
            raise RuntimeError(f"首次身份文件不匹配：{first_file}")

        loaded = run_case("reload")
        assert_identity(loaded, "Loaded", default_file, first_id)
        if default_file.read_bytes() != first_bytes:
            raise RuntimeError("重启加载后身份文件字节发生变化")

        profile = run_case("profile", "player2")
        profile_id = assert_identity(profile, "Created", profile_file)
        if profile_id == first_id:
            raise RuntimeError("player2 profile 复用了默认 profile 的身份")
        if default_file.read_bytes() != first_bytes:
            raise RuntimeError("player2 启动修改了默认 profile 文件")

        corrupt_contents = "{not valid json"
        default_file.write_text(corrupt_contents, encoding="utf-8")
        recovered = run_case("recover")
        recovered_id = assert_identity(
            recovered, "RecoveredFromCorruption", default_file)
        corrupt_backups = sorted(config_dir.glob(default_file.name + ".corrupt-*"))
        if len(corrupt_backups) != 1:
            raise RuntimeError(f"损坏备份数量异常：{corrupt_backups}")
        if corrupt_backups[0].read_text(encoding="utf-8") != corrupt_contents:
            raise RuntimeError("损坏备份内容与原文件不一致")
        if recovered_id == first_id:
            raise RuntimeError("损坏恢复不应复用旧身份")

        default_file.unlink()
        recreated = run_case("delete-create")
        deleted_id = assert_identity(recreated, "Created", default_file)
        if deleted_id == recovered_id:
            raise RuntimeError("删除身份文件后仍生成了相同身份")

        summary = {
            "ok": True,
            "run_dir": str(run_dir),
            "first_identity": first_id,
            "profile_identity": profile_id,
            "recovered_identity": recovered_id,
            "deleted_identity": deleted_id,
            "reports": reports,
        }
        (run_dir / "summary.json").write_text(
            json.dumps(summary, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
        )
        print(json.dumps(summary, ensure_ascii=False, indent=2))
        return 0
    finally:
        stop_process(game_process)
        stop_process(server_process)
        if plugin_target is not None:
            restore_plugin(plugin_target, plugin_backup, False)

        # Remove only artifacts created by this run; restore any real identity
        # that existed before the test.
        for target in test_targets:
            if target.exists():
                target.unlink()
            for artifact in config_dir.glob(target.name + ".corrupt-*"):
                if artifact not in preexisting_artifacts:
                    artifact.unlink()
        for target, backup in backups.items():
            shutil.copy2(backup, target)


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except KeyboardInterrupt:
        print("\n已中断；游戏进程、插件和身份文件会由清理逻辑恢复。",
              file=sys.stderr)
        raise SystemExit(130)
