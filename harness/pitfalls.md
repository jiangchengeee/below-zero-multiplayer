# 踩坑（P）

`症状 → 原因 → 修法`。依据写 commit / 日志关键字 / 文件。

**P-01 光标锁不住**
原因：直接设 Cursor.lockState，游戏 `AvatarInputHandler.Update` 里每帧按鼠标又设回去。
修法：用 `UWE.Utils.lockCursor`。

**P-02 弹窗开着 WASD 还能动**
修法：`PlayerController.inputEnabled = false`（游戏传送/冻结玩家也用它）。

**P-03 退出存档回主菜单后 Ctrl+R 没反应**
原因：插件/UI 是根物体，游戏加载 Cleaner 场景时 `SceneCleaner` 把它们 Destroy。
修法：挂 `SceneCleanerPreserve`。

**P-04 弹窗开着按 ESC 再关弹窗 → ESC 菜单鼠标没了**
原因：关弹窗时无条件 lockCursor=true，但输入权已经给了暂停菜单。
修法：看 `FPSInputModule.lastGroup`，不是我们的就别碰。

**P-05 点我们的按钮顺带触发游戏菜单（把新游戏点了）**
原因：我们自己建了第二个 EventSystem，`EventSystem.current` 取 `m_EventSystems[0]` → 两个都在收鼠标。
修法：`EnsureEventSystem()` —— 有游戏的就用它的。

**P-06 去掉 EventSystem 后点按钮没反应**
原因：`uGUI_InputGroup.Raycast` 用 `GetComponentInChildren<BaseRaycaster>()`（只在子物体找），
我们的 raycaster 在 Canvas 根（父）。
修法：继承 `uGUI_InputGroup` 重写 `Raycast` → `BzmInputGroup` 用自己的 raycaster。

**P-07 创建房间报「人数上限不是数字」**
原因：空房间名发出 `ROOM_CREATE test  4 open 1`（两个空格），Go `strings.Fields` 把连续空格折叠 → 参数错位。
修法：用 `strings.Split`（保留空字段）+ 回归测试。

**P-08 批准/拒绝后申请那一行还在** —— 客户端 `_pending` 只加不删；点按钮时先移除，ROOM_MEMBER 时也移除。

**P-09 申请者掉线后申请还在 → 批准后变幽灵成员**
修法：`Client.PendingRoom` + 掉线清队列 + 批准时校验在线。

**P-10 潜在 panic**：`hub.Remove` 里 `close(Send)`，房间广播可能同时在写 → 改 `done` channel（永不 close 发送队列）。

**P-11 自动载入后游戏卡死**：用 `menu.StartCoroutine(LoadGameAsync)`，载入途中场景切换把 menu 销毁 → 协程断。
修法：`UWE.CoroutineHost.StartCoroutine`（DontDestroyOnLoad）。

**P-12 加入者看不见球**：载入途中收到 POS → 在旧场景建球 → 切场景销毁 → 字典里留 `Go==null` 僵尸条目 → 永远跳过。
修法：`OnSceneLoaded` 清 `_remotePlayers`；`UpdateRemotePlayers` 里移除 `Go==null` 条目。

**P-13 两个球**：清字典时只清记录没 Destroy 球 → 孤球。修法：清之前 `Destroy(go)`。

**P-14 朝向不跟视角转**：读 `Player.main.transform.eulerAngles.y`（基本不变，第一人称是相机在转）。
修法：`MainCameraControl.main.rotationX`。

**P-15 没有头**：游戏 `SetHeadVisible(false)` 藏了 `staticHead`/`riggedHead`，还设了 shadowCastingMode=ShadowsOnly。
修法：克隆后按名字 SetActive(true) + shadowCastingMode=On。

**P-16 ANIM 丢第一个参数**：`handleAnim` 用了 `msg.Args[1:]`，但 C→S 的 ANIM 没有开头 playerId 字段。
修法：从 `Args[0]` 全部转发，前面补 `c.PlayerID`。之后只剩 move_speed，人变游泳（GotAnim=true 兜底也关了）。

**P-17 切场景后姿势残缺 / 又变游泳**：`OnSceneLoaded` 清 `_remotePlayers` → 重建 → GotAnim=false →
但发送方只发增量 → 只收到刚变的 2 个参数。修法：每 2 秒强制全量重发（R-03）。

**P-18 手持模型留在原地**：ADIAG 显示 parent 从 attach1 变 `CellRoot(Clone)` —— Pickupable 把模型注册到世界格子。
修法：Plug 之后 `Destroy` prefab 上所有 MonoBehaviour。

**P-19 手持模型往下掉**：`CraftData.InstantiateFromPrefabAsync` 出的是世界拾取物 prefab，带 Rigidbody。
修法：Destroy Rigidbody。

**P-20 两个实例的日志混在一起**：共用 `LogOutput.log`；诊断日志必须带 pid（`BZM-DIAG pid=… myId=…`）。

**P-21 双窗口操作**：游戏锁鼠标（Cursor.lockState=Locked）→ 用键盘切窗口，或 Swift/AppleScript 激活。
窗口模式启动加 `-screen-width 960 -screen-height 600 -screen-fullscreen 0`；
用 `AXUIElement` 摆窗口前要先 `NSRunningApplication.activate`（不然 `kAXWindows` 是空数组）。
F9 = `ScreenCapture.CaptureScreenshot("/tmp/bzm_shot.png")`（不需要系统录屏权限）。

**P-22 scp 覆盖正在运行的服务端失败**：text file busy → 先 `systemctl stop`。

**P-23 游戏内 ESC→保存游戏 写进临时槽 bzm_<room>（下次启动被清）→ 白存**
修法：每 2 秒比文件指纹，一发现变了 → 自动另存 `saved_<room>`；手动「保存到本地」也写同一个槽。
房主保存 → 自动重传存档（`WatchHostSlot`）。

**P-24 挥刀/用道具（右键）没动作** ⚠️ 未解决
试过：ANIM 的 bool（using_tool / using_tool_alt）；Harmony 钩 `Animator.SetTrigger` → 转发 ANIMTRIG → 仍无效。
下一步：对比两边 `GetCurrentAnimatorClipInfo(0)` 当前 clip；把 ADIAG 改成参数变化即打（5 秒采样会漏）。

**P-25 切换道具的中间态要取消** ⚠️ 未解决
症状：出现「双手拿匕首一段时间」「切 seaglide 先单手再到双手」。
猜测：参数逐个变化，对面短暂处于旧状态。
想法：一次清旧参数一起设新、或设置 Animator 过渡时长（CrossFade）为 0。

---

## 2026-12-24 下午 · 存档传输 / 出生 / 载具状态（以下 P-26 起）

**P-26 存档下载只有 0.09MB/s，改窗口/窗口大小都没用**
现象：`BZM: 下载进度 … 0.09MB/s`，还反复 `3 秒没进展 → 重新要缺的块`。
排查：自写 UDP bench：0.5MB/s 全到、1.0MB/s 收到 0 → **这条线路 UDP QoS 上限 ~0.5MB/s**；同线路 ssh TCP 10MB=15.8s(0.66MB/s)。
根因：KCP 窗口 1024 段（1.2MB）是 BDP(~35KB) 的 30 倍 + `nocwnd=1` 关拥塞控制 → 丢包重传风暴；改成 256 段 + 开 cwnd 也仅 0.07MB/s（KCP 吃不满 UDP 上限）。
修法（最终）：**存档 blob 改走 TCP**：同一 7888 端口，首条 `SAVE_TCP <roomId>` → 服务器 `serveSaveTCP` 发 `SDATA <idx> <b64>` 行 → `SDATA_END` 断开；元数据仍走 KCP。行：`cs_v2` 16KB 块、在途 32 块、`_downHave[]` 3s 补发缺块、`DrainKcpLines` 单次 ToString+IndexOf（原来每行 ToString→O(n²)）、无 `%` 不 Uri.Unescape。实测 0.5~0.8MB/s，10MB≈18s。
**P-26b** TCP 下载卡 0%：服务器是 **URL-safe base64**（`-` `_`），`Convert.FromBase64String` 只认 `+` `/` → 异常被 catch 吞 → 线程死。必须用 `SaveFiles.UnB64()`；catch 里 `_downTcp=false` 回退 KCP。
**P-27 上传也走 TCP**：`SAVE_UP_TCP <roomId> <total>`；客户端 `TcpUploadLoop` 发 `UDATA <idx> <b64>` + `UDATA_END`；服务器 `serveSaveUpTCP`（等 SAVE_BEGIN 的 roomSave 最多 3s，收满置 ready 广播 SAVE_READY + ROOMS_CHANGED）。上传线程必须在 **SaveLoader.Load 之后**才启动（见 P-43）。
**P-28 gzip 只省 5%**：10,076,160 → 9,526,656（gzip -9 / xz -1 都差不多）。存档本身高熵，别指望压缩省钱；我们仍压（`SaveFiles.Gzip/Gunzip`，解压失败退回原数据）。
**P-29 带宽 100Mbps 后加限速**：按流量计费≈0.8元/GB，10MB/次≈0.008元；限速不省流量、只慢。服务器 `serveSaveTCP` 按字节 sleep 限速，默认 2MB/s，env `BZM_SAVE_LIMIT_MBPS` 可调（systemd Environment=）。

**P-30 出生在海蛟号里却是“游泳状态”/ 车一动就掉出去摔死**
根因：只 `SetPosition(rpPos)` + 清 `currentInterior` → 游戏认为在户外。
修：`Player.main.MovePlayerToRespawnPoint(false)`（内部 SetPosition + EnterInterior）；本地复活点跟房主不同 → 扫 `IInteriorSpace` 用 `GetRespawnPoint().GetSpawnPosition()` 与房主坐标比（4m）→ `EnterInterior(intr)`；**海蛟号 interior 要 `GetFirstSegment()`（最前那节）**（沿 frontConnection 到 `isFrontConnected==false` 再 EnterInterior）。
**P-31 房主开着海蛟号时队友出生→立刻掉出/摔死**：房主 1s 前发的 RESPAWN 坐标已过期（车走了）。修：用本地该 interior 的 `GetRespawnPoint().GetSpawnPosition()`（当前坐标）。
**P-32 房主把海蛟号开走后，加入者读档找不到车（`房主复活点附近找不到任何 interior` / `BZM-ENT 本地找不到 uid`）**
根因：存档是建房时传的；读档要 1~2 分钟，房主早把车开走 → 本地车还在旧位置；而 ENT 只在 `motor.IsPiloted()` 时才发。
修：① 房主“人在海蛟号里但没开”时也续发整个 group 的 ENT（drive=false）；② 按 `_remoteTruckIn[host]` uid 找本地那列 → 用它自己的 RespawnPoint。
**P-33 房主开海蛟号时，乘客模型飘出车外（司机视角）**
根因：POS 插值 66ms vs ENT 120ms 差 54ms → 相对位置漂。修：**两边插值延迟统一 120ms**（`InterpDelay=0.12`）。
试错：曾把乘客模型硬锚到卧铺复活点 → 看着“卡在车尾” → 撤掉。
**P-34 电量不同步（92 vs 100）**
根因：`ApplyVehiclePower` 先判 `EnergyInterface`，而**海蛟号车厢模块上也挂着 EnergyInterface** → 写错对象；HUD 读的是 `motor.relay` 的 `GetPower()/GetMaxPower()`。
修：先判 `SeaTruckSegment` → `motor.relay ?? sg.relay` → `relay.ModifyPower(d)`（d=f*max-cur，|d|>0.5 才写）。其它才 `EnergyInterface.Add/ConsumeEnergy`（海虾号）或 `Hoverbike.energyMixin.ModifyCharge(delta)`（`EnergyMixin.charge` 是只读属性）。
VEHH = `<uid> <healthFraction> <powerFraction>`（每秒，`_localPilotedUids`），服务端同房间转发加 pid；接收端自己开的忽略。
**P-35 改完“续发位置”后不能驾驶海蛟号**
根因：`IsDrivenByOther(uid)` 只看「最近 0.5s 有没有收到这个 uid 的 ENT」→ 房主停车续发也被当成“他在开” → `AllowVehiclePiloting` 拒绝。
修：**ENT 加第 10 个参数 `driving` 0/1** → `EntTrack.OwnerDriving`；`IsDrivenByOther` 要求 OwnerDriving；停车时 `SendEnt(t,false)`。

