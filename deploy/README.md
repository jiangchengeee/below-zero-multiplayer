# 服务端发布

目标服务器：`8.148.11.139`。正式路径：

- 二进制：`/opt/bzm/bzm-server`
- systemd unit：`/etc/systemd/system/bzm-server.service`
- World 数据：`/srv/bzm/worlds`
- 监听：TCP 7888 与 UDP/KCP 7888

Linux 构建：

```bash
cd server-go
GOOS=linux GOARCH=amd64 CGO_ENABLED=0 go build \
  -o /tmp/bzm-server-linux ./cmd/bzm-server
sha256sum /tmp/bzm-server-linux
```

任何覆盖前先创建带 SHA-256 清单的备份目录，包含当前二进制、unit 和完整的 `worlds.tar.gz`。部署顺序固定为：校验 artifact → 备份 → `systemctl stop bzm-server` → 原子替换 binary/unit → `daemon-reload` → 启动 → 核对 active、SHA-256、TCP/UDP 监听和日志中的 world-root。回滚必须恢复同一备份目录中的三项，并重新验证旧进程可继续服务。

仓库内的 `deploy/systemd/bzm-server.service` 与服务器当前 unit 一致。
