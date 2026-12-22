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

```
✅ M0  让 mod 加载起来：BepInEx + HelloWorld 插件能在游戏日志里打字   （2026-12-22 完成）
✅ M1  读懂游戏：反编译找到玩家位置，日志里打印自己的坐标            （2026-12-22 完成）
⬜ M2  两端互通：两个游戏实例经你的服务器互发坐标
✅ M3  看见对方：在对方坐标生成一个可见物体（球，20Hz 跳动）   （2026-12-22 完成）
⬜ M4  房间/大厅：云服务器，创建房间（选存档）+ 加入 + 4 人上限
⬜ M5  聊天、名字、外观……
```

**第一个终点：两个人在同一片海里，能看见对方在动。**

## 进度

| 里程碑 | 状态 | 怎么验证的 |
|---|---|---|
| M0 | ✅ 2026-12-22 | `BepInEx/LogOutput.log` 里出现 `[Info   :Below Zero Multiplayer] BZM: Hello from Below Zero multiplayer!` |
| M1 | ✅ 2026-12-22 | `BZM: pos = (x, y, z)`，走动时坐标跟着变 |
| M3 | ✅ 2026-12-22 | 假玩家发 `POS 2 ...` → 游戏里出现橙色球绕圈（20Hz，还没插值）|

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
| 服务端 | 阿里云轻量 + .NET 或 C++ 服务器 | 房间目录、中继 |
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
```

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

**M1：读懂游戏 —— 反编译 `Assembly-CSharp.dll`，把玩家坐标打到日志里。**
（见 [docs/04-行动清单.md](docs/04-行动清单.md) 步骤 4–6）

## 参考资料

- [Nitrox（原版深海迷航多人 mod，源码）](https://github.com/SubnauticaNitrox/Nitrox) ← 架构参考
- [MidacoYT/Subnautica-Below-Zero-Multiplayer](https://github.com/MidacoYT/Subnautica-Below-Zero-Multiplayer) ← BZ 早期尝试
- [Tobey's BepInEx Pack for Subnautica: Below Zero](https://github.com/toebeann/bepinex.subnauticazero) ← **BZ 专门的 BepInEx 整合包（含 macOS）**
- [Nautilus（Subnautica Modding API）](https://github.com/subnauticamodding/nautilus)
- [BepInEx 官方](https://github.com/BepInEx/BepInEx)
