# 当前硬规则

## 生命周期与写入顺序

1. **持久 World 进入顺序固定**：base → materialized Delta → `INWORLD`。恢复完成前不能发布全量 baseline，否则旧存档会覆盖服务器权威。
2. **游戏初始化优先**：状态门控不能在 `restore`、`WorldOpen` 或 `WaitScreen` 期间停掉原版初始化；机器与 AI 行为权限只在客户端真正进入 gameplay 后生效。
3. **先落盘再宣布成功**：校验 lease/现行权限 → journal/fsync → 更新 materialized 状态 → 广播/确认。容器与电池快照必须整套落盘成功后才能发送分块、END 和暂存增量；失败不得假装成功。
4. **关闭顺序固定**：停止新写入 → flush/checkpoint → 更新 manifest → 清理权限 → 通知关闭。`SIGTERM` 必须走同一优雅停机。

## 权限与冲突

5. **资源 lease 与 simulation ownership 是两道独立授权**。两者都绑定 `identity + playerID + World scope`；旧连接不能操作重连后的新 owner。复制来的制造进度在 owner 明确变化前不得在跟随端完成或拾取。
6. **退出清理顺序固定**：先撤销 simulation，再撤销资源/SeaTruck topology lease。普通离开只清当前连接；踢出按 World + identity 清全部连接，随后移除持久成员身份。
7. **高频道写入必须归并**：连续 health/power/charge/pose 进入约 2 秒 dirty batch；身份变化、死亡、拆除、拾取和状态切换立即提交。
8. **未知状态不能造默认值**。只持久化真实样本确认可读写的字段；没有样本就不发送或保持原值。

## 协议与磁盘

9. **C→S 消息先过统一 schema**：参数数量必须用客户端真实发布线形做正向测试，不能只靠自动填充；TCP/KCP 帧 512 KiB、单参数 384 KiB、裸 UDP 1200 B。
10. **错误是数据契约**：服务端只发稳定 code 与纯数据 detail，客户端本地化；不要把房主权限、未入会话、人数已满和资源冲突折叠成同一个错误。
11. **磁盘格式 fail closed**：新写 manifest、journal、checkpoint、durable entity、player_state 都带显式 schema version；未来版本、未知字段、尾随数据和错误 fingerprint 拒绝读取。
12. **公开数据结构保持唯一权威**：creature/vehicle 行为只由 simulation owner 写；玩家私人状态只按 identity 恢复；服务器 World 不导出成本地单机世界。

## 测试与发布

