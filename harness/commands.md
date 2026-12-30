# 验证与发布命令

## 验证矩阵

命令从仓库根目录执行，多类改动取并集。先跑能复现问题的最小用例，生产行为改动提交前再跑完整本地基线。每个命令单独核对退出码与断言，不能用最后一条的成功覆盖前面的失败。

| 变更 | 验证范围 |
|---|---|
| 仅文档或 harness | 规则检查。改检查器时同时用正常和故意损坏的临时样本验证 |
| 服务端持久化、协议、权限 | 本地基线 + 协议、权限与重启。加入本次拒绝/失败路径测试，核对重启后权威值 |
| 客户端或影响客户端的同步行为 | 本地基线 + 真实 Unity 对应场景。涉及线上消息再跑协议回归 |
| 租约、换主、局部恢复 | 上述两行 + 下方同步专项。覆盖正常与失败路径，保留双方及服务端证据 |
| UI、启动、存档 | 本地基线 + 对应实机入口。UI 做真实点击与截图，开档核对运行前后槽位 |
| 发布候选 | 全部相关验证 + 公网验收 + [执行计划](../docs/15-持久世界开工执行计划.md)的发布门槛。触及平台特性时在对应平台复测 |

### 规则检查

```bash
python3 harness/check.py
git diff --check
```

## 提交前本地基线

```bash
(cd server-go && go test -race -count=1 ./... && go vet ./...)
dotnet build src/BelowZeroMultiplayer/BelowZeroMultiplayer.csproj \
  -c Release -p:TreatWarningsAsErrors=true -p:BzmE2E=false
dotnet test tests/WorldSync.Core.Tests/WorldSync.Core.Tests.csproj -c Release
python3 -m unittest discover -s server -p 'test_*.py' -v
python3 -m unittest discover -s tools -p 'test_*.py' -v
python3 server/world_restart_e2e.py
python3 server/world_reconnect_e2e.py
python3 server/world_concurrency_e2e.py
python3 server/world_active_set_p2_e2e.py
python3 server/world_load_e2e.py --duration 20
python3 tools/audit_release_surface.py
```

`audit_release_surface.py` 会严格构建生产与 E2E 两个 flavour，并检查生产 DLL 不包含测试入口、环境覆盖、ForTest 方法或测试日志。

## 协议、权限与重启

```bash
python3 server/protocol_version_e2e.py
python3 server/protocol_schema_e2e.py
python3 server/world_lifecycle_e2e.py
python3 server/world_members_e2e.py
python3 server/world_spatial_e2e.py
```

- `protocol_version_e2e.py`：匹配、缺版本、畸形、不匹配，以及拒绝后不得收到 `WELCOME`。
- `protocol_schema_e2e.py`：缺参、未知消息、奇偶字段和超限帧。
- `world_lifecycle_e2e.py`：踢出、权限撤销、普通成员重取、交接、关世界、SIGTERM 与重启后的权限清理。
- `world_members_e2e.py`：公开/私有可见性、完整 UID 搜索、直接/申请加入、房主批准/拒绝/踢出及重启持久化。
- `world_restart_e2e.py`：真实 Go 进程关闭、重启和 revision/checkpoint/materialized 恢复。
- `world_reconnect_e2e.py`：同一 identity 立即重连时，P2 owner 撤销、私人状态与模拟/拓扑/机器状态恢复。
- `world_spatial_e2e.py`：空间激活与恢复范围。

本地长跑在持久化、网络调度改动与发布候选时执行。100 轮重启检查磁盘增长，故障压测检查最终一致性。

```bash
python3 server/world_cycle_e2e.py --cycles 100
python3 server/world_fault_e2e.py
python3 server/world_load_e2e.py --duration 1200 --faults
(cd server-go && go test -race ./internal/server -run '^TestKCPFaultCoverageForP2State$' -count=1 -v)
```

## 同步专项

