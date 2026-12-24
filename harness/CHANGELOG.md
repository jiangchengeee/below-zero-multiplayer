# CHANGELOG（规则目录的演化）

- 2026-12-24 · commit 343f1ba 之后：建立 harness/ 目录
  - README / INDEX / hard-rules (R-01..R-18) / pitfalls (P-01..P-25) / decisions (D-01..D-09) / commands / open-questions / templates
  - 来源：2026-12-22 ~ 12-24 的开发踩坑 + docs/01-15
  - 当前进度：见 docs/15 开头（持久世界；下一步 1 租约接线 → 2 cell 兴趣 → 3 协调者交接 → 4 双游戏验收 → 5 部署）
- 2026-12-24 晚 · 追加（本人上下文）
  - pitfalls P-26..P-48（存档下载/上传 TCP、gzip、限速、出生 6 连坑与重构、VEHH 电量/耐久、ENT driving 位、INWORLD、日志截断）
  - hard-rules R-19..R-24；decisions D-10..D-15；INDEX 表格追加对应行
  - 注意：P-36..P-48 来自 12-24 下午的会话（早于上面 343f1ba 的持久世界工作），当时无 harness，故补录
- 2026-12-24 深夜 · commit `97981eb` 之后：补录持久 World 实现经验
  - pitfalls P-49..P-56：运行时锁死锁、`WORLD_CLOSED`/checkpoint 顺序、恢复与 `INWORLD` 门闩、checkpoint 尾段保留、materialized vs operation replay、BepInEx 非 TTY 启动、协议多层路由遗漏、新游戏首存闭环
  - hard-rules R-25..R-28：先落盘后确认、base→delta→INWORLD、协议全链路接线、真实进程重启 E2E 必跑
  - decisions D-16..D-22：materialized entity、测试金字塔、runtime coordinator、新游戏接管、电池尾差合并、lease 先申请后 mutation、模块分层
  - INDEX 补回遗漏的 R-18、D-09，并加入本轮条目；后续由 `harness/check.py` 做机械一致性检查
- 2026-12-24 深夜 · commit `1edec94` 之后：租约垂直链接线经验
  - pitfalls P-57..P-59：snapshot barrier 授权边界、Core outbound 发送 receipt、GHOST 进度单调 reducer
  - hard-rule R-29；decision D-23；D-21 从“未接线”更新为容器/基地/半成品已接
  - 验证层：Go 租约/授权单测、Core 18 项、真实进程 E2E revision 11
