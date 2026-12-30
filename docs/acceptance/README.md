# 验收证据

这里只保留每个最终能力的一份代表性原始记录，以及当前未解决问题的证据。重复通过、中间失败迭代和大型探针原始数据已从工作树删除，需要追溯时查看 Git 历史。

## 1.0.1 开发验证

[大倾角离座、四程换驾与三端换主](1.0.1-tilt-and-handoff-local-20261230.json)记录同一生产版本下的双端和三端回归，包含复活点绑定、停车、乘客同步及争抢物品归属。

[争抢拾取、四人同服与海蛟号长航程](1.0.1-loot-handoff-local-20261230.json)记录双端换主前后的物品归属、四人测试范围和双向换驾结果。

[断线换主与快照恢复](1.0.1-handoff-local-20261230.json)按 TCP、KCP 分别记录交接耗时、容器物品归属、隐藏电池槽电量和重开结果。

[客户端重构与换主](1.0.1-refactor-local-20261230.json)记录构建审计、分阶段双端回归、身份、新开档和服务端换主修复后的验证。

[打印与载具建造动画](1.0.1-animation-local-20261229.json)记录双端成形进度、画面摘要、手势、工具特效、制造库存与驾驶授权回归。

[进场与握姿](1.0.1-visibility-local-20261228.json)记录首次生成时序、舱内初始状态和双手握持画面摘要。

[动作与设备细节](1.0.1-animation-details-local-20261228.json)记录挥刀片段、握姿、八种设备、充电槽、换驾及重启结果。

[设备动画](1.0.1-machine-fx-local-20261228.json)记录双端动画参数和重启核对。

[负载与驾驶延迟](1.0.1-motion-load-local-20261228.json)包含生物批量提交对照、KCP 换驾压测、双 Unity 收发配对、短程和加长输入测试。原始日志保存在本机。

[驾驶延迟与舱内复活](1.0.1-motion-local-20261228.json)保留脚本对照、原版移动输入、换驾和重启核对。计时来自本机隔离进程，原始日志保存在本机。

[房主先行驶、客机迟加入](1.0.1-seatruck-late-join-local-20261228.json)包含旧版对照、错位注入和正常加载。

[海蛟号双端换驾、停车恢复和故障回归](1.0.1-seatruck-ride-local-20261228.json)区分原始运行结果和后续复核，保留旧版误通过样本。

[局部回读、连续恢复与故障压测](1.0.1-sync-local-20261227.json)包含前后对照和长等待差异。原始日志留在测试机，摘要记录运行目录名及原始报告 SHA-256。

## 1.0 发布工程

