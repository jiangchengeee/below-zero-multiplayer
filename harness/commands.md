# 命令 / 验证清单

## Harness 自检
```bash
python3 harness/check.py
# 期望：harness OK: R=.. · P=.. · D=..
```

## 提交前最少验证（来自 docs/15）
```bash
cd server-go && go test -race ./... && go vet ./...
cd .. && dotnet build src/BelowZeroMultiplayer/BelowZeroMultiplayer.csproj -c Release -p:TreatWarningsAsErrors=true
dotnet test tests/WorldSync.Core.Tests/WorldSync.Core.Tests.csproj -c Release
python3 server/world_restart_e2e.py
cd server && python3 -m unittest -v test_fake_player.py test_world_restart_e2e.py
cd .. && python3 harness/check.py
```

身份发布验收（会启动真实 Unity；结束自动恢复插件与原有身份文件）：
```bash
python3 tools/run_identity_e2e.py
python3 tools/run_container_e2e.py \
  --scenario persistent-newgame --anonymous-identities --timeout 900
```

## 环境变量（每开一个 shell 都要）
```bash
unset GIT_CONFIG_COUNT
for v in $(env | grep -o '^GIT_CONFIG_VALUE_[0-9]*'); do unset $v; done
```

## 服务端（云 8.148.11.139）
```bash
cd server-go && GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build -o /tmp/bzm-server-linux ./cmd/bzm-server
ssh root@8.148.11.139 "systemctl stop bzm-server"
scp /tmp/bzm-server-linux root@8.148.11.139:/opt/bzm/bzm-server
ssh root@8.148.11.139 "systemctl start bzm-server && systemctl is-active bzm-server"
# 日志: ssh root@8.148.11.139 "journalctl -u bzm-server -n 20 --no-pager"
```

2026-12-25 13:01 已部署 P0 durable 版：systemd `ExecStart=/opt/bzm/bzm-server -port 7888 -world-root /srv/bzm/worlds`，
备份保留此前各 stamp 与 P0 前 `20261225-050136-p0-durable`，服务端 SHA-256
`1e6e3b1053c6128483ad56c8960e4c94c325f2a3af013ed455485d97b7dff0ca`。
以后发布仍须先备份二进制、unit 和 world-root；客户端/服务端协议要配套升级。

## 客户端 DLL
```bash
python3 tools/plugin_build.py
cp src/BelowZeroMultiplayer/bin/Release/BelowZeroMultiplayer.dll \
   "$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero/BepInEx/plugins/"
```

生产构建不包含测试驱动或任何 `BZM_E2E_*` 分支。真实 Unity 自动化由启动器自动构建独立 E2E 产物：
```bash
python3 tools/plugin_build.py --e2e
# 输出 src/BelowZeroMultiplayer/bin/E2E/BelowZeroMultiplayer.dll
python3 tools/audit_release_surface.py
```
`run_container_e2e.py`、`run_identity_e2e.py`、`run_machine_bot_e2e.py`、`run_p1_stress_e2e.py`、`run_p1_spatial_e2e.py` 都调用 `build_plugin(e2e=True)`；不要手工把 `bin/E2E` 当成发布 DLL。

当前生产构建 SHA-256 与 E2E 构建 SHA-256 以最新 `docs/acceptance/1.0-release-surface-*.json` 为准。
默认匿名档案是 `BepInEx/config/bzm-identity.json`；同一台机器无 Steam 多开时使用
`BZM_PROFILE=player2 ./run_bepinex.sh ...`，对应 `bzm-identity-player2.json`。

P0 验收优先运行真实场景：
```bash
python3 tools/run_container_e2e.py --scenario persistent-world --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-newgame --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-handoff --timeout 900
python3 tools/run_container_e2e.py --scenario persistent-conflict --timeout 900
```
测试脚本会给 Go server 独立 session，并在重启前等待端口真正关闭；不要退回旧 `killpg(pid)` 假定。

四玩家 P1 真实压测与故障注入（约6–8分钟；自动记录真实指标）：
```bash
python3 tools/run_p1_stress_e2e.py --timeout 900 --settle 10
ls -lt docs/acceptance/p1-stress-*.json
```
脚本真实运行 host/guest/member2/member3，覆盖 member3 同 identity 重连、host 协调者交接、Go SIGKILL、reopen；停止后自动恢复插件。真实数据必须提交到 `docs/acceptance/`。

