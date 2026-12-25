# 未解决 / 待查

- **挥刀/用道具（右键）没动作**（P-24）：ANIMTRIG 试过无效。下一步：对比两边 `GetCurrentAnimatorClipInfo(0)`。
- **切换道具中间态**（P-25）：要取消。
- 中间态是不是因为 sending 参数逐个变？能否原子化？
- 载具同步未做（L2 时代遗留）：假玩家/玩家 穿模过海蛟号。

## 持久世界剩余边界

- **GAM-01 双 Unity 阻塞在 guest 原生 `WorldOpen`（未解决）**：`20af35e` 修复 `RESPAWN` 线形并加入 `wait-<role>.txt` 后，完整真实运行仍只有 host ready。guest 固定在 `restore=0;announced=0;waiting=1;player=1;active_session=1;in_world_session=1;spawn=0;player_id=2`，主线程栈在 Unity/Mono 原生 tick 且持续约 105% CPU；服务端 0 拒绝/异常。下一步需先定位或隔离第二实例的加载阻塞，再取得两端攻击 JSON；证据见 `docs/acceptance/1.0-creature-attack-failed-guest-worldopen-20261225T151800Z.json`。
- **租约拒绝路径已真实验证，覆盖面仍有边界**：容器/BASE/GHOST 已走 lease；`persistent-conflict` 实测 33 GRANTED、两次 busy deny 与客户端 resync。纯 charge、全局 runtime map、普通非持久房间不走实体 lease。
- **Checkpoint cadence 已按 128 action 自动触发**：关闭/交接仍强制 checkpoint；低写入但运行很多分钟的 Session 目前没有纯时间触发器（journal 很小）。若要严格“每 5 分钟”，再加后台定时器并避免测试 server 无停止 goroutine。
- **电池硬杀尾差**：纯 charge 最多合并 2 秒，正常关闭 flush；`kill -9` 可能损失最后 2 秒电量（D-20）。需要更强保证时把 dirty 状态纳入 checkpoint 或增加后台 flush。
- **同一 world-root 只支持一个 Go 进程**：worldstore/worlddelta 的锁是进程内 mutex，不是跨进程文件锁。部署时不能让两个服务实例同时挂同一目录。
- **BASE 整对象 last-write-wins — ✅ P0 已解决**：新客户端使用 `BASE_DELTA` + world-grid cell 实体合并；旧 `BASE` 仅保留旧客户端兼容。GHOST 身份不可变、进度最大、完成/拆除 tombstone（D-37）。
- **真实 Unity 已覆盖导入 base 与新游戏首存**：persistent-world 实测 33 containers/6 energy 跨重启；persistent-newgame 实测新槽自动保存/上传/adopt/reopen；租约冲突与 coordinator 交接仍需单独真实场景。
- **容器/电池 exact cell — ✅ 已实测并降级为兜底**：真实 Unity 每 5 秒上报 Owner Transform 精确定位；D-36 后主兴趣由 `ENTITY_LOADED` 激活集合决定，exact cell 只服务旧客户端、移动实体和空间兜底。
- **协调者真实交接已通过**：guest-ready 后强杀 host，服务端 epoch2，guest 发布 33/6 并真实搬运/reopen PASS。旧 owner 被强杀的客户端残留 UI 场景无需作为在线一致性条件。
- **粗 cell 参数 — ✅ 结论已确定**：成熟存档 active 对象最远约 779m，BZ 是多级 EntityCell，固定 64m/邻域 1 不能代表加载状态；保留为兼容兜底，不再继续调单一半径。
- **云端已部署持久模式，但 world-root 仍是空环境**：需要创建一个真实小世界、验证服务器备份/恢复流程，并确保测试数据不污染正式玩家目录。
- **身份认证/反作弊明确不在当前范围**：D-35 选择信任客户端 identity，只保证稳定识别与状态一致性；以后要做认证必须另立挑战协议和决策，不算当前 blocker。
- **真实 Unity 匿名生命周期 — ✅ 已验证**：commit `718ec69` 用仅 E2E 可见的 Steam provider stub 跑正式选号/存储/联网路径；真实 Unity 覆盖默认档案 Created→Loaded、profile 隔离、损坏备份、删除换号，并完成匿名 `persistent-newgame` 首存/成员/交接/重启/reopen。
- **匿名身份没有找回机制**：删除本机文件或损坏备份后换新号，原 World 创建者权限无法恢复；这是无账号系统的预期边界，不能用聊天名或 IP 自动认领。
- **P0 动态状态剩余边界**：连续 health/power、未驾驶 vehicle pose 与电池 charge 在 `kill -9` 下最多损失约 2 秒尾差；正常关闭/交接强制 flush。personal snapshot 暂不含氧量/床复活点。BreakableResource 掉落通过 0.75 秒、14m 扫描发现，需继续扩大资源 prefab 实机覆盖。
- **P0 兼容边界**：旧客户端仍可写 legacy BASE 整对象，但没有新 cell/fire/creature/private-state 语义；正式双方应使用同一 P0 客户端/服务端版本。
- **P1 四玩家真实容量 — ✅ 已通过**：4 Unity 同 World，33容器/6电池/69 base cell；member3 重连、host handoff、Go SIGKILL/reopen 全部通过。Go RSS峰值52.83MiB、CPU峰值8%，服务端不是瓶颈（D-40）。
- **P1 下一轮边界**：还需8–16协议机器人长跑、网络抖动/重复乱序/磁盘满/checkpoint 损坏故障注入；四 Unity 同机加载约5.5分钟，后续不要靠继续堆本机 Unity 测容量。
- **P2 SeaTruck 动态拓扑 — ✅ 已完成 D-48/D-50**：专用 topology lease、delta merge、原生事件同步、失败回滚与真实双 Unity 重启通过；继续扩物种白名单属于后续增强，不是当前 blocker。
- **P2 基地模块深度 — ✅ 已完成 D-48/D-49**：过滤机/制造机/两种反应堆运行态可捕获、唯一 owner 推进、checkpoint 恢复和协议观察者实时接收；月池/控制室按组合权威处理，不复制状态。
- **P2 Creature AI 深度 — 已拍板 D-47**：选择 B2 动态 Simulation Ownership + B-lite 语义状态，不保存完整 AI brain；主体已完成，继续补更多生物白名单的真实样本。