| 能力 | 记录 |
|---|---|
| 协议版本握手 | [1.0-protocol-version-20261225T130117Z.json](1.0-protocol-version-20261225T130117Z.json) |
| 入站 schema 与帧上限 | [1.0-protocol-schema-20261225T132221Z.json](1.0-protocol-schema-20261225T132221Z.json) |
| 稳定错误码 | [1.0-error-codes-20261225T133632Z.json](1.0-error-codes-20261225T133632Z.json) |
| Simulation ownership 不变量 | [1.0-worldsim-invariants-20261225T134048Z.json](1.0-worldsim-invariants-20261225T134048Z.json) |
| SeaTruck topology fuzz | [1.0-seatruck-topology-fuzz-20261225T134500Z.json](1.0-seatruck-topology-fuzz-20261225T134500Z.json) |
| 持久化 schema 兼容 | [1.0-schema-compat-20261225T134534Z.json](1.0-schema-compat-20261225T134534Z.json) |
| 写权限生命周期、P2 即时权限与协调者交接 | [1.0-lifecycle-cleanup-20261226T022740Z.json](1.0-lifecycle-cleanup-20261226T022740Z.json) |
| 房间策略改版后的踢出与权限清理 | [1.0-lifecycle-cleanup-20261226T080735Z.json](1.0-lifecycle-cleanup-20261226T080735Z.json) |
| 公开/私有、精确 UID、直接/申请加入、批准/拒绝/踢出及重启 | [1.0-room-policy-20261226T080733Z.json](1.0-room-policy-20261226T080733Z.json) |
| 最终 UI 改版后的真实双 Unity 持久房间 | [1.0-final-ui-persistent-world-20261226T080640Z.json](1.0-final-ui-persistent-world-20261226T080640Z.json) |
| 旧大厅复用与房间策略 UI/协议复核 | [1.0-room-policy-ui-20261226T060900Z.json](1.0-room-policy-ui-20261226T060900Z.json) |
| 发布面审计 | [1.0-release-surface-20261226T120417Z.json](1.0-release-surface-20261226T120417Z.json) |
| Windows amd64 服务端交叉构建 | [1.0-windows-server-build-20261225T193121Z.json](1.0-windows-server-build-20261225T193121Z.json) |
| Linux RC 公网部署、冒烟与回滚 | [1.0-linux-public-rollback-20261226T024228Z.json](1.0-linux-public-rollback-20261226T024228Z.json) |
| Linux 1.0.0 最终部署与公网重启恢复 | [1.0-linux-public-final-20261226T044916Z.json](1.0-linux-public-final-20261226T044916Z.json) |
| 房间策略改版 Linux 部署、备份与公网策略冒烟 | [1.0-linux-policy-deploy-20261226T060946Z.json](1.0-linux-policy-deploy-20261226T060946Z.json) |
| 房间详情参考图还原与最终生产部署 | [1.0-room-detail-polish-deploy-20261226T062827Z.json](1.0-room-detail-polish-deploy-20261226T062827Z.json) |
| 我的房间：转让、删除、退出与双列表 | [1.0-my-rooms-deploy-20261226T071722Z.json](1.0-my-rooms-deploy-20261226T071722Z.json) |
| 载具停靠持久化修复与生产部署 | [1.0-dock-persistence-deploy-20261226T113716Z.json](1.0-dock-persistence-deploy-20261226T113716Z.json) |
| 最终 UI 两档分辨率自动点击与 12 张截图 | [1.0-final-ui-click-20261226T081000Z.json](1.0-final-ui-click-20261226T081000Z.json) |
| 最终全部非 Windows 可执行回归 | [1.0-final-nonwindows-regression-20261226T082929Z.json](1.0-final-nonwindows-regression-20261226T082929Z.json) |
| Windows Server 2022 服务端生命周期、监听与备份恢复（REL-02） | [1.0-windows-rel02-server-20261227T035429Z.json](1.0-windows-rel02-server-20261227T035429Z.json) |
| Windows Unity 主机与 Mac TCP 客机联机（REL-03） | [1.0-windows-rel03-unity-tcp-20261227T035429Z.json](1.0-windows-rel03-unity-tcp-20261227T035429Z.json) |
| 公网 macOS↔Windows KCP 双端验证（REL-04/REL-10） | [1.0-windows-kcp-rel04-rel10-20261227T035429Z.json](1.0-windows-kcp-rel04-rel10-20261227T035429Z.json) |
| Windows 匿名身份、profile 与损坏恢复（REL-05） | [1.0-windows-rel05-identity-20261227T035429Z.json](1.0-windows-rel05-identity-20261227T035429Z.json) |
| 最终三平台产物、Linux 部署清理与公网冒烟 | [1.0.0-final-deploy-20261227T035900Z.json](1.0.0-final-deploy-20261227T035900Z.json) |
| 1.0.1 载具独占驾驶权、链级位置与双 Unity 回归 | [1.0.1-vehicle-authority-20261227T051500Z.json](1.0.1-vehicle-authority-20261227T051500Z.json) |
| 1.0.1 原版驾驶入口门禁、旧 TTL 后拒绝抢座与断线清理 | [1.0.1-vehicle-entry-gate-20261227T053622Z.json](1.0.1-vehicle-entry-gate-20261227T053622Z.json) |
| 1.0.1 乘客状态下海蛟号拆分、重拼与三端恢复 | [1.0.1-vehicle-entry-seatruck-passenger-20261227T053947Z.json](1.0.1-vehicle-entry-seatruck-passenger-20261227T053947Z.json) |
| 1.0.1 服务端审计：协议 v3 普通持久世界三端恢复 | [1.0.1-server-audit-persistent-world-20261227T060349Z.json](1.0.1-server-audit-persistent-world-20261227T060349Z.json) |
| 1.0.1 服务端审计：原版驾驶入口最终回归 | [1.0.1-server-audit-vehicle-entry-20261227T060349Z.json](1.0.1-server-audit-vehicle-entry-20261227T060349Z.json) |
| 1.0.1 服务端审计：海蛟号乘客与拓扑最终回归 | [1.0.1-server-audit-seatruck-passenger-20261227T060349Z.json](1.0.1-server-audit-seatruck-passenger-20261227T060349Z.json) |
| 1.0.1 海虾号停靠父节点、物理冻结与主动脱离下沉 | [1.0.1-vehicle-physics-boundary-20261227T072817Z.json](1.0.1-vehicle-physics-boundary-20261227T072817Z.json) |
| 1.0.1 UI 自动点击与无重叠：960×600 | [1.0.1-ui-click-960x600-20261227T070115Z.json](1.0.1-ui-click-960x600-20261227T070115Z.json) |
| 1.0.1 UI 自动点击与无重叠：1280×720 | [1.0.1-ui-click-1280x720-20261227T070115Z.json](1.0.1-ui-click-1280x720-20261227T070115Z.json) |
| 1.0.1 载具物理修复后生产/测试发布面 | [1.0-release-surface-20261227T073023Z.json](1.0-release-surface-20261227T073023Z.json) |
| 条件验收：普通月池对接、控制室恢复与特殊容器 | [1.0-conditional-base-audit-20261226T113338Z.json](1.0-conditional-base-audit-20261226T113338Z.json)（GAM-12/13/16 全部通过） |
| 公开仓库卫生 | [1.0-public-repo-hygiene-20261225T193300Z.json](1.0-public-repo-hygiene-20261225T193300Z.json) |
| GPL-3.0 许可证与第三方声明 | [1.0-gpl-license-20261226T020811Z.json](1.0-gpl-license-20261226T020811Z.json) |
| 1.0.0 三平台产物与依赖 manifest | [1.0.0-manifest.json](../release/1.0.0-manifest.json) |

