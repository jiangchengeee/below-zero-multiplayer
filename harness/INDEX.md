# 索引

> 状态：✅ 有效 / ⚠️ 待验证 / ❌ superseded

## 硬规则（hard-rules.md）

| ID | 一句话 | 状态 |
|---|---|---|
| R-01 | 用游戏自己的机制，不要自己造一套（光标/输入/事件系统/输入组） | ✅ |
| R-02 | 切场景会销毁场景物体：清 `_remotePlayers` 的同时必须 Destroy 球 | ✅ |
| R-03 | ANIM 参数必须每 2 秒全量重发（切场景后会丢状态） | ✅ |
| R-04 | playerId 一律由服务器分配并写入，绝不信客户端发来的 | ✅ |
| R-05 | 广播只在同一房间内（POS/ANIM/HAND/ANIMTRIG 都一样） | ✅ |
| R-06 | 手持模型实例化后要 Destroy Rigidbody / Collider / 所有 MonoBehaviour | ✅ |
| R-07 | 存档在 app 包内 `SNAppData/SavedGames`，不是 Application Support | ✅ |
| R-08 | 读档协程必须挂 `UWE.CoroutineHost`，不是 `menu.StartCoroutine` | ✅ |
| R-09 | 读档前先关我们的弹窗（否则 inputEnabled=false 动不了） | ✅ |
| R-10 | 不要自己建 EventSystem；用游戏的（没有才建） | ✅ |
| R-11 | 克隆玩家模型：RestoreRemoteHead + FindBodyAnimator(move_speed) | ✅ |
| R-12 | 跑 git/go 前先 unset `GIT_CONFIG_COUNT` / `GIT_CONFIG_VALUE_*` | ✅ |
| R-13 | 诊断日志必须带 pid（两个实例共写一个 LogOutput.log） | ✅ |
| R-14 | 换服务端二进制：先 `systemctl stop` 再 scp（text file busy） | ✅ |
| R-15 | 选存档必须显式：没选过点创建 → 提示 + 跳选择页，不许默认 slot0000 | ✅ |
| R-16 | 客户端 TCP 要 `NoDelay = true`（关 Nagle） | ✅ |
| R-17 | 进度以 `docs/15` 开头那节为准，改动后同步它 | ✅ |
| R-18 | 提交前最少跑 Go race/vet、严格 dotnet build/test、E2E | ✅ |

## 踩坑（pitfalls.md）

