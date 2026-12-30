# Below Zero Multiplayer

《深海迷航：零度之下》持久联机 mod。服务端保存一个由基础存档、materialized Delta、journal 和 checkpoint 组成的 World；玩家用稳定身份加入，客户端按写权限和空间激活集合恢复与同步世界。

**1.0.1 正在验证，尚未发布。** 在 1.0.0 的完整跨平台基线之上，修复载具驾驶独占权、海蛟号链级位置、停靠位姿，并完成 Nitrox 服务端权威对照审计；当前开发协议为 v4，客户端与服务端须配套使用。使用说明见 [1.0.1 Release Notes](docs/1.0.1-release-notes.md)，项目状态见 [执行计划](docs/15-持久世界开工执行计划.md)。

**开发维护从[项目维护地图](docs/项目维护地图.md)开始。** 按游戏现象查模块、源码和回归测试。

## 玩家快速开始

1. 安装 64 位 BepInEx 5，把生产版 `BelowZeroMultiplayer.dll` 放入游戏的 `BepInEx/plugins/`。
2. 启动游戏生成配置；在 `BepInEx/config/com.jiangchengeee.bzm.cfg` 的 `[网络]` 中填写 `ServerHost`、`ServerPort` 和 `Transport`。官方测试服默认是 `8.148.11.139:7888`。
3. 进入主菜单后按 `Ctrl+R`。在旧大厅点“创建房间”，选择存档、人数、直接/申请加入和公开/私有；其他玩家从公开大厅或完整房间 ID 搜索加入。
4. 保持 BepInEx、游戏和 mod 版本一致。完整身份、备份、申请/批准/踢出和 multi-open 说明见 [玩法与身份手册](docs/玩法与身份手册.md)。

当前已验收基线是 Steam macOS `1.22.53872`、Windows Server 2022 上的 Windows 客户端/服务端，以及 Linux amd64 公网服务端。Windows 基线不自动扩展到每个桌面系统版本；组合细节见 [兼容矩阵](docs/1.0兼容矩阵.md)。

## 已实现

- 持久 World：旧大厅创建/导入/加入、公开或完整 UID 搜索、直接/申请加入、房主批准/拒绝/踢出、关闭/重启恢复和协调者交接。
- 世界状态：容器、电池、结构化基地、GHOST、火、生物、载具、掉落物、私人库存、SeaTruck 实时拓扑和基地机器。
- 并发控制：资源 lease、独立 simulation ownership、TTL/epoch、防止旧连接接管、统一退出清理。
- 网络：Go 服务端，TCP/KCP 与裸 UDP；协议版本、入站 schema、帧上限和稳定错误码。
- 客户端：BepInEx 5 / Harmony / Unity，生产 Release 与 `BzmE2E` 测试构建编译期隔离。
- 生物模拟：动态 owner 运行原版 AI，其他端只应用 B-lite 位姿和行为状态；攻击入口、动作启动与最终伤害层已通过真实双 Unity 门控验收。

## 已知限制

- Steam/匿名 identity 是稳定标识，不是认证，服务器不防伪。
- 1.0 不把服务器 World 导出成本地单机存档；完整 AI brain、所有剧情脚本、物理对象和第三方 mod 不做通用同步。
- 连续 health/power/charge 等最多合并约 2 秒；强杀进程可能丢失声明窗口内的最后尾差。
- Linux 只验收服务端；Windows 实机基线为 Windows Server 2022，其他 Windows 版本和游戏补丁需要重新验收。

## 目录

| 路径 | 内容 |
|---|---|
| `src/BelowZeroMultiplayer/` | Unity 插件、协议桥和状态适配器 |
| `src/WorldSync.Core/` | 无 Unity 的纯状态机与身份逻辑 |
| `server-go/` | 唯一生产服务端 |
| `tests/WorldSync.Core.Tests/` | C# Core 单元测试 |
| `tools/` | Unity E2E、发布审计与构建工具 |
| `server/` | 真实进程协议 E2E 与测试假玩家 |
| `docs/` | 当前规格与精简验收证据 |
| `harness/` | 短规则与验证命令 |

## 常用验证

```bash
cd server-go
go test -race ./... && go vet ./...
cd ..
dotnet build src/BelowZeroMultiplayer/BelowZeroMultiplayer.csproj \
  -c Release -p:TreatWarningsAsErrors=true -p:BzmE2E=false
dotnet test tests/WorldSync.Core.Tests/WorldSync.Core.Tests.csproj -c Release
python3 server/world_restart_e2e.py
python3 tools/audit_release_surface.py
```

完整命令、真实 Unity 场景和发布步骤见 [harness/commands.md](harness/commands.md)。

## 许可证

本项目代码采用 **GPL-3.0-only**，见 [LICENSE](LICENSE)。第三方组件及其许可证原文见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 文档

- [文档导航](docs/README.md)
- [玩法与身份手册](docs/玩法与身份手册.md)
- [服务器运维手册](docs/服务器运维手册.md)
- [1.0 兼容矩阵](docs/1.0兼容矩阵.md)
- [1.0.0 Release Notes](docs/1.0.0-release-notes.md)
- [1.0.1 载具同步修复说明](docs/1.0.1-release-notes.md)
- [当前状态与下一步](docs/15-持久世界开工执行计划.md)
- [通信协议与边界](docs/18-通信协议与边界.md)
- [错误码与恢复提示](docs/19-错误码与恢复提示.md)
- [持久化 Schema](docs/20-持久化Schema与兼容策略.md)
- [写权限生命周期](docs/21-写权限生命周期与清理顺序.md)
- [测试钩子与发布构建隔离](docs/22-测试钩子与发布构建隔离.md)
