# BZM 交接（新会话先从这读）

## 位置
- 仓库 ~/Desktop/below-zero-multiplayer（最新 commit 3dfaa94）
- 客户端 C#: src/BelowZeroMultiplayer/ (BepInEx 5, net472; dotnet build -c Release)
- 服务端 Go: server-go/ (GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build -o /tmp/bzm-server-linux ./cmd/bzm-server)
- 云服务器 8.148.11.139:7888 (ssh root 可用); systemd 服务 bzm-server; 程序 /opt/bzm/bzm-server
  更新服务端: ssh ... systemctl stop bzm-server → scp → systemctl start
- 玩家配置 BepInEx/config/com.jiangchengeee.bzm.cfg (ServerHost/ServerPort)
- 部署 DLL: cp src/BelowZeroMultiplayer/bin/Release/BelowZeroMultiplayer.dll → 游戏 BepInEx/plugins/
- 游戏目录 ~/Library/Application Support/Steam/steamapps/common/SubnauticaZero/
- 日志: 该目录 BepInEx/LogOutput.log（两个实例共写一个文件，会混）
- shell 有 GIT_CONFIG_VALUE_*/GIT_CONFIG_COUNT 污染 → git/go build 前 unset 它们

## 测试操作
- 窗口模式启动: ./run_bepinex.sh -screen-width 960 -screen-height 600 -screen-fullscreen 0 &
- /tmp/axplace2.swift 左右摆窗口(屏幕1470x956); /tmp/axfocus.swift left|right 激活窗口(鼠标被游戏锁)
  （思路: CoreGraphics 列窗口 → AXUIElement 设 position; NSRunningApplication.activate）
- 流程: 左房主 Ctrl+R→创建房间→选存档 slot0000→进游戏; 右窗口 Ctrl+R→大厅→加入→下载→进游戏
- F9 = 游戏内截图 /tmp/bzm_shot.png
- 假玩家: python3 server/fake_player.py 8.148.11.139 7888 <房间ID> 假玩家 (自动绕真人转 带 yaw)

## 已完成
- 位置+朝向同步(30Hz, 插值 66ms)、房间系统、存档传输/自动进游戏/保存到本地
- 玩家模型(克隆 Player.main/body)、游泳动画、ANIM 参数同步、手持道具模型跟随

## 关键机制
- ANIM: 每33ms 对比 Animator 参数(Float/Int/Bool, 跳过 Trigger)→变了发 ANIM name=value; 每2秒全量重发
  (否则 OnSceneLoaded 清 _remotePlayers 后状态残缺)
- HAND: Inventory.main.quickSlots.heldItem 的 TechType → CraftData.InstantiateFromPrefabAsync
  → PlugIntoSocket 到克隆 attach1 socket → 必须 Destroy Rigidbody/Collider/所有 MonoBehaviour
  (否则 Pickupable 把模型挂回 CellRoot=留在原地)
- ANIMTRIG: Harmony 钩 Animator.SetTrigger(string/int) → 转发 (挥刀仍无效)
- 克隆保留: Transform/Renderer/MeshFilter/Animator + ArmsController/AimIK/AimIK2/FullBodyBipedIK (试验A)
- RestoreRemoteHead: staticHead/riggedHead 被游戏藏 → 重开 + shadowCastingMode=On
- FindBodyAnimator: 找带 move_speed 参数的 Animator (有多个)
- 朝向右取 MainCameraControl.main.rotationX (不是 Player.transform.eulerAngles.y)
- OnSceneLoaded: Destroy 球再清 _remotePlayers; 切场景还要清 _pendingAnim/_pendingHand
- 远程玩家 yaw 存 Snapshot 里, Mathf.LerpAngle 插值

## 未解决
1. 挥刀/用道具(右键)没动作: ANIMTRIG 无效。下一步: 比较两边 GetCurrentAnimatorClipInfo(0) 当前 clip;
   看挥刀时 using_tool/using_tool_alt 是否真的变(ADIAG 5s采样会漏)
2. 切换道具中间态要取消 (双手拿匕首/单手拿推进器 的过渡)
3. L2 世界同步没做; 载具没同步 → 穿模过海蛟号
4. 同 Steam 账号双开 → 名字相同、共用 SavedGames/日志

## 诊断日志(grep LogOutput.log)
- BZM-DIAG: 5s pid/myId/inRoom/收到POS数/球数
- BZM-ADIAG: local/remote 的 uw truck htool utool hknife ms; HM{parent hmpos gopos sockpos}
- BZM-ANIM 参数[330]; BZM: 收到 id= 的 ANIM 参数 N 个; BZM: 手持模型 ... 父节点=
