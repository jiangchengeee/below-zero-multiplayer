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
