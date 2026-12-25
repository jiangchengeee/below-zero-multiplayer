# 决策（D）

格式：背景 → 决定 → 后果。旧决策不要删，标 `superseded by D-xx`。

**D-01 房间 ID 由服务器分配**
背景：让玩家自己起 ID 会撞、会脏。
决定：服务器发 4 位短码（去掉 0/O/1/I）；玩家只填房间名。
后果：客户端不传 id；`ROOM_CREATE` 参数里存档名是最后一项。

**D-02 存档归属 / 联机存档模型**
房主：用自己的 `slot0000`（原始存档，不改它）→ 上传到服务器 → 记得内存里。
加入者：下载到临时槽 `bzm_<房间ID>`（启动时清）→ 自动载入。
想留：写 `saved_<房间ID>`（永久）；ESC 保存会自动镜像到它。
房主在游戏里保存 → 自动重传，后来加入的人拿到最新。
（这是 L1：同一起点各自演化，不是共享世界。后来被持久世界方案取代？见 docs/13-15。）
状态：`superseded by D-16 / D-18`（仅持久 World 路线；旧房间下载/另存流程仍保留兼容）。

**D-03 服务器地址放 BepInEx 配置**
`BepInEx/config/com.jiangchengeee.bzm.cfg` 的 `[网络] ServerHost/ServerPort`（默认 8.148.11.139:7888）。
想连本机改 127.0.0.1。不要写死在代码里。

**D-04 传输层抽象 → KCP + 裸 UDP（docs/10-KCP精简架构方案.md）**
约定：可靠（KCP）：房间/聊天/存档/一次性事件（ANIMTRIG）；
不可靠（裸 UDP，seq 去旧包、不重传）：POS/ANIM/HAND（状态，丢了等下一包；ANIM 有 2 秒全量兜底）。
细节参考 docs/10 + KCP 规则（见 CHANGELOG 引用的那条提示词）。

**D-05 权威模型演进：房主权威（docs/11）→ 分散玩家/空间分区（docs/12）→ 服务器持久世界（docs/13-15）**
现在代码走的是持久世界：WorldRecord/状态机/revision、worldstore、worlddelta、worldlease（容器/基地/半成品已接协议）、
World UI、持久 Session、重启 e2e。

**D-06 位置/动画 30Hz，插值缓冲 66ms**
原来 10Hz + 200ms 缓冲 ⇒ 延迟高且时高时低。改 30Hz 后 `SendIntervalMs = 33`，`InterpDelay = 2*33ms ≈ 66ms`。
ANIM 节流也 0.033s。

**D-07 ANIM 增量 + 2 秒全量重发**
每 33ms 对比 Animator 参数（Float/Int/Bool，跳过 Trigger）→ 变了发 `ANIM name=value ...`。
每 2 秒清 `_lastAnimSent` 全量重发（切场景后救命）。
`GotAnim=true` 后就不再自己算 move_speed（用发送者真实值）。

**D-08 HAND = 手持 TechType**
发送方 `Inventory.main.quickSlots.heldItem` 的 TechType（`CraftData.GetTechType(...)`）变了 → `HAND <TechType>`。
接收方 `CraftData.InstantiateFromPrefabAsync` → PlugIntoSocket 到克隆的 `attach1` socket（`Player.main.socketRightHand` 同名）。
模型要 Destroy Rigidbody/Collider/MonoBehaviour（P-18/P-19）。

**D-09 测试用「假玩家」+ 双开窗口**
`server/fake_player.py` 自动绕真人转圈（带 yaw）；需要两个真实客户端时用同一台机器双开（同 Steam 账号 → 同名、共 SavedGames）。
窗口模式 `-screen-width 960 -screen-height 600 -screen-fullscreen 0`。

**D-10 存档 blob 走 TCP + gzip + 限速**
`SAVE_TCP <roomId>` → `SDATA <idx> <b64>`；上传 `SAVE_UP_TCP <roomId> <total>` → `UDATA`。16KB 块、在途 32 块、3s 补发缺块；gzip（只省 5%）；服务器按字节 sleep 限速默认 2MB/s（env `BZM_SAVE_LIMIT_MBPS`）。元数据（SAVE_INFO/SAVE_FILE）仍 KCP。

**D-11 出生流程 = `Plugin.Spawn.cs` 状态机（partial Plugin）**
规则：① 房主 RESPAWN 新鲜(5s) → `MovePlayerToRespawnPoint` ② 否则房主在海蛟号里 → 车旁安全点/出口 ③ 否则 → 房主旁边 1.2m。
删掉：5s 延迟、hasBed、已在 interior 跳过/重套、TryHostRescue、LogBedDiagOnce（都是临时补丁）。`Plugin` 改成 `partial`。

**D-12 载具状态：VEHH + ENT driving 位**
`VEHH <uid> <hFrac> <pFrac>`（每秒，`_localPilotedUids`）→ 服务端同房间转发带 pid → 接收端改 LiveMixin / relay / EnergyInterface / energyMixin。
`ENT` 第 10 个参数 `driving 0/1` → `EntTrack.OwnerDriving` → `IsDrivenByOther` 要求它（房主停车续发位置不能算“在开”）。

**D-13 进世界提示用 `INWORLD`**：客户端加载完+出生完才发；房主发的 INWORLD 不弹 Toast。
**D-14 上传延后到读档完成**：`_pendingUploadSlot` → `LobbyUI.Update` 等 `Player.main!=null && !WaitScreen.IsWaiting` 再 `StartUpload`。
**D-15 诊断：`Diag()` 写每进程文件 + 关键节点（出生判定/队友出生）带毫秒时间戳。**

---

## 2026-12-24 深夜 · 持久 World 实现决策

