package transport

import (
	"bufio"
	"net"
	"strings"
)

// ---------------- TCP 版的 Listener ----------------

type tcpListener struct {
	ln net.Listener
}

func listenTCP(addr string) (Listener, error) {
	ln, err := net.Listen("tcp", addr)
	if err != nil {
		return nil, err
	}
	return &tcpListener{ln: ln}, nil
}

func (l *tcpListener) Accept() (Conn, error) {
	c, err := l.ln.Accept()
	if err != nil {
		return nil, err
	}
	return newTCPConn(c), nil
}

func (l *tcpListener) Close() error   { return l.ln.Close() }
func (l *tcpListener) Addr() net.Addr { return l.ln.Addr() }

// ---------------- TCP 版的 Conn ----------------

// tcpConn 是 TCP 版的 Conn。
//
// TCP 是字节流，所以分帧得自己干：M2 协议用 \n 当分隔符，
// bufio.Reader 负责把"字节流"切回"一条一条的消息"。
// 换成字节式的协议时（比如 4 字节长度前缀），改的也只是这个文件。
type tcpConn struct {
	c net.Conn
	r *bufio.Reader
}

func newTCPConn(c net.Conn) *tcpConn {
	return &tcpConn{c: c, r: bufio.NewReader(c)}
}

// ReadMessage：读到 \n 为止，返回不含换行的内容。
func (tc *tcpConn) ReadMessage() ([]byte, error) {
	line, err := tc.r.ReadString('\n')
	if err != nil {
		return nil, err // 包括 io.EOF（对方正常关闭）
	}
	// 去掉 \n，也顺手兼容 Windows 客户端发的 \r\n
	line = strings.TrimRight(line, "\r\n")
	return []byte(line), nil
}

// WriteMessage：写一条消息，自动补上结尾的 \n。
func (tc *tcpConn) WriteMessage(msg []byte) error {
	buf := make([]byte, len(msg)+1)
	copy(buf, msg)
	buf[len(msg)] = '\n'
	_, err := tc.c.Write(buf)
	return err
}

func (tc *tcpConn) Close() error         { return tc.c.Close() }
func (tc *tcpConn) RemoteAddr() net.Addr { return tc.c.RemoteAddr() }
