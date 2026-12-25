# P1 四玩家与协议机器人压测记录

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

## P1 多 World 协议机器人长跑

最终入口：

```bash
python3 tools/run_p1_bot_stress.py \
  --worlds 4 --bots-per-world 4 --duration 180 \
  --mutation-interval 0.4 --position-interval 0.2 \
  --record-dir docs/acceptance
```

没有放宽 World 的 4 人上限：4 个独立 World 各在线 4 个机器人，总连接数为
16；每个 World 另用第 5 个 identity 验证加入被拒绝。机器人走真实 TCP
行协议、真实 lease、真实 journal/checkpoint 和真实 Go 进程重启；网络故障
由仅用于测试的 `server/fault_proxy.py` 在加入/恢复完成后注入。

最终真实数据：

[p1-bot-passed-20261225T060649Z.json](p1-bot-passed-20261225T060649Z.json)

| 指标 | 真实值 |
|---|---:|
| 结果 | 通过，0 error / 0 state write failure / 0 panic |
| World / 在线机器人 | 4 / 16 |
| 第 5 人加入拒绝 | 4 / 4 |
| 总耗时 | 190.81 s |
| 有效 server 采样 | 369 samples / 189.66 s |
| Go RSS 平均 / 峰值 | 16.28 / 16.52 MiB |
| Go CPU 平均 / 峰值 | 2.54% / 12.5% |
| revision 合计峰值 | 6,399 |
| checkpoint 合计峰值 | 6,315 |
| world-root 峰值 | 682,347 B（约 0.65 MiB） |
| journal 峰值 | 441,910 B（约 0.42 MiB） |
| checkpoint 峰值 | 289,178 B（约 0.28 MiB） |
| 机器人确认 mutation | 6,144 |
| 同 identity 重连并 restore | 74 |
| 代理转发行 | 117,931 |
| 注入丢行 / 重复 / 乱序对 / 延迟 / 断线 | 153 / 4,190 / 549 / 59,340 / 76 |

终止机器人、优雅停机并重启 Go 后，4 个 World 分别恢复到 revision
1554 / 1597 / 1611 / 1639；每个 World 的 8 个容器逐项一致，16 个物品各只
存在一个副本。测试还真实触发了重复 mutation 自然幂等、同 identity 重连
restore、协调者 handoff 和周期 checkpoint。

开发过程中还保留了一份较早的 60 秒通过记录
[p1-bot-passed-20261225T060308Z.json](p1-bot-passed-20261225T060308Z.json)。
它的整体结论相同，但 `duplicate_echoes` 会把前几次操作留下的重复回显累计
到后续操作，口径不严谨；最终脚本已删除该字段，重复/乱序等网络注入数以
代理自身真实计数和最终物化状态为准。

### 磁盘故障单测

`worlddelta` 通过内部文件系统边界接收确定性故障，不改变生产路径：

| 故障 | 预期与验证 |
|---|---|
| journal write `ENOSPC` | `Apply` 返回错误，revision/内存状态不前进，重开仍只恢复旧 revision |
| journal `fsync EIO` | 写入的未提交帧被截断，不 materialize，重开不出现该记录 |
| checkpoint temp write `ENOSPC` | 已 fsync 的 mutation 仍返回成功，checkpoint error 独立暴露 |
| checkpoint rename `EACCES` | 旧 journal 继续可追加，后续 mutation 与重开恢复不受影响 |
| 最新 checkpoint 损坏 | 回退到上一份 checkpoint 并 replay journal 尾段（原回归测试） |

服务端 handler 另有回归：关闭已打开的 journal 后执行容器 mutation，客户端
收到 `state_write_failed`，同房间成员收不到伪造的成功广播。

## P1 成员角色与踢出

入口：

```bash
python3 server/world_members_e2e.py
```

最终记录：[p1-members-20261225T061054Z.json](p1-members-20261225T061054Z.json)
（同版首次通过记录保留在 `p1-members-20261225T061027Z.json`）。

真实 Go 进程完成创建、三人加入、角色变更、停服和重启：

- 创建者隐式拥有全部管理权限；管理员不能创建其他管理员、不能修改或踢出
  创建者/其他管理员；
- 管理员可把普通成员切换为只读或切换回来，并可踢出普通/只读成员；
- 只读成员申请 lease 和直接提交容器 mutation 都收到 `read_only`，不能取得
  协调者身份；协调者交接会跳过只读成员；
- 踢出会立即撤销其 lease、从在线房间移除，并把 identity 写入 blocked；
  被移出的 identity 用世界 ID 再加入会收到 `blocked`；
- 只有创建者可以解除限制；解除后恢复普通成员资格，原只读/管理员角色不会
  自动恢复；
- 重启后创建者/管理员/只读角色仍持久存在，管理员仍可进入并合法修改世界。