**P-36 出生在“虚无的海面”（trucks=0 / GetRespawnPosition=检查点）**
根因：`Player.GetRespawnPosition()` 在 `GetRespawnInterior()==null` 时**退到剧情检查点**（海面 y≈18）；
`SeaTruckSegment.IsValidForRespawn() = relay.IsPowered() && !isDocked`。读档后海蛟号要 ~2s 上电（`PowerRelay.GetPower()` 有 `enableElectronics` 的 2s 线性爬升，`isPowered` 由 UpdatePowerState 更新）→ 这期间复活点无效 → 掉到检查点。下载改 TCP 后读档变快，刚好撞进窗口（以前下载 2 分钟早过了）。
另：`trucks=0` 时（海蛟号不在世界）也同理 → 回到检查点。撞见过几次（偶发，单机读档正常）；**怀疑上传线程与 SaveLoader.Load 抢资源** → 改为读档完再上传（P-43）后次数少。
**P-37 读档期间 KCP 20s 没包 → 重连 → 新 playerId → OnReconnected 清房间 → 窗口卡死（CPU 100%）**
修：`Plugin.IsLoadingScene`（每帧 = `WaitScreen.IsWaiting`）→ 加载时 KCP 超时 20s→180s（`Net.cs` 里 `timeoutMs`）。
**P-38 诊断行被另一个实例插断**（`BZM: 出生判定 [Info…] BZM-VEH 发 …`）→ 两个进程同写 LogOutput.log，同帧写入互相截断。修：`Diag()` 另写 `BepInEx/bzm-diag-<pid>.log`（带毫秒时间戳）。
**P-39 出生逻辑补丁堆叠 → 改一处错一处**（useRespawn / hasBed / 5s 延迟 / 房主自救 / 已在 interior 跳过 / 重套复活点 …… 至少 8 个 if 叠起来，互相打架）。
修：**抽到 `Plugin.Spawn.cs`（partial Plugin），回到旧的三条规则**（① 房主 RESPAWN 新鲜(5s)→MovePlayerToRespawnPoint ② 否则房主在海蛟号里→车旁安全点/出口 ③ 否则→房主旁边 1.2m）。
**规则：以后出生逻辑只改 Plugin.Spawn.cs 的这三条，别再叠补丁。**
**P-40 我的“房主自救”把房主从海蛟号移到海面**：只判 `GetRespawnInterior()!=null`（SeaTruck 在上电前也非空但 `IsValidForRespawn()==false`）→ `GetRespawnPosition()` 退回检查点 → 我把房主 Move 到检查点了。**要判 `intr.IsValidForRespawn()==true` 且 `GetRespawnPoint()!=null`**。
**P-41 玩家死后“背包全空了”不是 bug**：`MovePlayerToRespawnPoint(onDeath:true)` → `Inventory.main.LoseItems()`（YouDiedLostStuff），连续冻死几次就掉光。存档本身没变（mtime Sep4 没被写）。
**P-42 出生传送 180s 超时静默放弃**：读档（下载+加载）超过 180s → `_spawnNearHostUntil` 过期直接 return（无日志）。→ 900s + 超时打 log。
**P-43 建房时立刻 StartUpload（TCP 线程读 10MB/gzip/发）与 SaveLoader.Load 同时跑 → 偶发加载出来世界 trucks=0（没海蛟号）。**
修：`ROOM_CREATED` 只记 `_pendingUploadSlot`；`LobbyUI.Update` 等 `Player.main!=null && !WaitScreen.IsWaiting` 再 `StartUpload`。侧效：房间要等上传完（= 房主进世界）才在大厅出现——用户要的就是这个。
**P-44 “某某加入房间”的提示时机**：`ROOM_MEMBER` 就 Toast 太早（还在大厅/下载）。加 `INWORLD`：客户端加载完+出生完才发；**房主发的 INWORLD 不弹 Toast**（不然下载中蹦“房主 加入了房间”看不懂）。
**P-45 大厅列表别显示“存档已就绪/上传中”**；选存档的房间要等 `sv.ready` 才在大厅出现（`roomListReady`）+ `ROOMS_CHANGED` 广播自动刷新。
**P-46 `SaveFiles.ModeName` 的 Survival 等硬编码英文** → `Loc.T("生存","Survival")` 等；切语言热切换用 `RebuildUiForLanguage()`。
**P-47 uGUI `MakeText(pos,size)` 的 pos 是矩形中心**（左对齐文字从 rect 左边缘开始）→ 按“左边缘=坐标”算会裁到面板外。center = left + width/2。
**P-48 非房主也能看到「解散房间」按钮**：服务器有 IsHost 拦截，但按钮对所有人显示 → 按 `MyId == _roomHostId` 才显示。

---

## 2026-12-24 深夜 · 持久 World Session / delta / 重启（P-49 起）

**P-49 `go test` 卡 45 秒不退，SIGQUIT 栈停在 `worldRuntime.forget`** — ✅ 已修

- 日期: 2026-12-24
- commit: `488aab0`
- 模块: 服务端 / Session
- **症状**: `go test -race ./...` 不报失败但一直挂；SIGQUIT 显示测试 goroutine 等 `worldRuntime.mu`。
- **原因**: `worldRuntime.isManaged()` `Lock()` 后漏了 `Unlock()`，随后 `leaveRoom -> forget()` 再锁同一把锁。
- **修法**: 所有 early-return 的加锁 helper 第一行统一 `defer r.mu.Unlock()`；禁止只在函数尾部手写解锁。
- **依据**: `server-go/internal/server/world_runtime.go:isManaged`；`488aab0`。
- **验证**: `go test -race ./...` 2 秒内完成；再加超时测试时先看 SIGQUIT goroutine 栈，不要只重跑。

**P-50 `WORLD_CLOSED` 已收到，但 checkpoint 还是 0 / 只留下 `.checkpoint-*`** — ✅ 已修

- 日期: 2026-12-24
- commit: `35d3ffd`
- 模块: 服务端 / 持久化 / 协议时序
- **症状**: 首次跑真实进程重启 E2E，manifest 为 `latest_revision=5, checkpoint_revision=0`，目录里有临时 checkpoint，测试收到 `WORLD_CLOSED` 后杀进程就丢结束 checkpoint。
- **原因**: `handleWorldClose` 先把 `WORLD_CLOSED` 发给客户端，之后 `leaveRoom` 才调用 `worldPersistence.finish()`；客户端把关闭消息当成落盘完成凭证，立即停服务产生竞态。协调者断线时 `ROOM_DISSOLVED` 也有同类提前通知风险。
- **修法**: 状态顺序固定为 **冻结 World → flush/journal checkpoint → manifest 同步 → 再发 `WORLD_CLOSED` / `ROOM_DISSOLVED`**。`handleWorldClose` 在发消息前 finish；`leaveRoom` 在广播解散前完成 freeze/finish。
- **依据**: `server-go/internal/server/server.go:handleWorldClose/leaveRoom`；`server/world_restart_e2e.py` 首轮失败日志；`35d3ffd`。
- **验证**: E2E 断言关闭后 `latest_revision == checkpoint_revision == 11`，随后杀进程重启仍恢复。

**P-51 恢复 delta 前就发 `INWORLD`，旧 base 快照可能覆盖服务器新状态** — ✅ 已修

- 日期: 2026-12-24
- commit: `33e4cec`
- 模块: 客户端 / 持久世界恢复
- **症状/风险**: base 下载完成即可发 `INWORLD`，协调者会立刻发布本地容器快照；若 `WORLD_RESTORE_*` 尚未应用，这份“旧 base 状态”会被服务器当成新 revision，覆盖容器/电池 delta。
- **原因**: “游戏已加载完”和“materialized delta 已应用完”是两个不同阶段，旧代码只检查前者。
- **修法**: 新增 `_worldRestoreReady`；World Session 必须收到 `WORLD_RESTORE_END` 后 `MarkWorldRestoreComplete`，`TryAnnounceInWorld` 才允许发 `INWORLD` 和发布快照。`ResetWorldAnnounce` / 会话清理会复位它。
- **依据**: `src/BelowZeroMultiplayer/Plugin.cs:_worldRestoreReady/TryAnnounceInWorld`；`33e4cec`。
- **验证**: Go 重启 E2E 恢复 revision 11；真实 Unity 场景仍列入待做的 `persistent-world` 双游戏测试。

**P-52 最新 checkpoint 损坏后只能回到一半；尾段 journal 太早被删** — ✅ 已修

- 日期: 2026-12-24
- commit: `33e4cec`
- 模块: `worlddelta` / 崩溃恢复
- **症状**: 单测把 revision 2 的最新 checkpoint 破坏后，期望从 revision 1 checkpoint + journal 恢复到 2，实际只有 revision 1。
- **原因**: 每次 checkpoint 都删除上一段 journal，连“回退到上一份 checkpoint 后还需要 replay 的尾段”也删了。
- **修法**: checkpoint retention=2；只删除起始 revision `<= 第二新 checkpoint` 的 journal segment，保留比 fallback checkpoint 新的段。原子写 checkpoint + SHA-256 envelope，最新损坏时降级到上一份再 replay。
- **依据**: `server-go/internal/worlddelta/store.go:pruneJournalsLocked`；`store_test.go:TestCorruptLatestCheckpointFallsBack...`。
- **验证**: `go test -race ./internal/worlddelta`；损坏最新 checkpoint 后恢复到 revision 2 且两个实体都在。

**P-53 base save 上直接 replay `CONT_MOVE` 历史，新客户端不知道物品原来在哪个容器** — ✅ 设计期修正

- 日期: 2026-12-24
- commit: `33e4cec`
- 模块: 持久化 / 恢复语义
- **症状/风险**: 新客户端拿到原始 base + `CONT_MOVE(item, destination)`，只能把物品放到目标；`ContainerSyncCore` 的 desired state 还是空，来源容器不会被移除，局部恢复后会同时出现在两边。
- **原因**: 增量 action 依赖作者当时的内存 baseline；只保存“操作历史”不等于新副本能从 base 独立重建，尤其 `MOVE` 线上只带目标不带完整来源。
- **修法**: journal 保留 action，但会话同时维护 materialized entity state；容器快照/后续变化都落成该容器完整 `{items[]}`。恢复发送完整容器 snapshot，不向新客户端 replay 业务操作日志。
- **依据**: `server-go/internal/server/world_persistence.go:applyContainerMutationLocked/containerChange`；`world_restart_e2e.py` 恢复 `source=[]`、`destination=[item-a]`。
- **验证**: 杀进程重启后容器内容与 revision 11 完全一致。

**P-54 BepInEx 没加载、World 面板怎么预览都不出现** — ✅ 测试环境问题

