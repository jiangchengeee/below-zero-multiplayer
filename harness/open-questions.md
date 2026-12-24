# 未解决 / 待查

- **挥刀/用道具（右键）没动作**（P-24）：ANIMTRIG 试过无效。下一步：对比两边 `GetCurrentAnimatorClipInfo(0)`。
- **切换道具中间态**（P-25）：要取消。
- 中间态是不是因为 sending 参数逐个变？能否原子化？
- 持久世界：容器/电池 cell 坐标、真实 Unity 协调者切换、双游戏持久场景（见 docs/15 开头）。
- 载具同步未做（L2 时代遗留）：假玩家/玩家 穿模过海蛟号。

## 持久世界剩余边界

- **租约覆盖面仍有边界**：容器、BASE、GHOST 已走 acquire→mutation→release；纯 charge 更新、全局 runtime map 和普通非持久房间不走实体 lease。客户端只做了编译和 Core receipt 测试，真实 Unity 冲突/重同步仍待双游戏验证。
- **Checkpoint cadence 已按 128 action 自动触发**：关闭/交接仍强制 checkpoint；低写入但运行很多分钟的 Session 目前没有纯时间触发器（journal 很小）。若要严格“每 5 分钟”，再加后台定时器并避免测试 server 无停止 goroutine。
- **电池硬杀尾差**：纯 charge 最多合并 2 秒，正常关闭 flush；`kill -9` 可能损失最后 2 秒电量（D-20）。需要更强保证时把 dirty 状态纳入 checkpoint 或增加后台 flush。
- **同一 world-root 只支持一个 Go 进程**：worldstore/worlddelta 的锁是进程内 mutex，不是跨进程文件锁。部署时不能让两个服务实例同时挂同一目录。
- **BASE 仍是整对象 last-write-wins**：已接 lease 防并行写，但同一基地的实体级合并规则没实现；GHOST progress 已在服务器取最大值（D-23）。
- **真实 Unity 已覆盖导入 base 与新游戏首存**：persistent-world 实测 33 containers/6 energy 跨重启；persistent-newgame 实测新槽自动保存/上传/adopt/reopen；租约冲突与 coordinator 交接仍需单独真实场景。
- **容器/电池 exact cell 已编码但未在双游戏中验收**：`ENTITY_CELLS` 会从 Owner Transform 覆盖 author cell，仍需验证上报频率、Transform 尚未就绪、流式加载半径与本地 despawn。
- **协调者客户端行为只完成编译/协议 E2E**：新 owner 会 RequestPublish/OnPeerEnteredWorld，但旧 owner 的本地 UI/同步器是否完全停止 authority、切换瞬间是否产生重叠 snapshot，需要真实双游戏验证。
- **粗 cell 参数需实测**：当前 64m、半径 1、三维 3×3×3 是首个可测模型；尚未对照 BZ 实际 EntityCells/流式加载距离调参。
- **云端已部署持久模式，但 world-root 仍是空环境**：需要创建一个真实小世界、验证服务器备份/恢复流程，并确保测试数据不污染正式玩家目录。
