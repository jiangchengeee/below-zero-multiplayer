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