- 日期: 2026-12-24
- 模块: 自动测试 / macOS BepInEx
- **症状**: 进程看起来启动了，但 title screen 正常而我们的 UGUI 面板没有；`LogOutput.log` 没更新，插件也没有 `BZM: Hello`。
- **原因**: 在分配 PTY 的自动化终端直接跑 `run_bepinex.sh`，BepInEx `LinuxConsoleDriver.Initialize` 构造 `CStreamWriter` 抛 `InvalidCastException`，链加载器在插件启动前退出；这不是 UI 层级或 `Canvas.sortingOrder` 问题。
- **修法**: 自动化启动必须无 TTY：Python `Popen(..., stdin=DEVNULL, stdout=log_file, stderr=STDOUT, start_new_session=True)`。先查最新 `preloader_*.log` 和 `LogOutput.log` 的 `BZM: Hello`，再谈界面。
- **依据**: `preloader_20261224_224837_034.log` 的 `System.IO.CStreamWriter..ctor InvalidCastException`；可复用模式见 `tools/run_container_e2e.py:launch_game`。
- **验证**: 改为非 TTY 启动后出现 `BZM: Hello`、`BZM-DIAG[打开面板]`，实际截图能看到 World Hub。

**P-55 新 World 协议在 Plugin 里处理了，客户端却永远等不到恢复完成** — ✅ 已修

- 日期: 2026-12-24
- commit: `33e4cec`
- 模块: 客户端 / 协议路由
- **症状/风险**: 服务端发 `WORLD_RESTORE_BEGIN/END`，`OnWorldServerMessage` 有 case，但消息根本没进去；随后 `WORLD_RESTORE_END` 不触发、`_worldRestoreReady` 永远 false、`INWORLD` 不发。
- **原因**: `LobbyUI.OnServerMessage` 还有一个顶层 World 类型白名单；只改 `LobbyUI.Worlds.cs` 的二级 switch 不够。同类消息还可能在 `Plugin.PumpNetwork` 被吞或转错层。
- **修法**: 新协议必须逐层核对：`proto/message.go` → Go `dispatch/handler` → `Plugin.PumpNetwork`（需转换的消息）→ `LobbyUI.OnServerMessage` 白名单 → `LobbyUI.Worlds.cs` 状态机 → 恢复完成门闩。
- **依据**: `src/BelowZeroMultiplayer/LobbyUI.cs:OnServerMessage` 与 `LobbyUI.Worlds.cs:OnWorldServerMessage`；`33e4cec`。
- **验证**: grep 所有 `WORLD_RESTORE_`；Go 进程 E2E覆盖线路但不覆盖 C# 路由，因此下一步必须有真实双游戏 `persistent-world` 场景。

**P-56 “创建新游戏”后 World 永远停在 CREATING，等玩家自己回来传存档** — ✅ 已修

- 日期: 2026-12-24
- commit: `33e4cec`
- 模块: 客户端 / World UI / base 生命周期
- **症状**: 新游戏入口只调用 `SaveLoader.StartNewGame()`，没有记录 World ID 与新槽位，也没有首存上传入口；服务器一直认为没有 base save。
- **原因**: 把“新游戏”当成 UI 动作，没有当作异步 base 生产流程。
- **修法**: 创建前记录 `SaveFiles.ListSlots()` 基线；每 0.5 秒找新增且含完整 `gameinfo.json` 的槽，连续稳定 1 秒后自动上传；`WORLD_IMPORT_DONE` 后发 `WORLD_OPEN` 并用 `_adoptCurrentGameWorldID` 接管当前游戏，不重新读盘。
- **依据**: `src/BelowZeroMultiplayer/LobbyUI.Worlds.cs:TickNewGameWorldUpload/FinishWorldImport`；`33e4cec`。
- **验证**: 编译通过；真实 Unity 新游戏首存仍需纳入双游戏验收，不能只靠协议重启脚本。

**P-57 租约在 mutation 发出时就释放，但服务器把它放在快照屏障后才检查 → 合法写入被误拒** — ✅ 实现期修正

- 日期: 2026-12-24
- 模块: 租约 / 容器快照屏障
- **症状/风险**: 客户端 `LEASE_GRANTED → CONT_MOVE → LEASE_RELEASE` 顺序合法；服务器因 `CONT_SYNC_BEGIN` 正开着，把 `CONT_MOVE` 暂存到 `CONT_SYNC_END` 后才持久化。若此时才 `Authorize`，租约已经按约定释放，mutation 被拒而两边分叉。
- **修法**: 授权属于 **mutation 到达边界**，不是延迟提交边界。屏障分支在入队前校验 lease；已授权的 buffered mutation 带 `checkLease=false` 进入 snapshot 后的持久化阶段。释放只表示“不再提交新动作”，不撤销服务器已接收的 ordered transition。
- **依据**: `server-go/internal/server/server.go:handleCont`；`world_persistence.go:authorizeContainerMutation/applyContainerMutationLocked`；`world_restart_e2e.py` 在屏障中持 lease 提交 move。
- **验证**: Go 租约/屏障测试 + 真实进程 E2E revision 11。

**P-58 服务端批准了，客户端却先发 `LEASE_RELEASE`、后发被 outbound 队列延迟的 mutation** — ✅ 实现期修正

- 日期: 2026-12-24
- 模块: 客户端 / `ContainerSyncCore` / 租约
- **症状/风险**: `ContainerSyncCore.Send()` 在快照分块还没发完时会把新 delta 排入 `_outbound`，并不立即进网络；租约回调若只看 `NotifyMove()` 返回就释放，线上顺序会变成 `RELEASE → CONT_MOVE`，服务器拒绝。
- **修法**: Core 的 `NotifyMove/Take/Equip/Unequip` 增加可选的 `Action sent`；立即发送时同步回调，排队时由 `FlushOutbound` 在 `_sink.SendReliable` 返回后回调。`WorldLeaseReplication` 只有收到这个 receipt 才发送 `LEASE_RELEASE`。
- **依据**: `src/WorldSync.Core/ContainerSyncCore.cs:Send/FlushOutbound`；`PluginWorldStateBridge` 调用链；Core 测试 `LeaseReleaseReceiptWaitsBehindQueuedSnapshotMessages`。
- **验证**: `dotnet test` 18/18；重启用协议脚本实际走 lease grant/mutation/release。

**P-59 基地/半成品改成并发写入后，旧 GHOST 进度包会把服务器状态回滚** — ✅ 已修

- 日期: 2026-12-24
- 模块: 持久化 reducer / 基地建造
- **症状/风险**: 建造双方原本每 2 秒都发完整 GHOST，客户端用 `max(progress)` 防回退；服务器 `applyGhost` 若按 last-write-wins 落 journal，较旧的低进度后到会把 materialized state 降低，重启恢复时进度倒退。
- **修法**: `worldPersistence` 内存维护 build artifact materialized map；GHOST 的 present 快照只接受 progress 新最大值，低进度不产生 revision；完成/拆除标记仍正常落盘。基地完整对象暂时仍是顺序 last-write-wins，需后续实体级 delta。
- **依据**: `world_persistence.go:artifacts`；`world_persistence_base.go:ghostProgress/applyBuildArtifact`。
- **验证**: `TestGhostPersistenceKeepsHighestProgress` 断言 0.8 后到达的 0.5 不增加 revision；lease grant E2E 仍恢复 `ghost-a=0.5`、`ghost-b=removed`。

**P-60 空间过滤后的 live BASE/GHOST 在初始 restore 前抢先到达** — ✅ 架构门闩

- 日期: 2026-12-24
- 模块: 空间兴趣 / 恢复顺序
- **症状/风险**: 位置服务器已经知道（POS 先到），但客户端还没完成 `WORLD_RESTORE_END`；此时 live artifact 广播若按距离命中，会在客户端只有 base、甚至 adapter 未 ready 时单独应用，破坏 R-26 的恢复顺序。
- **修法**: `shouldDeliverArtifact` 先查 `state.restored[playerID]`；未 restore 的玩家不接收逐个 live artifact，即将发送的完整 restore 会包含最新状态。restore 完成后才允许兴趣广播和跨 cell 补发。
- **依据**: `server-go/internal/server/world_persistence_spatial.go:shouldDeliverArtifact`；`world_persistence.go:restore` 末尾写 restored/interests。
- **验证**: `TestSpatialInterestFiltersArtifactsAndSendsOnCellEntry`；重启 E2E 先 POS→restore→跨 cell 补 `base-far`。

**P-61 删除实体后下标已清空，空间路由器不知道谁曾订阅它** — ✅ 设计期修正

- 日期: 2026-12-24
- 模块: 空间兴趣 / 删除广播
- **症状/风险**: `BASEGONE/GHOSTGONE` 落盘后会删除 `artifactCells[entity]`；若 route 只看当前坐标表，会得到“无位置”并错误广播给全世界，或保守地漏掉真正加载该对象的玩家。
- **修法**: 每个玩家维护 materialized `interests`；live artifact 成功投递时记入该集合，跨 cell 更新时重算。删除没有坐标时用 previous interest 决定 recipient，广播后再保留 tombstone 到下一次兴趣重算。
- **依据**: `world_persistence_spatial.go:shouldDeliverArtifact/noteArtifactDelivery/updatePosition`；`broadcastArtifact`。
- **验证**: 空间单测在 far cell 收到 far base 更新与 `BASEGONE`；near-only 更新不会泄漏。

**P-62 `cleanup()` 先 `DisconnectCoordinator` 把 World 挂起，后面的 leaveRoom 根本没机会交接** — ✅ 已修

- 日期: 2026-12-24
- 模块: Server cleanup / coordinator failover
- **症状/风险**: 加 handoff 时旧 cleanup 顺序仍是“先按 persistent identity 把所有 ACTIVE world suspend，再 leaveRoom”。等 leaveRoom 执行时 world 已经 OFFLINE，自然选不出/不会交接，代码看似有 TransferHost 但永远不会走。
- **修法**: 有 runtime room 的连接统一交给 `leaveRoom`：由它选 successor、checkpoint、attempt handoff，无 successor 才 freeze；`DisconnectCoordinator` 只作为“连接不在 runtime room”的陈旧状态兜底。
- **依据**: `server-go/internal/server/server.go:cleanup/leaveRoom`；`world_coordinator.go:handoffRuntimeWorld`；E2E 关闭 host socket 后 guest 收到 `WORLD_COORDINATOR` 并成功写 revision 13。
- **验证**: `TestCoordinatorDisconnectHandsOffToConnectedMember` + 真实进程 E2E。

**P-63 旧 `ROOM_DISSOLVE` 被当成普通房主离开，反而把 World 交接给下一个人** — ✅ 已修

- 日期: 2026-12-24
- 模块: 协议语义 / 兼容房间命令
- **症状/风险**: 普通房间的“解散”与持久 World 的“冻结”是不同意图；若 runtime room host 收到 legacy `ROOM_DISSOLVE` 走 handoff，请求者想关闭世界却让它继续在线。
- **修法**: `handleRoomDissolve` 检测 runtime room 后路由到 `handleWorldClose`，做 coordinator 校验、冻结、checkpoint；只有普通临时房间才真正 dissolve。普通成员离开和异常断线仍走 handoff-to-successor。
- **依据**: `server-go/internal/server/server.go:handleRoomDissolve`；`TestLegacyRoomDissolveOnWorldFreezesInsteadOfHandoff`。
- **验证**: legacy dissolve 后 durable status=OFFLINE，runtime 被清理。

**P-64 空间过滤把 mutation 的 sender 也滤掉，发送者自己的 `ContainerSyncCore` 永远收不到 ordered echo** — ✅ 实现期修正

- 日期: 2026-12-24
- 模块: 容器/电池空间路由
- **症状/风险**: `CONT_MOVE/ENERGY_SET` 即使本地先发生，Core 的 desired state 也要靠服务器有序回显才能推进；若 sender 当前不在目标实体兴趣内（例如手持物品从远处容器拿出、cell 元数据滞后），按 recipient 距离统一过滤会丢掉 sender echo，后续冲突/重建基线出错。
- **修法**: `broadcastContainer/broadcastEnergy` 对 `senderPlayerID` 无条件投递并记入 interest；其他 member 才按 restored/position/cell 过滤。临时房间仍保持原全房间广播。
- **依据**: `server-go/internal/server/world_persistence_spatial.go:broadcastContainer/broadcastEnergy`；`server.go:handleCont/handleEnergy`。
- **验证**: Go 空间/容器测试；E2E 跨 cell 的 container/battery 在重启前仍保持 sender echo 与 revision 14。