**先跑本地定向用例**，确认输出里有测试实际执行。新增场景另加用例，既有测试通过不代表覆盖待修路径。

```bash
(cd server-go && go test -race -count=1 ./internal/worldlease ./internal/worldsim)
(cd server-go && go test -race -count=1 ./internal/server -run 'Lease|Simulation|Creature|Durable|StaleCleanup' -v)
```

**真实 Unity** 先读下方运行约束。下面两项分别测容器冲突和主动触发的重复请求，默认 TCP，涉及可靠通道时再加 `--transport kcp` 复测。

```bash
python3 tools/run_container_e2e.py --scenario persistent-conflict --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-resync-storm --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-seatruck-ride --transport kcp --settle 4 --after-action 5 --timeout 900
```

- `persistent-conflict` 要求真实拒绝、两端和 reopen 一致。脚本逐 UID 核对 guest 的局部请求与响应，要求全量恢复只有首次进场。其他队列的独立性仍需另测。
- `persistent-seatruck-ride` 走原版驾驶入口，两端轮流驾驶并离座。脚本控制每程 64 米和 20 度转向，核对乘客相对位移 ≤ 0.5 米、车内状态、远程模型和驾驶标记。重启验证玩家仍在同一主舱，位置误差 ≤ 0.5 米、转角误差 ≤ 2 度。保留 `ride-*-report-*.txt`、`ride-parked.txt`、`ride-reopen.txt`。这不覆盖实际操舵、碰撞和走动。
  - 客机读档期间房主先驾驶 64 米。客机进入世界后、任何测试脚本主动进车前，核对同车、复活点距离 ≤ 2 米和水下状态。保留 `late-*.txt`。
  - 加 `--inject-stale-cabin` 复测读档错位。测试专用客户端在世界恢复后把玩家移回 64 米外，保留舱内状态。要求 `stale-cabin.txt` 存在、出生保护实际拦截移动且下落速度 ≤ 0.5 米/秒，上述出生检查仍通过。
  - 加 `--native-ride` 以原版游戏移动输入执行两程驾驶，保留加载期间的 64 米预先移动。房主获准驾驶后、第一帧位姿采样前强制执行一次权限维护，检查日志 `grant survived maintenance before sample`，不得失去驾驶权。两端各自驾驶至少 5 米，乘客行驶中走动 0.2–4 米，垂直偏移 ≤ 0.75 米，出舱应切换游泳并经舱口重新入车。再次出舱后调用原版复活定位（不触发死亡掉物），一秒后距本车复活点 ≤ 2 米。记录 `native-exit.txt`、`native-reentry.txt`、`native-respawn.txt` 与各程报告。计时从同机进程注入输入到车辆移动 5 厘米，不代表物理按键到显示器的延迟。
  - 可加 `--ride-seconds 12` 延长每程输入（范围 4–30 秒，默认 4）。超过 4 秒时通过游戏输入维持起始深度。KCP 同机运行在 `summary.json` 的 `motion_latency` 中按发送端、序号配对，分别记录发送到接收、主线程等待、发送到进入位姿处理的 P50、P95 和最大值。只统计成功配对的样本，不能用来计算丢包率或屏幕延迟。
  - `--native-ride --ride-seconds 30 --return-leg --ride-rounds 2` 测四程连续换驾。每轮房主前进、客机倒车，按轮次隔离起步与停车信号，四程须留下八份报告。累计航程不能作为单向跨区距离。
  - 新造车的直行路线另有 `--tilt-exit`，要求本地双端、每程 30 秒且第二程向前。必须在后舱连接且未受攻击时复现原版无法站立的倾角，未复现计失败。要求乘客保持舱内，客机离座入水，双方收到正确空间位置和驾驶标记，重开后客机仍在车旁水中，重开前后两份检查点中客机的 `CABIN_EXIT` 与同车复活点必须同时存在。结合两端各三帧 `tilt-*.png`、远端模型视图 `tilt-peer-*.png` 和停车报告检查，模型单独渲染仅验证姿势。普通留舱用例维持原断言。
  - `--native-ride --ride-seconds 30 --return-leg` 让客机第二程倒车，双端核对沿起始反方向移动至少 5 米。默认两程都向前。若驾驶员离座进水，先看 `ride-guest-before-exit.txt` 或 `ride-host-before-exit.txt` 的可站立状态、后舱连接、攻击标记和角度。报告里的 `visible` 只统计同舱角色，`visibleOutside` 单独记录附近处于舱外且位置匹配的活动角色对象。留舱验收仍要求两人都在舱内。
  - `(cd server-go && go test -count=1 -v -run 'Test(LateCreatureBurst|LoadedSeaTruckHandoffs|KCPMotionUnderLoad|MotionCoalescesOnlyCompleteSamples)$' ./internal/server)` 检查 240 个生物的空闲落盘、20 次换驾及停车恢复、回环 KCP 授权与裸数据报耗时。比较授权 P95 与 100 毫秒、同机 Unity 位姿处理 P95 与 120 毫秒的目标，保留原始日志。
