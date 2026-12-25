#!/usr/bin/env python3
"""Fast real-Unity machine acceptance with a protocol observer.

Launches one real Below Zero host, joins a second real TCP/KCP protocol
observer, and verifies that the observer receives the live fabricator recipe
started by the Unity process. This avoids a second expensive Unity load while
still exercising the production wire path end to end.
"""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from types import SimpleNamespace

from run_container_e2e import (
    PLUGIN_BUILT,
    PLUGIN_PROJECT,
    SERVER_DIR,
    cleanup_stale_process_saves,
    choose_port,
    install_plugin,
    launch_game,
    restore_plugin,
    stop_process,
    wait_port,
)

REPO = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(REPO / "server"))
from world_restart_e2e import (  # noqa: E402
    WorldClient,
    collect_restore,
    start_server,
    stop_server,
)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--slot", default="slot0000")
    parser.add_argument("--timeout", type=float, default=600.0)
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--keep-plugin", action="store_true")
    parser.add_argument(
        "--game-dir",
        default=str(
            Path.home()
            / "Library/Application Support/Steam/steamapps/common/SubnauticaZero"
        ),
    )
    return parser.parse_args()


def make_launch_args(cli: argparse.Namespace) -> SimpleNamespace:
    return SimpleNamespace(
        scenario="persistent-machines",
        single_client=True,
        actor="host",
        slot=cli.slot,
        settle=4.0,
        after_action=8.0,
        timeout=cli.timeout,
        anonymous_identities=False,
    )


def main() -> int:
    cli = parse_args()
    game_dir = Path(cli.game_dir).expanduser()
    run_dir = Path(tempfile.mkdtemp(prefix="bzm-machine-bot-"))
    server_binary = run_dir / "bzm-server"
    server = None
    host = None
    observer: WorldClient | None = None
    plugin_target = plugin_backup = None
    try:
        if not cli.skip_build:
            subprocess.run(
                ["go", "build", "-o", str(server_binary), "./cmd/bzm-server"],
                cwd=SERVER_DIR, check=True,
            )
            subprocess.run(
                ["dotnet", "build", "-c", "Release"], cwd=PLUGIN_PROJECT.parent,
                check=True,
            )
        else:
            shutil.copy2(SERVER_DIR / "bzm-server", server_binary)
        plugin_target, plugin_backup = install_plugin(game_dir, run_dir)
        port = choose_port(0)
        root = run_dir / "worlds"
        root.mkdir()
        server = start_server(server_binary, root, port, run_dir / "server.log")
        wait_port("127.0.0.1", port)
        host = launch_game(
            game_dir, run_dir, "host", make_launch_args(cli),
            "127.0.0.1", port,
        )

        world_path = run_dir / "world.txt"
        deadline = time.monotonic() + min(cli.timeout, 240.0)
        while time.monotonic() < deadline and not world_path.exists():
            if host.poll() is not None:
                raise RuntimeError("Unity host exited before writing world.txt")
            time.sleep(0.2)
        if not world_path.exists():
            raise RuntimeError("timed out waiting for Unity world creation")
        world_id = world_path.read_text(encoding="utf-8").strip()

        observer = WorldClient(
            port=port, host="127.0.0.1", name="observer",
            identity="steam:76561199684220343",
        )
        join_deadline = time.monotonic() + 60.0
        opened = None
        while time.monotonic() < join_deadline:
            observer.send("WORLD_JOIN", world_id)
            reply = observer.wait_for({"WORLD_OPENED", "WORLD_ERROR"})
            if reply[0] == "WORLD_OPENED":
                opened = reply
                break
            time.sleep(0.25)
        if opened is None:
            raise RuntimeError("protocol observer could not join active world")

        observer.send("WORLD_RESTORE_REQ", world_id)
        restored = collect_restore(observer, world_id)
        live = observer.wait_for(
            {"ENTITY_FIELDS"},
            timeout=cli.timeout,
            predicate=lambda message: (
                len(message) >= 12
                and message[2] == "basemachine"
                and message[3].startswith("basemachine:fabricator:")
                and _field(message, "recipe") == "515"
                and _field(message, "in_progress") == "1"
            ),
        )
        host_result_path = run_dir / "result-host.json"
        result_deadline = time.monotonic() + cli.timeout
        while time.monotonic() < result_deadline and not host_result_path.exists():
            if host.poll() is not None:
                raise RuntimeError("Unity host exited before writing result")
            time.sleep(0.25)
        report = json.loads(host_result_path.read_text(encoding="utf-8"))
        payload = {
            "ok": report.get("ok") is True,
            "errors": [] if report.get("ok") is True else [report.get("error")],
            "world_id": world_id,
            "restore_revision": restored.revision,
            "host_action": report.get("action_result"),
            "observer_live_fabricator": {
                "uid": live[3],
                "recipe": _field(live, "recipe"),
                "in_progress": _field(live, "in_progress"),
                "progress": _field(live, "progress"),
            },
        }
        (run_dir / "summary.json").write_text(
            json.dumps(payload, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
        )
        print(json.dumps(payload, ensure_ascii=False, indent=2))
        return 0 if payload["ok"] else 1
    finally:
        if observer is not None:
            observer.close()
        stop_process(host)
        stop_process(server)
        cleanup_stale_process_saves(game_dir)
        if plugin_target is not None:
            restore_plugin(plugin_target, plugin_backup, cli.keep_plugin)


def _field(message: list[str], name: str) -> str | None:
    for index in range(4, len(message) - 1, 2):
        if message[index] == name:
            return message[index + 1]
    return None


if __name__ == "__main__":
    raise SystemExit(main())
