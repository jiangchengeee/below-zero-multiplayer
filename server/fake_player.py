#!/usr/bin/env python3
"""协议机器人：不启动第二个游戏进程，也能测试服务器和真实房主。

旧的位置绕圈用法保持兼容：
    python3 server/fake_player.py HOST PORT ROOM NAME CX CY CZ RADIUS

大世界场景：
    # 收集房主快照并写成 JSON
    python3 server/fake_player.py --host 127.0.0.1 --port 7888 --room ABCD \
        --scenario snapshot --duration 8 --report /tmp/snapshot.json

    # 基线完成后把物品从 SOURCE 移到 DESTINATION
    python3 server/fake_player.py --room ABCD --scenario move \
        --move ITEM_UID,SOURCE_UID,TECH_TYPE,DESTINATION_UID

    # 快照分块尚未结束时插入移动，验证服务器的快照屏障
    python3 server/fake_player.py --room ABCD --scenario race \
        --move ITEM_UID,SOURCE_UID,TECH_TYPE,DESTINATION_UID

动作还可使用 --take ITEM,CONTAINER 和 --equip ITEM,CONTAINER,TECH,SLOT。
--report PATH 会写机器可读结果；stdout 最后一行也是 JSON。
"""

from __future__ import annotations

import argparse
import json
import math
import socket
import sys
import time
import urllib.parse
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any


@dataclass
class Action:
    type: str
    args: list[str]


@dataclass
class Snapshot:
    sender: int
    generation: str
    container_uid: str
    items: list[dict[str, Any]]

    def as_dict(self) -> dict[str, Any]:
        return {
            "sender": self.sender,
            "generation": self.generation,
            "container_uid": self.container_uid,
            "items": self.items,
        }


@dataclass
class ChunkSet:
    chunk_count: int
    chunks: dict[int, list[dict[str, Any]]] = field(default_factory=dict)

    def complete(self) -> bool:
        return len(self.chunks) == self.chunk_count

    def flatten(self) -> list[dict[str, Any]]:
        result: list[dict[str, Any]] = []
        for index in range(self.chunk_count):
            result.extend(self.chunks.get(index, []))
        return result


@dataclass
class SnapshotSession:
    sender: int
    generation: str
    containers: dict[str, ChunkSet] = field(default_factory=dict)


class ProtocolConnection:
    def __init__(self, host: str, port: int):
        self.sock = socket.create_connection((host, port), timeout=5)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.buffer = b""

    def send(self, typ: str, *args: Any) -> None:
        encoded = [urllib.parse.quote(str(arg), safe="") for arg in args]
        self.sock.sendall((" ".join([typ, *encoded]) + "\n").encode())

    def read_line(self, timeout: float) -> list[str] | None:
        self.sock.settimeout(timeout)
        while b"\n" not in self.buffer:
            try:
                data = self.sock.recv(65536)
            except (socket.timeout, TimeoutError, BlockingIOError, OSError):
                return None
            if not data:
                return None
            self.buffer += data
        line, self.buffer = self.buffer.split(b"\n", 1)
        parts = line.decode(errors="replace").split(" ")
        return [parts[0], *[urllib.parse.unquote(part) for part in parts[1:]]]

    def close(self) -> None:
        try:
            self.sock.close()
        except OSError:
            pass


