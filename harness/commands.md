# 验证与发布命令

## 提交前基线

```bash
cd server-go
go test -race ./... && go vet ./...
cd ..
dotnet build src/BelowZeroMultiplayer/BelowZeroMultiplayer.csproj \
  -c Release -p:TreatWarningsAsErrors=true -p:BzmE2E=false
dotnet test tests/WorldSync.Core.Tests/WorldSync.Core.Tests.csproj -c Release
python3 server/world_restart_e2e.py
python3 server/world_reconnect_e2e.py
python3 server/world_concurrency_e2e.py
python3 server/world_active_set_p2_e2e.py
python3 server/world_load_e2e.py --duration 20
python3 server/public_world_smoke.py
cd server
python3 -m unittest -v test_fake_player.py test_world_restart_e2e.py
cd ..
python3 tools/audit_release_surface.py
```

`audit_release_surface.py` 会严格构建生产与 E2E 两个 flavour，并检查生产 DLL 不包含测试入口、环境覆盖、ForTest 方法或测试日志。

## 协议、权限与重启

```bash
python3 server/protocol_version_e2e.py
python3 server/protocol_schema_e2e.py
python3 server/world_lifecycle_e2e.py
python3 server/world_members_e2e.py
python3 server/world_restart_e2e.py
python3 server/world_cycle_e2e.py --cycles 100
```

- `protocol_version_e2e.py`：匹配、缺版本、畸形、不匹配，以及拒绝后不得收到 `WELCOME`。
- `protocol_schema_e2e.py`：缺参、未知消息、奇偶字段和超限帧。
- `world_lifecycle_e2e.py`：踢出、权限撤销、普通成员重取、交接、关世界、SIGTERM 与重启后的权限清理。
- `world_members_e2e.py`：公开/私有可见性、完整 UID 搜索、直接/申请加入、房主批准/拒绝/踢出及重启持久化。
- `world_restart_e2e.py`：真实 Go 进程关闭、重启和 revision/checkpoint/materialized 恢复。
- `world_reconnect_e2e.py`：同一 identity 立即重连时，P2 owner 撤销、私人状态与模拟/拓扑/机器状态恢复。
- `world_cycle_e2e.py`：多轮真实进程重启与磁盘增长。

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
python3 tools/run_container_e2e.py --scenario persistent-conflict --timeout 900
python3 tools/run_container_e2e.py \
  --scenario persistent-playerstate --timeout 900 --settle 3 --after-action 5
```

P2 与当前门控：

```bash
python3 tools/run_container_e2e.py --scenario persistent-ai --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-seatruck --timeout 1200
python3 tools/run_container_e2e.py --scenario persistent-seatruck --timeout 1200 --kill-server
python3 tools/run_container_e2e.py --scenario persistent-vehicle-entry --timeout 1200
python3 tools/run_machine_bot_e2e.py --timeout 600
python3 tools/run_container_e2e.py --scenario persistent-machines --timeout 1200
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
cd server
python3 world_fault_e2e.py
python3 world_load_e2e.py --duration 1200 --faults
cd ../server-go
go test -race ./internal/server \
  -run TestKCPFaultCoverageForP2State -count=1 -v
```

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

失败时保留 `summary.json` 与必要的 `result-*.json`、`wait-*.txt` 到 `docs/acceptance/`；不要只保留终端输出。

## 服务端发布

```bash
cd server-go
GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build \
  -o /tmp/bzm-server-linux ./cmd/bzm-server
sha256sum /tmp/bzm-server-linux
GOOS=windows GOARCH=amd64 CGO_ENABLED=0 go build \
  -o /tmp/bzm-server-windows-amd64.exe ./cmd/bzm-server
file /tmp/bzm-server-windows-amd64.exe
sha256sum /tmp/bzm-server-windows-amd64.exe
```

服务器 `8.148.11.139` 的生产参数是 `-port 7888 -world-root /srv/bzm/worlds`。替换前备份 `/opt/bzm/bzm-server`、systemd unit 和 world-root；先 `systemctl stop bzm-server` 再替换，随后启动并检查：

```bash
systemctl is-active bzm-server
journalctl -u bzm-server -n 30 --no-pager
```

确认 TCP/KCP 监听、二进制 SHA-256 和日志中的 world-root 后再结束发布。

## 收尾

- 最终发布清单：`python3 tools/generate_release_manifest.py`。
- 不提交 `bin/`、`obj/`、`__pycache__/`、`.DS_Store` 或临时存档。
- 不覆盖 `outputs/` 中用户正在编辑的文件。
- 真实 Unity 测试结束后确认没有残留游戏/Go 进程，并已恢复临时安装的插件。
