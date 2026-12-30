package transport

// KCP 传输（可靠通道）+ 同端口上的裸 UDP（不可靠通道）。
//
// 设计：
//   - 一个 UDP 端口（和服务原来的 TCP 端口同一个数字）同时收两种数据报：
//       * 第一个字节是 rawMagic  → 不可靠消息明文（U ...），交给 onRaw 回调
//       * 其他                    → KCP 包，喂给 kcp-go
//   - 可靠通道 = kcp-go 的 UDPSession（有序、重传），上面还是"一行一条文本消息"
//   - 不可靠通道 = 裸 UDP 数据报（不重传、不保序）；发送用 RawConn.WriteRaw
//
// 客户端用同一个 UDP socket 发 KCP 包和裸数据报，所以两者的"源地址"一样 ——
// 服务器收到裸数据报时，按源地址就能找到是哪个客户端（不信任包里的 playerId）。

import (
	"bufio"
	"errors"
	"net"
	"time"

	kcp "github.com/xtaci/kcp-go/v5"
)

// rawMagic 标记"这是不可靠通道的数据报"。
// 客户端挑 KCP conv 时保证 conv 的低字节 != rawMagic，避免撞上。
const rawMagic = 0xF7

// RawConn 是实现了"不可靠通道"的连接的额外接口。
type RawConn interface {
	// WriteRaw 直接发一个裸 UDP 数据报（不重传、不保序）。
	WriteRaw(msg []byte) error
}

// kcpMuxConn 把 *net.UDPConn 包一层：截走 rawMagic 开头的裸数据报，其余给 kcp-go。
// 注意：故意不嵌入 *net.UDPConn（否则 kcp-go 会拿它走 udpConn 的批量快路径，
// 绕过这里的 ReadFrom 拦截）。
type kcpMuxConn struct {
	uc    *net.UDPConn
	onRaw func(net.Addr, []byte)
}

func (c *kcpMuxConn) ReadFrom(p []byte) (int, net.Addr, error) {
	for {
		n, addr, err := c.uc.ReadFrom(p)
		if err != nil {
			return 0, addr, err
		}
		if n > 0 && p[0] == rawMagic {
			// 去掉首字节的 rawMagic，只把正文（"U <seq> ..."）交给 onRaw
			buf := make([]byte, n-1)
			copy(buf, p[1:n])
			if c.onRaw != nil {
				c.onRaw(addr, buf)
			}
			continue // 这条不给 KCP，继续读下一条
		}
		return n, addr, nil
	}
}

func (c *kcpMuxConn) WriteTo(p []byte, addr net.Addr) (int, error) { return c.uc.WriteTo(p, addr) }
func (c *kcpMuxConn) Close() error                                 { return c.uc.Close() }
func (c *kcpMuxConn) LocalAddr() net.Addr                          { return c.uc.LocalAddr() }
func (c *kcpMuxConn) SetDeadline(t time.Time) error                { return c.uc.SetDeadline(t) }
func (c *kcpMuxConn) SetReadDeadline(t time.Time) error            { return c.uc.SetReadDeadline(t) }
func (c *kcpMuxConn) SetWriteDeadline(t time.Time) error           { return c.uc.SetWriteDeadline(t) }

type kcpListener struct {
	kl  *kcp.Listener
	uc  *net.UDPConn
	mux *kcpMuxConn
}

// ListenKCP 在 addr 上听 UDP：KCP 可靠会话 + 裸数据报不可靠通道。
// onRaw 会在**读协程**里被调用（每个裸数据报一次），里面别做长时间阻塞的事。
func ListenKCP(addr string, onRaw func(net.Addr, []byte)) (Listener, error) {
	ua, err := net.ResolveUDPAddr("udp", addr)
	if err != nil {
		return nil, err
	}
	uc, err := net.ListenUDP("udp", ua)
	if err != nil {
		return nil, err
	}
	mux := &kcpMuxConn{uc: uc, onRaw: onRaw}
	kl, err := kcp.ServeConn(nil, 0, 0, mux)
	if err != nil {
		uc.Close()
		return nil, err
	}
	return &kcpListener{kl: kl, uc: uc, mux: mux}, nil
}

func (l *kcpListener) Accept() (Conn, error) {
	s, err := l.kl.AcceptKCP()
	if err != nil {
		return nil, err
	}
	// 规则 12：interval 10ms / fastresend 2 / nodelay 1 / nocwnd 1
	// nocwnd=0：开 KCP 自己的拥塞控制；窗口 1024 段在 0.7MB/s 的上行上是 BDP 的 30 倍 →
	// 一路猛发丢包重传风暴，实测只有 0.09MB/s（ssh 同线路 0.7MB/s）
	s.SetNoDelay(1, 10, 2, 1)
	s.SetWindowSize(1024, 1024)
	// 不设 SetStreamMode(true)：kcp-go 默认 message 模式和客户端 kcp2k 一致。
	s.SetMtu(1200)
	return newKCPConn(s, l), nil
}

func (l *kcpListener) Close() error   { return l.kl.Close() }
func (l *kcpListener) Addr() net.Addr { return l.uc.LocalAddr() }

// kcpConn 把 kcp.UDPSession 适配成"按行读写的 Conn"（和 tcpConn 一样的行为）。
type kcpConn struct {
	s *kcp.UDPSession
	r *bufio.Reader
	l *kcpListener
}

func newKCPConn(s *kcp.UDPSession, l *kcpListener) *kcpConn {
	return &kcpConn{s: s, r: bufio.NewReader(s), l: l}
}

// ReadSessionMessage applies a shorter inactivity limit only after INWORLD.
// Non-KCP transports and save transfers keep their own framing and deadlines.
func ReadSessionMessage(conn Conn, inWorld bool) ([]byte, error) {
	if c, ok := conn.(*kcpConn); ok && inWorld {
		// Ten missing two-second heartbeats, matching the client gameplay timeout.
		return c.readWithin(20 * time.Second)
	}
	return conn.ReadMessage()
}

func (c *kcpConn) ReadMessage() ([]byte, error) {
	return c.readWithin(60 * time.Second)
}

func (c *kcpConn) readWithin(limit time.Duration) ([]byte, error) {
	if err := c.s.SetReadDeadline(time.Now().Add(limit)); err != nil {
		return nil, err
	}
	return readBoundedLine(c.r)
}

func (c *kcpConn) WriteMessage(msg []byte) error {
	buf := make([]byte, len(msg)+1)
	copy(buf, msg)
	buf[len(msg)] = '\n'
	if _, err := c.s.Write(buf); err != nil {
		return err
	}
	return nil
}

func (c *kcpConn) Close() error         { return c.s.Close() }
func (c *kcpConn) RemoteAddr() net.Addr { return c.s.RemoteAddr() }

// WriteRaw 通过同一个 UDP socket 给这个连接的对端发一个裸数据报。
func (c *kcpConn) WriteRaw(msg []byte) error {
	buf := make([]byte, len(msg)+1)
	buf[0] = rawMagic
	copy(buf[1:], msg)
	if c.l == nil || c.l.uc == nil {
		return errors.New("kcpConn: 没有 udp socket")
	}
	_, err := c.l.uc.WriteTo(buf, c.s.RemoteAddr())
	return err
}