- 本地 `persistent-handoff` 从终止房主开始计时，25 秒内必须看到客机接管，并核对服务端交接日志。加 `--interrupt-snapshot` 时须先观察到容器和电池两类操作暂存，再断开房主，核对客机与重开后的目标物品及电量。
  - 在上述快照中断场景加 `--handoff-loot`，双端先争抢一块测试生成的钛。加 `--handoff-loot guest-lease` 可让客机预先取得拾取权限。两种模式都要核对双方确实发起拾取、接管和重开时客机的背包数量，以及两份服务端检查点中同一物品只归属一个背包、地面和容器没有副本。仅限本地服正常停服重启。
  - 在此基础上加 `--third-picker` 可让第三个真实游戏进程加入。房主、客机依次加载完成后再启动第三端，三个身份都观察到同一物品才开始拾取。需要三份实际拾取记录，换主后两名幸存者背包数量须与服务端归属相符。第三端用独立匿名身份，重开复用第一名客机身份。
- `persistent-resync-storm` 是合并测试，guest 的 requested、sent、completed 各 1，suppressed ≥ 199。它无法证明正常游玩时没有周期性重同步。
- 需另测 A 超时而 B 继续、迟到授权与重申请、换主后旧写入、拒绝后相同值再发、拾取与转移失败、关闭时落盘失败。每项断言服务器状态、观察者状态、是否误触发全量恢复，必要时重启回读。未实现的用例标为未验证。
- 本轮真实 Unity 最小组合另含 `persistent-world`、`persistent-playerstate`、`persistent-ai`、`persistent-seatruck`。换主加 `persistent-handoff`，驾驶和拓扑加 `persistent-vehicle-entry`、`persistent-seatruck-passenger`。

**现场取证**。每轮使用独立目录，记录提交号、工作树差异、DLL 和服务端哈希、传输、World、时间和测试动作。客户端按 PID、角色、playerID、连接区分，身份脱敏。对齐实体 UID、请求 ID、资源持有人、模拟 owner、错误码和恢复原因。每 10 秒汇总帧率、CPU、队列深度、应用数量、拒绝/超时及恢复计数，KCP 另记 RTT 和重传。未取得的指标标缺失，禁止混用共享日志推断单端行为。测试文件日志限 E2E，正式客户端按[日志隔离约束](../docs/22-测试钩子与发布构建隔离.md)采集。

## 客户端构建

```bash
python3 tools/plugin_build.py
python3 tools/plugin_build.py --e2e
python3 tools/audit_release_surface.py
```

生产产物：

```bash
cp src/BelowZeroMultiplayer/bin/Release/BelowZeroMultiplayer.dll \
  "$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero/BepInEx/plugins/"
```

E2E 产物只用于测试器，不能用测试 DLL 覆盖生产发布 DLL。

## UI 自动点击与截图

