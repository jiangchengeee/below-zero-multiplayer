# 交接：把「Nitrox 明显更好」的部分搬进我们

> 被交接时的状态：build 通过、已 push（最新 commit `be1a56a`）。两个游戏进程已关闭。

## 0. 环境

- 仓库：`~/Desktop/below-zero-multiplayer`
  - 客户端 `src/BelowZeroMultiplayer/`（C# / BepInEx 5 / net472 / Harmony）
  - 服务端 `server-go/`（Go）
  - 构建：`cd src/BelowZeroMultiplayer && dotnet build -c Release`
  - 部署 DLL：`cp bin/Release/BelowZeroMultiplayer.dll "$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero/BepInEx/plugins/"`
  - 服务端：`cd server-go && GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build -o /tmp/bzm-server-linux ./cmd/bzm-server`
    → `ssh root@8.148.11.139 'systemctl stop bzm-server'` → scp 到 `/opt/bzm/bzm-server` → `systemctl start bzm-server`
- **每次 git/go 前必须** unset 环境变量 `GIT_CONFIG_VALUE_*` / `GIT_CONFIG_KEY_*` / `GIT_CONFIG_COUNT`（否则 git 报错）
- 游戏日志：`.../SubnauticaZero/BepInEx/LogOutput.log`（**两个实例共写一个文件，会互相截断**）
  关键诊断另有 `BepInEx/bzm-diag-<pid>.log`
- 启动两个游戏（平时）：`cd "$G" && ./run_bepinex.sh -screen-width 960 -screen-height 600 -screen-fullscreen 0 &`（30s 后起第二个）
  摆窗口脚本 `/tmp/axplace2.swift`（左 0 / 右 735），`/tmp/axfocus.swift left|right`
- **Nitrox 源码在 `/tmp/Nitrox_ref`**（`git clone --depth 1 https://github.com/SubnauticaNitrox/Nitrox.git`，需要 VPN；没网就找用户）
- 反编译器里我们的游戏程序集在 `/tmp/bzdecomp`（Class 源码，查 API 用）
- 今天的过程记录见 `docs/05-踩坑与解决记录.md`（面试素材，别乱删）

## 1. 现在做到哪了

### 刚做完（本轮，容器同步第一版）
新文件 **`src/BelowZeroMultiplayer/Plugin.Storage.cs`**（`partial class Plugin`，照 Nitrox `ItemContainers` 的 reparent 思路）：
- Harmony postfix：`ItemsContainer.NotifyAddItem(InventoryItem)` → `CONT_MOVE <itemUid> <containerUid> <techType>`
  `ItemsContainer.NotifyRemoveItem(InventoryItem)` → `CONT_TAKE <itemUid> <containerUid>`
- 跳过 `c.tr.GetComponentInParent<Player>() != null`（玩家自己的背包/装备不同步，等价 Nitrox 的 RemotePlayerIdentifier 排除）
- 服务端 `server-go/internal/server/server.go`：`handleCont` 同房间广播（前面加 pid）；
  `internal/proto/message.go` 加了 `TypeContMove/TypeContTake`
- 收端：`UniqueIdentifier.TryGetIdentifier(containerUid)` → 在它的组件里反射找 `ItemsContainer` 字段
  → `UnsafeAdd(new InventoryItem(pickupable))` / `RemoveItem(found.item, true)`；`ApplyingContainer` 防回环
- **注意**：容器里物品的 uid 来自 `UidOf(item.item.transform)`；接收端 `FindPickupableByUid(uid)`（Plugin 里已有）
- **限制**：只有「本地已存在这个 Pickupable」才加得上；找不到就 `return`（后面可以补：用 techType 实例化，参考 Plugin 里 ITEM_DROP 的处理）

### 之前已有
- 载具：ENT 位置（海蛟号整列/海虾号/雪狐号）、VEHH 耐久+电量、驾驶锁（BuildLockPatch）
- 玩家：POS 30Hz + ANIM 参数 + 手持、PSTAT 1Hz 状态、头顶圆环 HUD（Ctrl+R 开关）
- 物品：ITEM_PICK / ITEM_DROP（uid）
- 基地：BASE / BASEGONE / GHOST / GHOSTGONE / BUILDING 锁
- 海蛟号结构锁（TRUCK_IN）、死亡复活点出生（`Plugin.Spawn.cs`）、房间/大厅/详情页/多语言 UI、存档 TCP+gzip 传输
- 重要：`Plugin.Spawn.cs` 是刚重构好的出生逻辑，**别动它**

