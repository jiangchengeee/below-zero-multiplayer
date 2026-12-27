# 文档导航

仓库只保留当前实现规格和接手信息，不再保留学习路线、旧权威模型、逐次踩坑或重复验收日志；这些历史可在 Git 中查询。

| 文档 | 用途 |
|---|---|
| [玩法与身份手册](玩法与身份手册.md) | 安装、Ctrl+R 流程、Steam/匿名身份、profile、权限和玩家边界 |
| [服务器运维手册](服务器运维手册.md) | 端口、systemd、备份、部署、回滚和故障恢复 |
| [1.0 兼容矩阵](1.0兼容矩阵.md) | 已验证平台组合与存档、人数、传输边界 |
| [1.0.0 Release Notes](1.0.0-release-notes.md) | 1.0 能力、验收摘要、安装升级和已知限制 |
| [1.0.1 修复说明](1.0.1-release-notes.md) | 载具独占驾驶权、链级位置、服务端审计、协议 v3 与升级要求 |
| [Nitrox 服务端对照审计](1.0.1-nitrox-server-audit.md) | 权威边界、竞态、快照落盘、能源唯一性与剩余风险 |
| [当前状态与下一步](15-持久世界开工执行计划.md) | 1.0.1 载具修复状态、实机确认项和后续边界 |
| [1.0 后维护清单](maintenance-backlog.md) | 不阻塞 1.0.0 的后续项与维护规则 |
| [通信协议与边界](18-通信协议与边界.md) | 线上消息、参数数量、帧上限与兼容边界 |
| [错误码与恢复提示](19-错误码与恢复提示.md) | 稳定错误码和客户端提示 |
| [持久化 Schema](20-持久化Schema与兼容策略.md) | manifest、journal、checkpoint、实体与版本策略 |
| [写权限生命周期](21-写权限生命周期与清理顺序.md) | lease、simulation ownership、踢出、交接和停机清理 |
| [测试与发布隔离](22-测试钩子与发布构建隔离.md) | 生产 Release、E2E flavour 与发布审计 |
| [验收证据](acceptance/README.md) | 保留的代表性成功记录与发布判定证据 |

规则只看 [harness/README.md](../harness/README.md)、[hard-rules.md](../harness/hard-rules.md) 和 [commands.md](../harness/commands.md)。
