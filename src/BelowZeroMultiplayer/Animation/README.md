# 动画同步计划与维护入口

按触发方式选通道。所有接收逻辑只更新远端外观。角色生成、驾驶权、制造完成、物品归属和生命值以各自原有同步为准。消息格式见[通信协议](../../../docs/18-通信协议与边界.md)。

| 顺序 | 类别及场景 | 采集和播放 | 验收关注点 |
|---|---|---|---|
| 1 | 连续动作。走跑、游泳、转身、俯仰 | [Player.cs](Player.cs) 采集 Animator 参数，逐帧平滑速度和视线 | 突然停步、转身、出舱和入水，检查脚步及视线 |
| 2 | 握持和驾驶。工具、PDA、双手握点、换驾 | [Player.cs](Player.cs) 切换模型并更新双手 IK，驾驶位姿由车厢同步确定 | 快速切换不留旧道具，离座取消扶舵 |
| 3 | 单次交互。挥刀、拾取、打开设备 | [Triggers.cs](Triggers.cs) 转发原版触发器，[Actions.cs](Actions.cs) 补充空手动作 | 不重复触发，手持和驾驶优先 |
| 4a | 制作与建造。门板、设备开合、充电槽、工作灯 | [Devices.cs](Devices.cs) 合并多名观察者的开合状态 | 最后一人关闭后复位，保留本地使用状态 |
| 4b | 制作与建造。制造器、改装台、车载制造器等使用 GhostCrafter 的设备 | [Production.cs](Production.cs) 采集配方和进度，[Printing.cs](Printing.cs) 在出料口播放 | 对物品本身取两帧，检查成形、停机、取消、换配方及待领取阶段 |
| 4c | 制作与建造。海蛟号、车厢、海虾号、雪狐号 | [Production.cs](Production.cs) 采集原版 VFX 进度，[Assembly.cs](Assembly.cs) 切换临时网格和已同步实体，[ConstructionBots.cs](ConstructionBots.cs) 读取机器人路径和光束目标 | 先到进度、先到实体、延迟进场、完成及断线，确认不增加实体或驱动物理 |
| 5 | 持续特效。扫描、焊接、切割 | [ToolEffects.cs](ToolEffects.cs) 采集实际工作状态，在手持模型播放 | 无目标不误触发，收起、切枪或失联后关闭 |
| 6 | 生命状态。吃、喝、治疗、死亡及复活 | [Actions.cs](Actions.cs) 按成功结果播放手势，死亡复用原版 Trigger，复活重建 Animator 状态 | 区分成功与拒绝，复活不残留动作 |

## 扩展方法

- 新增打印产品优先沿用原版 `TechType` 和 `CrafterGhostModel`。设备有独立组件时，同步扩展 `MachineKey` 与 `FindMachine`，确认两端定位到同一台设备。
- 新的建造设备复用 `BuildSource` 和 `BuildView`。用 `Show` 应用进度，`Clear` 取消尚未完成的异步加载、释放预览资源。禁止在接收端调用消耗、领取、生成载具或原版建造完成回调。
- 测试场景在 [MachineAnimationTest.cs](../WorldState/Testing/MachineAnimationTest.cs)，判定入口在 [run_container_e2e.py](../../../tools/run_container_e2e.py) 的 `machine_animation_errors`。表格列出目标范围，实测覆盖以[验收证据](../../../docs/acceptance/README.md)为准。


连续打印以每次开工为界。同种物品重做也先撤下旧模型。船内制造器以车厢 UID 定位。载具建造结束后的实物登记、复建和储物格编号由 [VehicleConstruction.cs](../WorldState/VehicleConstruction.cs) 管理，动画接收端只显示预览。