class FakePlayer:
    def __init__(self, args: argparse.Namespace):
        self.args = args
        self.connection: ProtocolConnection | None = None
        self.player_id = 0
        self.room_id = args.room
        self.snapshots: list[Snapshot] = []
        self.sessions: dict[tuple[int, str], SnapshotSession] = {}
        self.trace: list[dict[str, Any]] = []
        self.actions_sent = 0
        self.actions_triggered = False
        self.action_started_at = 0.0
        self.baseline_ready = False
        self.race_end_seen = False
        self.race_action_echo_after_end = False
        self.error: str | None = None

    def send(self, typ: str, *args: Any) -> None:
        assert self.connection is not None
        self.connection.send(typ, *args)
        self.trace.append({"at": time.monotonic(), "direction": "out", "type": typ})

    def connect_and_join(self) -> None:
        self.connection = ProtocolConnection(self.args.host, self.args.port)
        self.send("HELLO", self.args.name, self.args.identity, 1)
        welcome = self.read_until({"WELCOME"}, 5.0)
        if welcome is None:
            raise RuntimeError("没有收到 WELCOME，服务器是否已启动？")
        self.player_id = int(welcome[1])

        self.send("ROOM_JOIN", self.args.room)
        joined = self.read_until({"ROOM_JOINED", "ROOM_PENDING", "ERROR"}, 3.0)
        if joined is None:
            raise RuntimeError(f"加入房间 {self.args.room} 没有响应")
        if joined[0] == "ROOM_PENDING":
            joined = self.read_until({"ROOM_JOINED", "ERROR"}, self.args.timeout)
            if joined is None:
                raise RuntimeError("等待房主批准超时")
        if joined[0] == "ERROR":
            if self.args.scenario != "orbit":
                raise RuntimeError(f"房间 {self.args.room} 不存在或无法加入: {joined[1:]}")
            self._create_room()
        # 真实客户端会在读档/出生完成后发 INWORLD；房主收到后才重发
        # 当前世界容器快照。协议机器人也必须完成这一步。
        self.send("INWORLD")

    def _create_room(self) -> None:
        self.send(
            "ROOM_CREATE", self.args.name + " 的房间",
            "4", "open", "1", "", "",
        )
        created = self.read_until({"ROOM_CREATED", "ERROR"}, 3.0)
        if created is None or created[0] == "ERROR":
            raise RuntimeError(f"创建房间失败: {created}")
        self.room_id = created[1]

    def read_until(self, types: set[str], timeout: float) -> list[str] | None:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            message = self.connection.read_line(
                max(0.05, deadline - time.monotonic()))
            if message is None:
                continue
            self.on_message(message)
            if message[0] in types:
                return message
        return None

    def on_message(self, message: list[str]) -> None:
        typ = message[0]
        trace_item: dict[str, Any] = {
            "at": time.monotonic(),
            "direction": "in",
            "type": typ,
            "sender": _int_or_none(message, 1),
        }
        if typ == "POS" and len(message) >= 6:
            trace_item["pos"] = [
                float(message[2]), float(message[3]), float(message[4])]
        self.trace.append(trace_item)

        if typ == "CONT_SYNC_BEGIN" and len(message) >= 3:
            sender, generation = int(message[1]), message[2]
            if sender != self.player_id:
                self.sessions[(sender, generation)] = SnapshotSession(sender, generation)
            return

        if typ == "CONT_SYNC" and len(message) >= 8:
            sender, container_uid, generation = (
                int(message[1]), message[2], message[3])
            try:
                index, count = int(message[4]), int(message[5])
            except ValueError:
                return
            session = self.sessions.get((sender, generation))
            if session is None:
                session = SnapshotSession(sender, generation)
                self.sessions[(sender, generation)] = session
            chunks = session.containers.setdefault(container_uid, ChunkSet(count))
            chunks.chunk_count = count
            items: list[dict[str, Any]] = []
            for pos in range(6, len(message) - 2, 3):
                try:
                    tech_type = int(message[pos + 1])
                except ValueError:
                    continue
                items.append({
                    "item_uid": message[pos],
                    "tech_type": tech_type,
                    "slot": message[pos + 2],
                })
            chunks.chunks[index] = items

            if (self.args.scenario == "race" and sender != self.player_id
                    and not self.actions_triggered):
                self.trigger_actions()
            return

        if typ == "CONT_SYNC_END" and len(message) >= 3:
            sender, generation = int(message[1]), message[2]
            if sender != self.player_id:
                self.race_end_seen = True
                self.finish_session(sender, generation)
            return

        if (self.actions_triggered and typ.startswith("CONT_")
                and self.args.scenario == "race" and self.race_end_seen):
            self.race_action_echo_after_end = True

    def finish_session(self, sender: int, generation: str) -> None:
        session = self.sessions.pop((sender, generation), None)
        if session is None:
            return
        completed = 0
        for container_uid, chunks in session.containers.items():
            if not chunks.complete():
                continue
            self.snapshots.append(Snapshot(
                sender, generation, container_uid, chunks.flatten()))
            completed += 1
        if completed == 0:
            return
        self.baseline_ready = True
        if (self.args.scenario in {"move", "actions"}
                and not self.actions_triggered):
            self.trigger_actions()

    def trigger_actions(self) -> None:
        if self.actions_triggered:
            return
        self.actions_triggered = True
        self.action_started_at = time.monotonic()
        for action in self.args.actions:
            self.send(action.type, *action.args)
            self.actions_sent += 1

    def pump(self, timeout: float = 0.05) -> None:
        message = self.connection.read_line(timeout)
        if message is not None:
            self.on_message(message)

    def run_orbit(self) -> None:
        print(
            f"[fake] {self.args.name} playerId={self.player_id} room={self.room_id} "
            "开始每 100ms 发送位置",
            flush=True,
        )
        center = [self.args.cx, self.args.cy, self.args.cz]
        angle = 0.0
        while True:
            x = center[0] + self.args.radius * math.cos(angle)
            z = center[2] + self.args.radius * math.sin(angle)
            yaw = math.degrees(math.atan2(-math.sin(angle), math.cos(angle)))
            self.send(
                "POS", self.player_id,
                f"{x:.1f}", f"{center[1]:.1f}", f"{z:.1f}", f"{yaw:.1f}",
            )
            angle += 0.08
            self.pump(0)
            self._update_orbit_center(center)
            time.sleep(0.1)

    def _update_orbit_center(self, center: list[float]) -> None:
        for item in reversed(self.trace):
            if item.get("direction") != "in" or item.get("type") != "POS":
                continue
            sender = item.get("sender")
            pos = item.get("pos")
            if sender and sender != self.player_id and pos:
                center[:] = pos
            return

    def run_scenario(self) -> bool:
        started = time.monotonic()
        deadline = started + self.args.timeout
        post_action_until = 0.0
        next_position = 0.0

        while time.monotonic() < deadline:
            now = time.monotonic()
            if now >= next_position:
                self.send(
                    "POS", self.player_id,
                    f"{self.args.cx:.1f}", f"{self.args.cy:.1f}",
                    f"{self.args.cz:.1f}", "0.0",
                )
                next_position = now + 0.2
            self.pump(0.05)

            if self.actions_triggered and self.args.scenario in {
                    "move", "race", "actions"}:
                post_action_until = max(
                    post_action_until, self.action_started_at + self.args.settle)
            if post_action_until and time.monotonic() >= post_action_until:
                break
            if (self.args.scenario == "snapshot" and self.baseline_ready
                    and time.monotonic() - started >= self.args.duration):
                break

        self.validate()
        return self.error is None

    def validate(self) -> None:
        if self.args.scenario == "snapshot" and not self.snapshots:
            self.error = "没有收到完整容器快照"
        elif self.args.scenario in {"move", "race", "actions"}:
            if not self.args.actions:
                self.error = f"--scenario {self.args.scenario} 至少需要一个动作"
            elif not self.actions_triggered:
                self.error = "等待房主基线快照超时，动作没有触发"
        if self.args.scenario == "race" and self.args.actions and self.error is None:
            if not self.race_end_seen:
                self.error = "没有收到 CONT_SYNC_END"
            elif not self.race_action_echo_after_end:
                self.error = "屏障期间的增量在 END 前被回送"

    def report(self) -> dict[str, Any]:
        return {
            "ok": self.error is None,
            "error": self.error,
            "name": self.args.name,
            "identity": self.args.identity,
            "player_id": self.player_id,
            "room_id": self.room_id,
            "scenario": self.args.scenario,
            "baseline_ready": self.baseline_ready,
            "actions_triggered": self.actions_triggered,
            "actions_sent": self.actions_sent,
            "race_end_seen": self.race_end_seen,
            "race_action_echo_after_end": self.race_action_echo_after_end,
            "snapshots": [snapshot.as_dict() for snapshot in self.snapshots],
            "trace_tail": self.trace[-80:],
        }

    def close(self) -> None:
        if self.connection is not None:
            self.connection.close()