四玩家物理分散区域真实验收（约10–12分钟，串行加载避免 Mono 原生崩溃）：
```bash
python3 tools/run_p1_spatial_e2e.py --timeout 900 --settle 5
python3 server/world_spatial_e2e.py
```
脚本传送到四组成熟存档容器区，逐项验证 checkpoint、跨区恢复、Go 重启和 reopen 四区；结果写 `docs/acceptance/p1-spatial-*.json`。

P2 私人状态与长期恢复：
```bash
python3 tools/run_container_e2e.py \
  --scenario persistent-playerstate --timeout 900 --settle 3 --after-action 5
python3 server/world_cycle_e2e.py --cycles 100
```
前者验证氧气/床位可选记录和真实 Unity 恢复；后者每 10 轮真实重启 Go，记录 revision、checkpoint、文件大小和错误。

P2 B2 模拟权与真实 AI 接管（双 Unity 约 2–4 分钟；自动停服、重启并 reopen）：
```bash
python3 server/world_restart_e2e.py
python3 tools/run_container_e2e.py \
  --scenario persistent-ai --timeout 1200
```
协议脚本必须保留 `SIM_GRANTED/DENIED/CHANGED`、busy 冲突、释放后再取得以及 Go 重启后的 target/action/home 字段；真实脚本记录 host/guest/reopen 的 owner、完整位姿和重复 owner 检查到 `summary.json`。

P2 SeaTruck 实时拓扑（真实双 Unity + Go/Unity 重启）：
```bash
python3 tools/run_container_e2e.py --scenario persistent-seatruck --timeout 1200
```
要求 guest 真实拆分车厢、host 收到并应用、reopen 拓扑快照/revision 一致；失败迭代 JSON 保留在 `docs/acceptance/p2-seatruck-failed-*`。

P2 基地机器（推荐快速真实域验收：一个 Unity + 真实协议观察者）：
```bash
python3 tools/run_machine_bot_e2e.py --timeout 600
python3 server/world_restart_e2e.py
```
前者证明 Unity capture/Craft→Go→另一客户端线协议收到 recipe/in_progress/progress；后者证明机器/拓扑/creature 字段跨真实 Go 重启。完整双 Unity 机器回归仍可用 `run_container_e2e.py --scenario persistent-machines`，但测试机连续运行时较慢。

1.0 协议版本握手（真实 Go 进程，秒级）：
```bash
python3 server/protocol_version_e2e.py
```
必须同时验证 matching、missing、malformed 和 mismatch；拒绝后不得收到 WELCOME。结果写入 `docs/acceptance/1.0-protocol-version-*.json`。

1.0 协议 shape 与帧上限：
```bash
cd server-go && go test -race ./internal/proto ./internal/transport
cd .. && python3 server/protocol_schema_e2e.py
```
真实脚本必须覆盖 too-few、unknown、uneven fields 和 513 KiB oversized frame；schema 单测会遍历所有入站类型。
同一个真实脚本还验证 room/save 稳定 code；错误码新增时同步 `docs/19-错误码与恢复提示.md` 和客户端 `Loc.ServerError`/`WorldErrorText`。

Simulation ownership 不变量：
```bash
cd server-go && go test -race -json ./internal/worldsim
```
必须包含 TTL 边界、同 identity 新旧 playerID、exclusive 不可降级、scope、重复 release、3,000 步随机参考模型和 12 goroutine race；最新结果以 `docs/acceptance/1.0-worldsim-invariants-*.json` 为准。

SeaTruck topology fuzz：
```bash
cd server-go
go test -race ./internal/seatrucktopology ./internal/server
go test ./internal/seatrucktopology -run '^$' \
  -fuzz '^FuzzTopologySnapshotCanonicalRoundTrip$' -fuzztime=3s
go test ./internal/seatrucktopology -run '^$' \
  -fuzz '^FuzzTopologyDeltaApplyNeverCorruptsState$' -fuzztime=3s
```
fuzz 只验证 panic 和 canonical round-trip；真实双 Unity 拆分/重连仍按 `persistent-seatruck` 验。

持久化 schema 与兼容性：
```bash
cd server-go
go test -race -count=1 -json ./internal/server ./internal/worldstore ./internal/worlddelta
go vet ./...
cd .. && python3 server/world_restart_e2e.py
```
新写磁盘 wrapper 必须带当前 schema version；读取器必须有 legacy 例外、未知字段和尾随 JSON 的拒绝测试，player_state 还必须重算并比较 fingerprint。字段矩阵与新增字段决策树见 `docs/20-持久化Schema与兼容策略.md`。