**D-16 World 的恢复单位是 materialized entity，不是业务操作回放**
背景：新客户端从不可变 base 启动，原始 `CONT_MOVE` 只有目标容器，没有足够上下文重建来源；纯 operation replay 会让副本分叉（P-53）。
决定：`worlddelta` 记录带 `revision/actionId/actor/epoch/checksum` 的原子 action；`worldPersistence` 同时把容器、电池、基地、半成品、运行状态归约成稳定 entity 的最新完整 payload。恢复发送当前 materialized state，不向客户端 replay 历史 action。
后果：journal 继续负责审计、幂等和崩溃恢复；客户端协议可以简单且与 base 独立。服务器 reducer 必须严格复现客户端 mutation 语义，新增持久类型要补 reducer 测试。

**D-17 测试金字塔增加“真实协议进程重启”层**
背景：双开 Unity 每次要等加载，且难以反复验证 `kill -9`/checkpoint/重启；仅 handler 单测又发现不了 socket、journal、manifest 时序。
决定：新增 `server/world_restart_e2e.py`，无 Unity，但真实构建并启动 Go、走 TCP/URL 编码、base 上传下载、双玩家修改、World close、停进程/重启、恢复断言。
后果：每次持久协议改动先跑秒级进程 E2E；双游戏测试只负责 Unity adapter、UI 路由和真实游戏对象执行。当前脚本已验证到 revision 11。

**D-18 一个 World 绑定一个 runtime room；协调者断线先冻结，不急着自动迁移**
背景：World 是持久实体，Session 是临时运行实例；多个客户端必须加入同一仿真，不能各自建 ACTIVE。
决定：首个打开者创建 runtime room 并成为当前 coordinator；其他 member Join 同一 room；普通 member 离开只退房不冻结；coordinator 主动关闭/断线则冻结、checkpoint、清 runtime；服务重启遗留的 ACTIVE 由首个重连 member reclaim。
后果：房主不必永久在线，但当前 coordinator 断线会暂停世界。主动 `TransferHost` 必须后续作为独立原子状态机实现，不能塞进 disconnect handler 补丁。

**D-19 新游戏创建是异步 base 生产流程，不要求二次手动上传/重载**
背景：服务器没有 Unity，不能生成初始世界；`StartNewGame()` 也不保证同步产生槽位。
决定：创建前记录本地槽基线，找新增且 `gameinfo.json` 完整的槽，连续稳定 1 秒后自动上传；完成导入后立即 `WORLD_OPEN`，用 `_adoptCurrentGameWorldID` 接管当前客户端，跳过下载/重读 base，只恢复 delta。
后果：新游戏体验保持连续；必须清理断线/取消状态，并由真实 Unity 双游戏测试验证首存触发时机。

**D-20 电池只对“电量尾差”合并，安装/卸下立即写**
背景：电量按 0.5 秒上报会制造高频 journal；但电池 UID/slot 变化影响实体身份，不能延迟。
决定：`ENERGY_SET/CLEAR` 改变存在性或电池 UID/TechType 时立即落 journal；仅 charge 数值变化在内存 dirty map 中最多合并 2 秒，正常退出前 `finish()` flush。恢复仍下发完整 materialized energy slot。
后果：正常关闭不丢最后电量；`kill -9` 最多丢 2 秒内最后一次纯 charge 尾差。若以后要求零损失，应把节流状态加入 checkpoint 或缩短 flush 定时器，而不是把所有 0.5 秒 charge 都写 journal。

**D-21 租约采用“先申请、后 mutation、操作后释放”，不在本地事件后假装回滚**
背景：游戏 Harmony 事件发生时本地物品已经变化；若先广播再发现租约冲突，只能靠复杂撤销，容易分叉。
决定：`worldlease` 是 Session 内存态，不进 journal；目标流程是客户端 mutation 先排队申请短 Transient/Exclusive lease，收到 `LEASE_GRANTED` 才发送动作，发送后释放；`LEASE_DENIED` 时请求 materialized delta 重新对齐。容器先接，再接基地/半成品。
后果：租约冲突在写入前被拒绝；延迟增加一个 RTT。实现时补充两个关键顺序：服务器在 mutation 到达 snapshot barrier 前授权（P-57），客户端等 Core 真正发送后才 release（P-58）。当前容器/基地/半成品已接；纯电量数组和世界全局状态仍按各自权威规则，不经过普通实体 lease。

**D-22 持久化按职责拆包，不把领域逻辑继续塞进 `server.go`**
背景：早期 `server.go` 同时承担连接、房间、广播和协议，持久世界如果继续平铺会迅速变成巨石。
决定：`worldstore` 只负责不可变 base/manifest；`worlddelta` 只负责版本化 materialized entity、journal/checkpoint；`server/world_persistence.go` 负责 Session 生命周期与恢复编排；容器、电池、基地/半成品分别放 `world_persistence_*` adapter；通用租约独立为 `worldlease`。
后果：`server.go` 只做协议路由和调用边界；新增领域写自己的 reducer/adapter/测试，不直接操作 journal 文件。跨层状态变化必须沿一个明确调用链，不能各 handler 各自补 setter。

**D-23 租约只负责串行编辑，不保证领域状态单调；冲突合并仍需 reducer**
背景：基地和 GHOST 都由多个客户端发完整快照。lease 能阻止同一时刻并行写，但无法阻止后一个已授权快照比已落盘状态更旧（P-59）。
决定：每种实体 reducer 明确自己的合并规则。容器按操作顺序/完整容器 snapshot；GHOST progress 取 max；BASE 暂时完整对象 last-write-wins；删除标记单独处理。不能因为加了 lease 就假设 last-write-wins 正确。
后果：未来实体级基地 delta 需要显式 merge/冲突规则和测试；新增 lease 保护的领域也必须先定义“旧状态包到达时怎么办”。

