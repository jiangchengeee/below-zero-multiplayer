# Below Zero Multiplayer（BZM）

给《深海迷航：零度之下》（Subnautica: Below Zero）做的**联机 mod**：玩家创建房间、选择自己的存档开世界，一个房间最多 4 人。

> 现状：**零度之下还没有成熟的联机 mod**（原版有一堆年的 [Nitrox](https://github.com/SubnauticaNitrox/Nitrox) 可参考）。
> 所以这个项目是想把「一个还玩不到的东西」做出来。

## 目标

| # | 做成什么 |
|---|---|
| 1 | 房间制：创建房间（选自己的存档）、房间列表、加入/退出、4 人上限 |
| 2 | 能看到对方：玩家位置/朝向同步，能看到别人在海里游 |
| 3 | 基础体验：名字、聊天 |

**非目标（先不做）**：完整的世界状态同步（地形/物品/生物/建造）、载具同步。那是 Nitrox 的工程量。

## 里程碑

- 概览：[docs/01-路线图.md](docs/01-路线图.md)
- **详细策划（每步做什么 / 为什么 / 学什么）：[docs/03-任务拆解与学习路线.md](docs/03-任务拆解与学习路线.md)**
- **行动清单（16 步，Mac 开发 + Windows 朋友联机）：[docs/04-行动清单.md](docs/04-行动清单.md)**
- **测试指南（核心单测 / 假玩家 / 自动双游戏）：[docs/08-测试指南.md](docs/08-测试指南.md)**
- **Nitrox 级演进计划与工程清单：[docs/09-Nitrox级演进计划.md](docs/09-Nitrox级演进计划.md)**
- **KCP + HTTP 精简架构：[docs/10-KCP精简架构方案.md](docs/10-KCP精简架构方案.md)**
- **当前最终目标：房主权威联机收敛方案：[docs/11-房主权威联机收敛方案.md](docs/11-房主权威联机收敛方案.md)**
- **分散玩家与空间分区权威：[docs/12-分散玩家与空间分区权威.md](docs/12-分散玩家与空间分区权威.md)**
- **服务器持久联机世界模型：[docs/13-服务器持久联机世界模型.md](docs/13-服务器持久联机世界模型.md)**
- **持久世界可行性与工程清单：[docs/14-持久联机世界可行性与工程清单.md](docs/14-持久联机世界可行性与工程清单.md)**
- **持久世界开工执行计划：[docs/15-持久世界开工执行计划.md](docs/15-持久世界开工执行计划.md)**
- **文档导航：[docs/README.md](docs/README.md)**

```
✅ M0  让 mod 加载起来：BepInEx + HelloWorld 插件能在游戏日志里打字   （2026-12-22 完成）
✅ M1  读懂游戏：反编译找到玩家位置，日志里打印自己的坐标            （2026-12-22 完成）
✅ M2  两端互通：两个游戏实例经你的服务器互发坐标（用假玩家代替第二个实例）   （2026-12-22 完成）
✅ M3  看见对方：在对方坐标生成一个可见物体（球，10Hz 跳动）   （2026-12-22 完成）
⬜ M4  房间/大厅：云服务器，创建房间（选存档）+ 加入 + 4 人上限
⬜ M5  聊天、名字、外观……
```

**第一个终点：两个人在同一片海里，能看见对方在动。**

## 进度

| 里程碑 | 状态 | 怎么验证的 |
|---|---|---|
| M0 | ✅ 2026-12-22 | `BepInEx/LogOutput.log` 里出现 `[Info   :Below Zero Multiplayer] BZM: Hello from Below Zero multiplayer!` |
| M1 | ✅ 2026-12-22 | `BZM: pos = (x, y, z)`，走动时坐标跟着变 |
| M2 | ✅ 2026-12-22 | 服务器日志里看到 `POS 1 ...` 随游动变化；位置按 10Hz 广播 |
| M3 | ✅ 2026-12-22 | 假玩家发 `POS 2 ...` → 游戏里出现橙色球绕圈（10Hz）|
| M3+ | ✅ 2026-12-22 | 快照缓冲插值后球变顺（模拟：速度变异 20%→7%，停滞帧 3%→0）|

**关键 API（反编译验证）**：

```csharp
public class Player : Living : MonoBehaviour   // Living : MonoBehaviour
{
    public static Player main;                 // 当前玩家（主菜单时为 null）
}
// 位置： Player.main.transform.position
```

## 技术栈

| 层 | 用什么 | 用在哪 |
|---|---|---|
| 游戏 | Unity **2019.4.36f1** / **Mono** / C# | 游戏本体（实测）|
| mod 加载 | **BepInEx 5**（macOS universal） | 把插件注入游戏 |
| 补丁 | **Harmony**（BepInEx 自带） | 拦截/改写游戏方法 |
| 反编译 | **ILSpy / dnSpy** | 看 `Assembly-CSharp.dll` |
| 网络 | C# socket / LiteNetLib（UDP） | 玩家间同步 |
| 服务端 | **Go 1.27**（`server-go/`） | 连接管理、广播、以后的房间/大厅 |
| 服务端部署 | 阿里云轻量 + Go 单文件二进制 | `GOOS=linux go build` → scp 上去就能跑 |
| 原型 | Python 3（`server/`，M2 时期的第一个版本） | 留在仓库里当对照 |
| 工具 | git / Rider 或 VS Code | — |

## 本机环境（2026-12-22 实测）

```
Steam 安装路径:
  ~/Library/Application Support/Steam/steamapps/common/SubnauticaZero/SubnauticaZero.app

游戏版本:  1.22.53872
Unity:     2019.4.36f1
运行时:    Mono（Managed/Assembly-CSharp.dll 存在）→ 用 BepInEx 5（不是 6）
可执行:    x86_64（在 Apple Silicon 上走 Rosetta 2）
BepInEx:   ✅ 5.4.23.5（gib 0.10.3 装好，Steam 启动项已指向 run_bepinex.sh）
.NET SDK:  11.0.101
Go:        ✅ 1.27.5（解压到 ~/sdk/go，软链到 /opt/homebrew/bin/go）
           —— Homebrew 从 ghcr.io 拉太慢，直接下的阿里云镜像 tarball
```

## 服务端（Go）

`server-go/` 是唯一生产服务端；`server/` 下只保留协议假玩家和自动化测试工具。

```
server-go/
├── go.mod
├── cmd/bzm-server/main.go          入口：监听、accept、每连接一个协程
└── internal/
    ├── transport/                  传输层：怎么收发"一条消息"
    │   ├── transport.go            Conn / Listener 接口（底下是 TCP 还是 UDP，上层不关心）
    │   └── tcp.go                  TCP 实现：按 \n 分帧
    ├── proto/proto.go              协议：POS 这行怎么编、怎么解
    └── hub/hub.go                  连接管理 + 广播
```

**分层是刻意这么划的**：`proto` 和 `hub` 里没有任何"深海迷航"的知识 ——
以后换个游戏做联机，这些包能原样搬走，只重写 `cmd/` 里的游戏专属部分。

`transport` 是一道**换传输方式的闸门**：上层只调 `ReadMessage` / `WriteMessage`，
不知道底下是 TCP 还是 UDP。以后要上 UDP/KCP，新增一个实现文件就行，上面一层不用动。

> 为什么接口是"消息"而不是"字节"？
> TCP 是字节流（一次 Read 可能给半条、也可能给三条，得分帧）；
> UDP 是数据报（一次 Read 就是一个包，边界天生存在）。
> 把分帧收进传输层，上层就永远只处理"一条一条的消息"。
> 接口若只暴露字节，UDP 就只能硬套字节流模型 —— 那是错的。

```bash
cd server-go
go run ./cmd/bzm-server              # 监听 :7888
go run ./cmd/bzm-server -port 9000   # 换端口
go run ./cmd/bzm-server -verbose     # 打印每一个包（调试用，10Hz 会刷屏）

go test ./...                        # 协议解析的单测
```

### 和 Python 版的区别

| | Python 版 | Go 版 |
|---|---|---|
| 每连接一条执行流 | 一个线程 | 一个 goroutine |
| 广播写 socket | 直接 `sendall`：某个客户端卡住，会把**发送者**那条线程一起卡住 | 每连接一个发送队列，满了就丢包，**绝不阻塞** |
| 粘包处理 | 手写 `buf += chunk` 按 `\n` 切 | `bufio.Reader.ReadString('\n')` |
| Nagle | 要手动设 `TCP_NODELAY` | Go 默认就关了（`TCPConn` 的 NoDelay 默认 true）|
| 日志 | 每个包都打印 | 默认安静，`-verbose` 才打印 |
| 部署 | 目标机器要装 Python | 交叉编译成一个二进制文件 |

## 怎么运行（M0 之后）

```bash
# 从 Steam 点「开始游戏」即可（启动项已配置为走 run_bepinex.sh）

# 或者命令行（Steam 要先开着）
"$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero/run_bepinex.sh" > /tmp/bzm.log 2>&1 & disown
```

编译插件并部署：

```bash
cd ~/Desktop/below-zero-multiplayer/src/BelowZeroMultiplayer
dotnet build -c Release
cp bin/Release/BelowZeroMultiplayer.dll "$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero/BepInEx/plugins/"
```

看日志：

```bash
grep "BZM" "$HOME/Library/Application Support/Steam/steamapps/common/SubnauticaZero/BepInEx/LogOutput.log"
```

## 下一步

1. **快照缓冲插值** —— 现在是"收到就跳到新坐标"，所以球一顿一顿。要像 Nitrox 的 `MovementReplicator` 那样攒一小段缓冲（≈133ms）再 Lerp。
2. **传输层换 UDP** —— TCP 有队头阻塞，而位置包本来就该"丢了就丢了"。要上"KCP 可靠通道 + 裸 UDP 不可靠通道"。
3. **M4 房间/大厅** —— 房间列表、选存档建房、加入、4 人上限、阿里云部署。

（M0–M3 的具体步骤见 [docs/04-行动清单.md](docs/04-行动清单.md)）

## 参考资料

- [Nitrox（原版深海迷航多人 mod，源码）](https://github.com/SubnauticaNitrox/Nitrox) ← 架构参考
- [MidacoYT/Subnautica-Below-Zero-Multiplayer](https://github.com/MidacoYT/Subnautica-Below-Zero-Multiplayer) ← BZ 早期尝试
- [Tobey's BepInEx Pack for Subnautica: Below Zero](https://github.com/toebeann/bepinex.subnauticazero) ← **BZ 专门的 BepInEx 整合包（含 macOS）**
- [Nautilus（Subnautica Modding API）](https://github.com/subnauticamodding/nautilus)
- [BepInEx 官方](https://github.com/BepInEx/BepInEx)
