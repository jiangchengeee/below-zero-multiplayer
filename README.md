# Below Zero Multiplayer

《深海迷航：零度之下》持久联机 mod。服务端保存一个由基础存档、materialized Delta、journal 和 checkpoint 组成的 World；玩家用稳定身份加入，客户端按写权限和空间激活集合恢复与同步世界。

当前主体功能已完成到 P2，GAM-01 生物攻击门控也已通过严格真实双 Unity 验收。剩余工作集中在当前版本集成、故障、长跑、跨平台和正式发布收口，见 [当前状态](docs/15-持久世界开工执行计划.md)。

## 已实现

- 持久 World：创建、导入、加入、关闭、重启恢复、成员角色、只读、踢出和协调者交接。
- 世界状态：容器、电池、结构化基地、GHOST、火、生物、载具、掉落物、私人库存、SeaTruck 实时拓扑和基地机器。
- 并发控制：资源 lease、独立 simulation ownership、TTL/epoch、防止旧连接接管、统一退出清理。
- 网络：Go 服务端，TCP/KCP 与裸 UDP；协议版本、入站 schema、帧上限和稳定错误码。
- 客户端：BepInEx 5 / Harmony / Unity，生产 Release 与 `BzmE2E` 测试构建编译期隔离。
- 生物模拟：动态 owner 运行原版 AI，其他端只应用 B-lite 位姿和行为状态；攻击入口、动作启动与最终伤害层已通过真实双 Unity 门控验收。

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
- [当前状态与下一步](docs/15-持久世界开工执行计划.md)
- [通信协议与边界](docs/18-通信协议与边界.md)
- [错误码与恢复提示](docs/19-错误码与恢复提示.md)
- [持久化 Schema](docs/20-持久化Schema与兼容策略.md)
- [写权限生命周期](docs/21-写权限生命周期与清理顺序.md)
- [测试钩子与发布构建隔离](docs/22-测试钩子与发布构建隔离.md)
