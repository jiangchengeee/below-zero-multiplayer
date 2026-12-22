#!/usr/bin/env python3
"""假玩家 —— 没找着真人时用它测试「看见对方」

它会连上 BZM 服务器，每 100ms 发一条 POS 行，在某个圆心附近绕圈走。
游戏里的插件收到这些坐标 → 就会在游戏里生成一个球并让它跟着动。

用法：
    python3 server/fake_player.py
    python3 server/fake_player.py 127.0.0.1 7888 2 -170 -6 -488 6
                                    host     端口  id  圆心x 圆心y 圆心z 半径

    id     = 2（游戏插件自己是 1）
    圆心   = 靠近你游戏里所在的位置（这样球才在你旁边，容易看到）
    半径   = 绕圈半径（米）

停下来：Ctrl + C
"""

import math
import socket
import sys
import time

HOST = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 7888
PLAYER_ID = int(sys.argv[3]) if len(sys.argv) > 3 else 2
CX = float(sys.argv[4]) if len(sys.argv) > 4 else -170.0
CY = float(sys.argv[5]) if len(sys.argv) > 5 else -6.0
CZ = float(sys.argv[6]) if len(sys.argv) > 6 else -488.0
RADIUS = float(sys.argv[7]) if len(sys.argv) > 7 else 6.0

print(f"假玩家 id={PLAYER_ID} 连接 {HOST}:{PORT}，绕 ({CX}, {CY}, {CZ}) 半径 {RADIUS} 转圈")

sock = socket.create_connection((HOST, PORT), timeout=5)
sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)   # 关 Nagle
print("已连接。开始发坐标（每 100ms 一条）...  Ctrl+C 停止", flush=True)

angle = 0.0
try:
    while True:
        x = CX + RADIUS * math.cos(angle)
        z = CZ + RADIUS * math.sin(angle)
        line = f"POS {PLAYER_ID} {x:.1f} {CY:.1f} {z:.1f}\n"
        sock.sendall(line.encode())
        angle += 0.08
        time.sleep(0.1)
except KeyboardInterrupt:
    print("\n停止。")
finally:
    sock.close()
