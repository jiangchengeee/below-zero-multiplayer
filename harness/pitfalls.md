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