**D-24 第一版空间兴趣使用固定粗 cell；先 BASE/GHOST，后容器/电池**
背景：真实流式世界需要按距离裁剪，但当前容器和电池协议没有稳定世界坐标；直接把所有恢复做“假空间化”会漏发。
决定：`worldspatial` 用 64m 固定 cell、3×3×3 邻域，位置只存在 Session 内存。BASE/GHOST 自带坐标，先进入索引：restore 按玩家当前 cell 过滤，跨 cell 补完整实体，live 更新/删除按兴趣路由。容器和电池继续全局恢复，等待客户端可靠上报容器/电池位置后再迁入。
后果：当前只能证明“不同距离的基地/半成品不会互相污染”，还不能宣称容器级 Nitrox 空间同步完成。粗 cell 没有离开 despawn，垂直方向也按三维邻域；后续需要按游戏 streaming cell 粒度校准。
状态：容器/电池部分由 D-26 推进；D-36 后 64m 几何仅作为未上报客户端的兼容兜底。

**D-25 协调者交接是带 epoch 的持久状态机，不是换一个 socket**
背景：仅把 room.HostID 改成另一个 playerId 会让 manifest 仍归旧 identity，旧 epoch/旧动作和新 coordinator 同时自称有效。
决定：离开的 ACTIVE coordinator 优先选已连接且为 World member 的后继；`worldPersistence.handoff` 先 checkpoint 并递增 Session epoch，`worldmanager` 原子改 coordinator identity，`room.TransferHost` 改 live 广播权威，最后向全员广播 `WORLD_COORDINATOR`。新协调者立即发布容器/电池/runtime 基线。无后继则冻结。
后果：显式关闭与 legacy dissolve 必须绕过 handoff；旧客户端即使还开着也不能继续写（c.Room 已清空、server IsHost/identity 均拒绝）。真实 Unity 客户端在收到通知后要停止旧 authority 并由新 owner 发布基线，仍需双游戏验证。

**D-26 容器/电池先按 author cell 索引，精确实体坐标作为下一协议升级**
背景：D-24 时容器和电池没有位置字段；直接空格子会漏恢复，等完整新协议又阻塞空间路由验证。
决定：snapshot/mutation 落盘时，若实体 cell 未知，记录发布者/修改者当前粗 cell；cell 存进 materialized payload 支持重启。实体之后保持该 cell。未知 cell 保守全局发送。mutation 仍 sender echo，source/destination 分开路由（R-32）。
后果：这是保守近似，不是最终精度：host 发布一批流式加载对象时可能把 64m 邻域内多个对象记到 host cell；若加载半径超过 3×3×3，可能误过滤，需后续 `ENTITY_CELL` 精确上报并实测半径。当前 E2E 明确把 far object 在 far cell 发布，只证明机制闭环。
状态：作者 cell 仍作为兜底保留；主兴趣依据已由 D-36 的显式激活集合接管。

**D-27 durable mutation 与 checkpoint 是两阶段结果，不能混成一个 error**
背景：journal append/fsync 成功后 mutation 已提交；checkpoint 只是压缩加速。旧 `Apply` 把 checkpoint error 当整个 Apply error，破坏请求语义（P-67）。
决定：`Apply` 的 error 只表示“未提交”；提交后只返回 revision/replayed。checkpoint 状态通过 `LastCheckpointError` 或服务器日志单独呈现。服务器每 128 action 主动 checkpoint，失败保留 journal 并在后续重试。
后果：网络 handler 可安全广播已提交 mutation，不会因磁盘压缩问题诱发重试/actionId 混淆。若 journal 本身写/fsync 失败仍返回 error 并截断尾包。

**D-28 Unity 精确坐标通过元数据通道 `ENTITY_CELLS` 覆盖 author-cell**
背景：D-26 的 author cell 可闭环但有流式半径误差；给空间索引改整个业务 mutation envelope 成本高。
决定：container/energy adapter 批量上报 `[uid x y z]`（每包≤8），服务器只更新 cell。未 materialize 的对象合并进后续 snapshot/mutation；已有 materialized payload 的 cell 变化写一个合并 `spatial-cells` action。索引仍用 64m CellKey，客户端只在 World restore 完成、发布基线、安装/修改实体时上报。
后果：无需改变 `CONT_*`/`ENERGY_*` 业务语义，metadata 可独立演进；Unity exact report 的真实频率、Transform 时机和 cell 尺寸仍需双游戏性能/正确性验证。
状态：精确坐标继续周期上报并服务旧客户端/移动实体兜底；D-36 后不再单独承担激活判定。

**D-29 真实持久 E2E 分三进程：host/guest 写入 → 停服重启 → reopen 恢复**
背景：同一机双开共享 SavedGames 且前台 streaming 会互相影响；只比较两个同时在线客户端不能证明磁盘恢复。
决定：`persistent-world` 阶段一 host 建 World/导入 base、guest 执行真实容器移动，保存 reports；随后停止两游戏与 Go，用同 world-root 重启，再启动第三 Unity 进程 reopen。临时槽按 PID 隔离（R-34），host 预热前台；持久恢复 comparator 聚焦容器/电池和世界 ID，runtime 剧情由专门场景负责。
后果：真实测试耗时仍高于协议 E2E，但无需人工点击，且实测 host/guest/reopen 均有 33 容器、6 电池槽，guest 的真实搬运跨进程保留。

