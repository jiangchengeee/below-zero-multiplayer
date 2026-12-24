# 从主机权威镜像推进到 Nitrox 级联机

> 后续优化方案见 `10-KCP精简架构方案.md`。该方案复用本文件的阶段目标，但通过
> KCP/HTTP 分工、服务器 opaque EntityStore 和绞杀者迁移减少服务端与协议重复代码；
> 如果冲突，以精简架构方案为准。
>
> 产品目标进一步收敛见 `11-房主权威联机收敛方案.md`：不做专用服务器级完整模拟，
> 以房主游戏为唯一权威。若与 09/10 冲突，以 11 为准。

## 1. 先纠正一个预期

Nitrox 的协议名字和文件组织可以参考，但“照 Nitrox 做”不等于复制几个 Harmony 补丁。

Nitrox 真正花工程量的地方是下面四层：

1. **统一实体系统**：实体有稳定 ID、类型、父实体、子实体、生命周期和序列化元数据。
2. **服务器权威世界状态**：实体注册、生成、销毁、状态变化由服务器排序和保存。
3. **模拟所有权**：服务器把临时/独占模拟权授给某个客户端，其他客户端接收结果。
4. **客户端实体工厂**：收到实体快照后按类型调用对应 spawner，在不同场景重新构造真实对象。

BZM 现在已经完成的是第五层之前的实用版本：房主权威状态镜像。它适合当前四人联机探索，
但还不能称为 Nitrox 级双向模拟。

## 2. 当前能力与 Nitrox 的差距

| 能力 | BZM 当前 | Nitrox 级目标 |
|---|---|---|
| 实体身份 | 游戏 `UniqueIdentifier` + 各模块自定义 key | 统一 `WorldEntityId`，含类型、UID、owner/component 路径 |
| 初始状态 | 房主按各模块发快照 | 服务器提供统一初始同步，所有实体按可见范围生成 |
| 增量状态 | 容器/电池双端事件；运行/剧情仅房主覆盖 | 所有重要操作都变成经过授权的状态转换 |
| 客户端写入 | 容器允许；基地/剧情/生物不允许 | 客户端提交操作，服务器授予模拟权并排序结果 |
| 实体创建/销毁 | 部分模块单个处理 | 统一 spawn/despawn、父子层级、元数据 |
| 断线恢复 | 重新连接后重新同步 | 服务器权威状态恢复 + 本地临时状态重建 |
| 世界持久化 | 房间存档上传，服务器不保存实体状态 | 服务器实体注册表与可恢复快照 |
| AI | 生物血量/死亡镜像 | 白名单生物的移动、目标、攻击动作 |

## 3. 目标架构

```text
游戏 API / Harmony 适配
        │
        ▼
World Adapter（只读状态、执行状态、提供事件）
        │
        ▼
WorldState.Client
  Entity Cache / Desired State / Spawner Registry / Action Gateway
        │
        ▼
会话同步层（可靠命令、不可靠高频状态、请求/响应、版本）
        │
        ▼
Go Server
  Session
  Entity Registry
  Ownership Manager
  Command Validator
  Visibility / Spatial Cells
  Room World Snapshot / Persistence
        │
        ▼
其他客户端
```

### 固定边界

- `WorldSync.Core`：与 Unity 无关的数据模型、状态转换、版本、排队、冲突规则。
- `UnityWorldAdapter`：只负责读取游戏对象和执行 Core 下发的命令。
- `Net`：只负责消息收发、可靠/不可靠通道和连接会话。
- `Go server`：只保存权威状态、校验操作、分配所有权，不知道 Unity 类型细节。
- `Harmony`：只做薄事件入口，不做规则判断。

任何新功能如果需要在 `Plugin.cs` 中增加大段业务分支，都应先停下来重新检查边界。

## 4. 分阶段计划表

