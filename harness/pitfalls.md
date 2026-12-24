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