`UiClickTestDriver` 只在显式 E2E 构建中存在，使用真实 `GraphicRaycaster` 确认按钮未被遮挡，再触发原生 UGUI 点击。常用环境变量：

```bash
BZM_E2E_UI_SCRIPT='open;wait_button:创建房间;check_layout;click:我的房间;wait_text:我创建的;check_layout;close'
BZM_E2E_UI_REPORT=/tmp/bzm-ui-click.json
BZM_E2E_UI_TIMEOUT=30
```

- 步骤还包括 `screenshot:/绝对路径.png`、`wait_seconds:N`、`input:占位文字|值`、`wait_input:占位文字`、`wait_main_menu` 和 `click_contains:按钮子串`。
- 游戏内房间页用 `BZM_UI_PREVIEW=room` 打开，不再执行 `open`；正式 DLL 不读取这些变量。
- 截图前确认原版开始菜单与开场警告已隐藏，关闭后再确认原版提示恢复。

## 真实 Unity 回归

- 测试器会临时安装 E2E 插件并启动游戏。先确认无其他实例和用户操作，记录插件、存档及进程基线。保护全部已有槽位、`saved_DA4F` 与 `options`，清理范围遵循[硬规则 15、29](hard-rules.md)。
- 同机 Mac 使用独立身份，先房主进世界再启动客机。动作前双方均须 ready。核对 Harmony 挂载、协议错误、结果 JSON 与清理状态。慢加载或超时记失败。
- 实机成功和失败都要保存原始 `summary.json`、`result-*.json`、相关 `wait-*.txt` 和分端日志。失败未生成报告时保存已有输出并注明缺失。只将代表性成功与当前失败的必要脱敏记录放入 `docs/acceptance/`。

身份：

```bash
python3 tools/run_identity_e2e.py
python3 tools/run_container_e2e.py \
  --scenario persistent-newgame --anonymous-identities --timeout 900
```

持久 World：

```bash
python3 tools/run_container_e2e.py --scenario persistent-world --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-newgame --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-handoff --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-handoff --interrupt-snapshot --transport tcp --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-handoff --interrupt-snapshot --transport kcp --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-handoff --interrupt-snapshot --third-picker --handoff-loot guest-lease --transport tcp --after-action 6 --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-handoff --interrupt-snapshot --third-picker --handoff-loot race --transport kcp --after-action 6 --timeout 900
for transport in tcp kcp; do
  for mode in race guest-lease; do
    python3 tools/run_container_e2e.py --scenario persistent-handoff --interrupt-snapshot --handoff-loot "$mode" --transport "$transport" --timeout 900 || break 2
  done
done
python3 tools/run_container_e2e.py \
  --scenario persistent-playerstate --timeout 900 --settle 3 --after-action 5
```

P2 与当前门控：

```bash
python3 tools/run_container_e2e.py --scenario persistent-ai --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-seatruck --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-seatruck --timeout 1200 --kill-server
python3 tools/run_container_e2e.py --scenario persistent-seatruck-passenger --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-idle-physics --transport kcp --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-seatruck-fault --transport kcp --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-vehicle-entry --timeout 1200
python3 tools/run_machine_bot_e2e.py --timeout 600
python3 tools/run_container_e2e.py --scenario persistent-machines --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-machines --transport kcp --machine-animation --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-machines --timeout 1200 --kill-server
python3 tools/run_container_e2e.py \
  --scenario persistent-machine-complete --timeout 900
python3 tools/run_container_e2e.py \
  --scenario persistent-conditional-base --slot slot0000 --timeout 600
python3 tools/run_container_e2e.py \
  --scenario persistent-control-room --slot slot9999 --timeout 600
python3 tools/run_container_e2e.py \
  --scenario persistent-four-players --timeout 900
python3 tools/run_container_e2e.py \
  --scenario persistent-attack --timeout 900 --settle 10 --after-action 12
python3 tools/run_container_e2e.py \
  --scenario persistent-attack-missing --timeout 900
```