写权限生命周期与清理顺序（Go 秒级 + 真实 TCP 进程）：
```bash
cd server-go
go test -race -count=1 ./internal/worldlease ./internal/worldsim ./internal/server
go vet ./...
cd .. && python3 server/world_lifecycle_e2e.py
```
退出路径必须覆盖只读、踢出、交接、关世界、优雅停机与 stale cleanup；断言 simulation 先于资源/拓扑 lease 撤销、普通清理不跨 World、旧 `playerID` 不影响重连新 owner。真实脚本结果写 `docs/acceptance/1.0-lifecycle-cleanup-*.json`，架构矩阵见 `docs/21-写权限生命周期与清理顺序.md`。

P1 多 World 协议机器人与网络故障（至少 8 连接；正式长跑建议 180 秒）：
```bash
python3 tools/run_p1_bot_stress.py \
  --worlds 4 --bots-per-world 4 --duration 180 \
  --mutation-interval 0.4 --position-interval 0.2 \
  --record-dir docs/acceptance
cd server && python3 -m unittest -v test_fault_proxy.py
```
每个 World 仍最多 4 个成员；故障代理只在客户端加入/恢复完成后 arm，不得放宽成员上限或把测试代理代码放进生产插件。

World 角色、只读和踢出进程 E2E：
```bash
python3 server/world_members_e2e.py
```
脚本真实走创建/加入、管理员授权、只读 lease/mutation 拒绝、踢出后重入拒绝、解封、停服重启角色保留和管理员合法修改；结果写入 `docs/acceptance/p1-members-*.json`。

## 启动两个实例（窗口模式 960x600）
```bash
cd "$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero"
./run_bepinex.sh -screen-width 960 -screen-height 600 -screen-fullscreen 0 > /tmp/bzm.log 2>&1 &
# …等 30 秒…
./run_bepinex.sh -screen-width 960 -screen-height 600 -screen-fullscreen 0 > /tmp/bzm2.log 2>&1 &
```

### AI 自动化预览 UI 时不要给 BepInEx 分配 PTY
BepInEx 5 在 PTY 环境里可能于 `LinuxConsoleDriver.Initialize` 抛 `CStreamWriter` `InvalidCastException`，
结果是游戏正常 title screen、插件却完全没加载（P-54）。用 Python 非 TTY 启动并先看 `preloader_*.log`：
```python
subprocess.Popen(
    [str(game_dir / "run_bepinex.sh")],
    cwd=game_dir,
    env=env,                         # 例如 BZM_UI_PREVIEW=world
    stdin=subprocess.DEVNULL,
    stdout=log_file,
    stderr=subprocess.STDOUT,
    start_new_session=True,
)
```
验收前先确认 `LogOutput.log` 最新内容含 `BZM: Hello from Below Zero multiplayer!` 和
`BZM-DIAG[打开面板]`，再截图；不要先去调 `Canvas.sortingOrder`。
窗口摆位/激活：Swift + Accessibility（`/tmp/axplace2.swift`、`/tmp/axfocus.swift left|right`）——
先 `NSRunningApplication.activate` 才拿得到 `kAXWindows`。

## 日志
`~/Library/Application Support/Steam/steamapps/common/SubnauticaZero/BepInEx/LogOutput.log`
- `BZM-DIAG`（5s: pid/myId/inRoom/收到POS/球数）
- `BZM-ADIAG`（5s: uw/truck/htool/utool/hknife/ms + HM{parent hmpos gopos sockpos}）
- `BZM-ANIM 参数[330]`（玩家动画器参数表）
- `BZM: 手持模型 … 父节点=` / `BZM: 收到 id= 的 ANIM 参数 N 个`
- F9 → `/tmp/bzm_shot.png`（游戏内 ScreenCapture，读图用 read_image）

## 假玩家
```bash
python3 server/fake_player.py 8.148.11.139 7888 <房间ID> 假玩家
```

## 操作流程
左房主：Ctrl+R → 创建房间 → 选存档 slot0000 → 进游戏
右窗口：Ctrl+R → 大厅 → 点房间 → 加入 → 下载 → 自动进游戏
