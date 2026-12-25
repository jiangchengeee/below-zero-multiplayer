# 文档导航

仓库只保留当前实现规格和接手信息，不再保留学习路线、旧权威模型、逐次踩坑或重复验收日志；这些历史可在 Git 中查询。

| 文档 | 用途 |
|---|---|
| [当前状态与下一步](15-持久世界开工执行计划.md) | 接手入口、已完成能力、当前阻塞和验证方式 |
| [通信协议与边界](18-通信协议与边界.md) | 线上消息、参数数量、帧上限与兼容边界 |
| [错误码与恢复提示](19-错误码与恢复提示.md) | 稳定错误码和客户端提示 |
| [持久化 Schema](20-持久化Schema与兼容策略.md) | manifest、journal、checkpoint、实体与版本策略 |
| [写权限生命周期](21-写权限生命周期与清理顺序.md) | lease、simulation ownership、踢出、交接和停机清理 |
| [测试与发布隔离](22-测试钩子与发布构建隔离.md) | 生产 Release、E2E flavour 与发布审计 |
| [验收证据](acceptance/README.md) | 保留的代表性成功记录与当前阻塞证据 |

规则只看 [harness/README.md](../harness/README.md)、[hard-rules.md](../harness/hard-rules.md) 和 [commands.md](../harness/commands.md)。