**P-65 搬运物品时只按 `CONT_MOVE` 的目标容器路由，来源端不会收到移除** — ✅ 协议语义约束

- 日期: 2026-12-24
- 模块: 容器 mutation / 空间兴趣
- **症状/风险**: `CONT_MOVE` 只带 destination；若来源容器和目的容器相隔很远，只按 destination 的 cell 广播，来源附近客户端看不到物品消失。服务器虽在 reducer 里 removes-everywhere，客户端没有收到动作。
- **修法**: 真实客户端动作拆成 `CONT_TAKE(source lease) → CONT_MOVE(destination lease)`；服务器分别按 source/entity 和 destination/entity 路由两条有序事件。take/equip/unequip 的容器 UID 都在 Arg1；snapshot begin/end 保持全局屏障，但 chunks 按各 container 路由。
- **依据**: `ContainerReplication.NotifyItemsContainerRemoved/Added`；`server.go:handleCont`；`broadcastContainer`。
- **验证**: 单测验证 far snapshot chunk 被过滤、跨 cell 恢复完整；真实同 cell move E2E。

**P-66 容器/电池最初拿不到实体坐标，空间恢复若假装精确会漏发远处对象** — ⚠️ 当前近似方案

- 日期: 2026-12-24
- 模块: 空间索引 / 协议演进
- **症状/风险**: 现有 `CONT_SYNC/ENERGY_SNAPSHOT` 只有 UID，没有 Transform；直接用玩家 cell 过滤而实体 cell 为空会漏同步。
- **修法（临时）**: 在 snapshot 到达或 mutation 落盘时，用发布者/修改者当前 cell 给实体保守打标；cell 写入 materialized payload，跨重启保留。未知 cell 的实体保持全局恢复，不丢数据。E2E 将 far container 在 host 位于 far cell 时发布，验证过滤/重入。
- **后续**: Unity adapter 应发 `ENTITY_CELL <kind> <uid> <position>` 替换作者近似，并按实际 streaming 半径校准（D-26）。
- **依据**: `observeContainerSnapshot/applyContainerMutationLocked/observeEnergySnapshot/applyEnergyLocked`；`world_restart_e2e.py` initial filter + far-cell restore。
- **验证**: Go 单测 + 协议 E2E revision 14。

**P-67 mutation 已 fsync，却因为后续自动 checkpoint 失败返回 error** — ✅ 已修

- 日期: 2026-12-24
- 模块: `worlddelta` / 调用方重试语义
- **症状/风险**: `Store.Apply` 先把 record 写 journal+fsync、更新内存，再尝试自动 checkpoint；旧代码 checkpoint 失败直接 `return result, err`。调用方会把整个 mutation 当失败/不广播，但磁盘 revision 已推进；若下次沿用同一 actionId 还可能把不同动作当成 replay。
- **修法**: journal 成功后 `Apply` 永远返回成功；自动 checkpoint 错误存到 `LastCheckpointError()` 单独观察。服务器另设 128-action cadence：先同步 manifest，再 checkpoint，失败只 log 并在下一 action 重试，不撤已提交状态。
- **依据**: `server-go/internal/worlddelta/store.go:Apply/LastCheckpointError`；`world_persistence.go:recordMutationLocked`；`TestApplyDoesNotReportFailureAfterJournalWasDurable`、`TestLongSessionCheckpointsEveryMutationWindow`。
- **验证**: 故意破坏 checkpoint 目录，Apply 仍返回 rev1、journal 可重开恢复；第 128 action 自动生成 checkpoint+manifest。

**P-68 精确 cell 在 snapshot 完成前到达，没有单独产生 revision 并不是丢更新** — ✅ 预期行为

- 日期: 2026-12-24
- 模块: 空间元数据 / 事务边界
- **症状/风险**: E2E 在收到 `CONT_SYNC` chunk 回显后立刻发 `ENTITY_CELLS`，但服务端要等 `CONT_SYNC_END` 才把容器写入 materialized map。起初测试期待多一个 revision，实际没有：cell 先更新到 Session map，END 时随容器 snapshot 一起落盘。
- **修法**: cell 上报总是更新内存索引；只有已存在 materialized entity 的 cell 变化才写 `spatial-cells` action。若实体尚未 materialize，就由紧随其后的 snapshot/mutation 把最新 cell 写进 payload，避免无意义 revision 和“先写空实体”。
- **依据**: `reportEntityCells` 的 persisted 判断；`observeContainerSnapshot` 提前记录 sender cell；E2E 最终 revision 14 且 source 被初始 restore 过滤。
- **验证**: `TestExactEntityCellOverridesAuthorApproximation`（已 materialize 后上报产生 rev2）+ E2E snapshot 前上报并入同一 rev。

**P-69 `ItemsContainer` 不是 Unity Component，不能直接取 `.transform.position`** — ✅ 已修

- 日期: 2026-12-24
- 模块: Unity adapter / entity position
- **症状**: 编译报 `CS0030 无法将 ItemsContainer 转换为 UnityEngine.Component`。
- **原因**: `ResolveOnIdentifier` 是从 MonoBehaviour 的反射字段里找到容器对象，容器本身只是集合；Transform 属于找到它的 MonoBehaviour。
- **修法**: `ContainerTarget` 记录 Owner Transform，创建 target 时用 `behaviour.transform`；位置上报取 `target.Owner.position`。Energy 的 `EnergyMixin` 是 Component，可直接取自身 Transform。
- **依据**: `UnityContainerWorld.ResolveOnIdentifier/ContainerTarget.Owner`；`UnityEnergyWorld.CaptureEntityPositions`。
- **验证**: TreatWarningsAsErrors 的 Release build + Core 18 项；真实坐标仍待双游戏验收。

**P-70 双游戏共用 `bzm_world_<id>` 临时槽，且启动清理把另一进程正在读的存档删掉** — ✅ 已修

- 日期: 2026-12-24
- 模块: 客户端 / 双开 SavedGames
- **症状**: 同一台机器双开共享 `SNAppData/SavedGames`；host 下载后 guest 启动，guest `CleanRoomSaves()` 把 host 临时槽删除。host 只加载 1 个空容器、剧情极少，而 guest/新进程恢复 33 containers/6 energy；两个 `gameinfo` 文件内容实际相同，说明不是 base 校验失败。
- **原因**: `bzm_world_<worldID>` 不含连接/进程隔离；清理器无差别删除所有 `bzm_*`，没有考虑另一 Unity 进程仍在使用。
- **修法**: World 临时槽改 `SaveFiles.ProcessTempSlotName("world_"+id)` → `bzm_p<pid>_world_<id>`。`CleanRoomSaves` 对 `bzm_p*` 只删除超过 24 小时的遗留目录，不再动另一活进程的槽；旧普通房间 `bzm_<room>` 清理逻辑保留。
- **依据**: `SaveFiles.CleanRoomSaves/ProcessTempSlotName`；`LobbyUI.Worlds.StartWorldDownload`。
- **验证**: 第三次真实双游戏 host/guest 都报告 33 个容器、6 个电池槽，重启后第三个 Unity 仍为 33/6。

**P-71 第二 Unity 实例抢焦点后，前台 host 的流式场景停在最小加载集** — ✅ 测试编排已修

- 日期: 2026-12-24
- 模块: macOS 双游戏 E2E
- **症状**: guest 在 host 刚恢复时立刻启动；host 窗口失去焦点后只保留 1 个容器和很少剧情，guest 后台进入后反而加载 33 个容器。
- **原因**: 两进程竞争前台/Unity background throttling，世界 streaming 进度不同；不是网络恢复或存档槽差异。
- **修法**: persistent-world 编排先等 `ready-host.txt`，让 host 保持前台额外 15 秒完成场景流式加载，再启动 guest；跨进程恢复比较聚焦 durable containers/energy，动态剧情集合由专门 `runtime` 场景验收。
- **依据**: `tools/run_container_e2e.py` `host_warmup_until`；第三轮真实运行 host 33/guest 33/reopen 33。
- **验证**: `compare_reports(host,guest,compare_runtime_state=False)` 与重启后同参数比较均无容器/电池差异。

**P-72 持久重启 E2E 把不同加载时刻的剧情集合当硬失败，掩盖真正要验的 durable object 状态** — ✅ 判定边界修正

- 日期: 2026-12-24
- 模块: E2E comparator
- **症状**: 第三轮恢复后容器/电池全一致，但 guest 比 host 多 1～2 个 knownTech/story，重启进程又回到 host 的旧集合；两个方向都报剧情不一致。
- **原因**: 新会话加载期间 runtime map 仍在动态发布/补齐，计数不是持久 World 的基础容器状态；已有 `runtime` 场景专门比较同一 Session 的剧情集合。
- **修法**: `compare_reports` 增加 `compare_runtime_state`；`persistent-world` 只比较容器/电量、成功标志和 World ID，重启进程另加 `compare_time=False`，不把加载中时钟/剧情波动混入恢复验收。
- **依据**: `tools/run_container_e2e.py compare_reports`；第三轮保存的 reports 用新参数复算 PASS。
- **验证**: 用已保存 host/guest/reopen JSON 复算 `PASS`；两者都 33 containers / 6 energy。

**P-73 `StartNewGameAsync` 进入世界不会立刻创建保存槽，自动上传逻辑会无限等新槽** — ✅ 已修

- 日期: 2026-12-24
- 模块: 新游戏 World / 首次保存
- **症状**: `persistent-newgame` host 成功进入 Main/Essentials/IceCliffs，但 SavedGames 没有新增 slot；服务器一直停在 CREATING，因为只轮询 `ListSlots()` 找不到候选。
- **原因**: BZ 的新游戏从内存会话开始，槽目录是在第一次真正保存时由 `SaveLoadManager` 创建，不保证启动即落盘。
- **修法**: World new-game tracker 等到 `Player.main != null && !WaitScreen.IsWaiting` 后等 2 秒，调用原生 `IngameMenu.SaveGameAsync()`（挂 `UWE.CoroutineHost`）；失败 2 秒后重试。随后仍按新槽基线 + 两次扫描上传。
- **依据**: `SaveLoader.SaveCurrentGame`；`LobbyUI.Worlds.TickNewGameWorldUpload`；`persistent-newgame` 实测出现 213234 字节/7 文件新槽。
- **验证**: host 自动上传、自动 Open、guest 加入、host 真实推进 `time=0|30`、服务重启和 reopen 全流程 `结果：通过`。

**P-74 新游戏初始世界没有两个共享容器，搬物品场景必然误报** — ✅ 测试场景修正

- 日期: 2026-12-24
- 模块: `persistent-newgame` E2E
- **症状**: guest 执行通用 `MoveFirstAvailableItemForTest` 失败：“没有找到两个可移动物品的共享容器”；新游戏只有一个空/少量共享容器，与导入成熟存档不同。
- **修法**: `persistent-newgame` 改由协调者 host 执行真实 `DebugAdvanceTime(30)`/基地电力 pulse，验证新 World 的 durable runtime mutation；真实容器搬运继续由 `persistent-world` 成熟存档场景负责。
- **依据**: `tools/run_container_e2e.py launch_game` 对 persistent-newgame 设 `action=runtime, actor=host`；host report `time=0|30;power=`。
- **验证**: 新游戏场景实际命令退出码 0，phase1 host/guest、restart、reopen 全通过。

**P-75 同机双开共用 SteamID，协调者交接把目标判定成“同一 holder”而拒绝** — ✅ E2E 身份隔离

