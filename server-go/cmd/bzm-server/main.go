// bzm-server —— Below Zero Multiplayer 的服务器。
//
// 结构（从上到下）：
//
//	cmd/bzm-server  入口：开监听、accept、每个连接一个协程
//	internal/hub    连接管理 + 广播（不知道包的内容）
//	internal/proto  协议：一条消息怎么编、怎么解
//	internal/transport  怎么收发消息（现在 = TCP，以后可以换成 UDP/KCP）
//
// 用法：
//
//	go run ./cmd/bzm-server                 # 监听 :7888
//	go run ./cmd/bzm-server -port 9000      # 换端口
//	go run ./cmd/bzm-server -verbose        # 打印每一个收到的包
package main

import (
	"flag"
	"fmt"
	"io"
	"log"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/transport"
)

func main() {
	port := flag.Int("port", 7888, "监听端口")
	network := flag.String("net", "tcp", "传输方式（目前只有 tcp；以后会有 udp/kcp）")
	verbose := flag.Bool("verbose", false, "打印每一条收到的消息（调试用，10Hz 会刷屏）")
	flag.Parse()

	addr := fmt.Sprintf(":%d", *port)
	ln, err := transport.Listen(*network, addr)
	if err != nil {
		log.Fatalf("监听 %s（%s）失败: %v", addr, *network, err)
	}
	defer ln.Close()

	log.Printf("BZM 服务器已启动，监听 %s（传输方式 %s）", addr, *network)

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

// handle 是一个客户端的整个生命周期：收消息 → 广播，直到对方断开。
func handle(h *hub.Hub, conn transport.Conn, verbose bool) {
	c := h.Add(conn)
	remote := conn.RemoteAddr().String()
	log.Printf("[连接] %s（内部编号 %d，现在 %d 个连接）", remote, c.ID, h.Count())

	defer func() {
		h.Remove(c)
		log.Printf("[断开] %s（还剩 %d 个连接）", remote, h.Count())
	}()

	for {
		// ReadMessage 给的就是"一条完整消息"：粘包、半包、\n 都由传输层处理掉了
		msg, err := conn.ReadMessage()
		if err != nil {
			if err != io.EOF {
				log.Printf("[错误] %s: %v", remote, err)
			}
			return // 对端关闭（EOF）或者连接出错了
		}

		if _, perr := proto.ParsePos(string(msg)); perr != nil {
			log.Printf("[忽略] %s 发来的看不懂的消息: %v", remote, perr)
			continue
		}

		if verbose {
			log.Printf("[收到] %s: %s", remote, msg)
		}

		h.Broadcast(c, msg)
	}
}