| 阶段 | 规模 | 依赖 | 目标 | 退出标准 |
|---|---|---|---|---|
| N0 测试安全 | S | 无 | 临时存档 fixture、统一测试命令、CI | 自动测试不接触正式存档；非游戏测试进 CI |
| N1 统一实体模型 | L | N0 | `WorldEntityId`、实体记录、版本号、命令/事件包 | 容器、电池、基地、生物统一进入 Entity Registry |
| N2 服务器权威状态 | L | N1 | Go 保存房间实体表；客户端不再直接发 `WORLD_SET` | 服务重启前可恢复状态；所有写操作有版本 |
| N3 模拟所有权 | M | N1/N2 | 临时/独占锁、申请、拒绝、撤销、租约 | 两人同时修基地/开载具不会都成为权威 |
| N4 操作网关 | L | N2/N3 | 客户端提交维修、灭火、扫描、击杀等操作 | 非房主能完成持久操作，结果通过权威状态广播 |
| N5 实体生命周期 | L | N1/N2 | Spawn/Despawn/Parent/Child/Metadata 统一路径 | 世界物品、火点、基地模块可跨客户端创建销毁 |
| N6 基地/载具完整化 | L | N4/N5 | 基地运行、建造、模块、电池、载具损伤双向同步 | 多人建造/维修/驾驶形成完整场景 |
| N7 时间/剧情服务器化 | M | N2/N4 | 服务器时钟、KnownTech、PDA、故事目标、调度事件 | 客户端剧情进度由服务器确认，不靠房主覆盖 |
| N8 生物 AI | L | N3/N5 | 白名单大型生物动作、目标、攻击、死亡、重生 | 攻击目标和动作在客户端重现；普通小生物无回归 |
| N9 持久化与运维 | L | N2/N7 | 房间快照、自动保存、恢复、热重启、管理命令 | 所有玩家退出后可恢复；崩溃后可诊断 |
| N10 发布质量 | M | 全部 | Windows/Mac 联调、安装包、日志、性能、安全 | 公网四人长时间测试通过 |

规模只表示相对工程量：S 小、M 中、L 大。N1–N4 是分水岭，完成前不要投入大量时间做 AI。

## 5. 每个阶段的具体工程清单

### N0：测试安全与工程基线

- [ ] 房间存档 fixture 自动复制到临时槽。
- [ ] 房主和成员端到端测试都不修改正式 `slot0000`。
- [ ] 增加 `scripts/test-fast`：C# 构建、Core 测试、Go race/vet、Python 假玩家/比较器测试。
- [ ] GitHub Actions 运行上述非游戏测试。
- [ ] 保留 `scripts/test-e2e` 作为本地游戏验收。
- [ ] 输出每实例日志、协议 trace、世界快照和失败截图。
- [ ] 清理 README 中已过时的里程碑和能力描述。

验收：一条命令跑完秒级测试；一条命令自动启动本地/公网双游戏；失败目录可直接定位。

### N1：统一实体模型

新增独立 Core 包，不在现有 `ContainerSyncCore` 上继续加万能分支。

- [ ] 定义 `WorldEntityId`：
  - `Domain`：world/base/vehicle/creature/player/progress；
  - `PersistentUid`；
  - `SubPath`：owner 下的稳定组件/子对象路径。
- [ ] 定义 `EntityRecord`：
  - id、class/type、parentId、children；
  - revision、owner session、simulation lock；
  - transient metadata、persistent metadata。
- [ ] 定义表示层无关的 `EntityMutation`：
  - Spawn、Despawn、Reparent、SetMetadata、SetHealth、SetCharge 等。
- [ ] 定义结果包：Accepted、Rejected、Superseded、Conflict。
- [ ] 将现有容器、装备槽、电池映射为 EntityRecord 的 adapter，不改游戏行为。
- [ ] 为每个实体类型增加稳定 ID 生成测试。
- [ ] 协议文档列出所有字段类型、长度、版本和兼容策略。

验收：同一份世界快照经序列化/反序列化后实体与关系完全一致；Core 无 UnityEngine 引用。

### N2：服务器权威实体注册表

Go 服务端不再只转发容器/电量和 `WORLD_*`。

- [ ] `internal/world`：按 room 保存 `EntityRegistry`。
- [ ] `EntityStore` 支持原子加载、差异、revision、事务提交。
- [ ] 房间状态包含：entities、containers、batteries、bases、fires、creatures、story、clock。
- [ ] 所有客户端写操作都变成 request，服务器校验后产生新 revision。
- [ ] 广播内容包含 `entityId/revision/mutation`，客户端可幂等重放。
- [ ] 新客户端通过 `INITIAL_SYNC_REQUEST` 按空间/类别分页拉取。
- [ ] 废弃客户端直接写 `WORLD_SET` 的路径；旧协议短期兼容但只接受房主。

验收：服务器日志可回答“谁在 revision N 修改了什么”；重复发送同一命令不会重复生效。

### N3：模拟所有权

参考 Nitrox `SimulationOwnership.cs`、`LockRequest.cs` 和服务器 `SimulationOwnershipData`。

