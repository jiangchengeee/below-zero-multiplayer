# BZM Harness 规则目录

给新 AI 会话/新窗口接手用：**过往踩坑、硬性架构要求、决策细节**。
本目录在仓库根 `~/Desktop/below-zero-multiplayer/harness/`。

## 新会话先读（按顺序）

1. `harness/hard-rules.md` —— 不许犯的（短，每条带 ID）
2. `harness/pitfalls.md` —— 要碰哪个模块，先搜关键字看有没有坑
3. `docs/15-持久世界开工执行计划.md` 开头「下一次接手从这里开始」 —— 当前进度 / 下一步
4. `harness/commands.md` —— 构建 / 测试 / 部署命令
5. `harness/decisions.md` —— 为什么这么做（ADR）
6. `harness/INDEX.md` —— 所有条目总索引
7. `harness/check.py` —— 机械检查 ID 唯一、INDEX 无漏项

## 目录

| 文件 | 放什么 |
|---|---|
| `hard-rules.md` | 硬规则 R-xx（必须遵守，少而精） |
| `pitfalls.md` | 踩坑 P-xx（症状 → 原因 → 修法 → 依据） |
| `decisions.md` | 决策 D-xx（背景 → 决定 → 后果） |
| `commands.md` | 命令 / 验证清单 |
| `open-questions.md` | 没解决、待查的 |
| `INDEX.md` | 全部条目总索引（每次新增都要更新） |
| `CHANGELOG.md` | 演化记录 |
| `templates/entry.md` | 新条目模板 |
| `check.py` | 检查 R/P/D 定义与 INDEX 是否一一对应 |

## 自进化规则（每次会话收尾必须做一步）

会话结束前问自己：**这次有没有学到新东西？**

- 新踩坑 → `pitfalls.md` 追加一条（下一个 P 编号），写清 **症状 / 原因 / 修法 / 依据**（commit、日志行、文件名）
- 同一个坑出现 ≥2 次 → 提炼进 `hard-rules.md`（下一个 R 编号）
- 做了架构决策 / 推翻了旧决策 → `decisions.md` 新增 D 编号，旧条目标 `superseded by D-xx`
- 命令变了 → 改 `commands.md`
- 没解决 → `open-questions.md`
- **每次新增都必须更新 `INDEX.md` + `CHANGELOG.md`（日期 + commit）**
- **不删旧条目**：过时的写 `状态: superseded` / `已修`
- 条目的「依据」要能查证：commit hash / 日志关键字 / 文件名:行号

## 用法约定

- 新会话第一句可写：`先读 harness/README.md 和 docs/15 的开头，再接着做 ___`
- 做某模块前可以先 `grep -ri "关键词" harness/` 查坑
- 规则数字不要重排；新条目用下一个编号
- 这份目录本身也是「活的」：它的 CHANGELOG 就是项目的学习轨迹
- 每次改完运行 `python3 harness/check.py`，再提交；它只检查机械一致性，不代替人工写清原因和依据