def _int_or_none(message: list[str], index: int) -> int | None:
    if index >= len(message):
        return None
    try:
        return int(message[index])
    except ValueError:
        return None


def parse_action(kind: str, raw: str) -> Action:
    parts = [part.strip() for part in raw.split(",")]
    expected = {"move": 4, "take": 2, "equip": 4}[kind]
    if len(parts) != expected or any(not part for part in parts):
        raise argparse.ArgumentTypeError(
            f"--{kind} 需要 {expected} 个逗号分隔字段，收到 {raw!r}")
    if kind == "move":
        item, _source, tech_type, destination = parts
        return Action("CONT_MOVE", [item, destination, tech_type])
    if kind == "take":
        return Action("CONT_TAKE", parts)
    return Action("CONT_EQUIP", parts)


def build_parser() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host_pos", nargs="?", help=argparse.SUPPRESS)
    parser.add_argument("port_pos", nargs="?", type=int, help=argparse.SUPPRESS)
    parser.add_argument("room_pos", nargs="?", help=argparse.SUPPRESS)
    parser.add_argument("name_pos", nargs="?", help=argparse.SUPPRESS)
    parser.add_argument("cx_pos", nargs="?", type=float, help=argparse.SUPPRESS)
    parser.add_argument("cy_pos", nargs="?", type=float, help=argparse.SUPPRESS)
    parser.add_argument("cz_pos", nargs="?", type=float, help=argparse.SUPPRESS)
    parser.add_argument("radius_pos", nargs="?", type=float, help=argparse.SUPPRESS)

    parser.add_argument("--host", default=None)
    parser.add_argument("--port", type=int, default=None)
    parser.add_argument("--room", default=None)
    parser.add_argument("--name", default=None)
    parser.add_argument(
        "--identity", default="",
        help="稳定身份，例如 steam:76561199684220342；世界协议测试应显式提供")
    parser.add_argument("--cx", type=float, default=None)
    parser.add_argument("--cy", type=float, default=None)
    parser.add_argument("--cz", type=float, default=None)
    parser.add_argument("--radius", type=float, default=None)
    parser.add_argument(
        "--scenario",
        choices=["orbit", "snapshot", "move", "race", "actions"],
        default="orbit",
    )
    parser.add_argument("--move", action="append", type=lambda value: parse_action("move", value),
                        dest="actions", default=[])
    parser.add_argument("--take", action="append", type=lambda value: parse_action("take", value),
                        dest="actions")
    parser.add_argument("--equip", action="append", type=lambda value: parse_action("equip", value),
                        dest="actions")
    parser.add_argument("--duration", type=float, default=5.0)
    parser.add_argument("--settle", type=float, default=1.0)
    parser.add_argument("--timeout", type=float, default=20.0)
    parser.add_argument("--report", default="")
    args = parser.parse_args()

    args.host = args.host or args.host_pos or "127.0.0.1"
    args.port = args.port or args.port_pos or 7888
    args.room = args.room or args.room_pos or "test"
    args.name = args.name or args.name_pos or "假玩家"
    args.identity = args.identity or ""
    args.cx = args.cx if args.cx is not None else (
        args.cx_pos if args.cx_pos is not None else -176.9)
    args.cy = args.cy if args.cy is not None else (
        args.cy_pos if args.cy_pos is not None else -5.9)
    args.cz = args.cz if args.cz is not None else (
        args.cz_pos if args.cz_pos is not None else -489.1)
    args.radius = args.radius if args.radius is not None else (
        args.radius_pos if args.radius_pos is not None else 6.0)
    return args


def main() -> int:
    args = build_parser()
    player = FakePlayer(args)
    exit_code = 1
    try:
        player.connect_and_join()
        print(
            f"[fake] {args.name} playerId={player.player_id} room={player.room_id} "
            f"scenario={args.scenario}",
            flush=True,
        )
        if args.scenario == "orbit":
            player.run_orbit()
            return 0
        exit_code = 0 if player.run_scenario() else 2
    except KeyboardInterrupt:
        print("\n[fake] 已停止")
        exit_code = 130
    except Exception as exc:
        player.error = str(exc)
        print(f"[fake] ERROR: {exc}", file=sys.stderr)
        exit_code = 1
    finally:
        report = player.report()
        if args.report:
            path = Path(args.report)
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(
                json.dumps(report, ensure_ascii=False, indent=2) + "\n",
                encoding="utf-8",
            )
        print(json.dumps(report, ensure_ascii=False, separators=(",", ":")))
        player.close()
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
