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

2026-12-25 11:36 已部署匿名身份兼容版：systemd `ExecStart=/opt/bzm/bzm-server -port 7888 -world-root /srv/bzm/worlds`，
备份保留 `20261224-233458`、`20261225-000851`、`20261225-111525`、身份版前 `20261225-033621-identity`，服务端 SHA-256
`2b091fac4e2af72d2838b99790ad1a317317db40ab87077a71bd98f87b7b29e0`。
以后发布仍须先备份二进制、unit 和 world-root；客户端/服务端协议要配套升级。

## 客户端 DLL
```bash
dotnet build src/BelowZeroMultiplayer/BelowZeroMultiplayer.csproj -c Release
cp src/BelowZeroMultiplayer/bin/Release/BelowZeroMultiplayer.dll \
   "$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero/BepInEx/plugins/"
```

当前已复制身份验收版 DLL，SHA-256 `ef854edb7180d6b34a03b4c7238f31b33b96f2bd7baebf98a2ba1fd0bd14ce26`。
默认匿名档案是 `BepInEx/config/bzm-identity.json`；同一台机器无 Steam 多开时使用
`BZM_PROFILE=player2 ./run_bepinex.sh ...`，对应 `bzm-identity-player2.json`。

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
