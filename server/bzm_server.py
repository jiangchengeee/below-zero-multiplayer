#!/usr/bin/env python3
"""BZM 联机服务器 —— M2 原型

协议（M2 阶段先用最简单的“文本行”）
-----------------------------------
每条消息一行，以 \\n 结尾：

    POS <玩家id> <x> <y> <z>

例如：

    POS 1 -176.9 -5.9 -489.1

服务器做什么
------------
收到某个客户端发来的行 → **原样转发给其他所有客户端**（不转发回发送者自己）。

为什么先用文本行、而不是你学过的“4字节长度前缀”二进制？
    文本行用 nc（netcat）就能手打、肉眼看，调协议的时候最省事。
    等链路跑通了，再换成二进制格式（那时候协议设计你是熟的）。

用法
----
    python3 server/bzm_server.py            # 监听 0.0.0.0:7888
    python3 server/bzm_server.py 9000       # 换端口
"""

import socket
import sys
import threading

HOST = "0.0.0.0"
PORT = 7888

clients = []                      # 所有已连接的 socket
clients_lock = threading.Lock()   # 保护 clients 的锁（多线程会同时读写它）


def broadcast(sender, data: bytes) -> None:
    """把 data 发给除 sender 以外的所有客户端。"""
    with clients_lock:
        targets = [c for c in clients if c is not sender]
    for c in targets:
        try:
            c.sendall(data)
        except OSError:
            pass   # 对端已经断了：忽略（handle() 里会把它踢掉）


def handle(conn: socket.socket, addr) -> None:
    """一个客户端的整个生命周期：收行 → 广播。"""
    print(f"[连接] {addr}", flush=True)
    with clients_lock:
        clients.append(conn)

    buf = b""
    try:
        while True:
            chunk = conn.recv(4096)
            if not chunk:            # recv 返回 0 = 对端关闭了连接
                break
            buf += chunk
            # TCP 是字节流：可能一次收到半行或几行 → 先攒着，按 \n 切
            while b"\n" in buf:
                line, buf = buf.split(b"\n", 1)
                line += b"\n"
                print(f"[收到] {addr}: {line.decode(errors='replace').strip()}", flush=True)
                broadcast(conn, line)
    except OSError as e:
        print(f"[错误] {addr}: {e}", flush=True)
    finally:
        with clients_lock:
            if conn in clients:
                clients.remove(conn)
        conn.close()
        print(f"[断开] {addr}", flush=True)


def main() -> None:
    port = int(sys.argv[1]) if len(sys.argv) > 1 else PORT

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    # SO_REUSEADDR：服务器重启时端口可能还在 TIME_WAIT，加这个才能立刻重绑
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((HOST, port))
    srv.listen(16)

    print(f"BZM 服务器已启动，监听 {HOST}:{port}", flush=True)
    while True:
        conn, addr = srv.accept()
        # 关掉 Nagle 算法：小包立刻转发，不攒着
        conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        threading.Thread(target=handle, args=(conn, addr), daemon=True).start()


if __name__ == "__main__":
    main()