| ID | 一句话 | 状态 |
|---|---|---|
| P-01 | 光标锁不住 → 用 UWE.Utils.lockCursor | ✅ 已修 |
| P-02 | 弹窗开着 WASD 还动 → PlayerController.inputEnabled | ✅ 已修 |
| P-03 | 回主菜单 Ctrl+R 没反应 → SceneCleanerPreserve | ✅ 已修 |
| P-04 | ESC 菜单鼠标不见 → 看 FPSInputModule.lastGroup | ✅ 已修 |
| P-05 | 点按钮顺带触发游戏菜单 → 别建第二个 EventSystem | ✅ 已修 |
| P-06 | 去掉 EventSystem 后按钮没反应 → BzmInputGroup 重写 Raycast | ✅ 已修 |
| P-07 | 空参数消失 → Go 用 strings.Split 不是 Fields | ✅ 已修 |
| P-08 | 批准后申请行还在 → 客户端 _pending 删掉 | ✅ 已修 |
| P-09 | 掉线申请变幽灵成员 → PendingRoom 清理 | ✅ 已修 |
| P-10 | hub close(Send) race → 改 done channel | ✅ 已修 |
| P-11 | 自动载入卡死 → CoroutineHost | ✅ 已修 |
| P-12 | 加入者看不到球 → 场景销毁 + 僵尸条目 | ✅ 已修 |
| P-13 | 两个球 → 清字典要 Destroy 球 | ✅ 已修 |
| P-14 | 朝向不跟视角 → MainCameraControl.rotationX | ✅ 已修 |
| P-15 | 没头 → staticHead/riggedHead 被藏 + ShadowsOnly | ✅ 已修 |
| P-16 | ANIM 丢第一个参数 → Args[0] 不是 playerId | ✅ 已修 |
| P-17 | 切场景后姿势残缺 → 每 2s 全量 ANIM | ✅ 已修 |
| P-18 | 手持模型留原地 → CellRoot 抢走，Destroy MonoBehaviour | ✅ 已修 |
| P-19 | 手持模型往下掉 → prefab 带 Rigidbody | ✅ 已修 |
| P-20 | 两实例日志混一起 → 诊断带 pid | ✅ |
| P-21 | 切窗口：F9 截图/⌘`/Swift AX 激活；AX 需先 activate | ✅ |
| P-22 | `systemctl stop` 前 scp 失败 text file busy | ✅ |
| P-23 | 游戏内保存写进临时槽 → 自动镜像到 saved_<room> | ✅ |
| P-24 | 挥刀没动作（ANIMTRIG 无效，未解决） | ⚠️ 待解决 |
| P-25 | 切换道具中间态要取消（未解决） | ⚠️ 待解决 |

## 决策（decisions.md）

| ID | 一句话 |
|---|---|
| D-01 | 房间 ID 服务器分配 4 位短码 |
| D-02 | 存档归属：host slot0000 → 服务器 → joiner bzm_<room> → saved_<room> |
| D-03 | 服务器地址放 BepInEx 配置 |
| D-04 | 传输层抽象 → KCP + 裸 UDP（docs/10） |
| D-05 | 房主权威（docs/11）→ 后转持久世界（docs/13-15） |
| D-06 | 位置/动画 30Hz，插值缓冲 66ms |
| D-07 | ANIM 增量 + 2 秒全量重发 |
| D-08 | HAND = 手持 TechType → 实例化对应 prefab |
| D-09 | 测试用假玩家 + 双开窗口（后由 D-17 增加无 Unity 层） |

## 2026-12-24 晚 追加（存档传输 / 出生 / 载具状态）

| ID | 一句话 | 状态 |
|---|---|---|
| P-26 | 下载 0.09MB/s → 线路 UDP QoS ~0.5MB/s → blob 改走 TCP（0.5~0.8MB/s） | ✅ |
| P-26b | TCP 下载卡 0%：URL-safe base64 用错解码（要用 SaveFiles.UnB64） | ✅ 已修 |
| P-27 | 上传也走 TCP（SAVE_UP_TCP） | ✅ |
| P-28 | gzip 只省 5% | ✅ |
| P-29 | 100Mbps 后加限速 env BZM_SAVE_LIMIT_MBPS 默认 2MB/s | ✅ |
| P-30 | 出生在海蛟号里却游泳 → MovePlayerToRespawnPoint + EnterInterior(firstSegment) | ✅ 已修 |
| P-31 | 房主开车时出生坐标过期 → 用本地 RespawnPoint 现在坐标 | ✅ 已修 |
| P-32 | 房主把车开走 → 加入者本地没车 → 停车续发 ENT + TRUCK_IN uid 兜底 | ✅ 已修 |
| P-33 | 司机视角乘客模型飘出车外 → POS 66ms vs ENT 120ms → 统一 120ms | ✅ 已修 |
| P-34 | 电量不同步 → 先判 SeaTruckSegment/motor.relay，别先 EnergyInterface | ✅ 已修 |
| P-35 | 不能驾驶海蛟号 → ENT 加 driving 位，IsDrivenByOther 要求 OwnerDriving | ✅ 已修 |
| P-36 | 出生在“虚无” → GetRespawnPosition 退剧情检查点；上电 2s 窗口 | ✅ 已修 |
| P-37 | 读档中 KCP 20s 超时→重连→新 playerId→房间被清→卡死 → IsLoadingScene 180s | ✅ 已修 |
| P-38 | 日志被另一实例截断 → per-pid bzm-diag-<pid>.log | ✅ |
| P-39 | 出生逻辑补丁堆叠 → 重构 Plugin.Spawn.cs 三条规则 | ✅ |
| P-40 | 房主自救把房主移到海面 → 要判 IsValidForRespawn | ✅ 已修 |
| P-41 | 死后背包空 → 游戏 LoseItems 机制 | ✅ 非 bug |
| P-42 | 出生传送 180s 超时静默放弃 → 900s + log | ✅ |
| P-43 | 上传线程与 SaveLoader.Load 抢资源 → 偶发 trucks=0 → 读档完再上传 | ✅ |
| P-44 | “加入房间”提示时机 → INWORLD；房主不弹 | ✅ |
| P-45 | 大厅隐藏“存档已就绪/上传中”；上传完才显示房间 | ✅ |
| P-46 | ModeName 英文漏网 → Loc.T；切语言重建界面 | ✅ |
| P-47 | uGUI MakeText pos 是中心不是左边缘 → 文字被裁 | ✅ |
| P-48 | 解散按钮只给房主看 | ✅ |
| R-19 | 存档 blob 走 TCP；调 KCP 先量基准 | ✅ |
| R-20 | 出生逻辑只改 Plugin.Spawn.cs，不叠补丁 | ✅ |
| R-21 | “复活点有效”= IsValidForRespawn && GetRespawnPoint!=null | ✅ |
| R-22 | 关键诊断写 per-pid 文件 | ✅ |
| R-23 | 读档中禁止 KCP 超时重连 | ✅ |
| R-24 | URL-safe base64 用 SaveFiles.UnB64 | ✅ |
| D-10 | 存档 blob TCP + gzip + 限速 | ✅ |
| D-11 | 出生 = Plugin.Spawn.cs 状态机（三条规则） | ✅ |
| D-12 | VEHH + ENT driving 位 | ✅ |
| D-13 | INWORLD 提示 | ✅ |
| D-14 | 上传延后到读档完成 | ✅ |
| D-15 | per-pid 诊断 | ✅ |

## 2026-12-24 深夜 追加（持久 Session / checkpoint / 重启 E2E）

| ID | 一句话 | 状态 |
|---|---|---|
| P-49 | `worldRuntime.isManaged` 漏 Unlock → Go 测试死锁 45s | ✅ 已修 |
| P-50 | `WORLD_CLOSED` 早于 checkpoint → manifest 停在 cp0 | ✅ 已修 |
| P-51 | 恢复完成前发 `INWORLD` → 旧 base 可能覆盖 delta | ✅ 已修 |
| P-52 | 过早删旧 checkpoint 尾段 journal → 最新损坏无法恢复尾差 | ✅ 已修 |
| P-53 | 新客户端直接 replay `CONT_MOVE` 不知道来源容器 → 分叉 | ✅ 设计期修正 |
| P-54 | PTY 启动使 BepInEx 控制台初始化失败，World 面板不是没画出来 | ✅ 测试环境已识别 |
| P-55 | 新 World 消息只改二级 switch、漏顶层白名单 → 永久等恢复 | ✅ 已修 |
| P-56 | 新游戏 World 停在 CREATING、没有首存上传闭环 | ✅ 已修 |
| R-25 | 先 journal/checkpoint/manifest，再广播成功或关闭 | ✅ |
| R-26 | 持久 Session 进入顺序：base → delta restore → INWORLD | ✅ |
| R-27 | 新协议必须贯通 Go、Plugin、LobbyUI 白名单、状态机和 E2E | ✅ |
| R-28 | 持久化/恢复变更必须跑真实 Go 进程重启 E2E | ✅ |
| D-16 | 恢复单位是 materialized entity，不回放业务 operation | ✅ |
| D-17 | 秒级真实进程重启 E2E 作为持久协议主测试层 | ✅ |
| D-18 | 单 World 单 runtime room；断线先冻结，主动交接另做状态机 | ✅ |
| D-19 | 新游戏是异步 base 流程；上传后接管当前游戏不重载 | ✅ |
| D-20 | 电池身份变化立即写，纯 charge 尾差最多合并 2 秒并正常关闭 flush | ✅ |
| D-21 | 租约先申请后 mutation；容器/基地/半成品已接，纯电量仍走原权威规则 | ✅ |
| D-22 | worldstore/worlddelta/worldPersistence/领域 adapter 分层 | ✅ |
| P-57 | 屏障中 mutation 延迟提交时重新查 lease → 合法动作被误拒 | ✅ 已修 |
| P-58 | Core outbound 延迟 mutation，客户端却先发 lease release | ✅ 已修 |
| P-59 | GHOST 低进度后到会回滚服务器 materialized state | ✅ 已修 |
| R-29 | 服务端到达时授权；客户端等真实发送 receipt 后再 release | ✅ |
| D-23 | lease 只串行编辑，领域 reducer 仍负责 max/last-write/删除规则 | ✅ |
| P-60 | 未完成 restore 的玩家可能先收到 live 空间 artifact → 增加 restored 门闩 | ✅ |
| P-61 | 删除后无当前 cell，路由改用 materialized interest/tombstone | ✅ |
| R-30 | 空间兴趣必须 restore-before-live；删除按最后兴趣路由 | ✅ |
| D-24 | 64m 粗 cell/3×3×3；先 BASE/GHOST，容器电池仍全局 | ✅ |
| P-62 | cleanup 先 suspend 导致 handoff 永远走不到 | ✅ 已修 |
| P-63 | legacy ROOM_DISSOLVE 误触发 handoff，而非冻结 World | ✅ 已修 |
| R-31 | 协调者离开：checkpoint→epoch→identity→room→通知；显式关闭不 handoff | ✅ |
| D-25 | 协调者交接是带 simulation epoch 的持久状态机 | ✅ |
| P-64 | 空间过滤误丢容器/电池 sender 的有序回显 | ✅ 已修 |
| P-65 | MOVE 只按目标路由导致来源附近看不到移除，靠 TAKE/MOVE 双事件 | ✅ |
| P-66 | 容器/电池无坐标，先用 author cell，未知则全局 | ⚠️ 临时方案 |
| R-32 | 空间过滤保留 sender echo、来源/目标双路由、未知 cell 全发 | ✅ |
| D-26 | 容器/电池 author-cell 索引；Unity 精确 ENTITY_CELL 为下一步 | ⚠️ |
| P-67 | journal 已 fsync 后 checkpoint 失败被误报为 Apply 失败 | ✅ 已修 |
| D-27 | durable mutation 与 checkpoint 两阶段结果；128-action 自动 checkpoint | ✅ |
| P-68 | 精确 cell 早于 snapshot 持久化时并入同一 revision，不造空 action | ✅ |
| P-69 | ItemsContainer 不是 Component，位置取 owner MonoBehaviour Transform | ✅ |
| R-33 | ENTITY_CELLS 是元数据，不创建空实体；精确坐标取真实 Owner | ✅ |
| D-28 | Unity 批量 ENTITY_CELLS 覆盖 author-cell，业务 mutation 不改 | ✅ |
| P-70 | 双开共享 bzm_world 槽且清理器删活进程存档 → PID 隔离 | ✅ 已修 |
| P-71 | 第二 Unity 抢焦点使 host streaming 停在最小集合 → 前台预热 | ✅ |
| P-72 | 重启 E2E 把动态剧情噪声混入 durable comparator | ✅ 判定修正 |
| R-34 | 多实例临时槽按 PID 隔离；前台预热后双开 | ✅ |
| D-29 | 三进程真实恢复：host/guest 写入→重启服务→reopen | ✅ |
| R-35 | 持久服务发布：备份 binary/unit/world-root，显式启动参数并验收 | ✅ |
| D-30 | 生产 world-root=/srv/bzm/worlds；最终备份 stamp 20261225-000851 | ✅ |
| P-73 | StartNewGameAsync 不立即建槽 → 原生 SaveGameAsync 触发首存 | ✅ 已修 |
| P-74 | 新游戏初始世界不够搬物品 → runtime mutation 场景 | ✅ |
| R-36 | 新游戏 World 必须原生首存后再扫描上传 | ✅ |
| D-31 | 新游戏原生首存上传后 adopt 当前进程，不重载 base | ✅ |
| P-75 | 同机 SteamID 相同导致 handoff from==to → E2E identity 隔离 | ✅ |
| P-76 | 新 scenario 漏 C# persistent 分支，handoff 误走旧房间 | ✅ 已修 |
| R-37 | 真实多客户端用不同 E2E identity，仅 E2E 生效 | ✅ |
| D-32 | guest-ready 后强杀 host，验证真实接管发布+搬运+重启 | ✅ |
| P-77 | 冲突屏障误等“请求排队”而非 GRANTED → guest 未撞锁 | ✅ 已修 |
| R-38 | 租约冲突屏障必须等服务器 GRANTED/HeldCount | ✅ |
| D-33 | 双端 Action 屏障验证 busy→resync→重启一致 | ✅ |
| P-78 | SIGTERM 默认直退绕过 checkpoint/ACTIVE→OFFLINE | ✅ 已修 |
| R-39 | 服务端发布/停止必须走优雅停机 | ✅ |
| D-34 | Session 生命周期包含优雅停机：先冻结落盘再退出 | ✅ |
| P-79 | 非 Steam 无限等 SteamID → 启动宽限期后本机匿名 | ✅ 已修 |
| P-80 | 空身份先 HELLO 后补报会孤立 World 归属 → 联网前定号 + 服务端锁号 | ✅ 已修 |
| P-81 | 每次随机/覆盖损坏匿名文件会丢创建者权限 → 持久档案 + 备份/原子写 | ✅ 已修 |
| R-40 | 身份先定后连、使用后锁定；无名持久匿名；不做认证 | ✅ |
| D-35 | Steam 优先、本机匿名兜底；信任格式校验，认证/反作弊暂缓 | ✅ |
| P-83 | 64m 邻域漏掉 520–779m 外的 active Unity 对象 → 显式激活集合 | ✅ 已修 |
| P-84 | 容器/电池共享“全 kind”上报互相清零 → 每适配器唯一 kind | ✅ 已修 |
| R-41 | 空间兴趣显式激活集合为权威；cell 仅旧客户端兜底 | ✅ |
| D-36 | 恢复前+每 5 秒 `ENTITY_LOADED`，重激活立即补 materialized 状态 | ✅ |
| P-85 | 逐条 WORLD_SET/动态字段 fsync → 700+ revision → WORLD_BATCH + dirty batch | ✅ 已修 |
| P-86 | 测试 server 非独立 PGID，killpg 未杀旧进程导致假重启 | ✅ 已修 |
| P-87 | base-save 资源首次移除无 tombstone 会复活；Breakable 掉落未持久 | ✅ 已修 |
| P-88 | 不同角色继承同 base save 个人 UID → identity 稳定重键 | ✅ 已修 |
| R-42 | BASE cell 级合并、lease/tombstone；GHOST 固定身份+max 进度 | ✅ |
| R-43 | durable 字段 lease/字段 merge；连续值合并，进展 batch，不逐条 fsync | ✅ |
| R-44 | personal state identity-scoped；物品 UUID 重键；等 worlditem lease 后快照 | ✅ |
| D-37 | BASE=meta+stable cell；旧整 protobuf 仅兼容 | ✅ |
| D-38 | fire/creature/baseruntime/vehicle/worlditem 统一 durable field 层 | ✅ |
| D-39 | private Inventory/Equipment/QuickSlots/vitals 按 identity 持久 | ✅ |
| P-89 | 四端恢复 `Base.masks=null` → ApplyCells NRE；双开无法触发 | ✅ 已修 |
| P-90 | 异步四端 report/电池充电误判分叉 → 统一 barrier + charge drift | ✅ 判定修正 |
| R-45 | 四玩家统一 barrier；拓扑比较；必须覆盖重连/handoff/SIGKILL/指标 | ✅ |
| D-40 | 4 真实 Unity 为上限，8–16 容量用协议机器人；当前不扩大2秒窗口 | ✅ |
| P-91 | 行级代理控制行越过延迟 mutation / 乱序无限持有 → 顺序 flush + 有界等待 | ✅ 已修 |
| P-92 | 机器人 lease key 缺 `container:` 前缀造成并发假拒绝 | ✅ 已修 |
| D-41 | worlddelta 文件系统边界；ENOSPC/EIO/EACCES 注入不污染 handler | ✅ |
| D-42 | creator/admin/readonly/blocked 持久角色；只读统一拒绝；踢出阻止重入 | ✅ |
| D-43 | 砍掉联机 World 到本地单机存档的导出/分叉；服务器 World 唯一权威 | ✅ |
| R-46 | 恢复完成 + pending 清空 + 稳定3秒后才允许全量 baseline | ✅ |
| P-93 | restore 未稳先发全量快照覆盖服务器 Delta → 收紧 publish 许可 | ✅ 已修 |
| P-94 | RemoveItem bool 语义制造 computed TAKE/双发 → orphan + 显式测试 mutation | ✅ 已修 |
| D-44 | baseline 只作恢复后收敛；协议测隔离、Unity 记真实 active fanout | ✅ |
| P-95 | 反射写氧气裸字段不可靠 → 优先 AddOxygen 并校验 | ✅ 已修 |
| D-45 | PlayerState 可选记录兼容；Creature 单行为权威 | ✅ |
| D-46 | 只持久化真实确认字段；未知 basemodule 不写默认值 | ✅ |
| R-47 | 旧“仅协调者写 Creature”由动态 simulation owner 规则替代 | ✅ |
| R-48 | 模拟权与资源 lease 分离；先回收 identity 的模拟权再清 scope | ✅ |
| P-96 | BZ AI 私有成员/只读属性需字符串 patch 与 backing-field 反射 | ✅ 已修 |
| D-47 | B2 动态 Simulation Ownership + B-lite；独立实现，不改 GPL | ✅ |
| D-48 | SeaTruck 实时拓扑与基地完整机器状态的产品范围 | ✅ 已拍板 |
| R-49 | 动态实体字段参数数组必须精确，必须用独立观察者验线协议 | ✅ |
| P-97 | SendFields 多分配槽导致所有 ENTITY_FIELDS 增量被静默丢弃 | ✅ 已修 |
| P-98 | restore 前抑制机器 Update 会卡住 WorldOpen 初始化 | ✅ 已修 |
| P-99 | 232 个残留 bzm_p 临时存档拖慢 Unity 注册扫描 | ✅ 测试环境已修 |
| D-49 | basemachine 独立运行态；月池/控制室复用组合权威 | ✅ |
| D-50 | 一个 Unity + 协议观察者做高频真实域验收；双 Unity 保留高风险场景 | ✅ |
| R-50 | 精确协议版本握手；先匹配再分配 playerId；拒绝后停重连 | ✅ |
| P-100 | 缺版本 HELLO 可能在旧服务端被静默放行并延后失败 | ✅ 已修 |
| D-51 | 1.0 协议采用严格版本匹配，不静默兼容混合版本 | ✅ |
| R-51 | C→S 统一 schema 先行；TCP/KCP/Raw 有硬帧上限 | ✅ |
| P-101 | 逐 handler 参数检查不一致、ReadString 无界、未知消息静默 | ✅ 已修 |
| D-52 | 集中入站 schema + 传输硬上限；语义/权限仍在 domain | ✅ |
| R-52 | ERROR/拒绝消息只发稳定 code + 数据 detail，客户端本地化 | ✅ |
| P-102 | 自由英文 ERROR 与字符串翻译脆弱，World code 映射不全 | ✅ 已修 |
| D-53 | 错误码是稳定协议契约，不是英文文案 | ✅ |
| R-53 | 新写入口分层返回 not_in_session/not_member/read_only/domain deny | ✅ |
| P-103 | simulation 只读折叠为 invalid_request；无会话写入静默 | ✅ 已修 |
| D-54 | session→domain lease/sim 的分层授权；cleanup release 不受只读阻断 | ✅ |
| R-54 | simulation 绑定 identity+playerID；epoch 单调高水位 | ✅ |
| P-104 | holder-only 授权/释放泄漏旧连接；Renew 未推进 epoch 高水位 | ✅ 已修 |
| D-55 | Simulation 是连接级租约；重连接管使旧连接立即失效 | ✅ |
| R-55 | topology 编解码双长度上限；accepted graph 必须 canonical round-trip | ✅ |
| P-105 | 只限原始长度会生成 parser 拒绝的超长编码拓扑 | ✅ 已修 |
| R-56 | 磁盘边界校验版本/未知字段/尾随数据/完整性；legacy 例外显式登记 | ✅ |
| P-106 | prepare 局部 entity kind 白名单会漏掉 P2 新域，重启不恢复权威 | ✅ 已修 |
| P-107 | checkpoint 接受尾随 envelope；player fingerprint 只检查非空 | ✅ 已修 |
| D-56 | 磁盘 schema v1 显式版本、fail-closed、无自动就地迁移 | ✅ |
| R-57 | 写权限绑定连接+World scope；退出时先 sim 后资源/拓扑 lease | ✅ |
| P-108 | identity-only lease 会被旧连接/跨 World 清理误伤 | ✅ 已修 |
| P-109 | 只读漏撤 sim；踢出/关世界/停机清理顺序颠倒 | ✅ 已修 |
| D-57 | lease/sim 按连接持有；普通清理 client scope，管理撤销 identity scope | ✅ |
| R-58 | 测试驱动/覆盖编译期隔离；生产 Release 与 E2E flavour 分离 | ✅ |
| P-110 | Release DLL 携带 driver、环境覆盖、文件日志和 ForTest 钩子 | ✅ 已修 |
| D-58 | 生产/E2E 两套产物；E2E 才定义 BZM_E2E，生产不含测试能力 | ✅ |
| P-111 | FiltrationMachine 错误 Harmony 目标让整个 PatchAll 失败；E2E 必须查挂载日志 | ✅ 已修 |
| P-112 | RESPAWN schema 漏掉客户端已发布的 hasBed 第四参数 | ✅ 已修 |
| P-113 | 机器 suppression 早于 INWORLD/WaitScreen 结束，覆盖残余原版初始化 | ✅ 代码已修，GAM-01 待验 |
