# 1.0 后维护清单

1.0.0 的发布阻断已经清零。以下 4 项保留为非阻断的后续工作，不改变 1.0.0 发布判定：

- GAM-02：补充被动/群游生物 B2 下巡游、逃跑、归巢和重载的长样本稳定性验证；现有失败证据与固定样本继续由 Git 和验收目录追溯。
- GAM-14：按实际出现的数据丢失问题扩展 BreakableResource 掉落 prefab 覆盖；不以穷举全部 prefab 作为 1.0 门槛。
- GAM-15：评估并补充 Ghost 多玩家同时推进同一建造进度的合并策略；当前 1.0 不承诺多人同时对同一 Ghost 写入。
- UX-04：补充自动 resync 后制造、驾驶、拓扑和角色控制的多场景人工复测记录。

后续功能请求按范围冻结规则处理：

- 新物种、载具、机器、完整 AI brain、通用物理、完整剧情脚本和第三方 mod 兼容层进入 1.0.x/1.1 评估，不混入 1.0.0。
- Windows 10/11 桌面版和其他游戏补丁需要单独复跑 Windows 真机、TCP/KCP 与身份验收。
- 每次服务端替换继续先备份 binary、unit 和 world-root，并核对 SHA-256、systemd、TCP/UDP 监听与日志中的 world-root。

1.0.0 的成功证据见 `docs/acceptance/README.md` 与 `docs/acceptance/1.0.0-final-release-report-20261227T040000Z.json`；失败迭代不复制进长期文档，由 Git 历史和验收记录追溯。
