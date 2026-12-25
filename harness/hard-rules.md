# 硬规则（R）

> 必须遵守。每条带编号；新增用下一个号；不要重排。
> 反复踩的坑会从 `pitfalls.md` 提炼到这里。

**R-01 用游戏自己的机制，不要自己造一套。**
光标用 `UWE.Utils.lockCursor`（不是直接设 Cursor.lockState）；玩家输入用 `PlayerController.inputEnabled`；
输入组用 `uGUI_InputGroup`（必要时继承重写 `Raycast`，见 P-06）；
根物体要挂 `SceneCleanerPreserve`（P-03）；不要自己建 EventSystem（P-05）。
> 教训：这个游戏有一套自己的机制，另写一套必然打架。

**R-02 切场景会销毁场景物体。**
`OnSceneLoaded` 要清 `_remotePlayers` —— **清字典的同时必须 `Destroy(rp.Go)`**（P-12/P-13）。
同时清 `_pendingAnim` / `_pendingHand`。

**R-03 ANIM 参数必须每 2 秒全量重发一次**（`_lastAnimSent.Clear()`）。
原因：切场景清空 `_remotePlayers` 后 `GotAnim=false`，只靠增量会拿到残缺状态（P-17）。

**R-04 playerId 只信服务器。** 服务器转发时用 `c.PlayerID` 重写，不转发客户端给的那个。
C→S 的 ANIM/HAND/ANIMTRIG 没有开头 playerId 字段（只有 POS 有），服务端要从 `Args[0]` 开始全部转发（P-16）。

**R-05 只在同一房间广播。** POS/ANIM/HAND/ANIMTRIG 都要 `c.Room.Broadcast(out, c.PlayerID)`（除自己外）。

**R-06 手持道具模型：实例化后 Destroy 掉 Rigidbody、Collider 和所有 MonoBehaviour。**
否则 Pickupable 会把它重新挂到 `CellRoot` → 模型留在原地（P-18）；Rigidbody 会往下掉（P-19）。
顺序：先 `ModelPlug.PlugIntoSocket`（要用 ModelPlug），再拆 MonoBehaviour。

**R-07 存档路径在 app 包内**：`.../SubnauticaZero.app/SNAppData/SavedGames/`
（`Directory.GetParent(Application.dataPath)` + `SNAppData/SavedGames`），不是 Application Support。

**R-08 读档协程挂 `UWE.CoroutineHost.StartCoroutine`**，不是 `menu.StartCoroutine`（P-11）。

**R-09 读档/进游戏前先 `SetOpen(false)`**，否则 `inputEnabled=false` 角色动不了。

**R-10 不要自己建 EventSystem**；没有才建（`EnsureEventSystem`）。

**R-11 克隆玩家模型：`Player.main/body` → 剥组件只留 Transform/Renderer/MeshFilter/Animator
（+ 试验 A：ArmsController/AimIK/AimIK2/FullBodyBipedIK）→ `RestoreRemoteHead` →
`FindBodyAnimator`（选参数里带 `move_speed` 的那个；克隆里有多个 Animator）。**

**R-12 跑 git / go build 前先清环境变量**：
`unset GIT_CONFIG_COUNT; for v in $(env | grep -o '^GIT_CONFIG_VALUE_[0-9]*'); do unset $v; done`
（shell 里被污染了，会报 `missing config key GIT_CONFIG_KEY_0`）。

**R-13 诊断日志必须带 pid**：两个游戏实例共写同一个 `LogOutput.log`，不带 pid 分不清是哪个。

**R-14 换服务端二进制：先 `ssh ... systemctl stop bzm-server` 再 scp**（否则 text file busy），
scp 完再 `systemctl start`。

**R-15 选存档必须显式**：`_saveSlotChosen == false` 时点创建 → 提示「请先选择存档」+ 跳选择存档页；
**不要默认替玩家选 slot0000**。选中后创建页显示 `已选：…`。

**R-16 客户端 TCP 设 `NoDelay = true`**（关 Nagle，否则小包时延抖动）。

**R-17 进度以 `docs/15-持久世界开工执行计划.md` 开头「下一次接手从这里开始」为准**；
改完进度要同步它。开工先看它，不要凭记忆。

**R-18 提交前最少验证**（见 `commands.md`）：
`go test -race ./... && go vet ./...`、dotnet build（TreatWarningsAsErrors）、dotnet test、e2e 脚本。

---