- 日期: 2026-12-24
- 模块: 真实多客户端测试 / persistent identity
- **症状/风险**: 两个本地 Unity 都读取同一 SteamID；协议 E2E 用不同开发 identity 时可以 handoff，但真实双开若直接杀 host，manager 会看到 from==to，不满足不同成员交接条件。
- **修法**: 仅当 `BZM_E2E_ROLE` 存在时允许 `BZM_E2E_IDENTITY` 覆盖；host 注入 `steam:...342`，guest/reopen 注入 `steam:...343`。这是测试隔离，不是生产防伪；无名玩家的生产身份由 D-35 的本机匿名 ID 提供。
- **依据**: `Plugin.Awake` E2E identity override；`tools/run_container_e2e.py launch_game`。
- **验证**: 服务端日志 `player=1 -> player=2, epoch=2`，guest 接管后真实发布 33/6 并完成搬运。

**P-76 新 scenario 只加进 Python/persistent 分支，C# 驱动仍按旧 `== persistent-world` 判断** — ✅ 已修

- 日期: 2026-12-24
- 模块: E2E 驱动分支
- **症状**: `persistent-handoff` 首次运行意外创建了传统 4 位房间 `JHA7`，服务端日志走 `ROOM_CREATE` 而不是 `WORLD_CREATE`。
- **原因**: Python 已把 scenario 当持久场景，但 `WorldStateTestDriver.IsPersistentScenario` 只列 world/newgame 两个字符串。
- **修法**: 把 handoff 纳入统一 `IsPersistentScenario`，并保留连接时 role=host/guest/reopen 分派；新场景必须同时检查 Python、driver、Lobby 三层。
- **依据**: `WorldStateTestDriver.IsPersistentScenario/TickConnect`；修正后日志为 WORLD 创建、handoff、reopen。
- **验证**: `persistent-handoff` 完整命令退出码 0。

**P-77 冲突测试在 host “已发 acquire 请求”时就放行 guest，服务器实际还没 GRANTED** — ✅ 已修

- 日期: 2026-12-24
- 模块: 租约 E2E 同步
- **症状**: `persistent-conflict` 第一次 host 报告 held=33，但 guest 仍成功搬动、`lease_denials=0`。服务端日志显示 guest 在 00:03:45 已获得 source/dest，host 的 33 个 GRANTED 到 00:03:47 才到；后台 Unity 的 UDP/TCP 发送延迟使“已排队”不等于服务器已持有。
- **修法**: `WorldLeaseReplication` 暴露 `HeldCount`（只在收到 `LEASE_GRANTED` 后增长）；host 写入冲突屏障前必须等 `HeldCount == expected(33)`。guest 只有在屏障出现后再等 1.5 秒行动。
- **依据**: `WorldLeaseReplication.HeldCount/OnGranted`；`WorldStateTestDriver.TickAction leasehold`。
- **验证**: 修正后服务端两次 `deny ... code=busy`，guest report `lease_denials=2`，最终 33/6 收敛且 reopen PASS。

**P-78 systemd stop/发布默认杀进程，会把在线 World 留在 ACTIVE 而跳过关闭 checkpoint** — ✅ 已修

- 日期: 2026-12-25
- 模块: Go 进程生命周期
- **背景**: journal 每条 mutation 都 fsync，所以不会丢已提交数据；但正常发布时直接退出不执行 `worldPersistence.finish`，磁盘 manifest 仍是 ACTIVE，下一次靠 reclaim 修复属于事后补偿。
- **修法**: 新增 `Server.Shutdown()`：持 `dispatchMu` 设 `stopping`，拒绝新可靠/raw dispatch；遍历 active world，先 `SuspendIfActive`，再 finish checkpoint+manifest；main 监听 SIGINT/SIGTERM 后调用再退出。
- **依据**: `server-go/internal/server/server_lifecycle.go`、`cmd/bzm-server/main.go`；`TestGracefulShutdownFreezesAndCheckpointsActiveWorld`。
- **验证**: Go race/vet、Linux cross-build；停机后记录 OFFLINE、latest==checkpoint，迟到的 WORLD_SET 被忽略。

**P-79 非 Steam 客户端把“等 SteamID”当成永久等待，`_playerIdentity` 可以一直为空** — ✅ 已修

- 日期: 2026-12-25
- 模块: 客户端身份选择 / 非 Steam 启动
- **症状**: 本地版或未初始化 Steamworks 的客户端没有 SteamID，旧 `Update` 每帧重试，永远不发 `HELLO`；若先空身份连接，服务器回退身份又可能让玩家不能稳定管理自己的 World。
- **原因**: Steam 初始化较晚被当成暂时状态，没有明确的兜底截止点，也没有独立的本机匿名身份；身份生命周期散落在 `Plugin.Awake/Update`。
- **修法**: `PlayerIdentityResolver` 给 Steam 一个 2 秒启动优先窗口；超时后由 `LocalIdentityStore` 从 `BepInEx/config/bzm-identity.json` 读取或首次生成 128-bit 匿名 ID，选定后才调用 `StartNetworking()`。一旦选定，进程内不改号（commit `c81a825`）。
- **依据**: `src/WorldSync.Core/PlayerIdentityResolver.cs`、`LocalIdentityStore.cs`；`Plugin.ConfigureIdentityResolution/TryResolveIdentity`。
- **验证**: Core 测试 `SteamWinsDuringGraceButLateSteamCannotReplaceChosenAnonymousIdentity`、`SteamBeforeDeadlineAvoidsCreatingAnonymousFile`；插件 Release 构建通过。commit `718ec69` 增加仅 E2E 的 Steam provider stub，真实 Unity 5 次启动验证 Created/Loaded/profile/损坏恢复/删除换号，并用两个匿名 profile 完成 persistent-newgame 的首存、成员、交接、重启和 reopen。

**P-80 空身份先 `HELLO` 会先占到一个回退号，晚到的真实身份再改号会孤立 World 归属** — ✅ 协议约束

- 日期: 2026-12-25
- 模块: 握手 / World creator-member-coordinator
- **症状/风险**: 旧流程先无身份连接，服务器以远端地址+名字生成 `dev:`；若玩家在补报前创建/打开 World，随后 `IDENTITY` 即便只改连接字段，磁盘 manifest 仍记旧号，创建者权限和协调者交接会分裂。
- **原因**: “连接身份可更新”和“World 持久身份不可变”没有同一个锁定点；只把生成逻辑挪到客户端仍不足以防止协议乱序。
- **修法**: 新客户端联网前确定身份；服务器在规范 `HELLO` 到来时立即置 `PersistentIDLocked`，旧客户端回退号一旦被 `persistentIdentity()` 用于世界操作也锁定，之后 `IDENTITY` 一律忽略。身份格式同时要求规范小写/无前导零，避免同值别名（commit `c81a825`）。
- **依据**: `server-go/internal/hub/hub.go:PersistentIDLocked`；`server.go:handleHello/handleIdentity/persistentIdentity`；`server/world_restart_e2e.py` 故意发送换号包后检查 manifest creator。
- **验证**: `TestHelloAnonymousIdentityIsCanonicalAndCannotChange`、`TestLegacyIdentityReportCanReplaceFallbackOnlyBeforeUse`；真实 Go 进程重启 E2E 使用两个 `anon:` 玩家完成交接/reopen，revision 14。

**P-81 每次启动随机或损坏后静默覆盖，会让匿名玩家失去 World 创建者权限** — ✅ 已修

- 日期: 2026-12-25
- 模块: 本机匿名档案
- **症状/风险**: 只在内存生成 ID 时重启变新玩家；若损坏的 JSON 被直接覆盖，也无法审计或恢复原身份。
- **修法**: 匿名值由 CSPRNG 生成 16 字节并固定为 `anon:<32 hex>`，JSON v1 保存在 `BepInEx/config`；首次创建用同目录临时文件 + fsync + atomic move/replace，后续只读同一值。损坏文件先复制为 `.corrupt-<UTC时间>-<随机>` 再替换；无法备份则不覆盖原文件，仅本次使用临时身份并明确日志。`BZM_PROFILE` 只允许安全字符，其余稳定哈希为安全文件名（commit `c81a825`）。
- **依据**: `src/WorldSync.Core/LocalIdentityStore.cs`、`PlayerIdentity.cs:IdentityProfile`；`Plugin.TryResolveIdentity` 记录 Created/Loaded/RecoveredFromCorruption/EphemeralOnError。
- **验证**: Core 8 项身份测试覆盖首次生成、重载、删除重建、跨 profile/路径穿越、损坏备份、改名不变号、CSPRNG 注入与写失败降级。

**P-83 固定 64m/3×3×3 把 Unity 当前激活的远处对象误判为“未加载”** — ✅ 已修

- 日期: 2026-12-25
- 模块: 空间兴趣 / Unity 流式对象
- **症状/风险**: 成熟存档在玩家 `(-176.9,-5.9,-489.1)` 时，Unity 实际有 30 个 `activeInHierarchy=true` 的共享容器；旧几何过滤只覆盖其中 26 个。另外 4 个激活容器分布在约 520m/773–779m，1 个激活电池约 766m（Player Time Capsule 在 Essentials、其余在 Main），旧邻域会漏掉它们的 restore/live delta。3 个容器和 1 个电池确实 inactive，又不应靠近邻强行订阅。
- **原因**: BZ 的 `EntityCell.GetCellSize(level, blocksPerBatch)` 是多级流式模型；大型世界根对象不等于“玩家 64m 内的对象”。固定粗 cell 是作者坐标近似，不能代表 Unity 当前加载集合。
- **修法**: 新增每玩家每 kind 的 `ENTITY_LOADED` 完整集合；恢复前上报，之后每 5 秒刷新。显式 kind 存在时服务端只看该集合，不在集合中的对象不投递；重新加入集合时立即发当前 materialized entity。没有显式 kind 的旧客户端继续走 cell/邻域兜底（commit `8019f06`）。
- **依据**: `Plugin.ReportLoadedEntities/ReportWorldSpatialMetadataForRestore`；`server/world_entity_loaded.go`；`world_persistence_spatial.go:reportLoadedEntities/explicitEntityLoaded/shouldDeliverEntity`。
- **验证**: 真实 `persistent-world` 三端均 33 个基础容器、30 active、6 电池/5 active，距离 0.6–779m；匿名 `persistent-newgame` 和协议重启 E2E revision 14 均通过。

**P-84 “全 kind” presence 报告让容器与电池适配器互相用空集合覆盖** — ✅ 已修

- 日期: 2026-12-25
- 模块: 客户端 `ENTITY_LOADED` 上报
- **症状**: 真实搬运测试中 guest 本地已移动物品，host 没收到有序 `CONT_TAKE/CONT_MOVE`，三端两容器分叉。服务端日志每 5 秒出现 `container active=30 → 0`、`energy active=5 → 0` 翻转。
- **原因**: 初版 `ReportLoadedEntities(positions)` 同时打包 container/energy，并为输入中没有的 kind 生成空集合；容器适配器先发 `energy=[]`，电池适配器又发 `container=[]`，共享缓存使两次报告来回覆盖，动作到达时 host 的 container 集合可能正好为空。
- **修法**: API 改为 `ReportLoadedEntities(kind, positions)`，每个适配器只拥有并替换一个 kind；空集合仍可表示该 kind 当前无激活对象，但不会触碰另一类。服务端保留变化日志用于发现集合抖动（commit `8019f06`）。
- **依据**: `Plugin.Storage.cs:ReportLoadedEntities`；`ContainerReplication/EnergyReplication.ReportEntityCells`。
- **验证**: 修复后服务端日志每种 kind 只出现稳定 30/5，不再翻转；真实 `persistent-world` 三阶段 host/guest/reopen 通过，两个搬运容器内容一致。

