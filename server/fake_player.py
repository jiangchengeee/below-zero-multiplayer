#!/usr/bin/env python3
"""假玩家 —— 没找着真人时用它测试「看见对方」

它会：
    连上服务器 → HELLO 报名字 → 收 WELCOME（拿到服务器分配的 playerId）
    → ROOM_JOIN 某个房间（房间不存在就自己建一个）
    → 每 100ms 发一条 POS，在某个圆心附近绕圈

用法：
    python3 server/fake_player.py
    python3 server/fake_player.py 127.0.0.1 7888 test 假玩家 -176.9 -5.9 -489.1 6
                                   host     端口  房间id 名字   圆心x  圆心y 圆心z 半径

    room_id  要和游戏里建的房间 id 一致，才能看见彼此
    圆心     放在你游戏里所在的位置附近，球才看得见

停下来：Ctrl + C
"""

import math
import socket
import sys
import time
import urllib.parse

HOST = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 7888
ROOM_ID = sys.argv[3] if len(sys.argv) > 3 else "test"
NAME = sys.argv[4] if len(sys.argv) > 4 else "假玩家"
CX = float(sys.argv[5]) if len(sys.argv) > 5 else -176.9
CY = float(sys.argv[6]) if len(sys.argv) > 6 else -5.9
CZ = float(sys.argv[7]) if len(sys.argv) > 7 else -489.1
RADIUS = float(sys.argv[8]) if len(sys.argv) > 8 else 6.0

sock = socket.create_connection((HOST, PORT), timeout=5)
sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)   # 关 Nagle
buf = b""


def send(typ, *args):
    parts = [typ] + [urllib.parse.quote(str(a), safe="") for a in args]
    sock.sendall((" ".join(parts) + "\n").encode())


def read_line(timeout=3.0):
    """读一行，返回 [类型, 参数...]（参数已 URL 解码）。"""
    global buf
    sock.settimeout(timeout)
    while b"\n" not in buf:
        d = sock.recv(4096)
        if not d:
            return None
        buf += d
    line, buf = buf.split(b"\n", 1)
    parts = line.decode().split(" ")
    return [parts[0]] + [urllib.parse.unquote(p) for p in parts[1:]]


def read_until(types, timeout=3.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        m = read_line(max(0.1, deadline - time.time()))
        if m is None:
            return None
        if m[0] in types:
            return m
    return None


# 1) 报名字，拿 playerId
send("HELLO", NAME)
m = read_until({"WELCOME"})
if m is None:
    print("没等到 WELCOME，服务器是不是没起来？")
    sys.exit(1)
player_id = int(m[1])
print(f"【假玩家】我是 {NAME}，playerId = {player_id}")

# 2) 加入房间；房间不存在就自己建一个
send("ROOM_JOIN", ROOM_ID)
m = read_until({"ROOM_JOINED", "ERROR", "ROOM_PENDING"})

if m is not None and m[0] == "ERROR":
    print(f"【假玩家】房间 {ROOM_ID} 不存在，我来建一个…")
    # 房间 id 由服务器分配，这里只给名字
    send("ROOM_CREATE", NAME + " 的房间", "4", "open", "1", "")
    m = read_until({"ROOM_CREATED", "ERROR"})
    if m is None or m[0] == "ERROR":
        print(f"【假玩家】建房失败: {m}")
        sys.exit(1)
    new_id = m[1]
    print(f"【假玩家】已创建房间，服务器分配的 ID = {new_id}")
elif m is not None and m[0] == "ROOM_PENDING":
    print(f"【假玩家】房间 {ROOM_ID} 是申请制，已申请，等房主批准…")
    m = read_until({"ROOM_JOINED", "ERROR"}, timeout=120)
    if m is None:
        print("【假玩家】没等到批准，退出")
        sys.exit(1)
    if m[0] == "ERROR":
        print(f"【假玩家】被拒绝了: {m[1] if len(m) > 1 else ''}")
        sys.exit(1)
    print(f"【假玩家】已加入房间 {ROOM_ID}")
elif m is not None:
    print(f"【假玩家】已加入房间 {ROOM_ID}")
else:
    print("加入房间没响应")
    sys.exit(1)

print(f"【假玩家】开始发位置（每 100ms 一条，带朝向），在真人周围绕圈。Ctrl+C 停止", flush=True)

angle = 0.0
center = [CX, CY, CZ]

try:
    while True:
        x = center[0] + RADIUS * math.cos(angle)
        z = center[2] + RADIUS * math.sin(angle)

        # 朝向 = 沿圆周的切线方向（Unity 的 yaw 约定：forward = (sin yaw, 0, cos yaw)）
        dx = -math.sin(angle)
        dz = math.cos(angle)
        yaw = math.degrees(math.atan2(dx, dz))

        send("POS", player_id, f"{x:.1f}", f"{center[1]:.1f}", f"{z:.1f}", f"{yaw:.1f}")
        angle += 0.08   # 半径 6m → 约 4.8 m/s（游泳速度）

        # 顺便读一下别人发来的包 → 自动把圆心对准真人位置
        try:
            sock.settimeout(0)
            d = sock.recv(65536)
            if d:
                buf += d
                while b"\n" in buf:
                    line, buf = buf.split(b"\n", 1)
                    parts = line.decode().split(" ")
                    if parts[0] == "POS" and len(parts) >= 5:
                        try:
                            oid = int(parts[1])
                        except ValueError:
                            continue
                        if oid != player_id:
                            center[0] = float(parts[2])
                            center[1] = float(parts[3])
                            center[2] = float(parts[4])
        except (BlockingIOError, socket.timeout, OSError):
            pass

        time.sleep(0.1)
except KeyboardInterrupt:
    print("\n停止。")
finally:
    sock.close()
