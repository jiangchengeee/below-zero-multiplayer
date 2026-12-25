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

## 1.0.0 发布工程验收

### 协议版本握手

记录：[1.0-protocol-version-20261225T130117Z.json](1.0-protocol-version-20261225T130117Z.json)

真实 Go 进程 1.24 秒完成四类握手：

- 匹配版本 1：`WELCOME <playerId> <identity> 1`；
- 缺版本和畸形版本：`PROTOCOL_REJECTED version_required 0 1`；
- 客户端版本 999：`PROTOCOL_REJECTED version_mismatch 999 1`；
- 被拒绝连接等待 150 ms 未收到迟到 `WELCOME`，不会先分配 playerId。

客户端同时校验 `WELCOME` 中的服务端版本；拒绝后停止重连并显示中英文错误，不把不兼容连接带进房间状态。

### 入站协议 schema 与帧上限

记录：[1.0-protocol-schema-20261225T132221Z.json](1.0-protocol-schema-20261225T132221Z.json)

真实 Go 进程验证：

- 参数不足 `POS`、未知消息、奇数字段 `ENTITY_FIELDS` 均返回 `ERROR protocol_invalid`；
- 513 KiB 超限帧在进入 dispatch 前被传输层拒绝并关闭连接；
- 协议审计覆盖 dispatcher 的全部入站类型，包括 exact、range 和 stride 三类 shape；
- 合法空值（空手、空搜索、空 room 名称、空 container slot）仍保留；
- 512 KiB 帧、384 KiB 单参数和 1200 B 裸 UDP 边界写入 [通信协议与边界](../18-通信协议与边界.md)。

### 生物攻击门控：GAM-01 失败迭代（未通过）

失败记录：
[1.0-creature-attack-failed-guest-worldopen-20261225T151800Z.json](1.0-creature-attack-failed-guest-worldopen-20261225T151800Z.json)

- 统一 schema 将客户端已发布的 4 参数 `RESPAWN x y z hasBed` 错写成 3 参数，真实双 Unity 运行中服务端持续拒绝复活点广播；修复为 4 参数并增加线协议正向测试后，重跑服务端已无协议拒绝。
- E2E 在等待世界就绪时写 `wait-guest.txt`。本轮诊断固定在 `restore=0;announced=0;waiting=1;player=1;active_session=1;in_world_session=1;spawn=0;player_id=2`，guest 尚未进入物化恢复，更未进入攻击 settle/action。
- guest 主线程仍持续占用约 105% CPU；进程栈采样位于 Unity/Mono 原生 tick，并非 Python 脚本、Go 服务或 Harmony 崩溃。
- host 一直正常发布状态，直到自身 880 秒驱动超时生成失败报告；Go 服务端本轮 0 协议拒绝、0 异常。清理器已停止两端 Unity 与服务，并恢复临时插件和存档。
- 本轮没有 `result-guest.json`，因此没有 owner/follower 伤害结论；GAM-01 保持未开始，不能把 host 报告当成通过证据。

### 稳定错误码与本地化

记录：[1.0-error-codes-20261225T133632Z.json](1.0-error-codes-20261225T133632Z.json)

真实 Go 进程验证：

- 非法人数：`ERROR room_max_players_range`；
- 不存在房间：`ERROR room_not_found missing-room`；
- 未入房聊天：`ERROR room_not_joined`；
- 超大存档上传：`ERROR save_too_large`；
- 协议 shape 错误继续统一返回 `ERROR protocol_invalid`。

客户端 `Loc.ServerError` 按 code 输出中英文，`WorldErrorText` 补齐 base/entity/topology/machine/storage 状态码；完整目录见 [错误码与恢复提示](../19-错误码与恢复提示.md)。

### 新写入口的只读、踢出与未入会话拒绝

真实进程记录：[p1-members-20261225T133824Z.json](p1-members-20261225T133824Z.json)

- 只读成员尝试 simulation claim：`SIM_DENIED ... read_only`；
- 只读成员绕过 lease 写 SeaTruck topology：`LEASE_DENIED mutation ... read_only`；
- 只读成员写私人状态：`WORLD_ERROR player read_only`；
- 被踢成员再次发送 simulation claim：`SIM_DENIED ... not_in_session`；
- 被踢成员 stale 无会话状态不会写入或广播；
- 服务重启后 creator/admin/readonly 角色保持，普通管理员写入仍可提交 revision 1。

### Simulation Ownership 不变量

记录：[1.0-worldsim-invariants-20261225T134048Z.json](1.0-worldsim-invariants-20261225T134048Z.json)

`go test -race -json ./internal/worldsim`：10 个测试全部通过，耗时约 1.27 秒，包含：

