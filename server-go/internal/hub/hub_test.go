package hub

import (
	"io"
	"net"
	"sync/atomic"
	"testing"
)

type fakeConn struct {
	closed atomic.Bool
}

func (f *fakeConn) ReadMessage() ([]byte, error) { return nil, io.EOF }
func (f *fakeConn) WriteMessage([]byte) error    { return nil }
func (f *fakeConn) Close() error {
	f.closed.Store(true)
	return nil
}
func (f *fakeConn) RemoteAddr() net.Addr { return nil }

func TestSendMessageClosesSlowClientInsteadOfDropping(t *testing.T) {
	conn := &fakeConn{}
	client := &Client{
		Conn: conn,
		Send: make(chan []byte, 1),
		done: make(chan struct{}),
	}

	client.SendMessage([]byte("first"))
	client.SendMessage([]byte("queue-full"))

	select {
	case <-client.done:
	default:
		t.Fatal("发送队列满时没有关闭慢客户端")
	}
	if !conn.closed.Load() {
		t.Fatal("发送队列满时没有关闭底层连接")
	}
}