**D-30 持久服务首次上线以 `/srv/bzm/worlds` 为生产 world-root，并保留可回滚 unit**
背景：旧服务只保存临时房间存档和内存 blob，没有持久 World 目录；仅换 binary 会让 World API 保持禁用或写错磁盘位置。
决定：systemd 显式传 `-world-root /srv/bzm/worlds`；发布前备份 binary、unit（首次启用 20261224-233458，最终前一版 20261225-000851），先 stop 再 scp，daemon-reload 后启动；验收双协议监听、active、hash 和日志。
后果：云服务现在是持久模式；发布必须成对考虑客户端 DLL/协议版本。当前 `/srv/bzm/worlds` 初始为空，首个子环境创建后再做真实备份恢复演练。

**D-31 新游戏接管使用“原生首存 + 当前进程 adopt”，不重载刚创建的世界**
背景：BZ 新游戏初始只在内存，`StartNewGameAsync` 不保证槽目录立即存在（P-73）；如果上传后按普通流程下载并重读 base，用户体验会多一次长加载。
决定：稳定后调用游戏自己的 `IngameMenu.SaveGameAsync` 生成真实槽，自动上传 base；`WORLD_IMPORT_DONE` 后立即 `WORLD_OPEN`，用 `_adoptCurrentGameWorldID` 复用当前游戏对象并只请求 delta restore。
后果：`persistent-newgame` 真实验收覆盖自动保存/上传/接管/guest/restart/reopen；新游戏刚创建没有足够共享容器，测试动作用 runtime time mutation，容器 mutation 由导入成熟存档的场景验证（P-74）。

**D-32 协调者交接验收使用独立 E2E identity + guest-ready 后强杀 host**
背景：生产 SteamID 唯一，但同机双开共享 SteamID 无法验证异人交接；只跑协议 E2E 又不能证明 Unity 新 owner 会停止/接管发布。
决定：E2E 环境注入两个固定 Steam 格式测试 identity；`persistent-handoff` 在 guest 完成 restore 写入 ready 后终止 host（guest 仍在 settle），让服务端 handoff、guest 收到 `WORLD_COORDINATOR` 后 RequestPublish/OnPeerEnteredWorld，随后做真实搬运并重启恢复。
后果：真实验收已观察到 epoch=2、33 containers/6 energy 新 owner 基线、真实 move 与 reopen PASS。生产不允许 `BZM_E2E_IDENTITY`，不改变身份安全边界。

**D-33 租约拒绝路径用双端 Action 屏障和 GRANTED 计数验证**
背景：只测服务器 Acquire/Busy 单测不能证明客户端本地已变化的物品会经 materialized restore 回滚；仅写“请求已发”marker 又会因后台 Unity 网络延迟产生伪冲突。
决定：guest 进入 Action 写 ready；host 申请全部已加载容器 lease，并等 `HeldCount` 达到 33 个服务器 GRANTED 后写 hold；guest 等 barrier 1.5 秒再搬，报告 `lease_denials`。随后停服重启双端恢复比较。
后果：当前真实运行命中两次 `busy` deny，客户端自动 resync 后 host/guest/reopen 均为 33 containers/6 energy。该测试只验证乐观本地动作能回滚，不把 lease 当业务状态 journal。

**D-34 进程退出是 Session 生命周期的一部分，先落盘再退出**
背景：systemd `stop` 和滚动发布都会发 SIGTERM；Go 默认致命退出绕过 handler cleanup（P-78）。
决定：main 捕获 SIGTERM/SIGINT，`Server.Shutdown` 在 dispatch 锁内冻结所有 active persistence session并 checkpoint，再结束进程。协议关闭通知仍由正常在线 WORLD_CLOSE 处理；强制停机不等待所有客户端确认。
后果：正常运维停机后 manifest 立即 OFFLINE/checkpoint，下一次启动无需先 reclaim；逻辑单测和 cross-build 覆盖，部署后还要做一次 systemctl stop/start 日志验收。

**D-35 非 Steam 玩家使用本机持久匿名 ID；当前只做稳定识别，不做身份认证**
背景：这个 mod 面向 Steam 和本地启动的 BZ 玩家；游戏没有统一账号/名字体系，第一阶段目标只是正常联机、稳定保存 creator/member/coordinator 关系，不把上市游戏级认证、反作弊或抗攻击带入工程。
决定：身份优先级固定为 `仅在 BZM_E2E_ROLE 下的显式覆盖 → 可用 SteamID64 → 本机匿名 ID`。SteamID 保持 `steam:<canonical decimal>`；无名玩家首次由 CSPRNG 生成 `anon:<128-bit lowercase hex>`，存 `BepInEx/config/bzm-identity.json`，显示名独立为 `Explorer-<末四位大写>`。可选 `BZM_PROFILE` 为同机多实例选择隔离档案；不安全 profile 名用 SHA-256 稳定派生安全文件名。身份在联网前选定，选定后不切换；服务器和 World 状态机把 Steam/anon 都当普通持久 identity，只校验格式与状态一致性，信任客户端上报，不实现票据、登录、签名、反作弊或抗攻击。
后果：非 Steam 玩家能像 Steam 玩家一样创建、加入、删除 World 并参与协调者交接，重启保留权限；删除身份文件等于换新玩家。任何人伪造 identity 都可能冒用归属，这是本阶段明确接受的非目标；以后若要做认证必须新增独立决策和挑战协议，不能在现有 `HELLO` 上偷偷堆半套安全逻辑。真实 Unity 生命周期已用 E2E Steam provider stub 验收（D-35/commit `718ec69`）。