**R-19 存档 blob 走 TCP，不走 KCP**：`SAVE_TCP` / `SAVE_UP_TCP`（同一 7888 端口）；KCP 只做元数据。
KCP 传大文件前先量基准（ssh、UDP bench）——这条线路 UDP 被 QoS ~0.5MB/s，窗口 1024 + nocwnd=1 会变丢包风暴（P-26）。

**R-20 出生逻辑只改 `Plugin.Spawn.cs`**（三条规则）。不要再在别处加 `if (xxx) 跳过/重套/自救` 的补丁——之前叠 8 个 if 互相打架（P-39）。

**R-21 判“复活点有效”：`intr.IsValidForRespawn()==true` 且 `intr.GetRespawnPoint()!=null`**（`SeaTruckSegment.IsValidForRespawn = relay.IsPowered() && !isDocked`）。`Player.GetRespawnPosition()` 在没有有效 interior 时会**退到剧情检查点（海面 y≈18）**，别把那个当床（P-36/P-40）。读档后海蛟号要 ~2s 上电。

**R-22 关键诊断写 `BepInEx/bzm-diag-<pid>.log`**（`Diag()`）：两个实例同写 LogOutput.log 同帧写入会互相截断（P-38）。

**R-23 读档期间禁止 KCP 超时重连**：`Plugin.IsLoadingScene`（=WaitScreen.IsWaiting）→ Net.cs 超时 20s→180s（P-37）。

**R-24 URL-safe base64 一律 `SaveFiles.UnB64()`**，别用 `Convert.FromBase64String`（只认标准 `+/`）——否则异常被吞（P-26b）。

---

**R-25 持久化先落盘，再对外宣布成功。**
写 mutation 的顺序是 **校验 lease → 写 journal/fsync → 更新内存/materialized → 广播**；
关闭/解散的顺序是 **冻结 → flush/checkpoint → manifest 同步 → 才发 `WORLD_CLOSED` / `ROOM_DISSOLVED`**。
绝不能让客户端先收到完成/关闭消息再去 checkpoint（P-50）。checkpoint 是加速恢复，journal 才是事实来源。

**R-26 持久 World 进入顺序固定：base → materialized delta → `INWORLD`。**
客户端必须应用 `WORLD_RESTORE_*` 并收到 `END` 后，`_worldRestoreReady` 才为 true；在此之前不能发 `INWORLD`、
不能让协调者发布容器/电池/基地基线。否则旧 base 会生成一个新 revision 覆盖服务器恢复结果（P-51）。

**R-27 新增持久协议必须逐层接线并全局搜索。**
至少核对 Go `proto` + `dispatch/handler`、C# `Plugin.PumpNetwork`、`LobbyUI.OnServerMessage` 白名单、
`OnWorldServerMessage` 状态机、恢复/会话清理、Python `world_restart_e2e.py`。
只改其中一层会出现“服务端发了、UI 永远等”的假实现（P-55）。

**R-28 持久化/恢复改动必须跑真实进程重启 E2E。**
handler 单测只能证明内存分支；提交前必须跑
`python3 server/world_restart_e2e.py`，它会真实启动、杀进程、重启 Go，并核对 manifest、checkpoint、
revision 与恢复结果。容器/电池/基地/半成品恢复变化还要同步扩充该脚本（P-50/P-52/P-53）。

**R-29 租约按网络真实顺序生效，不按业务函数返回时间猜。**
服务端在 mutation **到达时**授权，快照屏障中的已授权动作标记为 authorized，不能在延迟提交时重新要求租约（P-57）。
客户端必须等 mutation 真正交给可靠发送 sink 后才发 `LEASE_RELEASE`；Core 有 outbound 队列时用发送 receipt（P-58）。
拒绝/超时后不再尝试逆运算，统一清队列并重新请求 materialized delta。

**R-30 空间兴趣不能绕过 restore 基线。**
未完成初始 `WORLD_RESTORE_END` 的玩家不接收逐个 live artifact；先完整恢复，再进入兴趣差量（P-60）。
删除实体缺少当前坐标时，recipient 以该玩家最后一次 materialized interest 为准，不能广播全世界或漏掉已加载者（P-61）。

**R-31 ACTIVE World 协调者离开时先尝试原子交接，不能先 suspend 再补救。**
顺序固定：选在线 member → checkpoint → epoch++ → durable coordinator 更新 → runtime room host 转移 → `WORLD_COORDINATOR` 通知。
只有没有合格 successor 才走冻结/解散 fallback（P-62）。明确的 `WORLD_CLOSE` 或 legacy `ROOM_DISSOLVE` 表示“结束会话”，不得被当成异常断线去 handoff（P-63）。

