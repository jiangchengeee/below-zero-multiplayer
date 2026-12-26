# Third-Party Notices

Below Zero Multiplayer 本身按 GPL-3.0-only 发布，见根目录 `LICENSE`。下列第三方组件保留各自许可证；本文件随源码和二进制发布物一并提供。

## 内嵌源码

| 组件 | 许可证 | 位置 |
|---|---|---|
| kcp2k | MIT | `src/BelowZeroMultiplayer/kcp2k/LICENSE-kcp2k.txt` |

## Go 服务端二进制依赖

以下模块由当前 Windows amd64 服务端二进制通过 `go version -m` 确认实际链接。对应许可证原文位于 `third_party/licenses/`。

| 模块 | 版本 | 许可证 | 许可证文件 |
|---|---:|---|---|
| github.com/emmansun/gmsm | v0.45.5 | MIT | `MIT-gmsm.txt` |
| github.com/juju/ratelimit | v1.0.2 | LGPL-3.0，含静态/动态链接例外 | `LGPL-3.0-with-exception-ratelimit.txt` |
| github.com/klauspost/cpuid/v2 | v2.4.2 | MIT | `MIT-cpuid.txt` |
| github.com/klauspost/reedsolomon | v1.14.2 | MIT | `MIT-reedsolomon.txt` |
| github.com/pion/transport/v5 | v5.1.6 | MIT | `MIT-pion-transport.txt` |
| github.com/pkg/errors | v0.9.1 | BSD-2-Clause | `BSD-2-Clause-pkg-errors.txt` |
| github.com/puzpuzpuz/xsync/v4 | v4.5.1 | Apache-2.0 | `Apache-2.0-xsync.txt` |
| github.com/xtaci/kcp-go/v5 | v5.7.12 | MIT | `MIT-kcp-go.txt` |
| github.com/xtaci/xlib-go | v1.0.6 | MIT | `MIT-xlib-go.txt` |
| golang.org/x/crypto | v0.60.0 | BSD-3-Clause | `BSD-3-Clause-go-x.txt` |
| golang.org/x/net | v0.63.0 | BSD-3-Clause | `BSD-3-Clause-go-x.txt` |
| golang.org/x/sys | v0.50.0 | BSD-3-Clause | `BSD-3-Clause-go-x.txt` |

## 构建与运行环境依赖

- `Microsoft.NETFramework.ReferenceAssemblies.net472` 1.0.3：仅用于构建，`PrivateAssets=all`，不进入生产插件。
- BepInEx 5：外部运行环境，LGPL-2.1；本仓库不打包 BepInEx 二进制。
- Harmony：外部运行环境，MIT；本仓库不打包 Harmony 二进制。
- Unity Engine、Steamworks.NET 与 Subnautica: Below Zero：由用户安装的游戏及平台提供，本仓库不包含或重新分发其程序集、模型、音频或美术资产；使用受各自权利人条款约束。

## 发布要求

分发客户端插件或 Go 服务端二进制时，必须同时提供根 `LICENSE`、本文件、`third_party/licenses/` 和 `src/BelowZeroMultiplayer/kcp2k/LICENSE-kcp2k.txt`。GPL-3.0 的完整对应源码也必须在分发二进制时提供或按许可证要求提供获取方式。