**P-85 全局进度逐条 WORLD_SET + 动态实体逐消息写盘，一次进入世界产生 700+ revision** — ✅ 已修

- 日期: 2026-12-25
- 模块: 持久 World 写入路径 / 性能
- **症状**: 真实 `persistent-world` 两分钟内 manifest revision 达 2117；checkpoint 里 661 条 `world.set` 每项 revision 都不同，约 50 个 creature 每秒 health 变化也各写一次 fsync。
- **原因**: `ReplicatedMapSyncCore` 把 encyclopedia 等进度基线每条发成独立 `WORLD_SET`；durable entity 初版每次字段变化直接 `Store.Apply`。单条 fsync 在几十实体×每秒下形成写放大。
- **修法**: progress/time 基线改 `WORLD_BATCH`（最多 256 条/包，服务端一个 worlddelta action 原子写，再逐条广播）；creature/fire/baseruntime/vehicle 的连续字段进入 2 秒 dirty 集合，以单 action 批量 flush；死亡/熄灭/拾取/掉落/私人状态仍立即落盘（commit `b9497fc`）。
- **依据**: `ReplicatedMapSyncCore.SendBatch`；`server/world_batch.go`；`durable_entity.go:applyDurableEntity/flushDirtyDurableLocked`。
- **验证**: 同一真实场景 revision 从 714/2117 降至约 129；700 条 progress 只占 1 个 action；`TestWorldBatchPersistsInOneRevision...`、`TestDurableVolatileFieldsCoalesceButFlushOnClose` 通过。

**P-86 测试服务器不是独立进程组，`killpg` 没杀到旧服务，restart E2E 出现假重启/端口占用** — ✅ 已修

- 日期: 2026-12-25
- 模块: 真实三进程 E2E 编排
- **症状**: `server-restart.log` 出现 `bind: address already in use`，reopen 实际仍连旧进程；manifest 仍有 2117 revision。停止 Python 时 `process.wait` 又超时。
- **原因**: `run_container_e2e.py` 启动 Go server 时未设 `start_new_session=True`，server PID 不是自己的 PGID，`os.killpg(pid)` 返回 ESRCH 被忽略；后续 `wait_port` 只验证“有东西可连”，没有验证新进程存活。
- **修法**: 所有 test server 都独立 session；stop 在 killpg 失败时回退 terminate/kill 并 wait；重启前等端口真正关闭，启动后检查 `process.poll()`；身份 E2E server 同样修复。
- **依据**: `tools/run_container_e2e.py:stop_process/wait_port_closed`；`tools/run_identity_e2e.py`。
- **验证**: 最新 `persistent-world` 的 `server-restart.log` 明确监听新端口，旧/新服务都记录“收到 terminated / 已安全停止”，reopen 通过。

**P-87 base-save 里的世界物品没有 materialized entity，首次拾取若直接 no-op 会跨重启复活** — ✅ 已修

- 日期: 2026-12-25
- 模块: worlditem tombstone / 资源采集
- **症状/风险**: 原资源来自 base save，`durableEntities` 中没有 `worlditem:<uid>`；旧 remove 逻辑在 current 不存在时返回“无变化”，所以拾取/打碎后不会留 tombstone，重进世界会从 base save 重新出现。
- **修法**: 首次 remove 也写 `Present=false` tombstone；tombstone 不可被延迟 drop/nearby loot 扫描复活。`Inventory.Pickup`、海虾号拾取、`BreakableResource.BreakIntoResources` 都把来源 UID 放入 worlditem lease 队列；打碎资源后延迟扫描附近新 Pickupable 并发布 `kind=resource`（commit `b9497fc`）。
- **依据**: `durable_entity.go:mergeDurableEntity`；`Plugin.WorldItems.cs`；`BreakableResourcePatch.cs`。
- **验证**: `TestRemovingBaseSaveWorldItemCreatesDurableTombstone`、`TestDurableBaselineNeverOverwritesAuthorityOrResurrectsTombstone`；真实 checkpoint 出现 `entity.worlditem`。

**P-88 不同玩家从同一 base save 继承相同个人物品 UID，造成跨角色复制装备** — ✅ 已修

- 日期: 2026-12-25
- 模块: 私人库存 baseline
- **症状**: host 和 guest 首次私人快照都含同一批 UID/装备，虽然各存 `playerstate:<identity>`，但物品身份在角色间重复；以后掉到共享世界时无法区分来源。
- **修法**: 仅首次无服务器私人状态时，对 Inventory/Equipment 每个 Pickupable 计算 `UUID = SHA256(identity + '\0' + oldUid)` 的前 16 字节并覆盖 `UniqueIdentifier.Id`；快捷栏继续绑定同一对象，随后发布 baseline。已有私人状态重连时直接恢复，不再次重键（commit `b9497fc`）。
- **依据**: `UnityPlayerStateWorld.RekeyPersonalItems`；`PlayerStateReplication.OnWorldRestoreComplete`。
- **验证**: 真实 `persistent-world` 报告 host/guest 个人 INV+EQUIP+QUICK 行交集为 0；guest 与 reopen 的库存、6 个装备槽和 5 个快捷栏逐行完全一致。

**P-89 四端同时恢复时 `Base.masks` 可为 null，结构化基地 apply 在真实 4-process 负载下 NRE** — ✅ 已修

- 日期: 2026-12-25
- 模块: `UnityBaseWorld.ApplyCells`
- **症状**: 双开测试未触发；四玩家 P1 时日志出现 `NullReferenceException ... UnityBaseWorld.ApplyCells`，两个基地快照均未应用，游戏暂时保留 base-save 原状所以表面没崩。
- **原因**: `Base.AllocateArrays` 不保证初始化 `masks`；Capture 已按可选处理，Apply 写 `b.masks[index]` 前只检查 index 没判 null。
- **修法**: `b.masks != null && index < b.masks.Length` 才写；修复后四端均恢复 69 base cell（commit `28779d3`）。
- **依据**: `src/BelowZeroMultiplayer/WorldState/UnityBaseWorld.cs:ApplyCells`。
- **验证**: 修复后真实四玩家日志无 base apply warning，phase1/reopen base geometry 一致。

**P-90 四玩家报告在不同结束时间采集，会把自然变化误判成状态分叉** — ✅ 测试/判定修正

- 日期: 2026-12-25
- 模块: P1 四玩家编排 / comparator
- **症状**: member2/3 还加载时 host/guest 已完成 settle/report；几分钟后 member2/3 触发 republish，容器和电池自然变化，报告却按同一时刻精确比较。reopen 电池从 `.9803/.7303` 自然充电到 `1.0/.8553` 也被误判 failure，但 checkpoint 401 证明恢复值正确。
- **原因**: 旧 driver 只等 ready-host/guest；真实 charge/运行状态随时间变化，跨分钟报告不能直接 equality。
- **修法**: `persistent-p1` 等四端 ready 后才统一 settle/action；容器/base 精确比较，电池比较拓扑并记录 charge drift。最终记录保留失败迭代和最终通过数据（commit `28779d3`）。
- **验证**: `docs/acceptance/p1-stress-final-20261225T054330Z.json` 为 0 error；phase1 drift 最大 `0.000021`，reopen 两个充电槽 drift `+0.0197/+0.125`，其余 0。

**P-91 行级故障代理把 `LEASE_RELEASE` 越过被延迟的 `CONT_MOVE`，或把孤立 mutation 挂到租约超时** — ✅ 测试代理修正

- 日期: 2026-12-25
- 模块: P1 网络故障注入
- **症状**: 并发机器人首轮全部收到 `lease container:...: player does not own` 或等待 `CONT_MOVE` 超时并重连；直接单连接却正常。后来乱序统计为 0，或只在连接结束时才放行被持有行。
- **原因**: 重排缓冲只在下一个“命中过滤类型且计数整除”的行到来时刷新；`LEASE_RELEASE` 等未命中控制行会直接越过 pending。之后又改成命中后立即持有、只等下一条匹配行，但孤立 `CONT_MOVE` 后面没有匹配行，最终在 8 秒后由客户端释放租约才触发 flush。
- **修法**: 命中计划外的控制行必须先 flush pending 再按原流顺序发送；重排等待改成基于 `select` 的有界时间（正式场景 0.35 秒），无后继匹配行时按时放行。新增“控制行必须排在被持有行之后”的回归单测（commit `47b6bb2`）。
- **依据**: `server/fault_proxy.py:_LinePump._forward/run`；`server/test_fault_proxy.py:test_nonmatching_control_line_flushes_held_matching_line`。
- **验证**: 正式 180 秒运行真实注入 549 对乱序、153 次丢行且 0 state write failure；重连后的物化容器全部一致。

**P-92 机器人申请短 lease 名，mutation 却按 `container:` scope 鉴权，导致并发长跑全部假拒绝** — ✅ 测试工具修正

- 日期: 2026-12-25
- 模块: P1 协议机器人
- **症状**: 4/16 机器人并发首轮 mutation 都记录 `lease container:bot-N-b: player does not own`，manifest revision 一直是 0；早先同步单客户端脚本使用正确的 `container:source` 所以可正常移动。
- **原因**: `BotRuntime` 申请和释放 `bot-N-a/b`，但服务端容器 reducer 的权威 lease key 是 `container:<uid>`；握手本身没有报错，日志又缺少 actor，表面上像并发释放。
- **修法**: 机器人统一申请/释放 `container:<uid>`；容器写失败日志补 actor。验收同时比较重启后的真实容器，不能只看“代理前后端行数”（commit `47b6bb2`）。
- **依据**: `tools/run_p1_bot_stress.py:BotRuntime._mutate`；`server-go/internal/server/server.go` 容器失败日志。
- **验证**: 同版本短跑和 180 秒正式长跑均确认 6,144 次 mutation，4 个 World 重启后 16 个物品各只存在一个副本。

**P-93 reopen 协调者在 prefab 重建未完成时发布全量容器快照，用 base-save 旧状态覆盖服务器 Delta** — ✅ 已修

- 日期: 2026-12-25
- 模块: 持久 World 恢复 / 无全量快照边界
- **症状**: 四端动作已写入 checkpoint；服务重启后单个新 Unity 进入 host 区域仍看不到迁移物品，最终 checkpoint 又回到旧物品列表。
- **原因**: `WORLD_RESTORE_END` 只表示恢复消息已应用；容器 prefab 重建和延迟 remove 仍可能继续多帧。`TryAnnounceInWorld` 恢复后 0.25 秒请求全量 baseline，协调者捕获的是尚未稳定的本地状态。
- **修法**: 持久 Session 只有 restore ready、`_spawning/_detachedItems` 清空并稳定 3 秒后 `CanAuthorWorldState` 才允许发布 snapshot；Core 的定时 publish 请求保留到条件满足。
- **依据**: `Plugin.Storage.cs:CanAuthorWorldState`；`Plugin.cs:MarkWorldRestoreComplete`；`UnityContainerWorld.HasPendingRestoreWork`。
- **验证**: `p1-spatial-passed-20261225T094638Z.json` 0 error；四端 checkpoint 正确，reopen 四次区域恢复全部通过。

**P-94 Unity `RemoveItem(bool)` 同时影响通知/销毁，测试搬运直接调用会制造 computed TAKE 和本地对象丢失** — ✅ 测试/适配器修正