隔离存档下运行 `python3 tools/run_container_e2e.py --scenario persistent-seatruck-ride --native-ride --ride-seconds 4 --inject-stale-cabin --build-vehicle --solo-launch --transport kcp --timeout 750`。从配方获准后的原版流程造车，脚本控制生成点并连接储物舱。核验车头与模块编号唯一、双向连接、乘客走动、下水、复活、换驾、容器一致和重开停车位。可选 `--solo-launch` 另让客机在海面上造独立车头，经舱口取得驾驶权后离座。

同一隔离场景可添加 `--death-loss`。仅使用临时测试存档，拒绝永久死亡模式。客机在水里调用原版死亡与复活流程，逐 UID 对照掉物、背包和重开检查点。`--race-loot` 另测两人同时拾取，要求最终仅一人拥有。`--inject-module-gap` 在第二程换驾后将储物舱向后错开 4.85 米，要求接缝回到 2 厘米内且乘客还能走动。

`--machine-animation` 需要双端。连续打印在临时复制的真实车载制造器上检查同配方重启、换配方和回收。核对两端四种电池装卸、八种设备开合和工作阶段、四块门板复位、远端两段挥刀的实际 clip、推进器水平朝向、双手握点及切回热能刀和空手。核对 `grip-view-0.png` 与 `grip-view-65.png`，确认推进器未遮脸。检查双端首次生成对方都晚于本机发送 `INWORLD`，首次舱内动作诊断应为 `got=1 uw=0`。保留 `fx-seen*.txt`、`grip-*.txt`、日志和重启报告。涉及副手握持还需跑 `persistent-seatruck-ride --native-ride` 检查换驾。

制作动画的夹具走原版 `CrafterLogic.Craft` 和 `NotifyCraftEnd` 回调，手动设定阶段，不购买真实载具。两台临时设备与四种载具预览在 25% 和 80% 时分别核对原版材质的 `_Built`，结束后必须回收。死亡回放须记录实际片段和复位状态，不能替代真实死亡掉物测试。保留 `life-*.txt`、`print-*.txt`、`bots-*.txt`、`action-*.txt`、各产品的两个 PNG、握姿画面及原始日志。两阶段画面完全相同、缺图或缺少动作标记均不能通过。工具和手势由测试端注入信号，接收端检查特效物体和 IK 目标。实际扣料、产出、旁观者库存和重启需另跑 `persistent-machine-complete`。

`persistent-attack` 只有两端结果都满足以下条件才算通过：

- owner `allowed_damage > 0`，目标玩家 health 下降；
- follower 的 `blocked_scan/choose/start/entry/damage` 有真实计数，health 不下降；
- 日志含 `BZM: Harmony Trigger 钩子已挂` 且无 `Patching exception`。

`persistent-attack-missing` 必须同时验证：host 发布空目标和 `aggression=0` 后才释放 owner；guest 接管后保持相同状态；Go 与 Unity 重启后四字段仍为 `target_kind=none / target_uid="" / target_locked=0 / aggression=0`。

`persistent-machine-complete` 必须同时验证：材料按配方恰好扣除一次、产物恰好增加一次；非制造者库存不变；guest 与 reopen 的库存/装备/快捷栏一致；制造机回到清理态。

`persistent-conditional-base` 必须选择普通月池，不能误用海蛟号专用停靠坞：原版停靠流程先脱开车厢，只允许海蛟号主舱 `docked=1`；三端拓扑应保持两组，以及 33 个共享容器/354 件物品逐 UID 一致。

`persistent-control-room` 只在用户提供的临时存档副本中使用创造模式样本，不能把正式存档改成创造模式。场景通过原版 `Base.SetCell` 放置 ControlRoom，并要求 host/guest/reopen 三端均有活动 `BaseControlRoom`、包含 `CellType 11` 的完整几何和一致的基地 runtime。验证后删除临时副本。

