// bzm-server —— Below Zero Multiplayer 的服务器。
//
// 结构（从上到下）：
//
//	cmd/bzm-server      入口：开监听、accept、每个连接一个协程
//	internal/server     消息路由：把连接、房间、协议接起来
//	internal/hub        连接管理 + 全局广播
//	internal/room       房间：成员、上限、申请、房间内广播
//	internal/proto      协议：消息怎么编、怎么解
//	internal/transport  怎么收发消息（tcp / kcp+udp）
//
// 用法：
//
//	go run ./cmd/bzm-server                 # 默认 both：TCP 7888 + UDP 7888(KCP) 都开
//	go run ./cmd/bzm-server -net tcp        # 只开 TCP（老客户端）
//	go run ./cmd/bzm-server -net kcp        # 只开 UDP(KCP + 裸 UDP 不可靠通道)
//	go run ./cmd/bzm-server -port 9000      # 换端口（TCP 和 UDP 用同一个数字）
package main

import (
	"flag"
	"fmt"
	"log"
	"net"
	"os"
	"os/signal"
	"syscall"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/server"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/transport"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

var version = "1.0.1"

func acceptLoop(ln transport.Listener, srv *server.Server, what string) {
	for {
		conn, err := ln.Accept()
		if err != nil {
			log.Printf("[%s] accept 失败: %v", what, err)
			continue
		}
		go srv.HandleConn(conn)
	}
}

func main() {
	bind := flag.String("bind", "", "监听地址，单机测试使用 127.0.0.1")
	port := flag.Int("port", 7888, "监听端口（TCP 和 UDP/KCP 用同一个数字）")
	network := flag.String("net", "both", "传输方式: tcp | kcp | both（both = TCP 7888 + UDP 7888 都开）")
	verbose := flag.Bool("verbose", false, "打印每一条收到的消息（调试用，10Hz 会刷屏）")
	worldRoot := flag.String("world-root", os.Getenv("BZM_WORLD_ROOT"),
		"持久联机世界目录；为空则暂不启用 WORLD_* 管理接口")
	showVersion := flag.Bool("version", false, "打印版本后退出")
	flag.Parse()
	if *showVersion {
		fmt.Println(version)
		return
	}

	addr := net.JoinHostPort(*bind, fmt.Sprint(*port))
	srv := server.New(*verbose)
	if *worldRoot != "" {
		store, err := worldstore.Open(*worldRoot)
		if err != nil {
			log.Fatalf("打开世界存储 %s 失败: %v", *worldRoot, err)
		}
		srv.SetWorldManager(worldmanager.New(store))
		log.Printf("BZM 持久世界目录: %s", store.Root())
	}

	// 双栈：TCP 7888 保留（老客户端 / tcp 配置），同时开 UDP 7888 的 KCP 可靠通道
	// + 同端口的裸 UDP 不可靠通道（同一个 socket，靠首字节 rawMagic 区分）。
	if *network == "tcp" || *network == "both" {
		ln, err := transport.Listen("tcp", addr)
		if err != nil {
			log.Fatalf("监听 TCP %s 失败: %v", addr, err)
		}
		log.Printf("BZM 服务器: TCP 监听 %s", addr)
		go acceptLoop(ln, srv, "tcp")
	}
	if *network == "kcp" || *network == "both" {
		ln, err := transport.ListenKCP(addr, srv.HandleRaw)
		if err != nil {
			log.Fatalf("监听 UDP/KCP %s 失败: %v", addr, err)
		}
		log.Printf("BZM 服务器: UDP/KCP 监听 %s（可靠=KCP，不可靠=裸 UDP 同端口）", addr)
		go acceptLoop(ln, srv, "kcp")
	}

	log.Printf("BZM 服务器 %s 已启动（传输方式 %s）", version, *network)
	signals := make(chan os.Signal, 1)
	signal.Notify(signals, os.Interrupt, syscall.SIGTERM)
	received := <-signals
	log.Printf("收到 %s，开始优雅停机", received)
	if err := srv.Shutdown(); err != nil {
		log.Fatalf("BZM 停机保存失败: %v", err)
	}
	log.Printf("BZM 服务器已安全停止")
}