- 日期: 2026-12-25
- 模块: 容器镜像 / 测试驱动
- **症状**: 四端本地搬运后 server MOVE 正确，但随后出现同 actor 对目标容器的 `CONT_TAKE`，或协调者全量快照缺少刚移动物品。
- **原因**: `RemoveItem(true)` 与 `RemoveItem(false)` 在通知和 GameObject 销毁上的组合不等于“真实玩家移动”；测试驱动依赖该回调，自动事件与显式 mutation 还可能双发。
- **修法**: 测试搬运在 `RunApplying` 内只迁移对象并显式排队 source TAKE / destination MOVE；远端 reconcile 先把对象摘除为 orphan，若目标 desired 接手则复用，否则延迟销毁；已重建/同步对象按实例和短 desired 窗口抑制 computed echo。
- **依据**: `UnityContainerWorld.MoveNearestAvailableItem/DetachWithoutDestroy/InstallInItemsContainer`；`ContainerReplication.MoveNearestAvailableItemForTest`。
- **验证**: 四 Unity checkpoint 四个目标容器均正确；协议级空间测试四端 `own=1/foreign=0`；reopen 四区全通过。

**P-95 直接反射写 `oxygenAvailable` 返回值仍不可靠，氧气恢复必须走游戏 `AddOxygen` 语义** — ✅ 已修

- 日期: 2026-12-25
- 模块: 私人状态 / OxygenManager
- **症状**: 测试动作试图把氧气设为 `90/225` 时，首个实现只反射写字段并返回失败；真实氧气管理还维护 cache/事件，不只是裸字段。
- **修法**: `SetOxygen` 优先调用 `OxygenManager.AddOxygen(delta)` 并用 `GetOxygenAvailable` 校验；字段写入仅作兜底，恢复也复用同一路径。
- **依据**: `UnityPlayerStateWorld.SetOxygen/ApplyVitals`。
- **验证**: 真实动作返回 `90/225`，guest/reopen 的 OXYGEN/RESPAWN payload 完全一致；角色在富氧环境自然回满的 drift 单独记录。

**P-96 Below Zero 的 AI 方法/字段可见性与原版 Subnautica 不同，字符串 patch 名和 BackingField 必须按 BZ 程序集核对** — ✅ 已修

- 日期: 2026-12-25
- 模块: Creature Simulation Ownership / Harmony adapter
- **症状**: 按原版示例用 `nameof(Creature.ChooseBestAction)` 编译时报方法不存在；`CreatureAction.creature`、`AggressiveWhenSeeTarget.creature` 不可直接访问，`LastTarget.target/targetLocked` 属性也只有 getter。
- **原因**: BZ 把这些成员做成非 public，属性值存放在 `<target>k__BackingField` / `<targetLocked>k__BackingField`；反射能列出不等于编译期可访问。
- **修法**: Harmony patch 名固定用真实 BZ 字符串；跨版本对象状态经 `AccessTools.Field` 缓存后读取，写回 LastTarget 使用 backing field；先用真实 `Assembly-CSharp.dll` 编译并在双 Unity 里跑通。
- **依据**: `WorldState/Patches/CreatureSimulationPatches.cs`；`WorldState/UnityCreatureSemantics.cs`。
- **验证**: 真实双 Unity `persistent-ai`：guest 7 只、host 40 只、无重复 owner；guest 7/7 有完整位姿和 B-lite 语义；重启后 reopen 48 只接管，0 error。

**P-97 `DurableEntityReplication.SendFields` 参数数组多分配 1 槽，所有动态实体增量末尾带空参数并被服务端静默丢弃** — ✅ 已修

- 日期: 2026-12-25
- 模块: durable entity 线协议 / 客户端发送
- **症状**: 客户端日志显示机器/动态字段已发送、lease 也 GRANTED，但服务端 reducer、journal 和另一客户端都看不到增量；host 一直保持旧状态。
- **原因**: 数组按 `3 + 2*fields` 分配，但 `type` 是 `SendWorldState` 的独立参数，不占数组槽；末尾 `null` 被编码成空 arg，服务端 `(len-2)%2` 校验拒绝。旧实机报告主要看到 baseline/本地 capture，掩盖了问题。
- **修法**: 改为 `2 + 2*fields`；新增 Unity host + 真实 Go + Python 协议观察者验收，要求观察者实际收到目标 `ENTITY_FIELDS`。
- **依据**: `WorldState/DurableEntityReplication.cs:SendFields`；`server-go/internal/server/durable_entity.go:handleEntityFields`。
- **验证**: 真实 host 启动 Pipe 配方，观察者在同一 World 收到 `recipe=515/in_progress=1/progress=0.005135804`；服务端 checkpoint 重启恢复仍为运行态并自然推进。

**P-98 机器运行抑制在持久恢复完成前生效，会卡住 Below Zero 的 `WorldOpen` 初始化** — ✅ 已修

- 日期: 2026-12-25
- 模块: base machine Harmony / world restore 生命周期
- **症状**: 后续真实双 Unity 机器测试中 guest 长时间停在 `WorldOpen`，CPU 活跃、无异常栈；单机 host 可恢复。
- **原因**: `FiltrationMachine.Update` / reactor `Update` 在加载阶段被 simulation owner 规则提前 prefix=false，而 prefab/场景初始化仍依赖原版 Update。
- **修法**: `CanRunNativeMachineAI` 在 `!IsWorldRestoreReady` 时返回 true；materialized restore 完成后才开始单 owner 准入。
- **依据**: `Plugin.Storage.cs:CanRunNativeMachineAI`；`BaseMachineSimulationPatches.cs`。
- **验证**: 修订后单 Unity host 在正常时间内恢复、执行 Pipe 制作并由协议观察者实时收到；不再阻塞加载初始化。

**P-99 连续真实 Unity 测试累积 232 个 `bzm_p<pid>_*` 临时存档（2.1GB），游戏注册扫描拖慢到分钟级** — ✅ 测试环境已修

- 日期: 2026-12-25
- 模块: 真实 Unity E2E 环境清理
- **症状**: 多轮后 host 可恢复，但后续 Unity 在 `WorldOpen` 原生加载阶段越来越慢；日志列出大量旧 `bzm_p*`。
- **原因**: 中断/失败迭代留下已退出 PID 的临时存档，测试器只清理本轮目录；Below Zero 启动时会注册全部槽。
- **修法**: 测试器 finally 仅删除名称为 `bzm_p<pid>_*` 且 `kill(pid,0)==ESRCH` 的目录；活 PID、普通 `slot*` 和玩家存档绝不动。
- **依据**: `tools/run_container_e2e.py:cleanup_stale_process_saves`。
- **验证**: 清理 232 个已退出 PID 目录 / 2.1GB；随后单 Unity host 恢复正常速度。

**P-100 无版本 HELLO 在旧服务端会被忽略多余参数，新客户端可能先拿到 playerId 后在复杂功能中随机失败** — ✅ 已修

- 日期: 2026-12-25
- 模块: 连接握手 / 协议兼容
- **症状/风险**: 新客户端连接旧服务端时，旧服务端可能忽略新增参数并照常 `WELCOME`，问题延后到某个 P2 消息才暴露；旧客户端缺版本时也没有明确拒绝。
- **修法**: 1.0 起 `HELLO` 第三参数必填版本；服务端匹配后才分配 playerId，并在 `WELCOME` 第四参数回传版本。不匹配发送 `PROTOCOL_REJECTED`。客户端同时校验服务端版本，拒绝后停止重连并在 UI 显示本地化原因。
- **依据**: `server-go/internal/server/server.go:handleHello`；`src/BelowZeroMultiplayer/Net.cs:HandleIncomingLine`；`LobbyUI.ShowProtocolRejected`。
- **验证**: `docs/acceptance/1.0-protocol-version-20261225T130117Z.json`：matching WELCOME version=1；missing/malformed → version_required；999 → version_mismatch；拒绝后无 WELCOME。

**P-101 逐 handler 的 `len(msg.Args)` 不一致，且 `ReadString('\n')` 没有帧上限，未知消息会被静默忽略** — ✅ 已修

- 日期: 2026-12-25
- 模块: 入站协议 / TCP-KCP 分帧
- **症状/风险**: 有的 handler 只检查最少参数，多余空参数可能被转发；有的完全没有上限；单条畸形超长行可让服务端无界分配；未知消息只在 verbose 下提示。
- **修法**: `internal/proto/schema.go` 成为全部入站类型单一事实源，dispatch/Raw 前统一校验；共享 `readBoundedLine` 为 TCP/KCP 设 512 KiB 帧上限；单参数 384 KiB，裸 UDP 1200 B；错误返回 `ERROR protocol_invalid`；新增 `docs/18-通信协议与边界.md`。
- **依据**: `server-go/internal/proto/schema.go`；`server-go/internal/transport/line.go`；`server-go/internal/server/server.go:dispatch/HandleRaw`。
- **验证**: schema 测试遍历全部入站类型的最小值、缺参、多参、必填空值和超长参数；真实 Go 进程测试输出见 `docs/acceptance/1.0-protocol-schema-20261225T132221Z.json`。

**P-102 `ERROR` 携带自由英文句子，客户端靠精确/前缀字符串翻译，新增措辞就会退化成英文或漏提示** — ✅ 已修

- 日期: 2026-12-25
- 模块: 错误响应 / 客户端本地化
- **症状/风险**: room 和 save 错误直接发送英文句子；动态字符串依赖 `Loc.Server` 前后缀规则，任何改写都会失去中文提示。World 错误目录也缺少部分 P2 code。
- **修法**: 服务端 `ERROR <code> [detail...]`；房间错误经 `roomErrorCode`，存档和协议使用 `proto/errors.go` 常量；客户端 `Loc.ServerError` 按 code 本地化，`WorldErrorText` 补齐 entity/base/topology/machine/storage code。
- **依据**: `server-go/internal/proto/errors.go`；`Loc.ServerError`；`docs/19-错误码与恢复提示.md`。
- **验证**: 真实 Go 进程输出 `room_max_players_range`、`room_not_found missing-room`、`room_not_joined`、`save_too_large`；见 `docs/acceptance/1.0-error-codes-20261225T133632Z.json`，Release 构建 0 警告。

**P-103 simulation handler 把只读和未入会话都折叠成 `invalid_request`，基线/私人状态在无会话时静默返回** — ✅ 已修

- 日期: 2026-12-25
- 模块: 新写入口授权 / 只读与踢出
- **症状/风险**: `simulationActor` 只返回 bool，只读成员尝试 claim 得到 `invalid_request` 而非 `read_only`；被踢后 `c.Room=nil` 的 baseline/私人状态直接无响应，客户端无法判断是丢包还是拒绝。
- **修法**: `sessionActor` 返回完整 session 的 identity 和稳定拒绝 code；只读在 B2/machine claim 返回 `read_only`，被踢/未入 World 返回 `not_in_session`；private/baseline/base delta 在无会话时发 `WORLD_ERROR ... not_in_session`，实体写统一走 requireLease。
- **依据**: `world_leases.go:sessionActor`；`world_simulation.go`；`player_state.go`；`durable_entity.go`。
- **验证**: 真实进程 `world_members_e2e.py` 通过：只读 topology/private/lease/sim 全拒绝；被踢后 sim claim=`not_in_session`；重启后角色持久且 admin 写正常。

**P-104 worldsim 只按 identity 授权/释放，旧连接可操作新连接 owner；Renew 后的 epoch 未进入高水位** — ✅ 已修

- 日期: 2026-12-25
- 模块: Simulation Ownership registry
- **症状/风险**: 同 identity 重连后旧连接用同一 holder 仍能 authorize/renew/release；旧连接清理也可能释放新连接 owner。释放后 epoch 从 1 重来，随机模型还发现 Renew 只改当前值、下一次 acquire 会回退到较低 epoch。
- **修法**: `Authorize`、`Renew`、`Release`、`ReleaseHolder` 都要求当前 playerID；同一 identity 新 playerID acquire 会递增 epoch，旧连接返回 `ErrNoOwner`。Registry 保存每实体 epoch 高水位，acquire/exclusive/renew 全部经 `nextEpochLocked`。
- **依据**: `server-go/internal/worldsim/registry.go`；`world_leases.go:sessionActor`；`world_simulation.go`。
- **验证**: 10 个 `-race` 测试通过，包含 3,000 步随机操作与参考模型逐步比较、12 goroutine 并发；数据见 `docs/acceptance/1.0-worldsim-invariants-20261225T134048Z.json`。

