# 持久化 Schema 与兼容策略（1.0.0）

1.0 的网络协议要求客户端和服务端精确同版本，见 D-51。磁盘数据没有在线协商；每个持久化边界必须自行说明版本、未知字段和损坏处理，不能依赖“Go JSON 默认忽略未知字段”。

## 总规则

1. 新写记录必须显式携带当前 schema version。
2. 只有文档明确列出的 legacy 缺省版本可解释为 v1；其他缺版本、未来版本和未知顶层字段一律拒绝。
3. 未知 enum、字段名、记录类型和损坏 payload 不猜测默认值。
4. 可选协议记录不等于磁盘 schema 可任意扩展：修改持久字段通常需要 bump schema 和迁移/拒绝策略。
5. 防止错误数据覆盖权威状态优先于“静默兼容”。若未来需要滚动升级，必须先新增迁移设计。

## 版本矩阵

| 边界 | 当前版本 | 版本字段 | 未知字段 | 缺版本 | 未来版本 |
|---|---:|---|---|---|---|
| World manifest | `world.SchemaVersion=1` | `manifest.version` | `DisallowUnknownFields`，拒绝 | 拒绝 | 拒绝 |
| delta journal frame | `worlddelta.SchemaVersion=1` | 4B magic + 2B frame version | 帧版本不符拒绝 | 拒绝 | 拒绝 |
| delta journal JSON | `worlddelta.SchemaVersion=1` | `record.version` | `DisallowUnknownFields`，拒绝 | 拒绝 | 拒绝 |
| checkpoint envelope | `worlddelta.SchemaVersion=1` | `envelope.version` | `DisallowUnknownFields`，拒绝 | 拒绝 | 拒绝 |
| checkpoint snapshot | 同 envelope | 无独立字段，受 envelope 保护 | `DisallowUnknownFields`，拒绝 | 不适用 | 拒绝 |
| durable entity wrapper | `1` | `schema_version` | `DisallowUnknownFields`，拒绝 | 仅旧记录 `0/缺失` 解释为 v1 | 拒绝 |
| durable entity fields | kind-specific | 字段名即 schema | 任何未注册字段拒绝 | 必需字段按 reducer 语义 | 拒绝 |
| player_state wrapper | `1` | `schema_version` | `DisallowUnknownFields`，拒绝 | 仅旧 wrapper 解释为 v1 | 拒绝 |
| player_state payload | 文本首行 `1` | `1\n` | 未知 record kind 拒绝 | 空/缺失拒绝 | 非 `1` 拒绝 |

## World manifest 可选策略字段

manifest 仍为 schema v1。`join_mode`（`open/apply`）与 `public` 缺失时规范化为 `open/false`；`applications` 缺失时为空列表。`save_summary`、`save_icons`、`host_name`、`has_screenshot` 是旧房间详情页的可选展示元数据，缺失时客户端使用游戏默认概念图与基础存档统计。它们不改变权威世界状态，已通过旧/新 manifest 重启测试，因此作为 v1 内可选字段读取。

旧版本写出的 `admins/readonly/blocked` 仍被严格解码和校验，以免历史 world-root 无法打开；但新策略只输出 `creator/member`，这些旧字段不再授予或拒绝权限，踢出现在只移除成员、不写 `blocked`。下一次成员变更后旧字段不会重新增长。

## durable entity

新记录写为：

```json
{
  "schema_version": 1,
  "kind": "basemachine",
  "uid": "basemachine:filtration:base:path",
  "present": true,
  "fields": {
    "kind": "filtration",
    "water_time": "500"
  }
}
```

兼容读取规则：

- 旧版本已落盘记录没有 `schema_version`，读取时规范化为 1。
- wrapper 未知顶层字段、尾随 JSON、未来版本、无效 kind/UID、未注册字段或非法值都使 World 打开失败，不能静默丢字段后继续。
- World prepare 按 journal entity 的 `value.Kind` 前缀 `entity.` 加载所有 durable 域，不再维护一份容易漏掉 `basemachine`/`seatrucktopology` 的 kind 白名单。
- 新域仍必须进入 Go `durableFields`、Unity capture/apply、真实样本和验收；泛化加载不等于允许任意字段。

## player_state

外层 wrapper 保存 `schema_version/present/payload/fingerprint`；内层 payload 第一行是 schema version。

- 旧 wrapper 无 `schema_version` 视为 v1。
- 当前 v1 允许 `INV/EQUIP/QUICK/VITALS/OXYGEN/RESPAWN/CABIN`。
- 未知 record、重复个人 UID、非法数值、头版本不是 `1`、错误 base64 或 fingerprint 不存在均拒绝。
- `fingerprint` 必须等于解码后 payload 的 SHA-256，不能只检查字段非空；内容与完整性元数据不一致时拒绝打开。
- 可选 `CABIN` 保存退出时玩家所在的联机新造主舱 UID。协调者首次载入等待原车组恢复，用已连接且能行走的主舱定位，电池恢复不会阻塞进场。客机首次进场仍跟随房主，不根据陈旧世界坐标传送。
- OXYGEN/RESPAWN 是 v1 内的可选记录：旧客户端 v1 payload 不会因为缺少它们失败；新客户端写出的它们由新版服务端严格验证。

## journal 与 checkpoint

- Journal 每帧先校验 magic、frame version、长度、SHA-256，再以严格 JSON 解码并验证 revision/action/actor/epoch/change。
- Checkpoint 先校验最大尺寸、严格 envelope（含拒绝尾随 JSON）、版本、snapshot SHA-256、严格 snapshot JSON，再验证 revision/entity 关系。
- 最新 checkpoint 损坏时允许回退上一 checkpoint 并重放 journal；如果所有可用 checkpoint 都含未知/未来 schema，则拒绝打开而不是忽略字段。

## 新字段决策树

### 可作为当前 schema 内的可选字段

仅当同时满足：

- 字段不影响旧记录解释；
- 缺字段时旧客户端仍能按原语义运行；
- 服务端能严格验证 field/value；
- 新客户端/服务端通过网络协议版本成对发布；
- 有真实旧记录和新记录测试。

PlayerState 的 `OXYGEN`/`RESPAWN` 属于这一类。

### 必须 bump schema

- 改变已有字段语义、类型、单位或不可变身份；
- 删除/重命名字段；
- 旧记录缺新字段时无法安全推导；
- 需要迁移 journal 内的结构。

1.0 引擎不自动就地改写旧 World。遇到不支持的更高版本明确拒绝，保留文件等待新版程序处理。


### 新造载具

`vehicle.build` 记录原始车型和建造变换，创建后不可改写。重开优先使用最新自由位姿，挂接模块和停靠载具仍由连接关系定位。原存档载具没有该字段时仅查找原对象。旧服务端不能处理新登记和 CABIN，使用该功能需成对更新本地客户端和服务端。
