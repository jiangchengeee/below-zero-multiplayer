// bzm-server —— Below Zero Multiplayer 的服务器。
//
// 结构（从上到下）：
//
//	cmd/bzm-server      入口：开监听、accept、每个连接一个协程
//	internal/server     消息路由：把连接、房间、协议接起来
//	internal/hub        连接管理 + 全局广播
//	internal/room       房间：成员、上限、申请、房间内广播
//	internal/proto      协议：消息怎么编、怎么解
//	internal/transport  怎么收发消息（现在 = TCP，以后可以换成 UDP/KCP）
//
// 用法：
//
//	go run ./cmd/bzm-server                 # 监听 :7888
//	go run ./cmd/bzm-server -port 9000      # 换端口
//	go run ./cmd/bzm-server -verbose        # 打印每一条消息
package main

import (
	"flag"
	"fmt"
	"log"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/server"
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

	srv := server.New(*verbose)
	for {
		conn, err := ln.Accept()
		if err != nil {
			log.Printf("accept 失败: %v", err)
			continue
		}
		go srv.HandleConn(conn)
	}
}