生产与 E2E 严格构建均为 0 警告；生产 DLL 禁止测试入口与环境覆盖，E2E 产物独立输出到 `src/BelowZeroMultiplayer/bin/E2E/`。

### Windows 实机收口

- Windows Server 2022、NVIDIA A10-4Q、驱动 `30.0.14.7404`。REL-02 发现并修复了目录 `Sync()` 在 Windows 上返回 `Access is denied` 的产品缺陷；文件本身先 flush/close，Windows 跳过不可用的目录 fsync，macOS/Linux 语义不变。
- `world_2126ef6c0b500fc2`：真实 `bzm-server.exe` 完成 TCP/KCP 同端口监听、创建/导入/加入/修改、协调者交接、关世界、重启、ZIP 备份、删除原 world-root 后还原并再次打开；revision 22、容器/能源/基地/GHOST/玩家状态均与预期一致。
- `world_e3908e0e4dd36a76`：Windows Unity host 真机创建并保持在线；Mac TCP guest 加入、移动物品并返回 `ok=true`。服务端恢复确认物品 UID `a69577e1-…` 最终位于目标容器 `343bb3f3-…`，源容器 `11b331bf-…` 不再包含它。
- `world_7efc4f6af8e229fe`：Mac KCP host 与 Windows KCP guest 经公网服务端同时在线；Windows 客机恢复 revision 213，完成物品移动并返回 `ok=true`，Mac 主机与 Windows 客机最终容器归属一致，服务端权威恢复一致。3 个本地 `baseruntime/worlditem` 非 owner 通知被 lease 拒绝后自动回滚重同步，未形成持久写入，目标容器动作成功。
- REL-05 五段结果均为 `ok=true`：`create=Created`、`reload=Loaded` 且字节不变、`profile=Created` 且身份不同、`recover=RecoveredFromCorruption` 且备份保留原损坏内容、`delete-create=Created` 且生成新身份。
- Windows 上真实 Unity 由交互式桌面会话启动。云助手后台会话无法显示 GUI；Steam 自定义参数确认/重启造成的 PID 空档由测试工具宽限处理，不改变生产插件。

### 最终 UI 截图

