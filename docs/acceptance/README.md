# P1 四玩家真实压测记录

测试入口：

```bash
python3 tools/run_p1_stress_e2e.py --timeout 900 --settle 10
```

每个 JSON 都是实际启动 4 个 Unity 进程和真实 Go server 的采样，不是模拟值。
采样周期为 0.5 秒，指标来自：

- `ps -o rss=,%cpu= -p <go-pid>`：Go 进程 RSS/CPU；
- world-root 文件遍历：base/journal/checkpoint 字节数；
- manifest：latest/checkpoint revision 和状态；
- Unity report：容器、电池拓扑、base cell、个人库存和动作结果；
- server log：连接、上线、handoff、lease denial、state failure。

## 最终通过数据

文件：[p1-stress-final-20261225T054330Z.json](p1-stress-final-20261225T054330Z.json)

| 指标 | 真实值 |
|---|---:|
| 结果 | 通过，0 error |
| 总耗时 | 419.22 s |
| 有效 server 采样时长 | 353.276 s / 679 samples |
| host ready | 52.41 s |
| guest ready | 111.75 s |
| 四端全部 ready | 334.49 s |
| member3 同 identity 重连完成 | 352.19 s |
| 协调者交接 | 352.62 s |
| Go `SIGKILL` | 356.00 s |
| SIGKILL 后 reopen | 419.09 s |
| Go RSS 平均 / 峰值 | 17.02 / 52.83 MiB |
| Go CPU 平均 / 峰值 | 1.59% / 8.0% |
| latest revision 峰值 | 405 |
| checkpoint revision 峰值 | 397 |
| world-root 峰值 | 10,593,243 B（约 10.10 MiB） |
| journal 峰值 | 692,239 B（约 0.66 MiB） |
| checkpoint 峰值 | 423,181 B（约 0.40 MiB） |
| 连接 / 上线 | 13 / 5 |
| 协调者交接 | 1 |
| lease denial | 3 |
| state write failure | 0 |

四端同时在线时都恢复：

- 33 个共享容器
- 6 个电池槽
- 69 个结构化基地 cell
- 2 个 baseruntime
- 7 个 vehicle
- 31–49 个当前场景实际激活的 creature

故障检查全部通过：

- member3 中断后以同 identity 重连，container/energy/base topology 一致；
- member3 Inventory/Equipment/QuickSlots 逐行复用；
- host 断开后 server log 观察到协调者交接；
- Go 被 `SIGKILL` 后，从 checkpoint 397 + journal 尾记录恢复到 revision 405；
- reopen 用 member2 identity 打开旧 ACTIVE World，reclaim 后与 phase1 收敛；
- host/guest 个人物品 UID 交集为 0。

电池 charge 在 reopen 时允许实时充电漂移：

- `54003…`: +0.0197
- `99a06…`: +0.125
- 其余 4 个槽位：0 或 ±0.000021

这些槽位的 owner/index/battery UID/TechType 拓扑完全一致；hard-kill 前 checkpoint
已保存 `.9803/.7303`，reopen 后游戏在 settle 中自然充电并写回更高电量，不属于丢更新。

## 迭代记录

四轮失败数据没有删除，用于审计测试和实现修正过程：

| 文件 | 结果 | 暴露的问题 | 修正 |
|---|---|---|---|
| `p1-stress-iter1-…052044Z.json` | 9 errors | `UnityBaseWorld.ApplyCells` 对 null `masks` 解引用；host/guest 在 member2/3 未 ready 时提前报告 | `masks` 判空；四端 ready barrier |
| `p1-stress-iter2-…052841Z.json` | 2 errors | reopen 时电池正常充电，被精确 charge comparator 误报 | 区分电池拓扑与 charge drift |
| `p1-stress-iter3-…053621Z.json` | 2 errors | member3 phase1 报告采集时间略晚，charge 自然变化 | phase1/reconnect 同样比较拓扑，记录 drift |
| `p1-stress-final-…054330Z.json` | 通过 | 无 | 最终验收数据 |

## 本轮优化结论

1. **Go 服务端不是瓶颈。**
   4 个 Unity 同时运行时，Go 平均 CPU 1.59%、峰值 8%，RSS 峰值 52.83 MiB，远低于目标（<300 MiB、CPU<50%）。

2. **当前瓶颈是单机同时加载 4 个 Unity。**
   四端全部 ready 需要约 334 秒；Go/网络状态处理本身很轻。后续测试更多玩家可以增加 KCP/协议机器人，不必在本机继续堆 Unity 进程。

3. **磁盘增长受控。**
   base 约 9.5 MiB，6 分钟会话 journal 峰值 0.66 MiB、checkpoint 0.40 MiB。按当前活跃度，单 World 50 MiB 预算有充足余量。

4. **revision 速率是下一项可优化指标，但当前不紧急。**
   353 秒内 405 revision，约 1.15 revision/s，主要来自：
   - 2 秒 dirty batch；
   - 容器/电池快照与实体 lease 事件；
   - 多端进入/重连时的 baseline。
   journal 仍远小于 base。暂时保持 2 秒窗口，避免为了降低少量写盘把 `kill -9` 尾差扩大；若长会话观测到 journal/fsync 压力，再考虑 5 秒窗口或把多实体 lease mutation 进一步批量化。

5. **下一步平台风险不在四玩家容量，而在更多故障和安全边界。**
   建议下一轮用 8–16 个协议机器人保持 4 个真实 Unity 在线，覆盖网络抖动、重复/乱序、磁盘满和长时间 checkpoint，不需要继续增加本机 Unity 数。