**D-36 空间兴趣的主依据是显式激活集合，粗 cell 降级为兼容兜底**
背景：真实成熟存档证明 Unity 会把 500–779m 外的基地/时间胶囊相关对象保持 active；固定 64m 几何同时会漏掉远处激活对象、又可能投递近处 inactive 对象。BZ 自身使用多级 EntityCell，单一距离阈值无法表达真实加载状态。
决定：客户端按 `container/energy/base/ghost` 上报完整 `ENTITY_LOADED`。恢复前先报一次，运行中每 5 秒刷新；每个 kind 由唯一适配器拥有，全量替换。服务端对已上报 kind 以集合为权威：不在集合中不投递，重新加入立即补 materialized 状态；未上报 kind 才继续使用 `ENTITY_CELLS` + 64m/邻域兜底。`ENTITY_CELLS` 继续周期性提供精确位置，用于移动载具/旧客户端/空间兜底。
后果：远距离激活对象与 inactive 对象不再被错误裁剪，也不需要把几何半径粗略扩大到 800m；代价是每玩家每 5 秒扫描一次已加载对象并发送一条 presence/坐标元数据，当前成熟存档约 30 个容器 + 5 个电池。集合上限 512/kind；超过时客户端拒绝发送并记录告警，后续若真实存档超过上限需要改成分块 generation 协议。

**D-37 BASE/GHOST 持久化的最小正确单位**
背景：整 Base protobuf last-write-wins 会出现两个玩家修改不同模块，后到完整快照覆盖先到变化；BZ 的 `Base` 实际持久字段是 `cells/faces/links/masks/isGlass/unpowered` 网格和 shape/offset/anchor/placement。
决定：world-grid 坐标取 `local cell + cellOffset`，保持基地扩容重排后身份稳定；meta 写 `basemeta:<key>`，每 cell 写 `basecell:<key>:x,y,z`，一个 `BASE_DELTA` 的所有变化在单 action 落盘。完整恢复携带全部 materialized cells 并清空本地旧网格，再按 cell 应用/Rebuild。旧 `BASE` 仅兼容旧客户端。GHOST 固定 key/TechType/位置/旋转/targetBase，进度取 max，完成/拆除写 tombstone。
后果：不同 cell 可被多人顺序合并，删除只影响对应 tombstone；旧客户端的整对象协议仍存在但不能与新协议混用写同一 World。Base 派生数组由游戏 `RebuildGeometry` 重建；真实 checkpoint 已验证 2 个基地共 69 个 cell 实体。

**D-38 动态世界对象统一进入 durable entity 字段表**
背景：火、生物、基地运行、载具和掉落物如果继续各做一套协议/持久 map，会重复 interest、lease、restore、tombstone 和冲突代码。
决定：统一 `ENTITY_FIELDS/REMOVE` + `WORLD_RESTORE_ENTITY`；kind-specific 字段 schema 在服务端校验，实体级 lease 串行写，恢复按 kind 的 loaded presence。server 只广播真正变化的字段。死亡/熄灭/拆拾取立即提交；存活 creature/fire/base 运行连续值和未驾驶 vehicle pose 走 2 秒 dirty batch，正常关闭/交接 flush。世界进度/time 仍走 `WORLD_BATCH`，但不与实体状态混用。
后果：新增动态对象只需实现 Unity capture/apply + 服务端字段 schema；不再改恢复主循环。连续字段在 kill -9 下最多损失约 2 秒尾差，与电池尾差语义一致；`ENTITY_BASELINE` 只填服务端缺失字段，不覆盖已有权威值。

**D-39 私人状态属于 identity，不属于空间世界**
背景：游戏是单机存档，同一 base save 携带一套玩家 Inventory/Equipment。多人直接加载会让角色拥有相同 UID 的“个人物品”，而 shared container 又不能承载私人背包。
决定：每 World 以 `playerstate:<identity>` 保存个人 Inventory/Equipment/QuickSlots/Health/Food/Water/Heat，只在本 identity 的 WORLD_RESTORE 中下发，不进入广播/space interest。首次无此 identity 状态时按 `identity + oldUid` 派生 UUID 重键本人物品后发 baseline；后续重连按服务器状态恢复。Personal source updates wait for all worlditem lease queue empty，确保“先世界 tombstone/drop，后个人快照”。
后果：同一角色重连库存/6 个装备槽/5 个快捷栏保持一致，不同角色不再共享 item UID；氧量、床/复活点仍是实时/本地状态，不在这一版私人快照内。共享容器中的物品仍走共享容器 UID/lease，不因离开持有 playerstate 而消失。

**D-40 P1 首轮容量用 4 个真实 Unity，后续规模用协议机器人而不是继续堆本机 Unity**
背景：真实 4 个 Unity 同机并发加载 9.5MB base 约需5.5分钟，主要消耗在本机 Unity/streaming；同期 Go RSS 仅17–53MiB、CPU 1.6–8%，服务端远未饱和。继续增加 Unity 会先压垮测试机，测不到服务器容量。
决定：4 个真实 Unity 作为 adapter/Session/故障验收上限；8–16 在线容量和长时间压力用真实 KCP/TCP 协议机器人扩展，真实 Unity 保留4个。所有 P1 结果写 JSON，保留失败迭代。当前不扩大2秒 dirty 窗口，因为 journal 峰值约0.69MiB、checkpoint约0.42MiB，不值得用更大 kill-9 尾差换微小写盘收益。
后果：四玩家真实压测已证明容量、重连、handoff 和 SIGKILL/reopen；下一步瓶颈是网络/磁盘故障注入与机器人规模，不是增加本机游戏窗口。