- acquire/renew/release、busy 和 exclusive 抢占；
- 精确 TTL 到期边界与 epoch 高水位不重用；
- 同 identity 新 playerID 接管后，旧连接的 authorize/renew/release 全部失败；
- exclusive claim 不能被 transient 请求降级，返回 `kind_change`；
- World scope 隔离、排序 list、重复 release/prune 幂等；
- 3,000 步随机操作逐步对照参考模型；
- 12 goroutine × 500 次并发操作在 race detector 下通过。

随机模型实际发现并修复了 Renew 未推进 epoch 高水位的漏洞；连接级 owner 修复也关闭了旧连接释放新 owner 的路径。

### SeaTruck topology 图与 fuzz

记录：[1.0-seatruck-topology-fuzz-20261225T134500Z.json](1.0-seatruck-topology-fuzz-20261225T134500Z.json)

- snapshot canonical round-trip：10 workers、3 秒、670,993 次执行、223,641 次/秒，PASS；
- delta apply：10 workers、3 秒、354,109 次执行、118,028 次/秒，PASS；
- Go 4 个常规测试、2 个 fuzz target，C# Core 8 个 topology 测试；
- 服务端非法矩阵覆盖单向边、环、重复 UID、跨组边、主舱非链头和超限 payload，全部拒绝，manifest revision 保持 0；
- 修复 Go/C# 编码器未检查 base64 后 32 KiB 上限的问题，保证接受的图可以规范化 re-encode/re-parse。

### 持久化 schema 与兼容策略

记录：[1.0-schema-compat-20261225T134534Z.json](1.0-schema-compat-20261225T134534Z.json)

`go test -race -count=1` 实际执行 server/worlddelta/worldstore 共 104 个测试，全部通过：

- World manifest 当前版本 1，未来版本、缺版本和未知字段均拒绝；
- journal frame/JSON 与 checkpoint envelope/snapshot 保持版本 1，严格拒绝未知字段、尾随 JSON、损坏校验和未来版本；
- durable entity wrapper 新写显式 `schema_version=1`，历史缺版本记录只按已登记的 legacy v1 读取；未知 kind/UID/field/value 拒绝；
- player_state 外层显式版本 1，旧 wrapper 兼容读取；内层 header 版本、未知 record、base64 与 SHA-256 fingerprint 都必须一致；
- World prepare 改为加载所有 `entity.*` durable wrapper，避免新增 `basemachine`/`seatrucktopology` 在重启时被局部 kind 白名单漏掉；
- 同一版本代码完成真实 Go 进程 `world_restart_e2e.py`：导入、双玩家修改、优雅关世界、重启恢复，restored revision 22。

完整字段矩阵、legacy 例外面与未来字段决策树见 [持久化 Schema 与兼容策略](../20-持久化Schema与兼容策略.md)。

### 写权限生命周期与清理顺序

记录：

- [1.0-lifecycle-invariants-20261225T135307Z.json](1.0-lifecycle-invariants-20261225T135307Z.json)
- [1.0-lifecycle-cleanup-20261225T135226Z.json](1.0-lifecycle-cleanup-20261225T135226Z.json)
- 失败测试脚本迭代也保留在 [1.0-lifecycle-cleanup-failed-harness-iterations-20261225T135226Z.json](1.0-lifecycle-cleanup-failed-harness-iterations-20261225T135226Z.json)

`go test -race -count=1` 实际执行 server/worldlease/worldsim 共 110 个测试，全部通过：

- 资源 lease 也绑定 `identity + playerID`，旧连接的 acquire/renew/authorize/release 与清理不能影响重连后的新 owner；
- 普通断线只清当前 World scope；踢出/只读按 identity 清该 World 内全部连接；
- 7 个生命周期场景验证断开、踢出、只读、协调者交接、关世界、优雅停机和 stale cleanup；
- 踢出与只读的模拟权释放广播发生在成员角色更新之前；关世界在 `WORLD_CLOSED` 前清完全 scope；停机在 checkpoint 前撤销 sim 与资源/拓扑 lease。

真实 TCP Go 进程 E2E 总耗时 0.647 秒，0 server 行为失败：

- 只读成员继续取得 sim/拓扑被拒，后续普通成员可立即取得；
- 踢出前持有 sim + topology 的成员被撤销，其他在线成员立即取得两种权限；
- host 断开后 handoff 给 guest；guest 自己的 sim 可续租、拓扑 lease 可续租，host 的 sim/资源 lease 立即释放；
- guest 关世界后，新连接无需等待 TTL 即取得 2 个 sim 与 topology；
- 持有写权限时 SIGTERM，Go 退出码 0、manifest `OFFLINE`，重启后同一 World 可重新取得 sim/topology。