- [ ] 锁类型：`NONE / TRANSIENT / EXCLUSIVE`。
- [ ] `OWNERSHIP_REQUEST <entity> <type> <ttl>`。
- [ ] 服务器根据当前 owner、优先级、距离、租约决定 grant/deny。
- [ ] 客户端 heartbeat 续租；超时自动释放。
- [ ] owner 被撤销时发送 `OWNERSHIP_REVOKED`。
- [ ] 高频位置只由 owner 发送；非 owner 端停止本地模拟并进入 replica 模式。
- [ ] 载具驾驶用 EXCLUSIVE；维修/灭火用有期限的 TRANSIENT。
- [ ] 所有权状态进入玩家界面或诊断日志。

验收：两人同时尝试修同一基地或驾驶同一载具，只有一人获得模拟权，另一人清楚收到拒绝。

### N4：操作网关与持久操作双向化

- [ ] `ActionRequest` 通用结构：actionId、player、entity、kind、payload、客户端 revision。
- [ ] 服务器校验：
  - 玩家在房间且存活；
  - 距离/视线是否合理；
  - 是否持有工具/电池；
  - 是否拥有对应模拟锁；
  - 冷却与频率限制。
- [ ] 第一批动作：
  - 基地维修与受伤；
  - 基地电力调整；
  - 火点灭火；
  - 物品放入/取出；
  - 电池安装/卸下；
  - 食谱与科技解锁。
- [ ] 动作结果广播权威 mutation。
- [ ] 客户端先做本地预测时必须带 actionId，收到拒绝后回滚。
- [ ] 失败/冲突用游戏内 UI 提示，不静默覆盖。

验收：非房主能维修基地、灭一团火、安装电池并解锁蓝图；房主和其他人最终一致。

### N5：实体生命周期与 Spawner Registry

- [ ] `EntitySpawnerRegistry`：按实体类型选择 spawner。
- [ ] 客户端对 `EntitySpawned`：
  - 已存在 → 应用元数据；
  - 不存在 → 异步创建；
  - 父实体未加载 → 等待；
  - 已删除 → 忽略过期 spawn。
- [ ] `EntityDestroyed` 处理对象销毁、子实体清理、streamer 注销。
- [ ] `EntityReparented` 把 reparent 和所有者变更分开。
- [ ] 每帧最多生成 N 个实体，避免一次进入大基地卡顿。
- [ ] 先覆盖：掉落物、火点、基地模块、升级模块、电池、生物尸体/重生器。
- [ ] 服务端使用实际世界种子或初始存档建立可控的初始实体集合。

验收：客户端 A 创建火点/掉落物/模块，B/C 生成同一实体；A 删除后 B/C 一并消失且无残留可拾取物。

### N6：基地、模块、载具完整化

- [ ] 基地实体的父/子结构、模块槽和构建进度统一到 EntityRecord。
- [ ] 基地运行状态（电力、强度、伤残、漏水）迁到 Mutation。
- [ ] 火点创建/增长/浇水/熄灭使用 N5，不再只轮询现有火。
- [ ] 载具模块、电池、耐久、电量使用同一 Entity ID。
- [ ] 载具驾驶使用 EXCLUSIVE 锁；乘员位置不再由普通 POS 猜测。
- [ ] 多玩家同时修复时由所有权或服务器合并修复量。

验收：成员远距离加入、建造模块、装电池、驾驶离开、维修、再拆模块，所有客户端一致。

### N7：时间、剧情和 PDA 服务器化

- [ ] 服务器成为唯一时间源；客户端只做插值/纠偏。
- [ ] 服务器记录 day、time、速度、暂停/睡觉状态。
- [ ] KnownTech、StoryGoal、PDALog、PDA 百科、扫描进度以 revision 提交。
- [ ] 服务器调度一次性剧情事件，避免每个客户端各触发一次。
- [ ] `PDAScanner` 同步扫描 UID、进度、完成和实例销毁。
- [ ] 管理命令：时间跳转、解锁查询、剧情状态导出。
- [ ] 客户端收到完整初始 progress 后不再重复播放已完成的广播/音效。

验收：非房主扫描解锁蓝图，所有人收到但只播放一次；睡觉/时间跳转后时间一致。

### N8：生物 AI 白名单

参考 Nitrox `AI.cs`：只同步经过验证的生物类型，不同步所有 `Creature`。