13. **生产与测试编译期隔离**。生产固定 `BzmE2E=false`，不得携带 `BZM_E2E_*`、测试 driver、ForTest 操作或测试文件日志；Unity 测试统一构建 `bin/E2E` 并临时安装、结束后恢复。
14. **真实 E2E 必须验证据**：等待双方 ready barrier；检查 Harmony 挂载日志、协议错误、结果 JSON 和清理状态。慢加载/超时只能记失败，不能推断门控成功。发布前必须至少走一次正式客户端主菜单 `Ctrl+R` 路径，不能只测持久 World E2E。
15. **同机多开使用进程隔离槽和独立 identity/profile**；测试清理只碰可确定属于已退出测试进程的 `bzm_p<pid>_*`，不能动正常存档或活进程目录。`persistent-newgame` 由原版入口生成的 `slotNNNN` 必须记录运行前基线，并在测试进程结束后只删除本轮新增的槽位；任何运行前已有的 `slot*`/`saved_*` 都不能动，否则零分钟测试档会污染正式创建列表并冒充“已有存档续玩”。`saved_DA4F` 即使与 `slot0000` 逐字节相同，也是游戏使用的当前玩家运行态目录；删掉后导入 `slot0000` 会丢失运行时载具/位置，回退到旧陆地出生点。
16. **部署先备份后替换**：备份 binary、unit 和 world-root；停止 systemd → 替换 → 启动 → 核对 active、hash、TCP/KCP 监听和日志中的 `-world-root`。
17. **`INWORLD` 是 live durable 投递边界**。未 `INWORLD` 的成员不接收持续字段增量；进入世界时从服务器当前 materialized 状态补发，客户端进入 gameplay 后按帧限量应用。presence 与 simulation ownership 属于元数据，仍需在加载期同步，不能一起延后。
18. **原版开始界面不能当作普通背景**：它叠在 ScreenSpaceOverlay UGUI 上，只提高 Canvas `sortingOrder` 无效。插件弹窗打开时必须暂存并隐藏原版主菜单与开场警告，关闭时恢复；同时用真实 `GraphicRaycaster` 点击和截图确认没有原版控件混入。
19. **载具停靠按原版设施区分**：普通月池只收海蛟号主舱，停放前自动脱开车厢；海蛟号专用停靠坞才收整列带模块海蛟号。海蛟号对接模块只挂海虾号，雪狐号只使用雪狐停靠板。持久化停靠必须记录 `dock_bay`/`dock_type`，`docked` 权威只归主舱或海虾号，不能让模块共享同一状态；恢复时驾驶位保护不得拦截停靠字段，并需在进入 gameplay 后短暂重放以防原生存档初始化覆盖。
20. **基地格坐标和恢复尺寸不能混用**：`Base.SetCell` 接收基地本地格坐标，只有几何快照输出才加 `cellOffset`。应用基地几何时按快照 `ShapeX/Y/Z` 调用 `SetSize`；不得把世界坐标 Bounds 再交给 `EnsureSize`，否则每次增量恢复都会错误扩高基地并影响控制室等原版组件生成。
21. **目录 fsync 必须区分平台**：Windows 对目录句柄调用 `Sync()` 返回 `Access is denied`，checkpoint/协调者交接不能因此失败。文件必须先 flush/close 再做原子重命名；仅在 Windows 跳过不可用的目录 fsync，macOS/Linux 保留原语义，并必须用真实 Windows 进程复测备份恢复。
22. **Windows 真实 Unity 必须在交互式桌面运行**。云助手后台会话不能拉起用户桌面 Unity；Steam 自定义参数确认和重启会产生 PID 空档，测试器要跟踪替代 PID 并给短暂消失留宽限，不能把测试器自己杀进程误报为游戏崩溃。
23. **载具驾驶权必须在原版入口前取得，不能按“已加载”自动授予**。海蛟号方向盘、海虾号和雪狐号先申请独占权，服务器批准后才执行原版进入动作；拒绝时不得短暂进入再回滚。锁不随后台暂停过期，退出/断线才释放。海蛟号只有主舱持有驾驶锁，模块不得各拿一把；主舱与拓扑是位置权威，连接模块和停靠载具不得独立持久化自由位姿。
24. **所有镜像通道服从同一权威**：持久 World 的 `ENT`/`VEHH` 只能由当前车辆 owner 发布，不能绕过 durable entity 门禁。无 owner 时协调者也不能兜底写 AI/机器字段；durable baseline 只能由当前协调者提交。同一身份的旧连接不得用较低 playerID 重新申请模拟权或租约。`seatrucktopology:world` 的初始基线同理只由协调者发布；加入者下载同一基础存档后必须等待权威拓扑，不能在空权威状态自行申请租约，否则会触发 `not_owned`/超时重同步风暴并破坏双端海蛟号恢复。
25. **共享物品 UID 只能有一个物理位置**。电池从容器进入 EnergyMixin、换槽或由快照恢复时，服务端必须在同一个事务里清理旧的容器/能源槽 owner；容器快照、电池快照和 live mutation 都不能制造双份电池。
26. **客户端也必须冻结非权威载具物理**。只拦网络包不够：停靠中或别人驾驶的载具必须冻结全部嵌套 `WorldForces`/刚体；海蛟号对接模块要把海虾号重新挂到真实 `dockingPosition` 并清零本地偏移。无人海蛟号保持冻结；真正解除停靠且无人驾驶的海虾号/雪狐号恢复原版重力。禁止用全局 `SetDocked(null)` 推断用户脱离，只有原生解除停靠动作才能解除冻结。
27. **加入者出生不能复用假复活点**。`RESPAWN hasBed=0` 是剧情默认点，只能丢弃，不能传给 `MovePlayerToRespawnPoint`。下载同一存档后若加入者已在房主附近，必须保留游戏建立的 `currentInterior` 和出生状态，不能再强制 `SetPosition`/清室内状态；否则会从出生舱或海蛟号掉出去。
28. **恢复期租约不能互相拖垮**。`baseruntime` 由当前协调者单独发布，跟随端不得观察本地原生变化后抢写；高频/大对象租约 TTL 必须覆盖低帧率恢复窗口（15 秒），超时只取消超时的 entity，不能清空其他 entity 的队列；迟到 grant 要立即 release。快捷栏绑定等异步重建物品完成后才能恢复，空槽用 `null` 而不是空 UID，避免恢复时 NullReference 和重同步风暴。
29. **同一台 Mac 双开必须顺序启动**。两个 Unity 进程共享 `saved_DA4F` 运行态目录；必须在没有第二实例驻留主菜单时先启动房主、加载原存档并进入世界，再启动加入者。并发启动两个主菜单会让房主误落旧陆地坐标，即使 `slot0000` 与 `saved_DA4F` 文件本身完全正确。
30. **未准备完的 World 必须完全不可发现**。公开大厅和精确 UID 搜索都只返回 `ACTIVE + base 完整 + runtime 存在 + 当前协调者已发送 INWORLD` 的 World；在此之前提前 `WORLD_JOIN` 必须返回 `room_not_ready`。客户端进入持久世界后先留 3 秒恢复稳定窗口再发 `INWORLD`。“我的房间”用独立 `WORLD_LIST "" mine` 管理查询，不受公开可见门槛影响。
31. **恢复阻塞只能影响当前对象**。非 simulation owner 不得写生物的任一持久字段，避免双方为同一 `creature:<uid>` 抢世界租约并触发整世界恢复；同步期间点击驾驶应排队，`restore_ready` 后自动发送，不要求玩家重复点击。快捷栏只绑定 inventory/equipment 中确实存在的 UID，并在异步重建结束后恢复。