完整路径矩阵与失败策略见 [写权限生命周期与清理顺序](../21-写权限生命周期与清理顺序.md)。

### 测试钩子与发布构建隔离

记录：[1.0-release-surface-20261225T140602Z.json](1.0-release-surface-20261225T140602Z.json)

`python3 tools/audit_release_surface.py` 实际执行生产与 E2E 两轮严格 Release 构建：

- 两轮均启用 `TreatWarningsAsErrors=true`，结果 0 warning / 0 error；
- 11 类测试/自动化 token 在 `src/BelowZeroMultiplayer` 与 `src/WorldSync.Core` 的全部出现都位于 `#if BZM_E2E`；
- 生产 DLL 557,056 B：`BZM_E2E_*`、`BZM_UI_PREVIEW`、`WorldStateTestDriver`、`BZM-E2E`、`ForTest`、`CaptureDebug`、`HoldForTest`、调试操作与 `ExplicitTestOverride` 全部命中 0；
- 生产 DLL 仍包含正常能力 `BZM_PROFILE`、`WorldLeaseReplication`、`WORLD_OPEN`；
- E2E DLL 589,824 B：上述测试驱动、环境覆盖、强制 Steam stub、测试身份与操作入口全部存在；
- 测试启动器统一构建 `bin/E2E`，不再用普通 Release DLL 执行 Unity 自动化。

完整编译边界与环境变量白名单见 [测试钩子与发布构建隔离](../22-测试钩子与发布构建隔离.md)。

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

## P1 四 Unity 物理分散区域

入口：

```bash
python3 tools/run_p1_spatial_e2e.py --timeout 900 --settle 5
python3 server/world_spatial_e2e.py
```

最终真实数据：

- [p1-spatial-passed-20261225T094638Z.json](p1-spatial-passed-20261225T094638Z.json)
- [p1-spatial-protocol-20261225T094703Z.json](p1-spatial-protocol-20261225T094703Z.json)

真实 Unity 场景把四个客户端分别传送到成熟存档中的四组实际容器区域。四端
各自移动一件真实物品，服务端 checkpoint 逐项确认 4 个目标容器都包含对应
物品；四个客户端随后进入下一角色区域，四组跨区 materialized 验证全部通过。
退出四端并重启 Go 后，一个新 Unity 依次进入 host/guest/member2/member3
四个区域，四次恢复全部通过。

| 指标 | 真实值 |
|---|---:|
| 总耗时 | 728.13 s |
| server 采样 | 1,155 samples / 603.338 s |
| Go RSS 平均 / 峰值 | 15.03 / 52.67 MiB |
| Go CPU 平均 / 峰值 | 1.75% / 10.3% |
| revision / checkpoint | 684 / 684 |
| world-root 峰值 | 10,423,049 B |
| journal / checkpoint 峰值 | 488,797 / 441,090 B |
| state write failure / panic | 0 / 0 |

另一条纯协议空间路由测试让四端各自只上报本区域 `ENTITY_LOADED` 容器集合。
四端均得到 `own_moves=1, foreign_moves=0`，验证显式激活集合确实阻止无关
区域 live mutation。真实 Unity 中所有对象可能仍在 active set 内，因此四
Unity 测试记录实际 fanout，不强行把“全部 active”误判成路由失败。

P1 完成部署：

- 云端备份：`/opt/bzm/backups/20261225-094722-p1-complete`，含旧 binary、
  systemd unit 和完整 world-root tar；
- 云端 Linux binary：`93c12f7d69b8a4e095b21c94f46832254af64b5bb423fe4c5ba106a4fba47b43`；
- systemd active，TCP 与 UDP/KCP 同时监听 7888；
- 公网真实 TCP 冒烟：创建 World、上传 base、加入、只读 lease `read_only`
  拒绝、协调者冻结均通过；
- 公网真实 Unity 双客户端 KCP 存档快照通过；
- 本机插件 DLL：`9255399ca767f5c9f296dea2ddd2ae09e3aee45b02b47b5822e3c0ea74b619b5`。

## P2 状态覆盖迭代

### 玩家氧气/复活点与基地 runtime

真实双 Unity + Go 重启记录：

- [p2-player-base-20261225T175924Z.json](p2-player-base-20261225T175924Z.json)
- [p2-playerstate-20261225T180538Z.json](p2-playerstate-20261225T180538Z.json)

严格检查：

- guest 与 reopen 的完整 `player_state` payload 完全相同；
- `OXYGEN 225/225`、`RESPAWN -177.453659/-5.846783/-488.9987`、
  bed/interior UID `4b21582c-ecfc-49f7-bd94-cacf07e78edb` 逐字段一致；