**D-41 worlddelta 在持久化包内部保留文件系统边界，故障注入不进入 handler**
背景：journal/checkpoint 的磁盘失败语义集中在 Append、fsync、原子 rename 和回退；若在 server handler 或测试里逐个加故障分支，会复制同一套状态规则并污染生产路径。
决定：`worlddelta.Store` 持有小型 `fileSystem/deltaFile` 适配器；生产固定使用 `osFileSystem`，包内测试可注入 ENOSPC/EIO/EACCES。提交语义仍是“journal fsync 成功才算 committed”；checkpoint 写/rename 失败只作为独立 checkpoint error，不撤销已提交 mutation。
后果：磁盘故障可确定复现，新增测试无需改 server；文件操作仍只存在于 `worlddelta` 持久化边界。协议机器人只验证状态机与规模，磁盘注入位于更靠近真实写入点的包内测试。

**D-42 World 管理权限保存为 creator/admin/readonly/blocked，只读在业务写入入口统一拒绝**
背景：合作世界允许成员自由修改，但需要创建者能委派管理、限制破坏性玩家，并在不改变匿名身份边界的前提下阻止被踢玩家立刻从公开世界 ID 回来。
决定：creator 由 creator identity 隐式确定；admins/readonly/blocked 作为 manifest 的三种互斥持久集合。创建者可管理全部非 creator 成员；管理员只能切换普通/只读和踢出普通/只读，不能制造管理员 peer、修改创建者或其他管理员。只读在 lease acquire/renew、容器 mutation、实体 baseline 和私人状态写入前统一检查；活动协调者不能降为只读或被踢。协调者 handoff 跳过只读。踢出移除成员/角色、记入 blocked 并立即释放 lease；只有创建者可解封，解封默认恢复普通成员，不自动恢复旧管理/只读角色。
后果：权限只有一个持久权威源 `world.Record`，UI 只在服务端成功更新后刷新；只读仍能查看、移动、恢复和分析世界，但不能取得权威 lease 或成为协调者。匿名身份仍不是认证（D-35），换 identity 可绕过 blocked，这是当前安全边界明确接受的限制。

**D-43 不提供联机世界到本地单机存档的导出或分叉**
背景：服务器 World 的完整状态由 base save + materialized Delta 组成；任意 Unity 客户端只按空间兴趣加载部分 cell，原版 `SaveGameAsync` 不能保证包含未加载区域的服务器变化。开发真实原生存档编译器会引入独立的二进制兼容、内存和双权威风险，而用户已明确决定砍掉该功能。
决定：产品只提供服务器持久 World；客户端下载基础存档仅作为临时运行副本，用来加载同一 World 并应用恢复 Delta。不实现普通存档导出、另存为本地世界、复制/分叉成本地单人世界或 `.bzmworld` 客户端导出；旧临时房间页的“保存到本地”按钮、自动复制到 `saved_*` 的 watcher 和 `SaveFiles.SaveCopy` 也一并删除。服务器运维备份仍限于持久化基础设施，不作为面向玩家的本地单机世界功能。
后果：路线图、协议和 UI 不再为本地单机导出保留入口或工程项。本地普通存档仍可作为创建新 World 的初始 base save，但它不携带原 World 的后续 Delta；P1 收尾只保留物理分散空间恢复与验收。

**D-44 全量 baseline 是恢复完成后的收敛工具，不是启动问候消息**
背景：持久 World 的 base save 不包含后续 Delta；新协调者在容器/能量 prefab 重建尚未完成时捕获全量快照，会以旧状态覆盖权威 journal（P-93）。
决定：把 snapshot 发布许可从“连接可发消息”收紧为“持久恢复完成 + pending 重建为空 + 稳定 3 秒”。等待期间的 publish 请求不丢弃，由 Core Tick 在许可恢复后发送。空间验收同时保留协议级显式 `ENTITY_LOADED` 隔离测试，真实 Unity 则记录实际 active fanout，不把全 active 误当成裁剪失败。
后果：reopen、handoff 和新成员进入不会再用半恢复 baseline 覆盖服务器状态；真实 Unity 测试更慢，但能区分适配器恢复、容量限制、延迟时间和测试机原生崩溃。

**D-45 玩家私人状态允许向后兼容的可选记录；creature 行为结果由协调者独占**
状态: creature 归属部分由 D-47 superseded；PlayerState 可选记录仍有效。
背景：旧客户端只有 INV/EQUIP/QUICK/VITALS；P2 需要恢复氧气和床/复活点，同时不能破坏旧 payload。Creature 若允许多人写 pose，四个本地 AI 会互相覆盖。
决定：player_state schema v1 保持 header，新增 `OXYGEN`、`RESPAWN` 作为可选严格记录；新客户端发送，旧端可忽略未知可选记录。Creature pose/velocity 只由协调者 capture 和提交，服务端拒绝普通成员写行为字段，跟随端只 apply。完整载具模块、基地模块和特殊 prefab 必须逐域建模，不能把该机制泛化成任意组件字段。
后果：同 identity 重连后恢复氧气和 respawn UID；creature 行为保持单一权威并继续走 2 秒 dirty batch。真实测试区分测试动作与富氧环境自然回氧 drift。

**D-46 P2 只持久化经过真实样本确认的字段，未知模块状态不制造默认值**
背景：游戏内部组件会跨版本/存档变化，反射读到字段名不等于其语义可安全写回。真实成熟存档没有暴露明确的 BaseHatch/BaseDoor/BaseWindow 布尔样本。
决定：`basemodule` 使用稳定 base key + 类型 + 组件路径；仅当明确读到 open/sealed 布尔字段才产生记录，恢复优先 `SetOpen/SetSealed`，读不到就不发送，不能默认成关闭。Vehicle 增加不可变 class 和真实 maxpower；Creature pose/velocity 由协调者独占。每个新领域必须同时有 Go schema、Unity capture/apply、真实样本和重启数据。
后果：反射适配不会悄悄覆盖未知组件状态；P2 可以按领域逐步扩展，但动态 SeaTruck 拓扑、高级基地机器和完整 AI mind 必须经过产品范围确认后再做。