- [ ] 第一阶段：大型生物攻击目标、锁定状态、攻击动作。
- [ ] 模拟 owner 决定 AI 决策，其他客户端播放 replica。
- [ ] 同步项目：
  - current target；
  - action state；
  - health/dead；
  - 攻击/受击关键动画；
  - 重生器。
- [ ] 对每种生物单独列白名单与验收场景。
- [ ] 禁止同步纯本地装饰动作/随机声音。

验收：一种大型生物在 owner 攻击目标，其他端看到同一目标和攻击阶段，无双重伤害。

### N9：持久化和恢复

- [ ] 房间世界快照写入磁盘：实体、容器、电池、基地、剧情、时间。
- [ ] 定期 autosave + 关键操作后增量日志。
- [ ] 服务重启后恢复最后完整 snapshot + 后续 journal。
- [ ] 房主离开后的策略：保留房间/迁移房主/解散可配置。
- [ ] 损坏快照回退与备份。
- [ ] 服务器管理命令：save、reload、inspect entity、kick、ban、health。

验收：所有玩家退出、服务器重启、重新加入后关键世界状态仍一致。

### N10：发布质量

- [ ] Windows/macOS 客户端自动化安装与启动脚本。
- [ ] 版本不匹配明确报错，不静默连接。
- [ ] 客户端/服务端协议版本协商。
- [ ] 日志按 PID/角色分文件。
- [ ] 带宽 profiling：实体可见范围、消息合并、不可靠通道。
- [ ] 4 人 60 分钟稳定性和断线恢复测试。
- [ ] 发布包、备份、回滚流程。

验收：公网 4 人连续测试通过，崩溃/重连/升级均可恢复并保留现场。

## 6. 推荐先做一个完整垂直切片

在 N1–N4 框架搭好后，只选一条业务链做通：

> 非房主维修受损基地

完整流程：

1. 服务器初始化基地实体及当前耐久。
2. 房主或服务器成为基地初始模拟 owner。
3. 非房主请求 TRANSIENT ownership。
4. 服务器授予锁。
5. 非房主每次维修提交 ActionRequest。
6. 服务器更新基地 health revision。
7. 其他客户端收到 mutation 并应用。
8. 锁超时释放。
9. 玩家断线重进得到当前耐久。

这条链跑通后，灭火、电池、建造、生物攻击都复用同一基础设施。不要同时开十个模块。

## 7. 这些测试必须提前设计

- **Core**：实体版本、幂等、所有权租约、并发操作、撤销锁。
- **Go server**：授权、拒绝、广播、持久化、恢复。
- **协议机器人**：伪造 owner、过期 revision、重复 action、断线重连。
- **Unity adapter**：父实体未加载、对象已销毁、重复 spawn、滚动世界卸载。
- **双游戏/多机器人**：同时维修、同时驾驶、房主掉线、中途加入。

## 8. Nitrox 参考入口

- `NitroxClient/GameLogic/Entities.cs`：实体队列、spawn 去重、父依赖、元数据应用。
- `NitroxClient/GameLogic/SimulationOwnership.cs`：锁类型、授予、撤销、载具特殊处理。
- `NitroxClient/GameLogic/Simulation/LockRequest.cs`：异步操作等待授权结果。
- `Nitrox.Server.Subnautica/Models/GameLogic/Entities/`：服务器 EntityRegistry、WorldEntityManager、批生成。
- `Nitrox.Server.Subnautica/Models/GameLogic/SimulationOwnership.cs`：服务器锁持有和校验。
- `NitroxClient/GameLogic/ItemContainers.cs` / `EquipmentSlots.cs`：reparent、防回环。
- `NitroxClient/GameLogic/Spawning/`：按实体类型分派 spawner。

这些文件用于学职责划分和状态机，不直接复制 Subnautica 类型；BZ 的单机实体、组建模和存档结构必须单独适配。

## 9. 完成定义

达到 Nitrox 级的最小标准：

- 非房主可以正常改变基地、物品、电池、剧情和大型生物状态；
- 任意持久操作都有 owner、动作 ID、revision 和冲突结果；
- 实体创建、销毁、父子关系、元数据不依赖零散特判；
- 晚加入与断线重连得到服务器当前状态；
- 服务器重启后世界可恢复；
- 至少一个完整垂直链和一类大型生物经过真实多客户端验收；
- 新功能按“Core 状态机 → adapter → 协议 → 双层测试 → 公网验收”交付。

完成这些后，项目才适合称为“BZM 的 Nitrox 级架构”；只完成当前主机权威镜像不应这样宣传。