| 页面 | 960×600 | 1280×720 |
|---|---|---|
| 大厅 | [打开](screenshots/final-ui/lobby-960.png) | [打开](screenshots/final-ui/lobby-1280.png) |
| 我的房间 | [打开](screenshots/final-ui/myrooms-960.png) | [打开](screenshots/final-ui/myrooms-1280.png) |
| 房间详情 | [打开](screenshots/final-ui/detail-960.png) | [打开](screenshots/final-ui/detail-1280.png) |
| 转让房主 | [打开](screenshots/final-ui/transfer-960.png) | [打开](screenshots/final-ui/transfer-1280.png) |
| 创建房间 | [打开](screenshots/final-ui/create-960.png) | [打开](screenshots/final-ui/create-1280.png) |
| 游戏内房间页 | [打开](screenshots/final-ui/room-960.png) | [打开](screenshots/final-ui/room-1280.png) |

## P1 / P2 功能

| 能力 | 代表记录 |
|---|---|
| 四玩家真实容量与恢复 | [p1-stress-final-20261225T054330Z.json](p1-stress-final-20261225T054330Z.json) |
| 多 World 协议机器人 | [p1-bot-passed-20261225T102432Z.json](p1-bot-passed-20261225T102432Z.json) |
| 历史成员角色/只读/封禁模型（已被房主+成员模型取代） | [p1-members-20261225T184745Z.json](p1-members-20261225T184745Z.json) |
| 四区域空间恢复 | [p1-spatial-passed-20261225T094638Z.json](p1-spatial-passed-20261225T094638Z.json) |
| 空间协议验证 | [p1-spatial-protocol-20261226T080951Z.json](p1-spatial-protocol-20261226T080951Z.json) |
| 100 轮当前 P2 状态重启与磁盘上界 | [p2-cycle-20261226T080805Z.json](p2-cycle-20261226T080805Z.json) |
| Simulation 协议与重启 | [p2-simulation-protocol-20261225T110213Z.json](p2-simulation-protocol-20261225T110213Z.json) |
| SeaTruck 拆分、再拼接与重启 | [1.0-seatruck-reattach-20261225T190042Z.json](1.0-seatruck-reattach-20261225T190042Z.json) |
| 机器字段真实重启 | [p2-machines-protocol-20261225T124628Z.json](p2-machines-protocol-20261225T124628Z.json) |
| 制造机双 Unity 交叉应用与重启 | [1.0-machines-dual-unity-20261225T184500Z.json](1.0-machines-dual-unity-20261225T184500Z.json) |
| 制造机同机独占竞争 | [1.0-machine-conflict-20261225T192151Z.json](1.0-machine-conflict-20261225T192151Z.json) |
| 制造机 owner 断线接管 | [1.0-machine-takeover-20261225T192558Z.json](1.0-machine-takeover-20261225T192558Z.json) |
| 制造机材料一次扣除与产物一次生成 | [1.0-machine-exactly-once-20261226T041733Z.json](1.0-machine-exactly-once-20261226T041733Z.json) |
| 过滤机/反应堆生产 owner 门控与切换 | [1.0-machine-owner-runtime-20261226T022005Z.json](1.0-machine-owner-runtime-20261226T022005Z.json) |
| SeaTruck 拓扑应用失败回滚 | [1.0-seatruck-apply-rollback-20261226T022449Z.json](1.0-seatruck-apply-rollback-20261226T022449Z.json) |
| SeaTruck 乘客传播与座位链 | [1.0-seatruck-passenger-propagation-20261226T025218Z.json](1.0-seatruck-passenger-propagation-20261226T025218Z.json) |
| 失效目标的 B-lite 安全降级与新 owner 接管 | [1.0-creature-missing-target-20261226T033845Z.json](1.0-creature-missing-target-20261226T033845Z.json) |
| 同 identity 的 P2 重连与强断清理 | [1.0-identity-reconnect-20261225T192719Z.json](1.0-identity-reconnect-20261225T192719Z.json) |
| 服务器时间驱动的权限 TTL | [1.0-server-clock-ttl-20261225T192748Z.json](1.0-server-clock-ttl-20261225T192748Z.json) |
| Journal/checkpoint 故障注入 | [1.0-storage-fault-injection-20261225T192843Z.json](1.0-storage-fault-injection-20261225T192843Z.json) |
| 机器连续值 dirty batch 上界 | [1.0-machine-dirty-batch-20261225T193328Z.json](1.0-machine-dirty-batch-20261225T193328Z.json) |
| 16 连接 P2 流量与 RSS/CPU 预算 | [1.0-go-load-traffic-20261225T193627Z.json](1.0-go-load-traffic-20261225T193627Z.json) |
| 20 分钟 4×4 P2 故障 soak 与最终一致性 | [1.0-p2-fault-soak-20m-20261226T082928Z.json](1.0-p2-fault-soak-20m-20261226T082928Z.json) |
| 高激活集合真实双 Unity 容量 | [1.0-active-set-capacity-20261225T194044Z.json](1.0-active-set-capacity-20261225T194044Z.json) |
| 独立实体并发与共享 lease 串行 | [1.0-entity-concurrency-20261226T022706Z.json](1.0-entity-concurrency-20261226T022706Z.json) |
| 四端同场机器/SeaTruck/Creature 并发 | [1.0-four-player-integration-20261226T044408Z.json](1.0-four-player-integration-20261226T044408Z.json) |
| 普通主菜单大厅与 960/1280 视觉复核（部分） | [1.0-normal-ui-review-20261226T045610Z.json](1.0-normal-ui-review-20261226T045610Z.json) |
| 普通月池只停海蛟号主舱、车厢自动脱开及 33 容器恢复 | [1.0-moonpool-containers-20261226T112556Z.json](1.0-moonpool-containers-20261226T112556Z.json) |
| 创造模式临时副本中的控制室真实恢复与三端一致性 | [1.0-control-room-20261226T120357Z.json](1.0-control-room-20261226T120357Z.json) |
| 月池修复后的海蛟号拆分/重拼回归 | [1.0-seatruck-docking-regression-20261226T113338Z.json](1.0-seatruck-docking-regression-20261226T113338Z.json) |
| 普通玩家创建、进入、退出与同身份重进 | [1.0-manual-player-flow-20261226T052822Z.json](1.0-manual-player-flow-20261226T052822Z.json) |
| 1280×720 与 960×600 关键页面人工布局验收 | [1.0-manual-ui-layout-20261226T053449Z.json](1.0-manual-ui-layout-20261226T053449Z.json) |
| 旧 epoch 迟到消息隔离 | [1.0-stale-epoch-messages-20261226T022834Z.json](1.0-stale-epoch-messages-20261226T022834Z.json) |
| 重同步风暴上界 | [1.0-resync-storm-bound-20261226T024000Z.json](1.0-resync-storm-bound-20261226T024000Z.json) |
| TCP 丢行/重复/乱序/延迟故障与最终一致性 | [1.0-tcp-fault-proxy-20261226T034835Z.json](1.0-tcp-fault-proxy-20261226T034835Z.json) |
| KCP 可靠重传与裸 UDP 丢包故障 | [1.0-kcp-fault-proxy-20261226T034835Z.json](1.0-kcp-fault-proxy-20261226T034835Z.json) |
| 服务端 SIGKILL 后的机器与拓扑恢复 | [1.0-server-sigkill-recovery-20261226T030045Z.json](1.0-server-sigkill-recovery-20261226T030045Z.json) |
| 4/4 容量与 P2 成员重入 | [1.0-room-capacity-p2-20261226T023026Z.json](1.0-room-capacity-p2-20261226T023026Z.json) |
| P2 激活集合恢复与实时隔离 | [1.0-p2-active-set-20261226T023433Z.json](1.0-p2-active-set-20261226T023433Z.json) |

