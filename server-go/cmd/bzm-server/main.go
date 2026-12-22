// bzm-server —— Below Zero Multiplayer 的服务器。
//
// 这一版（M4-Go 第 1 步）是"等价替换"：
// 协议、端口、行为都跟原来的 server/bzm_server.py 一模一样，
// 所以现有的 C# 插件和 Python 假玩家能直接连上，不用改客户端。
//
// 用法：
//
//	go run ./cmd/bzm-server                 # 监听 :7888
//	go run ./cmd/bzm-server -port 9000      # 换端口
//	go run ./cmd/bzm-server -verbose        # 打印每一个收到的包
package main

import (
	"bufio"
	"flag"
	"fmt"
	"io"
	"log"
	"net"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func main() {
	port := flag.Int("port", 7888, "监听端口")
	verbose := flag.Bool("verbose", false, "打印每一个收到的包（调试用，20Hz 会刷屏）")
	flag.Parse()

	addr := fmt.Sprintf(":%d", *port)
	ln, err := net.Listen("tcp", addr)
	if err != nil {
		log.Fatalf("监听 %s 失败: %v", addr, err)
	}
	defer ln.Close()

	log.Printf("BZM 服务器已启动，监听 %s", addr)

	h := hub.New()
	for {
		conn, err := ln.Accept()
		if err != nil {
			log.Printf("accept 失败: %v", err)
			continue
		}
		go handle(h, conn, *verbose)
	}
}

// handle 是一个客户端的整个生命周期：收行 → 广播，直到对方断开。
func handle(h *hub.Hub, conn net.Conn, verbose bool) {
	c := h.Add(conn)
	remote := conn.RemoteAddr().String()
	log.Printf("[连接] %s（内部编号 %d，现在 %d 个连接）", remote, c.ID, h.Count())

	defer func() {
		h.Remove(c)
		log.Printf("[断开] %s（还剩 %d 个连接）", remote, h.Count())
	}()

	// bufio.Reader 帮我们把"字节流切成一行一行"。
	// TCP 是字节流，一次 recv 可能收到半行或好几行——
	// Python 版里是手写 buf += chunk 然后按 \n 切，这里 ReadString 替你做了。
	r := bufio.NewReader(conn)

	for {
		line, err := r.ReadString('\n')
		if err != nil {
			if err != io.EOF {
				log.Printf("[错误] %s: %v", remote, err)
			}
			return // 对端关闭（EOF）或者连接出错了
		}

		if _, perr := proto.ParsePos(line); perr != nil {
			log.Printf("[忽略] %s 发来的看不懂的行: %v", remote, perr)
			continue
		}

		if verbose {
			log.Printf("[收到] %s: %s", remote, line[:len(line)-1])
		}

		h.Broadcast(c, []byte(line))
	}
}