**D-47 B2：动态 Simulation Ownership + B-lite 语义持久化；独立实现且不改 GPL**
背景：多个客户端同时运行原版 Creature AI 会重复决策/攻击；只让协调者算 AI 又会在玩家分散区域时让远处生物停摆。用户选择 Nitrox 风格动态 simulator，但不需要完整 AI 大脑快照，也不把项目改为 GPLv3。
决定：服务器以独立、短 TTL 的 `worldsim.Registry` 分配 creature/vehicle 模拟权，epoch 只在 acquire/renew 推进；资源编辑仍走原 lease。当前 owner 才运行原版 AI 和写行为结果；无 owner 时为滚动升级保留协调者回退。B-lite 只持久化真实可读写的 target/lock/aggression、粗粒度 action、home/pose/health；不启动远端 attack 组件，避免双伤害。Unity follower 禁止 `ChooseBestAction/StartPerform/ScanForAggressionTarget`，只在获得持有权后恢复原版 AI。实现只参考公开架构事实，不复制 Nitrox 源码，许可证保持不变。
后果：真实双 Unity 中 guest 可持 7 只、host 持 40 只且同一 UID 无双重 owner；重启后新 owner 接管 48 只。目标玩家解析失败时清空目标并降级 aggression=0，而不是让旧目标永久锁住新 owner。

**D-48 P2 产品范围：SeaTruck 实时动态拓扑、基地完整机器运行态**
背景：会话内冻结 SeaTruck 虽简单，但限制玩家实时拆装；只同步门/窗又无法覆盖制造机、过滤机等持续运行状态。
决定：SeaTruck 采用专用 topology lease，实时同步拼接/断开与连接方向，并保留失败回滚；基地机器采用稳定模块 UID + 配方/运行/进度/开关的独立 reducer，库存继续复用容器层。所有字段仍遵守 D-46，只有真实 Unity 样本确认能捕获/写回后才进入 schema。
后果：P2 不再是“有字段就算完成”；每个领域必须有 Go 协议、Unity 捕获/应用、真实重启数据和失败回滚证据。

**D-49 基地机器独立运行态与组合权威边界**
背景：过滤机/反应堆/制造机有可持续推进的计时、消耗与配方；月池与控制室的主要状态已经由载具 docked、基地 runtime/cell 和结构几何表达，再建一份会产生双权威。
决定：`basemachine` 只为 filtration、fabricator、bioreactor、nuclearreactor 建稳定 UID 和运行字段。连续计时/消耗/进度用 2 秒 dirty batch；配方开始/切换与 crafting 状态切换立即提交。制造机由 simulation owner 唯一推进，`Craft` 发起者用 exclusive claim 抢占旧 owner；跟随端应用 recipe/progress 但不运行完成逻辑。月池与控制室不发送重复 basemachine，分别复用 vehicle.docked 与 baseruntime/basecell。
后果：真实成熟存档发现 5 台机器并由 host 发布；真实协议观察者收到 Pipe 运行增量，Go checkpoint 重启后仍恢复 recipe=515/in_progress=1。特殊机器若未来出现不能由上述状态表达的新持久字段，再单独加入 schema。

**D-50 高频真实域验收使用“一个 Unity + 协议观察者”，双 Unity 保留给适配器/交接风险**
背景：成熟存档双 Unity 加载成本高且多次运行会累积临时存档；纯协议测试又无法证明 Unity 的真正 capture/apply。
决定：机器/线协议增量验收启动一个真实 Unity 捕获、执行和持久化，第二个客户端使用真实 Go 线协议观察者接收；涉及同时运行两份 Unity AI/碰撞/拓扑应用时仍使用双 Unity。测试器自动保存每进程 BepInEx 日志并清理已退出 PID 的 `bzm_p*` 临时存档，不触碰 `slot*`。
后果：机器真实 capture→Go→观察者广播在约一分钟内可重复完成；SeaTruck/B2 的双 Unity 实机证据仍独立保留。

**D-51 1.0.0 协议握手采用精确版本匹配，不做静默兼容**
背景：当前仓库在 1.0 前快速演进，混合版本可能导致新消息被旧服务端忽略，或新客户端收到缺版本 WELCOME 后运行到中段才失败。用户不做认证和复杂发布基础设施。
决定：协议版本从 1 开始；`HELLO` 必须发送版本，服务端仅在同版本时分配 playerId，并在 `WELCOME` 回传版本。旧/错误版本使用稳定 `PROTOCOL_REJECTED` code；客户端验证服务端版本，不匹配即停止重连并显示双语提示。1.0 发布要求客户端与服务端成对升级。
后果：不会静默混用不兼容版本；后续如要支持滚动升级，必须新增决策和明确兼容窗口，不能复用当前严格路径偷偷放行。

**D-52 入站协议采用集中 schema + 传输层硬上限**
背景：历史消息由各 handler 自行 `len` 检查，规则不一致；可增长 base64 帧需要一个足够大但有界的统一上限。用户明确不要求防恶意攻击，但畸形消息、版本错位和内存无界增长仍会破坏正常联机稳定性。
决定：`proto.ValidateClientMessage` 在 dispatch 和 Raw datagram 入口统一检查已知类型、参数数量、变长步长和 required 空值；语义范围与权限仍留在 domain handler。TCP/KCP 分帧使用 512 KiB payload 上限，单参数 384 KiB，裸 UDP 1200 B。新消息必须同步 schema 测试和协议文档。
后果：任何 C→S 形状错误在进入业务状态前被拒绝；大 restores 仍有空间。S→C 继续由服务端 `proto.Build` 和 handler 测试约束，玩家 ID 永不由客户端原样转发。