**R-32 空间过滤不能破坏 mutation 的 ordered echo 与来源/目标语义。**
容器/电池 mutation 的 sender 必须收到自己的可靠回显，不因距离被过滤（P-64）。
搬运按 `CONT_TAKE(source) → CONT_MOVE(destination)` 两条事件分别路由；不能只拿 destination 判断谁需要看到移除（P-65）。
未知实体 cell 时保守全发，禁止用空坐标直接丢包（P-66）。

**R-33 `ENTITY_CELLS` 是元数据覆盖，不是业务 mutation。**
未知/未 materialize 实体只更新 Session cell map，后续 snapshot/mutation 一起持久化；已 materialize 实体 cell 改变才写 `spatial-cells` action（P-68）。
上报真实坐标必须来自拥有该对象的 Unity Owner Transform，不能把集合类强转 Component（P-69）。

**R-34 同机多实例的临时存档必须按进程隔离，清理器不能碰活进程目录。**
World 下载槽用 `bzm_p<pid>_*`；清理只删除本进程可确定废弃或超过保留期的 `bzm_p*`（P-70）。
双游戏持久验收必须等第一个前台实例完成 streaming 后再启动第二实例（P-71）。

**R-35 发布持久服务必须同时备份 binary + unit + world-root，并把配置写进启动参数。**
不能只替换 `/opt/bzm/bzm-server`：首次启用持久世界要设置 `-world-root`（当前 `/srv/bzm/worlds`），
更新 unit 后 `daemon-reload`；验收 `systemctl active`、TCP/KCP 监听、二进制 hash 与日志中的 world-root。

**R-36 新游戏 World 不能假设 `StartNewGameAsync` 已创建槽。**
进入世界并稳定 2 秒后必须触发一次游戏原生保存（当前 `SaveLoader.SaveCurrentGame → IngameMenu.SaveGameAsync`），再按新增槽稳定扫描上传；不要要求玩家手点保存（P-73）。

**R-37 真实多客户端 E2E 必须使用不同测试 identity，但只在 E2E 开关下覆盖。**
`BZM_E2E_IDENTITY` 只能伴随 `BZM_E2E_ROLE` 生效；生产客户端使用 SteamID 或本机持久匿名 ID（D-35），否则同机双开永远测不到 coordinator handoff（P-75）。

**R-38 冲突屏障必须等服务器 GRANTED，不等客户端把请求塞进发送队列。**
真实租约持有数只在 `LEASE_GRANTED` 回包后增加；测试要等持有数到目标值再放行竞争者（P-77）。发送队列/后台进程延迟不算“已经持锁”。

**R-39 服务端发布/停止必须走优雅停机，不允许默认 SIGTERM 直接杀。**
收到信号先设 stopping、阻断新 dispatch，再冻结 ACTIVE World、checkpoint、同步 manifest 和清租约（P-78）。

**R-40 持久身份必须在联网前选定，一经用于 World 就绝不切换。**
Steam 玩家优先用 SteamID；无名玩家用 CSPRNG 生成 `anon:<32 lowercase hex>` 并保存在本机，不能每次启动随机。
`HELLO` 必须带最终身份；服务端收到规范身份或回退身份首次参与 World 后锁号，不能再接受 `IDENTITY` 改归属（P-79/P-80）。
匿名文件损坏先备份 `.corrupt-*`，写入必须原子且失败时可退化本次临时身份；多开用 `BZM_PROFILE` 隔离（P-81）。
本阶段不做 Steam 票据、登录、签名、反作弊或恶意攻击防护：服务端信任客户端上报，只校验格式、长度、状态机与持久一致性（D-35）。

**R-41 空间兴趣以客户端“当前激活集合”为权威，坐标 cell 只能作兼容兜底。**
Unity 的 `EntityCell` 是多级流式 cell，实际活跃对象可距玩家约 779m；不能用固定 64m/3×3×3 猜加载状态（P-83）。
客户端恢复前和每 5 秒按 `container|energy|base|ghost` 分别发送完整 `ENTITY_LOADED` 集合；每个适配器只能替换自己的 kind，禁止携带其他 kind 的空集合（P-84）。
对象重新激活时，服务端立即补当前 materialized 状态；显式集合存在后，缺席对象不再因距离近而被推送。旧客户端未上报该 kind 时才回退 `ENTITY_CELLS`/邻域。

