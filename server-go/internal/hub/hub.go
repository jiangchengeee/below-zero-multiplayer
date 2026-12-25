// Package hub 管理"当前有哪些连接"，以及把一条消息广播给所有人。
//
// 这一层是**游戏无关**的：它不知道包里的内容是什么，只负责转发。
// 以后换游戏，这层能原样搬走。
package hub

import (
	"sync"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/transport"
)

// sendQueueSize 是每个连接自己的发送队列长度。它吸收短时突发；
// 持续积压则说明客户端已经跟不上，由 SendMessage 主动断开。
const sendQueueSize = 1024

// Client 表示一个已连接的客户端。
type Client struct {
	ID   int            // 服务器内部用的连接编号（跟协议里的 playerId 不是一回事）
	Conn transport.Conn // 底层连接 —— 是 TCP 还是 UDP？这一层不关心
	Send chan []byte    // 发送队列：别的 goroutine 往里塞，写循环往外出
	done chan struct{}  // 关掉它 = 告诉写循环"该退出了"

	closeOnce sync.Once

	// ---- 玩家身份（HELLO 之后才填得上）----
	PlayerID int
	Name     string
	// PersistentID is stable across reconnects (Steam, anonymous local, or
	// development identity). Persistent worlds store it; PlayerID is only the
	// current connection-local routing ID.
	PersistentID string
	// PersistentIDLocked becomes true once a canonical identity arrives in
	// HELLO, or once a legacy fallback identity has been used by a world
	// operation. Identity must never change while a connection owns/joins
	// persistent state.
	PersistentIDLocked bool

	// ---- 当前所在房间（nil = 不在任何房间）----
	// 只是记着"你在哪个房间"；房间内部的逻辑归 room 包管。
	Room *room.Room

	// ---- 正在哪个房间"排队申请"（还没被批准）----
	// 掉线时要用它把申请从队列里清掉，不然会留下一条"幽灵申请"。
	PendingRoom *room.Room
}

// SendMessage 实现 room.Sender：给这个客户端推一条消息。
//
// 发送永不阻塞房间里的其他人。队列满说明这个客户端已经长时间跟不上；
// 此时关闭它的连接，让客户端重连，而不是静默丢掉可靠状态消息造成两边分叉。
func (c *Client) SendMessage(msg []byte) {
	select {
	case <-c.done:
		return
	default:
	}

	select {
	case c.Send <- msg:
	default:
		c.close()
		if c.Conn != nil {
			_ = c.Conn.Close()
		}
	}
}

// close 让写循环退出。
// 用 sync.Once 是因为它可能被调多次（读循环结束、主动踢人）。
func (c *Client) close() {
	c.closeOnce.Do(func() { close(c.done) })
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
		done: make(chan struct{}),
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

	// 注意：**不关 Send 这个 channel**。
	// 因为别的 goroutine（比如房间广播）可能正同时往它里面塞东西，
	// 关掉就会 panic（send on closed channel）。
	// 改成关 done：写循环退出，之后没人读 Send 了，塞进去的消息满了就丢。
	c.close()
	c.Conn.Close()
}

// ByRemoteAddr 按底层连接的对端地址找客户端。
// 裸 UDP 数据报就是靠它（同一个 socket → 同一个源地址）找到发送者的。
func (h *Hub) ByRemoteAddr(addr string) *Client {
	h.mu.RLock()
	defer h.mu.RUnlock()
	for c := range h.clients {
		if c.Conn != nil && c.Conn.RemoteAddr() != nil && c.Conn.RemoteAddr().String() == addr {
			return c
		}
	}
	return nil
}

// Broadcast 把 msg 发给除 from 以外的所有客户端（全局广播，不区分房间）。
func (h *Hub) Broadcast(from *Client, msg []byte) {
	h.mu.RLock()
	defer h.mu.RUnlock()

	for c := range h.clients {
		if c == from {
			continue
		}
		c.SendMessage(msg)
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
	for {
		select {
		case msg := <-c.Send:
			if err := c.Conn.WriteMessage(msg); err != nil {
				c.close()
				_ = c.Conn.Close() // 唤醒读循环，由 HandleConn 的 defer 做完整清理
				return
			}
		case <-c.done:
			return
		}
	}
}