**D-53 错误协议是稳定 code 契约，不是服务端英文文案**
背景：服务器不知道客户端语言；历史 `ERROR` 自由英文和客户端精确字符串翻译耦合，改一个字就中文失效。用户目标不做账号/安全体系，但仍需要正常联机时能理解失败原因。
决定：`ERROR` 使用 `<code> [detail...]`；协议先拒绝、房间、存档和通用错误都在 Go 常量命名；`WORLD_ERROR` 继续使用 `operation+code`；客户端按 code 做中英文映射，未知 code 显示通用错误并保留代码。细节只允许 ID/名字等数据，不拼英文句子。
后果：新增错误需要同时更新服务端目录、客户端地图和 docs/19；测试可直接断言稳定 code，不再依赖文案。

**D-54 session 身份、只读权限、资源 lease 与 simulation owner 分层判定**
背景：各类写入开始时面对不同失败原因；历史 `leaseActor`/`simulationActor` 的 bool 返回值把它们压成同一种错误，难以诊断，也容易让新入口漏掉只读检查。
决定：先由 `sessionActor` 验证当前 World Session、成员关系和只读状态并返回稳定 code；进入 domain 后再由资源 lease 或 simulation ownership 授权。写 operation 失败不修改状态、不广播、不推进 revision。Release 后清理仍允许，不因只读阻止释放自己的临时权限。
后果：B2、机器、拓扑、私人状态、baseline 和 base delta 的拒绝路径一致；新增写入入口必须先经过 session 判定，再经过对应 domain 授权。

**D-55 Simulation Ownership 是连接级租约，不只是 identity 标记**
背景：持久身份用于 World 归属，但同一 identity 可能在重连窗口出现新旧两个连接。若 simulation 只比较 identity，旧连接能继续续租、写结果，甚至 disconnect cleanup 释放新 owner。
决定：Lease 同时保存 Holder identity 和当前 PlayerID；authorize/renew/release/ReleaseHolder 必须两者都匹配。每实体 epoch 在 Registry 生命周期内采用高水位，acquire、exclusive、renew 都递增，release/expiry 不清零。World 关闭仍由 ReleaseScope 一次性清除所有当前 lease。
后果：重连接管后旧连接立即失去模拟权；stale epoch/旧连接清理不会伤害新 owner；协议字段无需额外携带 epoch，服务端仍以当前 registry 记录为唯一授权源。

**D-56 磁盘 schema v1 采用显式版本和 fail-closed 读取，不做自动就地迁移**
背景：1.0 前磁盘记录携带 JSON、二进制帧和私人文本等多种结构；Go 默认忽略未知字段会把未来版本静默降级解释，损坏 fingerprint 也可能进入权威状态。
决定：新写 durable/player wrapper 显式携带 `schema_version=1`；只有当前文档登记的 legacy 缺版本解释为 v1。未知顶层字段、尾随 JSON、未来版本、非法字段和 fingerprint 不符都拒绝打开 World，不自动改写文件。旧 World 保持原字节，等待兼容版本处理；未来需要迁移时先单独设计并保留备份，不在读取器里猜。
后果：旧 v1 数据可继续读取，未来数据不会被旧服务端误写覆盖；schema 演进比“自动忽略字段”更严格，但故障可预测且不会悄悄丢状态。新增可选字段只允许不改变旧记录语义且能严格验证的情况，否则必须 bump schema。

**D-57 资源 lease 与 simulation 都按连接持有，管理撤销按 identity scope**
背景：World 写权限由资源/拓扑 lease 和独立 simulation owner 共同表达；identity 用于持久归属，但同一 identity 重连会出现新旧连接并存。原 `worldlease` 只存 identity，普通断线既可能误清新连接，也可能跨 World 清理；管理员撤销则确实需要覆盖该 identity 的所有连接。
决定：两个 Registry 的程序 lease 都带 `playerID`，普通 acquire/renew/authorize/release 和延迟断线清理只命中当前连接。资源 lease 为每实体/身份保留 playerID 高水位，拒绝旧连接重新取得。提供两种 scope API：`client` 清理只命中一个连接和一个 World；`identity` 清理用于 kick/只读，命中该身份在此 World 全部连接；`world` 清理用于关闭/停机。所有路径先撤销 simulation，再撤销资源与 SeaTruck topology lease。
后果：旧连接清理不再制造新连接的 `not_owned`，不同 World 互不误伤，只读/踢出立即停止远端 AI 与拓扑写；在线成员在协调者交接后保持原权限。重复清理幂等，仍由各 Registry 自己维护授权，`worldPersistence` 不再承担 simulation 清理。

**D-58 插件采用生产/E2E 两个编译产物，测试能力不进入发布 DLL**
背景：E2E 自动化必须能直接操作真实 Unity，但运行时环境判断会让发布 DLL 继续携带 driver、测试日志、环境覆盖和修改钩子；一旦玩家环境被误设，正常路径就进入调试分支，二进制也持续膨胀。
决定：`BzmE2E` MSBuild 属性定义 `BZM_E2E`，E2E 固定输出 `bin/E2E`，生产固定输出 `bin/Release`。Unity 测试启动器只构建/临时安装 E2E flavour；生产构建移除 driver 文件并用预处理块剔除所有测试覆盖、`ForTest`/`Debug*`、测试 DTO/计数/日志及 Core test override。`BZM_PROFILE` 保持生产，因为它是正常同机多开档案选择。
后果：Release 环境变量无法开启测试自动化，测试代码也不在发布元数据中；代价是运行真实 Unity E2E 时必须使用 E2E DLL，所有启动器和新测试已统一走 `plugin_build.py`，自动审计防止后续回归。
