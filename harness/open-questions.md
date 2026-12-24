# 未解决 / 待查

- **挥刀/用道具（右键）没动作**（P-24）：ANIMTRIG 试过无效。下一步：对比两边 `GetCurrentAnimatorClipInfo(0)`。
- **切换道具中间态**（P-25）：要取消。
- 中间态是不是因为 sending 参数逐个变？能否原子化？
- 持久世界：容器/电池 cell 坐标、真实 Unity 协调者切换、双游戏持久场景（见 docs/15 开头）。
- 载具同步未做（L2 时代遗留）：假玩家/玩家 穿模过海蛟号。

## 持久世界剩余边界

- **租约覆盖面仍有边界**：容器、BASE、GHOST 已走 acquire→mutation→release；纯 charge 更新、全局 runtime map 和普通非持久房间不走实体 lease。客户端只做了编译和 Core receipt 测试，真实 Unity 冲突/重同步仍待双游戏验证。
- **服务器 checkpoint 目前主要靠关闭触发**：`worldPersistence` 把 `CheckpointInterval` 设为 `1<<30`，正常 World close 会 checkpoint；长会话若突然 `kill -9` 仍可从 journal 恢复，但启动 replay 时间长。需要定时/N 条自动 checkpoint，并先解决 `Store.Apply` 在持久化成功后返回 checkpoint error 的 result 语义，避免调用方复用了同一个 actionId。
- **电池硬杀尾差**：纯 charge 最多合并 2 秒，正常关闭 flush；`kill -9` 可能损失最后 2 秒电量（D-20）。需要更强保证时把 dirty 状态纳入 checkpoint 或增加后台 flush。
- **同一 world-root 只支持一个 Go 进程**：worldstore/worlddelta 的锁是进程内 mutex，不是跨进程文件锁。部署时不能让两个服务实例同时挂同一目录。
- **BASE 仍是整对象 last-write-wins**：已接 lease 防并行写，但同一基地的实体级合并规则没实现；GHOST progress 已在服务器取最大值（D-23）。
- **真实 Unity 持久 World 验收缺失**：秒级协议重启 E2E 不加载 C# 路由/Unity adapter；还需要 `persistent-world` 双游戏场景验证新游戏首存、恢复门闩和真实对象执行。
- **容器/电池仍是 author-cell 近似**：已接空间恢复/广播，但 cell 来自发布者/修改者当前位置而非对象 Transform。需要 `UnityContainerWorld`/`UnityEnergyWorld` 发稳定 `ENTITY_CELL`，更新 materialized cell，并处理离开视野后的本地清理/despawn。
- **协调者客户端行为只完成编译/协议 E2E**：新 owner 会 RequestPublish/OnPeerEnteredWorld，但旧 owner 的本地 UI/同步器是否完全停止 authority、切换瞬间是否产生重叠 snapshot，需要真实双游戏验证。
- **粗 cell 参数需实测**：当前 64m、半径 1、三维 3×3×3 是首个可测模型；尚未对照 BZ 实际 EntityCells/流式加载距离调参。
- **云端未部署新版**：新 DLL/协议不能假设 8.148.11.139 已支持 World restore/lease；先本地双游戏验收，再备份并部署服务端与客户端。
