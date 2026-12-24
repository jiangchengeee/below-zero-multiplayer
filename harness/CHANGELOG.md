# CHANGELOG（规则目录的演化）

- 2026-12-24 · commit 343f1ba 之后：建立 harness/ 目录
  - README / INDEX / hard-rules (R-01..R-18) / pitfalls (P-01..P-25) / decisions (D-01..D-09) / commands / open-questions / templates
  - 来源：2026-12-22 ~ 12-24 的开发踩坑 + docs/01-15
  - 当前进度：见 docs/15 开头（持久世界；下一步 1 租约接线 → 2 cell 兴趣 → 3 协调者交接 → 4 双游戏验收 → 5 部署）
- 2026-12-24 晚 · 追加（本人上下文）
  - pitfalls P-26..P-48（存档下载/上传 TCP、gzip、限速、出生 6 连坑与重构、VEHH 电量/耐久、ENT driving 位、INWORLD、日志截断）
  - hard-rules R-19..R-24；decisions D-10..D-15；INDEX 表格追加对应行
  - 注意：P-36..P-48 来自 12-24 下午的会话（早于上面 343f1ba 的持久世界工作），当时无 harness，故补录