真实双 Unity 已记录：guest 7 只 / host 40 只 creature owner、无同 UID 双 owner、重启接管 48 只；SeaTruck 六节拆为 1+5 后接回单一主舱组，三端 generation=3 且快照一致；guest 启动 Pipe 后 host 与重启实例均恢复同一配方和进度；私人状态与基地跨重启一致。真实 Go/TCP 另验证同一 identity 换新 playerId 后恢复 member、私人状态和 B2/拓扑/机器，旧 owner 不复活。原始大体积探针数据不再长期保存。

## GAM-01 生物攻击门控

成功记录：
[1.0-creature-attack-20261226T015100Z.json](1.0-creature-attack-20261226T015100Z.json)

- owner BruteShark 获得本地 simulation ownership；最终 `allowed_damage=3`，直接伤害探针 health `100→99`。
- follower 未获得 owner；强制攻击被入口拦截，`follower_blocked`，最终伤害探针 `100→100`，`blocked_scan=36 / choose=13 / start=1 / damage=1`。
- 两端 BepInEx 日志均确认 Harmony 已挂载，无 `Patching exception`。
- 严格校验器要求 host/guest UID 一致、owner/follower 权限正确、入口与最终伤害层都有真实 blocked 计数。
- Go 与 Unity 重启后 reopen 仍通过；临时插件和存档已恢复。

