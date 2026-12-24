# 以 KCP 为优势的精简 Nitrox 架构

> 产品目标收敛见 `11-房主权威联机收敛方案.md`。本文的 KCP/HTTP 和统一信封可保留；
> 服务器 EntityRegistry 权威、ownership 服务、房主迁移等不再作为当前目标。

这份方案用于优化 `09-Nitrox级演进计划.md`：保留 Nitrox 的实体、权威状态、
模拟所有权思想，但不复刻它所有 Subnautica 专用基础设施。

## 1. KCP 能解决什么，不能解决什么

KCP 很适合游戏状态：

- UDP 避免 TCP 的队头阻塞；
- 可靠有序消息用于状态变更和操作请求；
- 裸 UDP 用于位置、载具姿态、临时血量等可丢状态；
- 可调重传、窗口和 MTU，适合实时联机。

但 KCP 只替换传输层，不能替代：

- 稳定实体身份；
- 服务器状态版本与排序；
- 模拟所有权；
- 实体创建/销毁；
- 重连恢复；
- 客户端游戏 API 适配。

因此优化重点是：**保留游戏状态基础设施，砍掉重复的传输、保存和业务转发层。**

## 2. 三个通道，只保留三种职责

### A. KCP 可靠通道：世界命令

只发需要顺序和最终送达的内容：

- ActionRequest / ActionResult；
- ownership request/grant/revoke；
- EntityMutation；
- 容器、电池、基地、剧情变化；
- 初始同步分页和 revision。

所有消息统一进入 `WorldMutationEnvelope`，不再为容器、电池、基地各写一套服务器 handler。

### B. 裸 UDP：可丢的实时采样

只发“下一包会覆盖上一包”的状态：

- 玩家位置、朝向；
- 载具位置、旋转；
- 高速变化的临时表现状态。

带 `sender + entity + sequence + serverTime`，接收端插值。丢包不重传。

### C. HTTP 流：存档与大型附件

存档上传/下载不再使用当前自制协议：

- `SAVE_CHUNK <index> <base64>`；
- KCP 上的上传控制消息；
- 单独 `SAVE_UP_TCP` / `SAVE_TCP` 逻辑；
- 客户端自行拼接分块。

改为：

```text
POST /rooms/{room}/save
GET  /rooms/{room}/save
```

Go `net/http` 自动处理：

- 流式大文件；
- 背压；
- Content-Length / Range；
- 断点恢复；
- 临时文件落盘；
- 原子重命名；
- 限速中间件。

正式部署应使用域名 + HTTPS；IP 临时验收可先 HTTP，但不把明文存档协议当最终方案。

## 3. 服务器不模拟游戏，做“权威实体账本”

Nitrox 服务器需要理解大量 Subnautica 资产、Prefab、世界生成和批生成规则。
BZM 可以避免这一大块：

### 客户端负责

- 加载真实游戏世界；
- 把真实对象映射为 EntityRecord；
- 执行已验证的 mutation；
- 用 Unity 类型专用 adapter 重建对象。

### Go 服务器负责

- EntityRegistry；
- revision / mutation journal；
- ActionRequest 授权；
- Simulation Ownership 租约；
- 可见范围与广播；
- 房间快照持久化；
- 不解释游戏类型，只保存 domain/type/key/opaque fields。

服务器无需 AssetsTools、Unity、Prefab 数据库，也不需要知道基地格子如何计算。

## 4. 统一实体协议

不再继续增加：

- `CONT_MOVE/CONT_TAKE/CONT_SYNC_BEGIN...`；
- `ENERGY_SET/CLEAR/SNAPSHOT...`；
- 多套 `WORLD_SET` 周期差异；
- 每个模块自己的 revision 和重放队列。

统一成：

```text
EntityRecord
  entityId
  domain
  type
  parentId
  revision
  ownerSession
  fields
  metadata

EntityMutation
  actionId
  entityId
  baseRevision
  kind
  fields

ActionRequest
  actionId
  entityId
  kind
  payload
  expectedRevision
```

`fields` 可以先采用明确 schema 的二进制 TLV/Protobuf，不继续扩大 URL 编码文本行。
文本日志只在调试工具中解码展示。

## 5. 模拟所有权使用租约，不做永久 owner

服务器保存：

```text
entityId -> { sessionId, lockType, expiresAt, revision }
```

锁类型保留 Nitrox 的思路但简化：

- `TRANSIENT`：维修、灭火、短时拿取；
- `EXCLUSIVE`：驾驶、拆装、长时操作。

客户端操作前请求锁；服务器有权拒绝、覆盖或撤销。客户端断线后租约自动过期。

不需要第一版就做复杂优先级系统。先使用：

1. 当前 owner 优先；
2. EXCLUSIVE 高于 TRANSIENT；
3. 距离近者优先；
4. 同优先级按服务器到达顺序；
5. TTL 到期自动释放。

## 6. 运行状态利用确定性存档，不做全量服务器世界生成

所有玩家下载同一份房间存档，因此基础地形、原版实体、基地骨架和剧情初始状态天然一致。
服务器只持久化存档无法表达的 mutable delta：

- 容器/电池；
- 被玩家修改的基地运行状态；
- 火、掉落物、模块；
- 死亡/重生；
- 剧情解锁和一次性事件；
- 时间。

服务器初始存储：

```text
room
  saveObjectKey
  revision
  entities{}
  mutationJournal[]
  clock
```

