# 验收证据

这里只保留每个最终能力的一份代表性原始记录，以及当前未解决问题的证据。重复通过、中间失败迭代和大型探针原始数据已从工作树删除，需要追溯时查看 Git 历史。

## 1.0 发布工程

| 能力 | 记录 |
|---|---|
| 协议版本握手 | [1.0-protocol-version-20261225T130117Z.json](1.0-protocol-version-20261225T130117Z.json) |
| 入站 schema 与帧上限 | [1.0-protocol-schema-20261225T132221Z.json](1.0-protocol-schema-20261225T132221Z.json) |
| 稳定错误码 | [1.0-error-codes-20261225T133632Z.json](1.0-error-codes-20261225T133632Z.json) |
| Simulation ownership 不变量 | [1.0-worldsim-invariants-20261225T134048Z.json](1.0-worldsim-invariants-20261225T134048Z.json) |
| SeaTruck topology fuzz | [1.0-seatruck-topology-fuzz-20261225T134500Z.json](1.0-seatruck-topology-fuzz-20261225T134500Z.json) |
| 持久化 schema 兼容 | [1.0-schema-compat-20261225T134534Z.json](1.0-schema-compat-20261225T134534Z.json) |
| 写权限生命周期 | [1.0-lifecycle-cleanup-20261225T135226Z.json](1.0-lifecycle-cleanup-20261225T135226Z.json) |
| 发布面审计 | [1.0-release-surface-20261225T175303Z.json](1.0-release-surface-20261225T175303Z.json) |

生产与 E2E 严格构建均为 0 警告；生产 DLL 禁止测试入口与环境覆盖，E2E 产物独立输出到 `src/BelowZeroMultiplayer/bin/E2E/`。

## P1 / P2 功能

| 能力 | 代表记录 |
|---|---|
| 四玩家真实容量与恢复 | [p1-stress-final-20261225T054330Z.json](p1-stress-final-20261225T054330Z.json) |
| 多 World 协议机器人 | [p1-bot-passed-20261225T102432Z.json](p1-bot-passed-20261225T102432Z.json) |
| 成员角色、只读与踢出 | [p1-members-20261225T133824Z.json](p1-members-20261225T133824Z.json) |
| 四区域空间恢复 | [p1-spatial-passed-20261225T094638Z.json](p1-spatial-passed-20261225T094638Z.json) |
| 空间协议验证 | [p1-spatial-protocol-20261225T101034Z.json](p1-spatial-protocol-20261225T101034Z.json) |
| 长周期真实进程重启 | [p2-cycle-20261225T101043Z.json](p2-cycle-20261225T101043Z.json) |
| Simulation 协议与重启 | [p2-simulation-protocol-20261225T110213Z.json](p2-simulation-protocol-20261225T110213Z.json) |
| SeaTruck 协议与重启 | [p2-seatruck-protocol-20261225T113712Z.json](p2-seatruck-protocol-20261225T113712Z.json) |
| 机器跨 Go 重启 | [p2-machines-host-checkpoint-20261225T204500Z.json](p2-machines-host-checkpoint-20261225T204500Z.json) |
| Unity 机器到协议观察者 | [p2-machines-live-20261225T205100Z.json](p2-machines-live-20261225T205100Z.json) |
| 机器字段真实重启 | [p2-machines-protocol-20261225T124628Z.json](p2-machines-protocol-20261225T124628Z.json) |

真实双 Unity 已记录：guest 7 只 / host 40 只 creature owner、无同 UID 双 owner、重启接管 48 只；SeaTruck 六节拆为 1+5；私人状态、基地和机器跨重启一致。原始大体积探针数据不再长期保存。

## GAM-01 生物攻击门控

成功记录：
[1.0-creature-attack-20261226T015100Z.json](1.0-creature-attack-20261226T015100Z.json)

- owner BruteShark 获得本地 simulation ownership；最终 `allowed_damage=3`，直接伤害探针 health `100→99`。
- follower 未获得 owner；强制攻击被入口拦截，`follower_blocked`，最终伤害探针 `100→100`，`blocked_scan=36 / choose=13 / start=1 / damage=1`。
- 两端 BepInEx 日志均确认 Harmony 已挂载，无 `Patching exception`。
- 严格校验器要求 host/guest UID 一致、owner/ follower 权限正确、入口与最终伤害层都有真实 blocked 计数。
- Go 与 Unity 重启后 reopen 仍通过；临时插件和存档已恢复。

历史失败记录：

[1.0-creature-attack-failed-guest-worldopen-20261225T151800Z.json](1.0-creature-attack-failed-guest-worldopen-20261225T151800Z.json)

- host 健康运行至自身 880 秒 `WorldOpen` 超时。
- guest 固定在 `restore=0;announced=0;waiting=1;player=1;active_session=1;in_world_session=1;spawn=0;player_id=2`。
- guest 主线程持续位于 Unity/Mono 原生 tick；服务端 0 协议拒绝、0 异常。
- 该版本没有 `result-guest.json`；根因已修复，此文件只保留审计价值。