## GAM-03 失效目标安全降级

成功记录：
[1.0-creature-missing-target-20261226T033845Z.json](1.0-creature-missing-target-20261226T033845Z.json)

- host 把已加载攻击性生物的 `lastTarget` 替换为随后销毁的 Unity 对象；原对象仍存在但身份无法解析时，也按同样规则降级。
- host 在释放 simulation owner 前捕获并发布 `target_kind=none / target_uid="" / target_locked=0 / aggression=0`。
- guest 接管 creature owner 后保持空目标和零攻击性；不存在新 owner 锁死旧目标。
- Go 与 Unity 重启后，reopen 从持久 World 恢复相同的四个安全字段；临时插件和存档已恢复。

## FLT-01 / FLT-02 TCP 与 KCP 故障

成功记录：
[1.0-tcp-fault-proxy-20261226T034835Z.json](1.0-tcp-fault-proxy-20261226T034835Z.json)、
[1.0-kcp-fault-proxy-20261226T034835Z.json](1.0-kcp-fault-proxy-20261226T034835Z.json)

- TCP 行代理实际注入 1 次重复写、1 次下行丢弃和 3 次延迟乱序；重复写只增加 1 个 revision，丢弃的机器 delta 通过 materialized 重同步恢复。迟到机器的旧 lease、旧拓扑 lease 和旧 creature simulation 写入全部返回 `lease_denied:not_owned`，最终机器 `222`、拓扑 generation `2`、creature aggression `0.1`，owner 保持 guest/host/guest。
- KCP 测试在真实 UDP 代理上丢弃 15 个 KCP 包和 15 个裸 UDP 包、重复 26 个、延迟 19 个；观察到 10 次 KCP 数据段重传，机器、拓扑与 Creature 最终状态和 owner 全部一致。
- 同一 socket 的 80 个不可靠位置样本只送达 65 个唯一包并出现 12 个重复，验证裸 UDP 不会伪装成可靠状态；`go test -race` 通过。

## GAM-04 制造材料与产物单次闭环

成功记录：
[1.0-machine-exactly-once-20261226T041733Z.json](1.0-machine-exactly-once-20261226T041733Z.json)

- guest 通过原版 `CrafterLogic.ConsumeResources` 与 `CrafterLogic.Craft` 制作 `CookedArcticPeeper`；配方 `4527` 恰好消耗 1 个 `ArcticPeeper(2578)`，角色库存恰好新增 1 个成品，库存总数因 1 换 1 保持 32。
- 非制造者 host 的原料与成品数量前后不变，装备和快捷栏不变；早期真实运行发现 transient follower 在完成帧可能重复拾取，修复后重复产物消失。
- guest 报告与 Go/Unity 重启后的 reopen 在库存、装备和快捷栏上完全一致；三端制造机最终均为 `recipe=-1 / in_progress=0`，worlditem 集合同为空。

## PRF-02 20 分钟带故障长跑

成功记录：
[1.0-p2-fault-soak-20m-20261226T040652Z.json](1.0-p2-fault-soak-20m-20261226T040652Z.json)

- 4 World × 4 客户端持续 1200 秒，发送 361,388 条消息、300.4 msg/s；2,190 次采样中峰值 RSS 17.61 MiB、CPU 18.4%，均低于 64 MiB / 30% 预算。
- 16 个代理合计真实注入 403 次丢弃、441 次重复和 155 次延迟；停止长跑后用确定性直通规则写入最终样本。
- 4 个 World 的 16 台机器、16 只 Creature、SeaTruck 拓扑、容器和 live owner 全部按预期恢复；机器值 `800..815`、creature `0.90..0.75`、拓扑 generation 均为 546，最终 revision 为 2203/2204。

## INT-01 四端同场

成功记录：
[1.0-four-player-integration-20261226T044408Z.json](1.0-four-player-integration-20261226T044408Z.json)

