# 未解决 / 待查

- **挥刀/用道具（右键）没动作**（P-24）：ANIMTRIG 试过无效。下一步：对比两边 `GetCurrentAnimatorClipInfo(0)`。
- **切换道具中间态**（P-25）：要取消。
- 中间态是不是因为 sending 参数逐个变？能否原子化？
- 持久世界：租约协议接线、cell 兴趣索引、协调者主动交接（见 docs/15 的 1-5 步）。
- 载具同步未做（L2 时代遗留）：假玩家/玩家 穿模过海蛟号。

## 持久世界剩余边界

- **lease 协议尚未接线**：核心 `worldlease` 已有单写者/过期/并发测试，但 `LEASE_ACQUIRE/RENEW/RELEASE` 的 Go handler、客户端 mutation 排队、`LEASE_DENIED` 后重新请求 materialized delta 还没完成。目标顺序见 D-21。
- **服务器 checkpoint 目前主要靠关闭触发**：`worldPersistence` 把 `CheckpointInterval` 设为 `1<<30`，正常 World close 会 checkpoint；长会话若突然 `kill -9` 仍可从 journal 恢复，但启动 replay 时间长。需要定时/N 条自动 checkpoint，并先解决 `Store.Apply` 在持久化成功后返回 checkpoint error 的 result 语义，避免调用方复用了同一个 actionId。
- **电池硬杀尾差**：纯 charge 最多合并 2 秒，正常关闭 flush；`kill -9` 可能损失最后 2 秒电量（D-20）。需要更强保证时把 dirty 状态纳入 checkpoint 或增加后台 flush。
- **同一 world-root 只支持一个 Go 进程**：worldstore/worlddelta 的锁是进程内 mutex，不是跨进程文件锁。部署时不能让两个服务实例同时挂同一目录。
- **base/ghost 仍是顺序 last-write-wins**：分别作为完整 opaque entity 持久化并恢复，但尚未接 lease，两个远端同时编辑同一基地仍可能后者覆盖前者。
- **真实 Unity 持久 World 验收缺失**：秒级协议重启 E2E 不加载 C# 路由/Unity adapter；还需要 `persistent-world` 双游戏场景验证新游戏首存、恢复门闩和真实对象执行。
- **云端未部署新版**：新 DLL/协议不能假设 8.148.11.139 已支持 World restore/lease；先本地双游戏验收，再备份并部署服务端与客户端。