- 测试动作确实把 oxygen 写到 `90/225`；重新加载时角色已回到有氧环境并自然
  回满，因此最终 225 是环境恢复值，不把自然回氧误报成丢状态；
- 两个 base runtime 的真实 durable 字段均包含 hull/leaking：
  `9/0` 与 `6.31477356/0`；
- host 捕获 41 个 creature，41/41 均包含 x/y/z、四元数和 vx/vy/vz；跟随端
  capture 不写行为字段，服务端拒绝非 host 的行为 mutation。

### 100 次会话与进程重启

记录：[p2-cycle-20261225T100350Z.json](p2-cycle-20261225T100350Z.json)

```text
cycles=100, restarts=10, duration=6.67s
revision=100, checkpoint=100
final item=box-a, expected=box-a, errors=0
manifest=697 B, journal=445 B, checkpoint=4978 B
```

每轮真实打开、lease、搬运、关闭与 checkpoint；每 10 轮真实停止并重建 Go
进程。该数据验证 journal 分段切换和重复恢复，不使用内存 mock。

### 15 分钟高负载 soak

记录：[p1-bot-passed-20261225T102432Z.json](p1-bot-passed-20261225T102432Z.json)

| 指标 | 真实值 |
|---|---:|
| 结果 | 通过，0 error / 0 write failure / 0 panic |
| 时长 / 采样 | 906.97 s / 1,748 samples / 905.298 s |
| 在线连接 | 16（4 World × 4） |
| mutation 确认 | 29,647 / 30,027 attempted |
| 同 identity restore | 379 |
| RSS 平均 / 峰值 | 17.30 / 21.17 MiB |
| CPU 平均 / 峰值 | 3.06% / 14.2% |
| revision 合计峰值 | 30,955 |
| checkpoint 合计峰值 | 30,832 |
| world-root 峰值 | 1,884,359 B |
| journal / checkpoint 峰值 | 442,556 / 1,657,722 B |
| 转发 / 丢 / 重 / 乱序 / 延迟 / 断线 | 571,518 / 764 / 20,356 / 2,721 / 288,219 / 380 |

最终四个 World revision 7674/7704/7727/7852；每个 World 8 个容器逐项一致且
16 个物品各只有一个副本。低于 180 秒短跑的峰值来自 checkpoint 分段清理后
稳定态，CPU/RSS 没有随 revision 数线性增长。

### B2 动态 Simulation Ownership 与 B-lite

真实双 Unity + Go 重启：
[p2-simulation-ai-20261225T110204Z.json](p2-simulation-ai-20261225T110204Z.json)

严格检查结果：

- `persistent-ai` 为 `ok=true`、`errors=[]`，host/guest/reopen 三份报告均通过；
- 同一会话 guest（非协调者）本地持有 `7` 只 creature，host 本地持有 `40` 只；
  host/guest 对 54 个已观察实体的 owner 判断一致；
- guest 的 7/7 owner creature 都捕获完整
  `x/y/z/qx/qy/qz/qw/vx/vy/vz` 与 health/action/home；示例 `action=idle`
  和 `leash`，归巢点与位姿来自真实 Unity 对象；
- 验收器按 creature UID 比较行为字段交集：没有任何 UID 同时被 host/guest
  本地模拟；
- 停止双客户端与 Go、再启动新 Go 和新 Unity 后，reopen 重新取得
  `48` 只本地 owner 并发布完整位姿，证明模拟权不依赖旧进程内存。

快速真实协议/磁盘重启：
[p2-simulation-protocol-20261225T110213Z.json](p2-simulation-protocol-20261225T110213Z.json)

- guest `SIM_ACQUIRE` 成功，host 对同一 creature 得到 `SIM_DENIED busy`；
- guest 释放后 host 取得模拟权，epoch/所有者广播与 server registry 一致；
- target player、target lock、aggression、action、home、pose/health 跨真实 Go
  进程重启逐字段一致，最终 revision/checkpoint 均为 19；
- B2 只持久化粗粒度语义，不持久化完整 AI brain；跟随端不会启动远端攻击
  组件，避免双伤害。

### SeaTruck 实时动态拓扑

成功记录：
[p2-seatruck-20261225T113709Z.json](p2-seatruck-20261225T113709Z.json)

- guest 调游戏原生 `SeaTruckSegment.OnClickDetachLever`，6 节海蛟号拆成
  `main:4b21582c-...`（1 节主舱）与 `mod:2ac72f67-...`（5 节模块链）；