`persistent-vehicle-entry` 必须通过原版 Harmony 入口触发，不能直接写 `piloting=true`。主机保持驾驶位超过旧 12 秒 TTL 后，客机应收到 `SIM_DENIED` 且没有本地载具模拟权；主机只能持有海蛟号主舱的一把 exclusive 锁，不能把连接模块也列为车辆 owner；重启实例不得残留幽灵驾驶权。

Windows 实机：

```powershell
# 服务端：当前 Windows 二进制，TCP/KCP 同端口、重启与 ZIP 备份恢复
C:\bzm\python\python.exe C:\bzm\repo\server\world_restart_e2e.py `
  --binary C:\bzm\repo\server-go\bzm-server.exe --network both

# 匿名身份：Windows 本地服务器，五段身份生命周期
C:\bzm\python\python.exe C:\bzm\repo\tools\run_identity_e2e.py `
  --skip-build --timeout 120

# 跨平台 Unity：一端 --role-only host，另一端以返回的 world-id 运行 guest
C:\bzm\python\python.exe C:\bzm\repo\tools\run_container_e2e.py `
  --scenario persistent-world --external-host 8.148.11.139 `
  --role-only host --transport kcp --settle 240 --after-action 60 `
  --timeout 420 --skip-build
```

Windows Unity 必须在远程桌面的交互式 PowerShell 中启动；云助手只适合无界面服务端。Steam 自定义参数确认需要人工点“继续”，测试工具会跨重启 PID 跟踪并保留 90 秒消失宽限。主机与客机两侧 `summary.json` 都为 `ok=true` 后，还必须从服务端权威恢复确认目标写入已持久化；只看客户端动作返回字符串不够。

## 公网验收

仅在明确安排的公网验收窗口运行，不属于本地提交检查。先核对目标服务器、在线玩家、备份与回滚路径。两个脚本会创建、修改并删除各自的测试 World。第二个还会通过 SSH 执行 **`systemctl restart bzm-server`，中断该实例全部在线会话**。先结束长时间游玩测试，确认可停服后再运行。

```bash
python3 server/public_policy_smoke.py --host 8.148.11.139 --port 7888
python3 server/public_world_smoke.py --host 8.148.11.139 --port 7888 --restart-ssh root@8.148.11.139
```

保存两份 JSON，核对策略、跨重启恢复、测试 World 清理和服务健康。中途失败仅凭本轮明确记录的 World ID 核查残留，不清空世界目录。公网手动游玩和双机复测见[发布门槛](../docs/15-持久世界开工执行计划.md)。

## 服务端发布

```bash
(
cd server-go || exit 1
GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build \
  -o /tmp/bzm-server-linux ./cmd/bzm-server
sha256sum /tmp/bzm-server-linux
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build \
  -o /tmp/bzm-server-windows-amd64.exe ./cmd/bzm-server
file /tmp/bzm-server-windows-amd64.exe
sha256sum /tmp/bzm-server-windows-amd64.exe
)
```

服务器 `8.148.11.139` 的生产参数是 `-port 7888 -world-root /srv/bzm/worlds`。替换前备份 `/opt/bzm/bzm-server`、systemd unit 和 world-root；先 `systemctl stop bzm-server` 再替换，随后启动并检查：

```bash
systemctl is-active bzm-server
journalctl -u bzm-server -n 30 --no-pager
```

确认 TCP/KCP 监听、二进制 SHA-256 和日志中的 world-root 后再结束发布。

## 收尾

- 仅在通过发布门槛后生成最终清单。`python3 tools/generate_release_manifest.py` 默认覆盖目标版本清单，生成后核对协议、提交和实际分发产物 SHA-256。
- 不提交 `bin/`、`obj/`、`__pycache__/`、`.DS_Store` 或临时存档。
- 不覆盖 `outputs/` 中用户正在编辑的文件。
- 真实 Unity 测试结束后确认没有残留游戏/Go 进程，并已恢复临时安装的插件。