- 两个真实 Unity（playerId 1/2）与两个真实 TCP 协议成员（playerId 3/4）同时进入 4/4 World；guest 启动 120 秒制造机 Pipe(515) 后，两名协议成员在 x=+500 / x=-500 远区分别执行 machine、Creature 和 SeaTruck 拓扑写回。
- 最终远区 filtration `water_time=119`，Creature `health=0.700 / aggression=0.48`，SeaTruck topology generation 3；两协议成员均用 materialized restore 命中最终值。
- 两端 Unity 报告成功，共享 owner 观察一致，没有任何实体同时被两个 Unity 本地拥有；Go 与 Unity 重启后的 reopen 通过。

## 房间策略改版后的 UI 与交互

当前记录：
[1.0-room-policy-ui-20261226T060900Z.json](1.0-room-policy-ui-20261226T060900Z.json)

- 正式生产 DLL 在主菜单按 `Ctrl+R` 打开旧大厅；已删除“联机世界”入口和第二套世界/成员 UI。
- 960×600 与 1280×720 下复核旧大厅、创建页、房间页（成员、房主踢出、申请批准/拒绝、聊天、离开）与详情页；修复了并发刷新时房间行重复和单条申请行被纵向拉伸两个布局缺陷。
- 真实双 Unity `persistent-world` 场景通过：主机创建/导入、客机加入/下载、恢复、关闭重启后 reopen。
- 真实 Go 进程验证公开/私有可见性、完整 UID 精确搜索、申请待定/批准/拒绝、非房主拒绝、直接加入、满员、踢出重进与重启持久化。
- CUA 键盘可送达 Unity，但合成鼠标点击不会进入 Unity UGUI；视觉页面通过仅 E2E 构建提供的预览入口打开，按钮对应的协议与状态机由上述真实进程测试覆盖。

以下两节保留的是改版前“联机世界”页面的历史人工验收，不能再作为当前旧大厅复用方案的点击证据：

### 历史：改版前普通玩家 UI 复核

[1.0-normal-ui-review-20261226T045610Z.json](1.0-normal-ui-review-20261226T045610Z.json)

- 正式 `1.0.0` 客户端经真实 KCP 连接公网服务器，在主菜单按 `Ctrl+R`。首次复核发现 `ROOM_LIST` 缺搜索参数导致连接被 schema 拒绝；修复后空搜索返回 `ROOM_LIST_END`，大厅显示“已连接”和“没有找到房间”。
- 同一流程发现 `WorldMembersPage` 默认可见并与大厅控件重叠；纳入 `ShowPage` 后，[1280×720](screenshots/ux-lobby-1280x720.png) 与 [960×600](screenshots/ux-lobby-960x600.png) 实机截图中大厅按钮和提示均无重叠。
- 当前自动化能发送游戏快捷键并截图，但 Unity 不接收 CUA 合成鼠标点击，因此建房、导入、加入、退出/重进与错误提示点击流程尚未完成；UX-01～03 继续保留为发布阻断。

### 历史：改版前 UX-01

成功记录：
[1.0-manual-player-flow-20261226T052822Z.json](1.0-manual-player-flow-20261226T052822Z.json)

- 人工鼠标完成主菜单 `Ctrl+R`、世界列表、创建并导入本地存档、打开世界、首次进入。
- 第二个独立匿名 profile 成功加入；角色能移动，SeaTruck 能驾驶和打开。
- 退出并完全关闭客户端后，以同一 `manual-guest` profile 重进；服务器分配新 playerId 16，旧连接 playerId 15 已离开，容器、基地、机器、Creature 和载具恢复，移动与 SeaTruck 操作再次正常。
- 测试存档进入时已处于低饮食状态；这属于存档角色生命状态，不是联机恢复失败。

### 历史：改版前 UX-02

成功记录：
[1.0-manual-ui-layout-20261226T053449Z.json](1.0-manual-ui-layout-20261226T053449Z.json)

- 在真实 1280×720 与 960×600 窗口中人工确认大厅、世界列表、世界成员和创建世界四类页面。
- 两档尺寸下搜索/导航、世界卡片、成员行、创建表单、状态文字和按钮均完整，无重叠、截断或不可读控件。
- 世界卡片改为直接布局后正常渲染；误触软删除的 `world_f24c6a14b33688e6` 已恢复为 `OFFLINE`，正在验收的 `world_c80a8d61356800ad` 未受影响。