**P-105 topology 编码器只限制原始 32 KiB，不限制 base64 后 32 KiB，可能生成自己的 parser 会拒绝的快照** — ✅ 已修

- 日期: 2026-12-25
- 模块: SeaTruck topology 跨语言 codec
- **症状/风险**: 100 个合法 128 字符 UID 的原始规范文本低于 32 KiB，编码后超过 32 KiB；Go/C# Encode 仍返回字符串，但重新 Parse 因编码长度上限失败，破坏 canonical round-trip。
- **修法**: Go `encode` 与 C# `TryEncode` 在 base64 后再次检查 `MaxEncodedSize`；增加大 UID 状态拒绝测试、Go snapshot/delta fuzz 和非法图服务端矩阵。
- **依据**: `server-go/internal/seatrucktopology/topology.go:encode`；`SeaTruckTopology.TryEncode`。
- **验证**: snapshot fuzz 3 秒 670,993 次、delta fuzz 3 秒 354,109 次无失败；服务端 5 类非法图及超限 payload 全部拒绝且 revision=0；见 `docs/acceptance/1.0-seatruck-topology-fuzz-20261225T134500Z.json`。

**P-106 World prepare 只枚举早期五种 entity kind，新增 basemachine/seatrucktopology 在重启后不会回到权威内存表** — ✅ 已修

- 日期: 2026-12-25
- 模块: 持久 World 恢复 / durable entity registry
- **症状/风险**: journal 和 checkpoint 中有完整 P2 durable wrapper，但 prepare 的局部 switch 只解码 fire/creature/baseruntime/vehicle/worlditem；重启恢复和后续合并可能丢掉机器或拓扑的最新权威状态。
- **修法**: prepare 改为按 journal `value.Kind` 的 `entity.` 前缀加载全部 wrapper，由 `decodePersistedDurableEntity` 统一验证 kind/UID/field/value；不再维护与领域 schema 分离的恢复白名单。
- **依据**: `server-go/internal/server/world_persistence.go:prepare`；`durable_entity.go:decodePersistedDurableEntity`。
- **验证**: `TestRestartLoadsExtendedDurableKindsIntoAuthorityMap`；真实 `world_restart_e2e.py` 恢复 basemachine、seatrucktopology 等动态实体，revision 22。

**P-107 checkpoint/private schema 看似严格，但 envelope 未拒绝尾随 JSON，player fingerprint 只检查非空** — ✅ 已修

- 日期: 2026-12-25
- 模块: checkpoint / player_state 持久化读取
- **症状/风险**: checkpoint decoder 只解第一个 envelope，后面再跟任意 JSON 仍被当合法；player_state wrapper 的 fingerprint 即使全错也接受，完整性字段退化成装饰。
- **修法**: envelope 解码后再次 Decode 并要求 `io.EOF`； player_state 解码后重算 payload SHA-256，与 fingerprint 精确比较，不一致拒绝 World 打开。
- **依据**: `server-go/internal/worlddelta/store.go:loadCheckpoint`；`server-go/internal/server/player_state.go:decodePersistedPlayerState`。
- **验证**: `TestJournalAndCheckpointRejectFutureVersionsAndUnknownFields` 覆盖 checkpoint 尾随 envelope；`TestPlayerStateSchemaWrapperAcceptsLegacyV1AndRejectsUnknownOrFuture` 覆盖错误 fingerprint；三层 104 个 race 测试通过。

**P-108 worldlease 只按 identity 持有且用全局 ReleaseHolder，旧连接能撤新连接 lease、一次退房可清到别的 World** — ✅ 已修

- 日期: 2026-12-25
- 模块: 资源/SeaTruck 拓扑 lease 生命周期
- **症状/风险**: 同 identity 重连后，旧连接既可通过 acquire/renew/release 操作新 lease，也可在延迟断线清理中按 identity 全局删除；同一身份同时参与两个 World 时还会被跨 scope 误清。
- **修法**: `worldlease.Lease` 保存 `PlayerID`，Authorize/Renew/Release 必须匹配；Acquire 用每实体/身份高水位拒绝旧连接重新取得。拆分为 `ReleaseHolderScope(world, identity, playerID)` 与管理员 `ReleaseIdentityScope(world, identity)`；`ReleaseScope` 同时清高水位。
- **依据**: `server-go/internal/worldlease/registry.go`；`server-go/internal/server/world_cleanup.go`。
- **验证**: `TestStaleConnectionCannotOperateReconnectedLease`、`TestReleaseHolderScopeIsWorldAndConnectionScoped`、`TestStaleCleanupCannotRevokeReconnectedConnection`；110 个 race 测试通过。

**P-109 只读不撤 simulation，踢出先撤资源 lease；关世界/停机的 simulation 清理晚于确认或 checkpoint** — ✅ 已修

- 日期: 2026-12-25
- 模块: 退出路径 / lease-sim-topology 清理顺序
- **症状/风险**: 只读成员无法续租 sim，但旧 owner 要等 TTL 才消失；踢出先清 lease 再清独立 sim，存在混合清理窗口；关世界先发语义确认再清 sim；停机先 checkpoint 再清 sim，不符合“先撤销模拟权”的规则。
- **修法**: 新建 `world_cleanup.go` 三个统一入口，固定 sim → resource/拓扑 lease；leaveRoom 走 client scope，kick/readonly 走 identity scope，close/shutdown/fallback 走 World scope。成员/World 持久状态先更新，再撤销权限并广播；`WORLD_CLOSED` 和 checkpoint 都在 scope 清理之后。
- **依据**: `server-go/internal/server/world_cleanup.go`；`server.go:handleWorldClose/leaveRoom`；`server_lifecycle.go:Shutdown`；`world_members.go`。
- **验证**: 7 个生命周期单测 + 真实 TCP `world_lifecycle_e2e.py`：0.647 秒完成只读、踢出、交接、关世界、SIGTERM、重启，0 server 行为失败。

**P-110 测试驱动虽默认关闭，却和全部 `BZM_E2E_*`/文件日志/测试钩子一起编进普通 Release DLL** — ✅ 已修

- 日期: 2026-12-25
- 模块: 插件构建 / E2E 测试钩子
- **症状/风险**: 普通发布包只要进程环境误设 `BZM_E2E_ROLE+DIR` 就会启用自动建房、瞬移、lease 注入和结果文件写入；测试日志路径、driver 类型和大量 `ForTest` 方法也污染 Release 元数据。Core 身份解析还内置 `ExplicitTestOverride` 分支。
- **修法**: `BzmE2E` 独立构建属性；E2E 输出到 `bin/E2E` 并由所有 Unity 启动器统一调用。driver 文件生产不编译，其他测试覆盖/操作/计数/日志块用 `#if BZM_E2E`；Core override 同符号编译，普通插件链接源码时不含该分支。新增双 flavour 自动二进制/源码审计。
- **依据**: `BelowZeroMultiplayer.csproj`；`tools/plugin_build.py`；`tools/audit_release_surface.py`；`WorldStateTestDriver.cs`；`Plugin.cs`/`Plugin.Storage.cs`。
- **验证**: 两轮严格 Release 0/0；生产 DLL 557,056 B，11 类禁止测试 token 命中 0，E2E DLL 589,824 B 测试入口完整；数据见 `docs/acceptance/1.0-release-surface-20261225T140602Z.json`。

**P-111 `FiltrationMachine.Update` 目标不存在，单个错误 Harmony attribute 让整个 PatchAll 失败且插件继续联网** — ✅ 已修，GAM-01 真实场景待完成

- 日期: 2026-12-25
- 模块: Harmony 注册 / 基地机器与生物模拟门控
- **症状/风险**: 真实攻击 E2E 启动日志出现 `AccessTools.DeclaredMethod: Could not find method for type FiltrationMachine and name Update` 与 `BZM: Harmony 挂载失败`；游戏随后仍正常建房，测试若不查启动日志会误以为行为门控生效。程序集实际方法为 `UpdateFiltering`。
- **修法**: 目标改为 `FiltrationMachine.UpdateFiltering`；GAM-01 E2E 必须确认 `BZM: Harmony Trigger 钩子已挂` 且无 `Patching exception`。
- **依据**: `BaseMachineSimulationPatches.cs:FiltrationMachineSimulationPatch`；真实 `bepinex-host.log`。
- **验证**: 修订后真实 host 日志确认挂载成功；攻击场景因 guest 加载慢在 ready 前主动中止，最终 GAM-01 伤害/声音数据尚未完成。

**P-112 统一 schema 按旧注释把 `RESPAWN` 写为 3 参数，但客户端已发布 `hasBed` 第四参数** — ✅ 已修

- 日期: 2026-12-25
- 模块: 统一入站协议 schema / 复活点转发
- **症状**: 真实双 Unity 中服务端每秒拒绝 `RESPAWN has 4, want 3`，host 的 `hasBed` 复活点广播无法到达远端；通用 schema 测试只按 shape 自己构造参数，因此没有发现生产线形与表不一致。
- **原因**: 客户端自 `71555e5` 已发送 `x/y/z/hasBed`，统一 schema 依据更早的三参数注释写成了 `exactArgs(3)`。
- **修法**: 改为 `exactArgs(4)`，同步 `message.go` 注释和协议表；新增 `TestRespawnSchemaMatchesPublishedHasBedFlag`，正向接受生产四参数并拒绝旧三参数。
- **依据**: `server-go/internal/proto/schema.go:122`；`server-go/internal/proto/schema_test.go:143`；`src/BelowZeroMultiplayer/Plugin.cs:795`。
- **验证**: `go test -race ./internal/proto`；修复后真实 Go/双 Unity 重跑服务端不再出现 `RESPAWN` 拒绝，失败报告见 `docs/acceptance/1.0-creature-attack-failed-guest-worldopen-20261225T151800Z.json`。guest 仍卡在原版 `WorldOpen`，该失败不能归因于本协议修复。

**P-113 机器门控只在 restore ready 后才开始抑制，仍会覆盖 restore 后到 `INWORLD/WaitScreen` 结束前的原版初始化** — ✅ 代码已修，真实 GAM-01 待验证

- 日期: 2026-12-25
- 模块: base machine Harmony / WorldOpen 生命周期
- **症状/风险**: `IsWorldRestoreReady` 已为真、但客户端尚未发出 `INWORLD` 或仍处于 `WaitScreen` 时，非 owner 的机器原生 `Update` 会被抑制；Unity 在这个窗口仍可能依赖 `UpdateFiltering/Update/CrafterLogic.Update` 完成初始化。
- **原因**: P-98 只把门控从“会话已建立”推迟到“物化恢复完成”，没有覆盖恢复完成后的剩余加载窗口。
- **修法**: 新增 `IsWorldGameplayReady = restoreReady && inWorldAnnounced && !WaitScreen.IsWaiting`，机器原生更新只在 gameplay ready 后受 simulation ownership 约束；E2E 就绪判定复用同一事实来源，并写逐项 `wait-<role>.txt` 诊断。
- **依据**: `src/BelowZeroMultiplayer/Plugin.Storage.cs:92`、`Plugin.Storage.cs:128`、`Plugin.Storage.cs:435`；`WorldStateTestDriver.cs:263`。
- **验证**: `TreatWarningsAsErrors` 双 flavour 均 0/0，生产/E2E 发布面审计通过。真实双 Unity 最新运行在 guest 原生 `WorldOpen`、`restore=0` 时即阻塞，尚未走到本修复分支；因此只记为代码修复，不宣称 GAM-01 已通过。
