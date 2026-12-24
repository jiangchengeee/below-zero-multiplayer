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

**D-03 服务器地址放 BepInEx 配置**
`BepInEx/config/com.jiangchengeee.bzm.cfg` 的 `[网络] ServerHost/ServerPort`（默认 8.148.11.139:7888）。
想连本机改 127.0.0.1。不要写死在代码里。

**D-04 传输层抽象 → KCP + 裸 UDP（docs/10-KCP精简架构方案.md）**
约定：可靠（KCP）：房间/聊天/存档/一次性事件（ANIMTRIG）；
不可靠（裸 UDP，seq 去旧包、不重传）：POS/ANIM/HAND（状态，丢了等下一包；ANIM 有 2 秒全量兜底）。
细节参考 docs/10 + KCP 规则（见 CHANGELOG 引用的那条提示词）。

**D-05 权威模型演进：房主权威（docs/11）→ 分散玩家/空间分区（docs/12）→ 服务器持久世界（docs/13-15）**
现在代码走的是持久世界：WorldRecord/状态机/revision、worldstore、worlddelta、worldlease（已完成核心未接协议）、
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
**

**D-11 出生流程 = `Plugin.Spawn.cs` 状态机（partial Plugin）**
规则：① 房主 RESPAWN 新鲜(5s) → `MovePlayerToRespawnPoint` ② 否则房主在海蛟号里 → 车旁安全点/出口 ③ 否则 → 房主旁边 1.2m。
删掉：5s 延迟、hasBed、已在 interior 跳过/重套、TryHostRescue、LogBedDiagOnce（都是临时补丁）。`Plugin` 改成 `partial`。

**D-12 载具状态：VEHH + ENT driving 位**
`VEHH <uid> <hFrac> <pFrac>`（每秒，`_localPilotedUids`）→ 服务端同房间转发带 pid → 接收端改 LiveMixin / relay / EnergyInterface / energyMixin。
`ENT` 第 10 个参数 `driving 0/1` → `EntTrack.OwnerDriving` → `IsDrivenByOther` 要求它（房主停车续发位置不能算“在开”）。

**D-13 进世界提示用 `INWORLD`**：客户端加载完+出生完才发；房主发的 INWORLD 不弹 Toast。
**D-14 上传延后到读档完成**：`_pendingUploadSlot` → `LobbyUI.Update` 等 `Player.main!=null && !WaitScreen.IsWaiting` 再 `StartUpload`。
**D-15 诊断：`Diag()` 写每进程文件 + 关键节点（出生判定/队友出生）带毫秒时间戳。**