房主或第一个客户端加载世界后提交可同步实体的初始快照；后续变化写 mutation。
服务器不自行扫描游戏世界。

## 7. 当前代码哪些可以保留

| 当前模块 | 处理 |
|---|---|
| `WorldSync.Core` | 保留，作为 Entity/Mutation 状态机基础 |
| `ContainerReplication` / `EnergyReplication` | Unity adapter 可保留；专用协议逐步迁入统一 Entity protocol |
| `ReplicatedMapSyncCore` | 作为过渡期；N1 后由 EntityStore 替代 |
| Go `hub/room/transport` | 保留房间和 KCP 基础 |
| Go `server` 各 CONT/ENERGY/WORLD handler | 迁移后删除，只留通用 mutation handler |
| KCP reliable + raw UDP | 保留并做统一 channel router |
| 当前 legacy TCP 游戏长连接 | 迁移完成后删除 |
| 自制 SAVE_* / SDATA / UDATA | 用 HTTP 流替换后删除 |
| Python 服务端原型 | 不进入生产；仅保留协议假玩家 |
| Python 假玩家 / 自动双游戏 | 保留并扩展协议故障注入 |

## 8. 重写后的服务目录

```text
server-go/
├── cmd/bzm-server/
├── internal/
│   ├── transport/kcp.go       KCP reliable + raw UDP
│   ├── transport/http_save.go 流式上传下载
│   ├── session/               连接、认证、协议版本
│   ├── room/                  房间和成员
│   ├── world/
│   │   ├── entity.go
│   │   ├── registry.go
│   │   ├── mutation.go
│   │   ├── ownership.go
│   │   └── journal.go
│   ├── storage/               save object + room snapshot
│   └── protocol/              protobuf/二进制编解码
```

删除职责重叠的：

- `server.go` 中逐业务 handleCont/handleEnergy/handleWorld；
- 自制 save chunk/base64/TCP 上传下载代码；
- legacy TCP 会话与协议兼容分支。

## 9. 迁移顺序：绞杀者模式，不一次性重写

### M1：统一 transport 入口，不改业务

- 客户端默认改为 KCP，不再默认 TCP；
- 保留 raw UDP；
- 服务器只保留 KCP 会话；
- 增加协议版本握手；
- 把现有消息映射进统一 Envelope，但内部可以暂时仍分发旧类型；
- 用现有测试证明性能/重连不退化。

退出：所有真实客户端只走 KCP；无游戏功能回归。

### M2：HTTP 存档替换 SAVE 协议

- Go 增加流式保存端点；
- 客户端替换上传/下载；
- 删除 SAVE_* / SDATA / UDATA；
- 删除专用于存档的旧 TCP 协议。

退出：大存档上传、下载、重连、失败清理全部通过；自动测试不依赖聊天式 base64 分块。

### M3：EntityRegistry 接管现有世界状态

- 服务器新增 world registry/revision/mutation；
- 容器和电池双写：旧协议 + EntityMutation；
- 测试比较新旧结果；
- 客户端统一以 EntityStore 为准；
- 确认后删除旧 CONT/ENERGY handler 与专用 barrier。

退出：容器、装备、电池行为不变，协议和测试数量反而下降。

### M4：所有权与操作网关

- 实现 KCP 上的 ActionRequest/OwnershipRequest；
- 先做“非房主修基地”一条链；
- 随后迁移灭火、电池、建造；
- 删除房主每秒覆盖的 runtime map。

退出：非房主操作经服务器确认，其他客户端收敛。

### M5：生命周期、剧情、AI

- EntitySpawnerRegistry；
- 服务器时钟和 progress journal；
- 白名单大型生物动作；
- 持久化快照。

## 10. 这个方案比完整复刻 Nitrox 省在哪里

| Nitrox 重工程 | BZM 优化做法 |
|---|---|
| 服务端解析游戏资产、世界生成 | 客户端提交 opaque entity，服务端不加载游戏资源 |
| 每种实体大量 packet/processor | 统一 EntityMutation + ActionRequest |
| 多个 manager 各自同步 | 单一 EntityStore/Registry |
| 专用可靠网络和存档传输 | KCP 管游戏、HTTP 管大文件 |
| 所有实体长期存在服务器 | 只持久化相对存档的 mutable delta |
| 所有 AI 全面展开 | 先白名单垂直切片 |
| 先完整再上线 | 绞杀者迁移，现有功能不断线 |

## 11. 必须守住的工程规则

1. 不许再往 `Plugin.cs` 加业务状态机。
2. Harmony 只能采集事件，不能直接决定网络冲突。
3. 一个状态只能有一个权威来源：迁移期允许双写比较，不允许长期双权威。
4. 每种新 mutation 必须先定义 schema、revision、幂等和超时。
5. 先完成一条垂直链，再批量复制 adapter。
6. 删除旧路径必须配套回归测试和公网验收。

## 12. 推荐立即执行的前四步

1. **切换默认 KCP 并清理 legacy TCP 游戏会话**；
2. **存档改 HTTP 流**，删掉自制 chunk/base64/TCP 文件协议；
3. **实现 Go EntityRegistry + revision journal**；
4. **选“非房主修基地”打通 ownership → action → mutation 全链**。

这四步完成后，大世界同步才真正进入可扩展的 Nitrox 级基础层；之后的基地、剧情、AI
都是往同一个 EntityStore 增加 adapter 和 mutation type，而不是继续扩展协议特判。
