package server

import (
	"log"
	"slices"
	"sync"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

type motionPacket struct {
	client *hub.Client
	msg    proto.Message
	seq    uint32
	at     time.Time
}
type motionInbox struct {
	mu                sync.Mutex
	packets           []motionPacket
	running           bool
	replaced, dropped int
	ages              [512]time.Duration
	count             int
}

const maxMotionPackets = 256

// Position and pose are complete samples. Animation deltas are ordered.
// Only the drain worker takes dispatchMu, never the socket reader.
func (q *motionInbox) push(c *hub.Client, msg proto.Message, seq uint32) bool {
	q.mu.Lock()
	defer q.mu.Unlock()
	packet := motionPacket{c, msg, seq, time.Now()}
	if msg.Type == proto.TypePos || msg.Type == proto.TypeEnt {
		for i, v := range q.packets {
			if v.client != c || v.msg.Type != msg.Type || (msg.Type == proto.TypeEnt && msg.Arg(0) != v.msg.Arg(0)) {
				continue
			}
			if int32(seq-v.seq) > 0 {
				q.packets[i] = packet
			}
			q.replaced++
			return false
		}
	}
	if len(q.packets) >= maxMotionPackets {
		q.dropped++
		return false
	}
	q.packets = append(q.packets, packet)
	if q.running {
		return false
	}
	q.running = true
	return true
}
func (q *motionInbox) discard(c *hub.Client) {
	q.mu.Lock()
	defer q.mu.Unlock()
	kept := q.packets[:0]
	for _, v := range q.packets {
		if v.client != c {
			kept = append(kept, v)
		}
	}
	clear(q.packets[len(kept):])
	q.packets = kept
}

func (s *Server) drainMotion() {
	q := &s.motion
	for {
		s.dispatchMu.Lock()
		q.mu.Lock()
		if len(q.packets) == 0 || s.stopping {
			q.running = false
			q.packets = nil
			q.mu.Unlock()
			s.dispatchMu.Unlock()
			return
		}
		v := q.packets[0]
		q.packets[0] = motionPacket{}
		q.packets = q.packets[1:]
		age := time.Since(v.at)
		if age >= 150*time.Millisecond {
			q.dropped++
		}
		q.ages[q.count] = age
		q.count++
		var window []time.Duration
		replaced, dropped := q.replaced, q.dropped
		if q.count == len(q.ages) {
			window = slices.Clone(q.ages[:])
			q.count, q.replaced, q.dropped = 0, 0, 0
		}
		q.mu.Unlock()
		c := v.client
		if age < 150*time.Millisecond && c.PlayerID != 0 && c.Room != nil && s.hub.ByRemoteAddr(c.Conn.RemoteAddr().String()) == c {
			s.applyRaw(c, v.msg, v.seq)
		}
		s.dispatchMu.Unlock()
		if window != nil {
			slices.Sort(window)
			log.Printf("[motion] n=%d queueP95=%v max=%v replaced=%d dropped=%d",
				len(window), window[(len(window)*95-1)/100], window[len(window)-1], replaced, dropped)
		}
	}
}