## 2. 接下来要做的（按顺序）

### A. 容器/装备/电池（照 Nitrox）
Nitrox 参考文件（`/tmp/Nitrox_ref`）：
- `NitroxClient/GameLogic/ItemContainers.cs`
- `NitroxPatcher/Patches/Dynamic/ItemsContainer_NotifyAddItem_Patch.cs`、`ItemsContainer_DestroyItem_Patch.cs`
- `NitroxClient/GameLogic/EquipmentSlots.cs`
- `NitroxClient/GameLogic/Helper/InventoryContainerHelper.cs`（TryGetContainerByOwner / TryGetOwnerId）
- `NitroxClient/GameLogic/ExosuitModuleEvent.cs`
- `NitroxClient/GameLogic/Items.cs` / `NitroxClient/GameLogic/LiveMixinManager.cs`

要做：
1. ~~**初始化全量**：进房/读档后，对「已注册容器」发一次完整内容。~~ 已做成分块可靠快照，支持空快照、晚加载排队和缺失物品重建，详见 `07-大世界状态同步.md`。
2. 容器范围要真的覆盖到这些（我们的 patch 是全局的 ItemsContainer，理论都会触发）：
   - `Exosuit.storageContainer.container`（海虾号储物，6×4，`VehicleStorageModule` 会 `UpdateStorageSize`）
   - `SeaTruckStorageModule`（海蛟号储物车厢）
   - ~~`SeaTruckUpgrades`（海蛟号升级控制台 equipment）、`Exosuit.modules`、`Hoverbike` 的升级槽~~ 已由 `Equipment` 独立快照和增量覆盖。
   - 电池/能量槽：已增加 `EnergyMixin` 的电池 UID/TechType、安装/卸下、归一化电量和房主快照事务，详见 `07-大世界状态同步.md`。
3. 注意：`ItemsContainer` 是**普通类**不是 Unity Object（不能 FindObjectsOfTypeAll），所以找容器只能用 uid → UniqueIdentifier → 反射组件字段（我们的做法）或按 owner 类型试

### B. 基地
Nitrox：`NitroxClient/GameLogic/Bases/`、`Fires.cs`、`LiveMixinManager.cs`、`FireExtinguishers.cs`
- 基地电力（`Base.powerRelay` / `BasePowerRelay`）
- 耐久：`BaseHullStrength`（`GetStructualIntegrity()`、`text`…）
- 漏水/火
- 基地「Base」的同步我们已有 BASE/GHOST，这里指**运行状态**

现状：已用主机权威 `runtime.base/runtime.fire` 覆盖电力、耐久、结构强度、漏水和火；火只同步已存在火点，不包含跨客户端创建新火点的完整子实体生命周期。

### C. 时间 / 剧情
Nitrox：`TimeManager.cs`（`DayNightCycle`）、`StoryManager.cs`、`CorrectedTimeManager.cs`
- 时间、KnownTech 解锁、PDAScanner、StoryGoal、日志等

现状：已同步房主昼夜时间、KnownTech、StoryGoal、PDALog、PDA 百科；扫描片段/服务器时钟校正仍是增强项。

### D. 生物
Nitrox：`AI.cs`

现状：已同步持久生物血量和存活边界；巡逻/攻击动作仍按 Nitrox 的保守白名单思路留作后续。

## 3. 约定/注意
- 新的东西优先按 `Plugin.Spawn.cs` / `Plugin.Storage.cs` 的样式开新 partial 文件，别往 3000 行的 Plugin.cs 里堆
- 网络：`Plugin.Instance` 里 `_net.Send(type, args...)`（走 KCP 可靠）或 `_net.SendReliable`；
  服务端在 `dispatch` 的 switch 里加 case + 一个 `handleXXX`：`c.Room.Broadcast(proto.Build(type, pid+args...), c.PlayerID)`，参考 `handleVehHealth` / `handleCont`
- 客户端收消息：`Plugin.PumpNetwork` 的 switch 加 `case "XXX": OnXxx(msg); break;`（`msg.Arg(0)` 是 pid）
- 防回环的 bool（如 `_applyingRemoteItem` / `ApplyingContainer`）
- 每加一块都：build →（最好）找用户开两个窗口测 → 出问题看 `LogOutput.log` 与 `bzm-diag-<pid>.log`
- 出生逻辑（Plugin.Spawn.cs）和存档传输都刚修好，不要去动
- 文档：新的坑顺手记到 `docs/05-踩坑与解决记录.md`
- 用户要求：新 UI 文案必须中英双语（`Loc.T(zh, en)`）