**R-42 持久基地按稳定 world-grid cell 合并，禁止新客户端再发整 Base last-write-wins。**
新持久客户端走 `BASE_DELTA`：grid = 本地 cell + 当前 `cellOffset`，服务端按 base metadata + per-cell entity 原子落盘；旧 `BASE` 只保留给旧客户端兼容。
任何 cell 变化都必须在 `base:<key>` lease 下提交；删除写 `Present=false` tombstone，重放/旧快照不能把 tombstone 复活。
GHOST 的 TechType/坐标/旋转/targetBase 是不可变身份，进度只允许单调最大；完成/拆除只能走 tombstone。

**R-43 durable 动态字段只在 lease 内按字段合并；高频连续值必须合并，不能逐消息 fsync。**
fire/creature/baseruntime/vehicle/worlditem 走 `ENTITY_FIELDS/REMOVE`；死亡、熄灭、拾取/拆除、掉落实例立即提交。
存活 creature/fire/baseruntime 的连续 health/power 与未驾驶 vehicle 的位姿进入 2 秒 dirty batch；关闭/交接必须强制 flush（P-85）。
主机全局 time/progress 表按 `WORLD_BATCH` 批量提交并分批广播，禁止把几百条 encyclopedia 再拆成几百个持久 revision。

**R-44 私人库存/装备/快捷栏/生存状态只能按 identity 存取，不能广播或混入共享容器。**
首次没有服务器私人状态时，按 `identity + 原物品 UID` 稳定重键个人物品，再发布 baseline，避免两个玩家从同一 base save 得到相同 UID 的复制装备（P-88）。
私人状态更新要等 worlditem lease 队列清空，确保“世界物品 tombstone/掉落实例”先于个人库存快照；重连只恢复同一 identity（P-87）。

**R-45 四玩家真实压测必须在统一 barrier 后比较，并记录真实资源数据。**
host/guest/member2/member3 全部 ready 前不得进入 settle/action/report；否则先完成者报告与后到者基线不是同一时间点（P-90）。
容器和 base cell 精确比较；电池必须比较 owner/index/battery UID/TechType 拓扑，charge 允许自然充放电 drift 并写入记录。
每次 P1 验收必须真实覆盖同 identity 重连、协调者交接、Go `SIGKILL`、reopen，并保存 RSS/CPU/revision/磁盘/lease/state failure 数据到 `docs/acceptance/`。

**R-46 持久 World 恢复后不得立即发布全量 baseline。**
协调者只有在本进程 `worldRestoreReady`、容器 pending 重建清空、稳定至少 3 秒后才能发 `CONT_SYNC/ENERGY_SYNC`；恢复 Delta 未稳定前捕获的是 base-save 旧状态，会覆盖服务器 materialized authority（P-93）。

**R-47 creature/vehicle 模拟字段只由当前 simulation owner 写入。**
`x/y/z/qx..qw/vx..vz` 与 B-lite 语义字段走独立 `SIM_ACQUIRE/RENEW/RELEASE`，不能和短资源 lease 混为一谈。有 owner 时只有 owner 可写；无 owner 时仅保留协调者兼容回退。跟随端停本地 AI、只 apply；owner 卸载、断线或 TTL 过期后必须能重新分配（D-47）。

**R-48 模拟权与资源编辑权是两道独立授权。**
组件/API 对 Unity 对象的当前修改仍要资源 lease；AI 连续结果还要 simulation ownership。清理顺序必须先撤销该 identity 的模拟权，再销毁 room/session scope；不能靠资源 lease 自动推断 AI owner（D-47）。

**R-49 客户端构造 `ENTITY_FIELDS` 参数必须精确为 `2 + 2*字段数`，并用独立观察者验收线协议。**
`params` 的类型名不占数组槽；多一个 `null` 会变成末尾空字段，被服务端偶数校验静默丢弃。除单测外，至少用真实 Unity 发送 + 独立协议客户端接收证明增量确实到达服务器并广播（P-97）。

**R-50 1.0 客户端必须先完成精确协议版本握手，服务端才可分配 playerId。**
`HELLO` 必须携带版本，`WELCOME` 必须回传服务端版本；不匹配使用 `PROTOCOL_REJECTED`，不能先进入房间再随机坏功能。客户端确认不兼容后必须停止重连并显示明确提示（P-100）。

