// Package hub 管理"当前有哪些连接"，以及把一条消息广播给所有人。
//
// 这一层是**游戏无关**的：它不知道包里的内容是什么，只负责转发。
// 以后换游戏，这层能原样搬走。
package hub

import (
	"sync"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/transport"
)

// sendQueueSize 是每个连接自己的发送队列长度。
// 4 人房间 20Hz 位置包 ≈ 每秒 80 条，64 条 ≈ 0.8 秒的缓冲，够了。
const sendQueueSize = 64

// Client 表示一个已连接的客户端。
type Client struct {
	ID   int            // 服务器内部用的连接编号（跟协议里的玩家 id 不是一回事）
	Conn transport.Conn // 底层连接 —— 是 TCP 还是 UDP？这一层不关心
	Send chan []byte    // 发送队列：别的 goroutine 往里塞，写循环往外出
}

// Hub 保存所有在线连接。
type Hub struct {
	mu      sync.RWMutex
	clients map[*Client]struct{}
	nextID  int
}

func New() *Hub {
	return &Hub{clients: make(map[*Client]struct{})}
}

// Add 注册一个新连接，并启动它专属的写循环。
func (h *Hub) Add(conn transport.Conn) *Client {
	c := &Client{
		Conn: conn,
		Send: make(chan []byte, sendQueueSize),
	}

	h.mu.Lock()
	h.nextID++
	c.ID = h.nextID
	h.clients[c] = struct{}{}
	h.mu.Unlock()

	go c.writeLoop()
	return c
}

// Remove 把一个连接摘掉（读循环结束时调用）。
func (h *Hub) Remove(c *Client) {
	h.mu.Lock()
	delete(h.clients, c)
	h.mu.Unlock()

	close(c.Send)  // 让写循环的 range 结束
	c.Conn.Close() // 这时再关连接，写循环不会再往上面写
}

// Broadcast 把 data 发给除 from 以外的所有客户端。
//
// 关键：**绝不阻塞**。队列满了就丢掉这一条。
// 因为只要有一个客户端网络卡住（TCP 发送窗口打满），
// 在这里同步等它写完，就会把其他所有人一起拖死。
// 而位置包丢一个没关系——50 毫秒后下一个又来了。
func (h *Hub) Broadcast(from *Client, data []byte) {
	h.mu.RLock()
	defer h.mu.RUnlock()

	for c := range h.clients {
		if c == from {
			continue
		}
		select {
		case c.Send <- data:
		default:
			// 这个客户的队列满了：丢掉。这里没有任何日志——
			// 20Hz 的包如果真丢了，打印出来才是灾难。
		}
	}
}

// Count 返回当前在线连接数。
func (h *Hub) Count() int {
	h.mu.RLock()
	defer h.mu.RUnlock()
	return len(h.clients)
}

// writeLoop 是每个连接专属的写协程：只做一件事，把队列里的消息写进连接。
func (c *Client) writeLoop() {
	for msg := range c.Send {
		if err := c.Conn.WriteMessage(msg); err != nil {
			return // 对端断了：读循环那边也会跟着退出，由它负责收尾
		}
	}
}
