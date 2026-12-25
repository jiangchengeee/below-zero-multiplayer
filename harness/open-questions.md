# 未解决 / 待查

- **挥刀/用道具（右键）没动作**（P-24）：ANIMTRIG 试过无效。下一步：对比两边 `GetCurrentAnimatorClipInfo(0)`。
- **切换道具中间态**（P-25）：要取消。
- 中间态是不是因为 sending 参数逐个变？能否原子化？
- 载具同步未做（L2 时代遗留）：假玩家/玩家 穿模过海蛟号。

## 持久世界剩余边界

- **租约拒绝路径已真实验证，覆盖面仍有边界**：容器/BASE/GHOST 已走 lease；`persistent-conflict` 实测 33 GRANTED、两次 busy deny 与客户端 resync。纯 charge、全局 runtime map、普通非持久房间不走实体 lease。
- **Checkpoint cadence 已按 128 action 自动触发**：关闭/交接仍强制 checkpoint；低写入但运行很多分钟的 Session 目前没有纯时间触发器（journal 很小）。若要严格“每 5 分钟”，再加后台定时器并避免测试 server 无停止 goroutine。
- **电池硬杀尾差**：纯 charge 最多合并 2 秒，正常关闭 flush；`kill -9` 可能损失最后 2 秒电量（D-20）。需要更强保证时把 dirty 状态纳入 checkpoint 或增加后台 flush。
- **同一 world-root 只支持一个 Go 进程**：worldstore/worlddelta 的锁是进程内 mutex，不是跨进程文件锁。部署时不能让两个服务实例同时挂同一目录。
- **BASE 仍是整对象 last-write-wins**：已接 lease 防并行写，但同一基地的实体级合并规则没实现；GHOST progress 已在服务器取最大值（D-23）。
- **真实 Unity 已覆盖导入 base 与新游戏首存**：persistent-world 实测 33 containers/6 energy 跨重启；persistent-newgame 实测新槽自动保存/上传/adopt/reopen；租约冲突与 coordinator 交接仍需单独真实场景。
- **容器/电池 exact cell 已编码但未在双游戏中验收**：`ENTITY_CELLS` 会从 Owner Transform 覆盖 author cell，仍需验证上报频率、Transform 尚未就绪、流式加载半径与本地 despawn。
- **协调者真实交接已通过**：guest-ready 后强杀 host，服务端 epoch2，guest 发布 33/6 并真实搬运/reopen PASS。旧 owner 被强杀的客户端残留 UI 场景无需作为在线一致性条件。
- **粗 cell 参数需实测**：当前 64m、半径 1、三维 3×3×3 是首个可测模型；尚未对照 BZ 实际 EntityCells/流式加载距离调参。
- **云端已部署持久模式，但 world-root 仍是空环境**：需要创建一个真实小世界、验证服务器备份/恢复流程，并确保测试数据不污染正式玩家目录。
- **身份认证/反作弊明确不在当前范围**：D-35 选择信任客户端 identity，只保证稳定识别与状态一致性；以后要做认证必须另立挑战协议和决策，不算当前 blocker。
- **真实 Unity 匿名生命周期 — ✅ 已验证**：commit `718ec69` 用仅 E2E 可见的 Steam provider stub 跑正式选号/存储/联网路径；真实 Unity 覆盖默认档案 Created→Loaded、profile 隔离、损坏备份、删除换号，并完成匿名 `persistent-newgame` 首存/成员/交接/重启/reopen。
- **匿名身份没有找回机制**：删除本机文件或损坏备份后换新号，原 World 创建者权限无法恢复；这是无账号系统的预期边界，不能用聊天名或 IP 自动认领。
