// Package transport 定义"消息怎么收发"，把具体的传输方式藏在接口后面。
//
// 上层（hub、以后的房间系统、proto）只跟 Conn 打交道，
// **不知道底下是 TCP 还是 UDP**。以后要换成 UDP/KCP，
// 只要新写一个文件实现这里的接口，上面一层都不用动。
//
// 为什么接口是"消息"而不是"字节"？
//
//	TCP 是字节流：一次 Read 可能只给半条消息，也可能一次给三条（粘包/半包），
//	          所以分帧（怎么把字节流切回一条条消息）得有人干。
//	UDP 是数据报：一次 Read 就是一个完整的包，边界天生就在。
//
//	把"分帧"这件事收进传输层，上层就永远只需要处理"一条一条的消息"。
//	如果接口只暴露 Read(byte[])，UDP 就只能硬套字节流的模型 —— 那是错的。
package transport

import (
	"fmt"
	"net"
)

// Conn 是一条能收发**完整消息**的连接。
type Conn interface {
	// ReadMessage 读一条完整消息。对方正常关闭时返回 io.EOF。
	ReadMessage() ([]byte, error)

	// WriteMessage 写一条完整消息。
	WriteMessage(msg []byte) error

	Close() error
	RemoteAddr() net.Addr
}

// Listener 在某个地址上等连接进来。
type Listener interface {
	Accept() (Conn, error)
	Close() error
	Addr() net.Addr
}

// Listen 按名字开一个监听器。
//
// 现在只有 "tcp"。以后要加 "udp"/"kcp"，就在这个 switch 里多一个分支，
// 顺便新写一个实现文件 —— 这之外的地方一行都不用改。
func Listen(network, addr string) (Listener, error) {
	switch network {
	case "tcp":
		return listenTCP(addr)
	default:
		return nil, fmt.Errorf("不支持的传输方式 %q（目前只有 tcp）", network)
	}
}

// errClosed 用于"连接已关闭了还在写"的情况。
var errClosed = fmt.Errorf("连接已关闭")
