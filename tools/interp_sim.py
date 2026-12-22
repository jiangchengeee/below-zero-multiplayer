"""稳态对比：新旧插值算法在不同帧率 + 不同网络抖动下的平滑度。

平滑度指标 = 每帧位移的变异系数（越小越平滑）。
只统计稳态窗口（跳过缓冲填充期），否则会把启动延迟算成"停顿"。
"""
import math
import random
import statistics

PKT = 0.10325
RADIUS = 6.0
ANGLE_STEP = 0.08
CX, CY, CZ = -176.9, -5.9, -489.1
OLD_INTERP = 0.1
INTERP_DELAY = 0.2
DURATION = 3.0
WARMUP = 0.6          # 跳过前 0.6 秒（缓冲填充 + 观察初值）


def gen_packets(n):
    out, angle = [], 0.0
    for _ in range(n):
        out.append((round(CX + RADIUS * math.cos(angle), 1),
                    CY,
                    round(CZ + RADIUS * math.sin(angle), 1)))
        angle += ANGLE_STEP
    return out


def dist(a, b):
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b)))


def arrival_times(count, jitter):
    """包到达时刻序列。jitter 单位秒，±jitter 均匀随机。"""
    ts, t = [], 0.0
    for _ in range(count):
        t += PKT + (random.uniform(-jitter, jitter) if jitter > 0 else 0.0)
        ts.append(t)
    return ts


def sim_old(packets, times, fps, frames):
    dt = 1.0 / fps
    pos = packets[0]
    frm = to = pos
    T = 1.0
    idx = 1
    out = []
    for k in range(frames):
        t = k * dt
        while idx < len(packets) and idx < len(times) and t >= times[idx - 1]:
            frm, to, T = pos, packets[idx], 0.0
            idx += 1
        if T < 1.0:
            T = min(1.0, T + dt / OLD_INTERP)
        pos = tuple(f + (tt - f) * T for f, tt in zip(frm, to))
        out.append(pos)
    return out


def sim_new(packets, times, fps, frames):
    dt = 1.0 / fps
    snaps = []
    idx = 1
    out = []
    for k in range(frames):
        t = k * dt
        while idx < len(packets) and idx < len(times) and t >= times[idx - 1]:
            snaps.append((times[idx - 1], packets[idx]))
            idx += 1
        rt = t - INTERP_DELAY
        if not snaps:
            out.append(packets[0])
            continue
        if rt <= snaps[0][0]:
            out.append(snaps[0][1])
            continue
        if rt >= snaps[-1][0]:
            out.append(snaps[-1][1])
            continue
        p = snaps[-1][1]
        for i in range(len(snaps) - 1):
            a, b = snaps[i], snaps[i + 1]
            if rt < b[0]:
                span = b[0] - a[0]
                f = (rt - a[0]) / span if span > 1e-6 else 1.0
                p = tuple(ai + (bi - ai) * f for ai, bi in zip(a[1], b[1]))
                break
        out.append(p)
    return out


def score(positions, fps):
    start = int(WARMUP * fps)
    disp = [dist(positions[i], positions[i + 1]) for i in range(start, len(positions) - 1)]
    if not disp:
        return None
    mean = statistics.mean(disp)
    sd = statistics.pstdev(disp)
    stops = sum(1 for d in disp if d < mean * 0.25)
    return sd / mean * 100, stops / len(disp) * 100


print(f"{'帧率':>5} {'抖动':>7} | {'旧算法 变异':>12} {'停滞':>6} | {'新算法 变异':>12} {'停滞':>6}")
print("-" * 66)
for fps in (30, 60):
    for jitter_ms in (0, 20, 40):
        random.seed(42)
        frames = int(DURATION * fps)
        pkts = gen_packets(frames)
        times = arrival_times(frames, jitter_ms / 1000.0)
        o = score(sim_old(pkts, times, fps, frames), fps)
        n = score(sim_new(pkts, times, fps, frames), fps)
        print(f"{fps:>5} {jitter_ms:>5}ms | {o[0]:>11.1f}% {o[1]:>5.1f}% | {n[0]:>11.1f}% {n[1]:>5.1f}%")