- host、guest、reopen 的 `seatruck_topology_generation=2`、
  `seatruck_topology_groups=2`，完整规范快照逐字节一致；
- 快照保留 5 节模块链内部的前后方向，仅删除主舱到首个模块的方向边；
- Go 与 Unity 全停后重新打开，reopen 仍恢复相同 generation/拓扑。

快速协议记录：
[p2-seatruck-protocol-20261225T113712Z.json](p2-seatruck-protocol-20261225T113712Z.json)

保留 3 份真实失败迭代 `p2-seatruck-failed-*`：新 capture 无 group 标签被
规范化器误拒；同步回显把刚分离的链重新接回；原地合成动作会被原版
FixedUpdate 自动重连。最终用 Harmony postfix 同步捕获原生连接事件，并让
新 intent 在 own echo 中优先，修复后通过。

### 基地机器运行态

真实成熟存档发现 5 台机器：2 台制造机、过滤机、生物反应堆、核反应堆。
字段按稳定 base/component path 标识，连续水/盐计时、反应堆消耗与制作进度
进入 2 秒 dirty batch，配方开始/切换与制作状态切换立即提交。

真实快速闭环：
[p2-machines-live-20261225T205100Z.json](p2-machines-live-20261225T205100Z.json)

- 真实 Unity host 用游戏 `CrafterLogic.Craft` 启动 Pipe（TechType 515），
  时长 120 秒；
- 独立真实协议客户端加入同一 World 并完成 restore 后，在线收到
  `basemachine` 增量：`recipe=515`、`in_progress=1`、
  `progress=0.005135804`；
- host 本地报告同为同一 fabricator UID 与 Pipe 配方，证明不是只跑在
  客户端日志里的假广播。

真实 Unity checkpoint → Go 重启：
[p2-machines-host-checkpoint-20261225T204500Z.json](p2-machines-host-checkpoint-20261225T204500Z.json)

- host 写出 checkpoint 后 revision=43，状态为
  `craft_duration=120.101563`、`recipe=515`、`in_progress=1`；
- 新 Go 进程从同一 world-root materialized restore，制造机仍运行，
  progress 从 `0.0669` 自然推进到 `0.0898`；
- 结论是“制造中状态确实由 Unity 捕获、落盘并跨 Go 重启恢复”，不是仅凭
  baseline 或内存本地状态判断。

协议重启记录：
[p2-machines-protocol-20261225T124628Z.json](p2-machines-protocol-20261225T124628Z.json)

- 过滤机 water/salt 字段经真实 Go 进程重启逐字段保持，revision/checkpoint
  均为 22；
- 机器测试暴露并修复 `ENTITY_FIELDS` 客户端数组多一个空参数的问题；此前
  所有动态实体增量都会被服务端严格校验静默丢弃，baseline 掩盖了该 bug；
- 机器运行抑制只在 restore ready 后生效，避免阻塞 `WorldOpen` 初始化；
- 测试器清理 232 个已退出 PID 的 `bzm_p*` 临时目录（2.1GB），不触碰普通
  `slot*` 或活进程存档。

### 域覆盖真实样本

记录：[p2-domain-coverage-20261225T180912Z.json](p2-domain-coverage-20261225T180912Z.json)

- 7/7 载具记录包含 `class`，样本为 `seatruck`、`power=.994949937`、
  `maxpower=400`、`docked=0`、`health=.981643558`；
- 2/2 base runtime 包含 power/maxpower/health/hull/leaking；
- 37 个当前激活 creature 全部包含 pose + velocity；
- 该成熟存档没有暴露带明确布尔状态的 BaseHatch/BaseDoor/BaseWindow 样本，
  适配器跳过空状态，不制造 `open=0` 假记录；后续用具体模块存档补实机验收。

开发过程保留 18 份 `p1-spatial-failed-*.json` 迭代记录，暴露并修复了：

- 多个 Unity 同时加载时 Mono 原生崩溃 → guest、member2、member3 串行 ready；
- 测试搬运用错 `RemoveItem` 布尔语义、显式/自动 mutation 双发 → 测试动作
  在 `RunApplying` 中只改 Unity，统一显式排队 TAKE/MOVE；
- Unity 延迟 remove 把已移动对象从目标容器回删 → 重建对象/desired-state
  身份保护；
- 协调者在异步 restore 未稳定时发布全量容器快照并覆盖 rev → 持久 Session
  必须 restore ready、pending 重建清空且稳定 3 秒后才能发布 baseline；
- 测试选中的小容器容量已满但服务端 reducer 不模拟容量 → 空间动作从少物品
  容器移向同区域更大容器，并在 checkpoint 与服务端 materialized 层验证。