**R-51 C→S 帧先在统一 schema 校验，再进入 handler；帧和参数必须有硬上限。**
新增/修改消息必须同步 `proto/schema.go` 和 schema 测试；精确参数数量必须按客户端实际发布的线形做正向回归，不能只靠全表自动填充“数量正确”的合法参数。TCP/KCP 文本帧 512 KiB、单参数 384 KiB、裸 UDP 1200 B；畸形消息返回 `protocol_invalid`，不能靠每个 handler 各自猜测（P-101/P-112）。

**R-52 服务端错误只发稳定 code 和纯数据 detail，客户端按 code 本地化。**
`ERROR`、`PROTOCOL_REJECTED`、`WORLD_ERROR`、lease/sim deny 禁止发送自由英文句子。新增 code 必须同步服务端命名、客户端映射和错误码目录（P-102）。

**R-53 新写入口先判断完整会话身份，再判断资源/simulation 权限。**
不得把“不在 World”“已被踢/非成员”“只读”“有会话但无 lease”折叠成同一 `invalid_request`。B2、拓扑、机器、私人状态和 baseline 必须分别返回 `not_in_session`、`not_member/blocked`、`read_only` 或资源/模拟权 deny（P-103）。

**R-54 simulation ownership 必须绑定 `identity + playerID`，epoch 使用进程内高水位。**
同 identity 新连接接管后，旧连接不得 renew、authorize、release 或通过 holder cleanup 释放新 owner。每次成功 acquire/exclusive/renew 都推进高水位；释放/过期不得让旧 epoch 重用（P-104）。

**R-55 SeaTruck topology 的 Go/C# 编码器必须同时检查原始长度和编码后长度，并保持 canonical round-trip。**
接受任意图后必须保证再次 Encode→Parse 字节一致；拒绝环、断边、跨组、重复 UID、主舱非头、超限 payload，任何拒绝不得推进 revision（P-105）。

**R-56 磁盘持久化边界必须显式校验版本、未知字段、尾随数据和完整性元数据。**
World manifest、journal、checkpoint、durable entity 与 player_state 新写都携带当前 schema version；只有策略文档明确登记的 legacy 缺版本可解释为 v1，未来版本一律 fail closed（P-106/P-107）。
durable/player wrapper 使用 `DisallowUnknownFields` 并检查尾随 JSON；player_state fingerprint 必须与解码后 payload 的 SHA-256 一致。新增持久字段先按 `docs/20` 的决策树判定可选字段或 bump schema，不靠 Go JSON 默认忽略未知字段。
读取不受领域 kind 的局部白名单限制：World prepare 装载所有 `entity.*` wrapper，具体合法性由统一 schema 校验，避免新增领域重启丢失。

**R-57 写权限生命周期必须绑定连接并限定 World scope，清理时先 simulation 后资源/拓扑。**
`worldlease` 与 `worldsim` 都保存 `identity + playerID`；普通离开只清当前连接的 World scope（P-108）。
踢出/只读是身份级撤销，可清该 identity 在此 World 的所有连接，但绝不能触碰其他 World。
所有退出路径统一经 `revokeClientWorldAuthority`、`revokeIdentityWorldAuthority` 或 `revokeWorldScopeAuthority`；不得从资源 lease 推断或替代 simulation owner（P-109）。
交接只清除离开者并保留在线继任者权限；关世界在 `WORLD_CLOSED` 前、优雅停机在 checkpoint 前撤销全 scope 的 sim 与资源/拓扑 lease（R-48/D-57）。

**R-58 自动化测试驱动与覆盖必须编译期隔离，生产 Release 不得靠环境变量“碰巧禁用”。**
E2E 使用独立 `-p:BzmE2E=true` 构建与 `bin/E2E` 产物（P-110）。`BZM_E2E_*`、UI 预览、测试身份覆盖、`ForTest`/`Debug*` 操作、测试计数、driver 和环境文件日志全部只在 `#if BZM_E2E` 内。
生产 Release 必须用 `BzmE2E=false`；所有 Unity 测试启动器统一经 `tools/plugin_build.py:build_plugin(e2e=True)`，测试产物不得覆盖生产 DLL。
每次修改测试入口或插件构建后运行 `python3 tools/audit_release_surface.py`：严格构建双 flavour，并同时对源码预处理块和 DLL 字符串做双向检查（D-58）。
