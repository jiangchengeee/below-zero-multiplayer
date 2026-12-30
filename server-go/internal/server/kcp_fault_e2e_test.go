package server

import (
	"bufio"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"net"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	kcp "github.com/xtaci/kcp-go/v5"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/transport"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

const (
	kcpTopologyChain  = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
	kcpTopologySplit  = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"
	kcpTopologyRejoin = "MgpECW1vZDpCClMJQQltYWluCS0JQgltYWluOkEKUwlCCXN0b3JhZ2UJQQktCW1haW46QQo"
)

type rawPacketMux struct {
	conn *net.UDPConn
	addr *net.UDPAddr
	raw  chan []byte
}

func (m *rawPacketMux) ReadFrom(p []byte) (int, net.Addr, error) {
	for {
		n, addr, err := m.conn.ReadFromUDP(p)
		if err != nil {
			return 0, addr, err
		}
		if n > 0 && p[0] == 0xF7 {
			data := append([]byte(nil), p[1:n]...)
			select {
			case m.raw <- data:
			default:
			}
			continue
		}
		return n, addr, nil
	}
}

func (m *rawPacketMux) WriteTo(p []byte, _ net.Addr) (int, error) {
	return m.conn.WriteToUDP(p, m.addr)
}

func (m *rawPacketMux) Close() error                       { return nil }
func (m *rawPacketMux) LocalAddr() net.Addr                { return m.conn.LocalAddr() }
func (m *rawPacketMux) SetDeadline(t time.Time) error      { return m.conn.SetDeadline(t) }
func (m *rawPacketMux) SetReadDeadline(t time.Time) error  { return m.conn.SetReadDeadline(t) }
func (m *rawPacketMux) SetWriteDeadline(t time.Time) error { return m.conn.SetWriteDeadline(t) }

func (m *rawPacketMux) writeRaw(payload []byte) error {
	buffer := make([]byte, len(payload)+1)
	buffer[0] = 0xF7
	copy(buffer[1:], payload)
	_, err := m.conn.WriteToUDP(buffer, m.addr)
	return err
}

type faultDirection struct {
	count        int
	seenSegments map[string]bool
	dropped      int
	duplicated   int
	delayed      int
	retransmit   int
}

type udpFaultRoute struct {
	mu         sync.Mutex
	client     *net.UDPAddr
	upstream   *net.UDPConn
	directions map[bool]*faultDirection
	closed     atomic.Bool
}

type udpFaultStats struct {
	Packets         int64
	KCPDropped      int64
	RawDropped      int64
	Duplicated      int64
	Delayed         int64
	Retransmissions int64
	C2SPackets      int64
	S2CPackets      int64
}

type udpFaultProxy struct {
	front   *net.UDPConn
	backend *net.UDPAddr
	mu      sync.Mutex
	routes  map[string]*udpFaultRoute
	stats   udpFaultStats
	closed  chan struct{}
}

func startUDPFaultProxy(t *testing.T, backend *net.UDPAddr) *udpFaultProxy {
	t.Helper()
	front, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP("127.0.0.1")})
	if err != nil {
		t.Fatal(err)
	}
	proxy := &udpFaultProxy{
		front: front, backend: backend,
		routes: make(map[string]*udpFaultRoute),
		closed: make(chan struct{}),
	}
	go proxy.forwardClients()
	return proxy
}

func (p *udpFaultProxy) address() *net.UDPAddr {
	return p.front.LocalAddr().(*net.UDPAddr)
}

func (p *udpFaultProxy) forwardClients() {
	buffer := make([]byte, 65535)
	for {
		n, client, err := p.front.ReadFromUDP(buffer)
		if err != nil {
			select {
			case <-p.closed:
				return
			default:
				return
			}
		}
		packet := append([]byte(nil), buffer[:n]...)
		route := p.route(client)
		if route == nil || p.shouldDropAndForward(route, true, packet) {
			continue
		}
	}
}

func (p *udpFaultProxy) route(client *net.UDPAddr) *udpFaultRoute {
	p.mu.Lock()
	defer p.mu.Unlock()
	if route := p.routes[client.String()]; route != nil {
		return route
	}
	upstream, err := net.DialUDP("udp4", nil, p.backend)
	if err != nil {
		return nil
	}
	route := &udpFaultRoute{
		client:   client,
		upstream: upstream,
		directions: map[bool]*faultDirection{
			true:  {seenSegments: make(map[string]bool)},
			false: {seenSegments: make(map[string]bool)},
		},
	}
	p.routes[client.String()] = route
	go p.forwardServer(route)
	return route
}

func (p *udpFaultProxy) forwardServer(route *udpFaultRoute) {
	buffer := make([]byte, 65535)
	for {
		n, err := route.upstream.Read(buffer)
		if err != nil {
			return
		}
		packet := append([]byte(nil), buffer[:n]...)
		p.shouldDropAndForward(route, false, packet)
	}
}

// shouldDropAndForward applies deterministic loss, duplication and delay.
// It returns true when the original packet was dropped or scheduled later.
func (p *udpFaultProxy) shouldDropAndForward(
	route *udpFaultRoute, clientToServer bool, packet []byte,
) bool {
	route.mu.Lock()
	direction := route.directions[clientToServer]
	direction.count++
	if key, ok := kcpDataSegment(packet); ok {
		if direction.seenSegments[key] {
			direction.retransmit++
			atomic.AddInt64(&p.stats.Retransmissions, 1)
		} else {
			direction.seenSegments[key] = true
		}
	}
	drop := direction.count%11 == 0
	duplicate := !drop && direction.count%13 == 0
	delay := !drop && !duplicate && direction.count%17 == 0
	if clientToServer {
		atomic.AddInt64(&p.stats.C2SPackets, 1)
	} else {
		atomic.AddInt64(&p.stats.S2CPackets, 1)
	}
	atomic.AddInt64(&p.stats.Packets, 1)
	raw := len(packet) > 0 && packet[0] == 0xF7
	if drop {
		direction.dropped++
		if raw {
			atomic.AddInt64(&p.stats.RawDropped, 1)
		} else {
			atomic.AddInt64(&p.stats.KCPDropped, 1)
		}
	} else if duplicate {
		direction.duplicated++
		atomic.AddInt64(&p.stats.Duplicated, 1)
	} else if delay {
		direction.delayed++
		atomic.AddInt64(&p.stats.Delayed, 1)
	}
	route.mu.Unlock()

	write := func(data []byte) {
		if clientToServer {
			_, _ = route.upstream.Write(data)
		} else {
			_, _ = p.front.WriteToUDP(data, route.client)
		}
	}
	if drop {
		return true
	}
	if duplicate {
		write(packet)
		write(packet)
		return true
	}
	if delay {
		go func(data []byte) {
			time.Sleep(15 * time.Millisecond)
			write(data)
		}(packet)
		return true
	}
	write(packet)
	return false
}

// kcpDataSegment extracts the stable KCP message sequence from a data
// segment. Timestamps may change on retransmit, while conv+sn stays fixed.
func kcpDataSegment(packet []byte) (string, bool) {
	if len(packet) < 24 || packet[0] == 0xF7 || packet[4] != 81 {
		return "", false
	}
	conv := binary.LittleEndian.Uint32(packet[0:4])
	sn := binary.LittleEndian.Uint32(packet[12:16])
	return fmt.Sprintf("%d:%d", conv, sn), true
}

func (p *udpFaultProxy) close() {
	select {
	case <-p.closed:
		return
	default:
		close(p.closed)
	}
	_ = p.front.Close()
	p.mu.Lock()
	routes := make([]*udpFaultRoute, 0, len(p.routes))
	for _, route := range p.routes {
		routes = append(routes, route)
	}
	p.mu.Unlock()
	for _, route := range routes {
		_ = route.upstream.Close()
	}
}

func (p *udpFaultProxy) snapshot() udpFaultStats {
	return udpFaultStats{
		Packets:         atomic.LoadInt64(&p.stats.Packets),
		KCPDropped:      atomic.LoadInt64(&p.stats.KCPDropped),
		RawDropped:      atomic.LoadInt64(&p.stats.RawDropped),
		Duplicated:      atomic.LoadInt64(&p.stats.Duplicated),
		Delayed:         atomic.LoadInt64(&p.stats.Delayed),
		Retransmissions: atomic.LoadInt64(&p.stats.Retransmissions),
		C2SPackets:      atomic.LoadInt64(&p.stats.C2SPackets),
		S2CPackets:      atomic.LoadInt64(&p.stats.S2CPackets),
	}
}

type kcpE2EClient struct {
	t        *testing.T
	name     string
	id       string
	session  *kcp.UDPSession
	mux      *rawPacketMux
	lines    chan proto.Message
	pending  []proto.Message
	playerID int
}

func newKCPClient(
	t *testing.T, addr *net.UDPAddr, conv uint32, name string,
) *kcpE2EClient {
	t.Helper()
	udp, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.ParseIP("127.0.0.1")})
	if err != nil {
		t.Fatal(err)
	}
	mux := &rawPacketMux{
		conn: udp,
		addr: addr,
		raw:  make(chan []byte, 256),
	}
	session, err := kcp.NewConn4(conv, addr, nil, 0, 0, false, mux)
	if err != nil {
		_ = udp.Close()
		t.Fatal(err)
	}
	session.SetNoDelay(1, 10, 2, 1)
	session.SetWindowSize(256, 256)
	session.SetMtu(1200)
	client := &kcpE2EClient{
		t: t, name: name, session: session, mux: mux,
		lines: make(chan proto.Message, 256),
	}
	go func() {
		reader := bufio.NewReader(session)
		for {
			line, err := reader.ReadString('\n')
			if err != nil {
				return
			}
			message, err := proto.Parse(strings.TrimSpace(line))
			if err != nil {
				continue
			}
			client.lines <- message
		}
	}()
	return client
}

func (c *kcpE2EClient) send(typ string, args ...string) {
	c.t.Helper()
	line := append(proto.Build(typ, args...), '\n')
	if _, err := c.session.Write(line); err != nil {
		c.t.Fatalf("%s send %s: %v", c.name, typ, err)
	}
}

func (c *kcpE2EClient) waitFor(
	timeout time.Duration, accept func(proto.Message) bool,
	types ...string,
) proto.Message {
	c.t.Helper()
	wanted := make(map[string]bool, len(types))
	for _, typ := range types {
		wanted[typ] = true
	}
	deadline := time.NewTimer(timeout)
	defer deadline.Stop()
	for {
		for index, message := range c.pending {
			if wanted[message.Type] && (accept == nil || accept(message)) {
				c.pending = append(c.pending[:index], c.pending[index+1:]...)
				return message
			}
		}
		select {
		case message := <-c.lines:
			if wanted[message.Type] && (accept == nil || accept(message)) {
				return message
			}
			c.pending = append(c.pending, message)
		case <-deadline.C:
			c.t.Fatalf("%s timed out waiting for %v; pending=%v",
				c.name, types, c.pending)
		}
	}
}

func (c *kcpE2EClient) waitField(
	timeout time.Duration, kind, uid, field, value string,
) {
	c.t.Helper()
	c.waitFor(timeout, func(message proto.Message) bool {
		return message.Arg(1) == kind && message.Arg(2) == uid &&
			messageField(message, field) == value
	}, proto.TypeEntityFields)
}

func (c *kcpE2EClient) close() {
	_ = c.session.Close()
	_ = c.mux.conn.Close()
}

func messageField(message proto.Message, name string) string {
	for index := 3; index+1 < len(message.Args); index += 2 {
		if message.Arg(index) == name {
			return message.Arg(index + 1)
		}
	}
	return ""
}

func helloKCP(
	t *testing.T, addr *net.UDPAddr, conv uint32, name, identity string,
	tcpAddress net.Addr,
) (*kcpE2EClient, string) {
	t.Helper()
	client := newKCPClient(t, addr, conv, name)
	client.id = identity
	client.send(proto.TypeHello, name, identity,
		strconv.Itoa(proto.ProtocolVersion))
	welcome := client.waitFor(8*time.Second, nil, proto.TypeWelcome)
	playerID, err := strconv.Atoi(welcome.Arg(0))
	if err != nil {
		t.Fatal(err)
	}
	client.playerID = playerID
	client.send(proto.TypeWorldCreate, "KCP Fault World", "4")
	created := client.waitFor(8*time.Second, nil,
		proto.TypeWorldCreated, proto.TypeWorldError)
	if created.Type == proto.TypeWorldError {
		t.Fatalf("world create failed: %v", created.Args)
	}
	worldID := created.Arg(0)
	uploadKCPBase(t, client, worldID, tcpAddress)
	return client, worldID
}

func uploadKCPBase(
	t *testing.T, client *kcpE2EClient, worldID string, tcpAddress net.Addr,
) {
	t.Helper()
	blob := []byte("kcp-fault-base-save")
	client.send(proto.TypeWorldImportBegin, worldID,
		strconv.Itoa(len(blob)), "1")
	client.send(proto.TypeWorldImportFile, worldID,
		"gameinfo.json", strconv.Itoa(len(blob)))
	client.send(proto.TypeWorldImportReady, worldID)
	ticket := client.waitFor(8*time.Second, nil,
		proto.TypeWorldImportTicket, proto.TypeWorldError)
	if ticket.Type == proto.TypeWorldError {
		t.Fatalf("import ticket failed: %v", ticket.Args)
	}
	conn, err := net.Dial("tcp4", tcpAddress.String())
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	_, err = fmt.Fprintf(conn, "WORLD_UP_TCP %s %d\n", ticket.Arg(1), len(blob))
	if err != nil {
		t.Fatal(err)
	}
	_, err = fmt.Fprintf(conn, "UDATA 0 %s\nUDATA_END\n",
		base64.RawURLEncoding.EncodeToString(blob))
	if err != nil {
		t.Fatal(err)
	}
	done := client.waitFor(8*time.Second, nil,
		proto.TypeWorldImportDone, proto.TypeWorldError)
	if done.Type == proto.TypeWorldError {
		t.Fatalf("import failed: %v", done.Args)
	}
}

func (c *kcpE2EClient) enterWorld(worldID string, owner bool) {
	c.t.Helper()
	c.send(proto.TypePos, "0", "0", "0", "0", "0")
	if owner {
		c.send(proto.TypeWorldOpen, worldID)
	} else {
		c.send(proto.TypeWorldJoin, worldID)
	}
	opened := c.waitFor(8*time.Second, nil,
		proto.TypeWorldOpened, proto.TypeWorldError)
	if opened.Type == proto.TypeWorldError {
		c.t.Fatalf("%s world entry failed: %v", c.name, opened.Args)
	}
	c.restore(worldID)
	c.send(proto.TypeInWorld)
}

func (c *kcpE2EClient) restore(worldID string) map[string]map[string]string {
	c.t.Helper()
	c.send(proto.TypeWorldRestoreReq, worldID)
	entities := make(map[string]map[string]string)
	for {
		message := c.waitFor(12*time.Second, func(message proto.Message) bool {
			return message.Type == proto.TypeWorldRestoreEnd ||
				message.Type == proto.TypeWorldError ||
				(message.Type == proto.TypeWorldRestoreEntity &&
					message.Arg(0) == worldID)
		}, proto.TypeWorldRestoreEnd, proto.TypeWorldError,
			proto.TypeWorldRestoreEntity)
		if message.Type == proto.TypeWorldError {
			c.t.Fatalf("%s restore failed: %v", c.name, message.Args)
		}
		if message.Type == proto.TypeWorldRestoreEnd {
			return entities
		}
		key := message.Arg(2) + ":" + message.Arg(3)
		fields := make(map[string]string)
		for index := 5; index+1 < len(message.Args); index += 2 {
			fields[message.Arg(index)] = message.Arg(index + 1)
		}
		entities[key] = fields
	}
}

func (c *kcpE2EClient) acquireLease(entity string, expect bool) {
	c.t.Helper()
	request := fmt.Sprintf("%s-%d", c.name, time.Now().UnixNano())
	c.send(proto.TypeLeaseAcquire, request, entity, "transient", "10000")
	response := c.waitFor(8*time.Second, func(message proto.Message) bool {
		return message.Arg(0) == request
	}, proto.TypeLeaseGranted, proto.TypeLeaseDenied)
	if (response.Type == proto.TypeLeaseGranted) != expect {
		c.t.Fatalf("%s lease %s unexpected: %v", c.name, entity, response.Args)
	}
}

func (c *kcpE2EClient) acquireSimulation(entity string, expect bool) {
	c.t.Helper()
	request := fmt.Sprintf("sim-%s-%d", c.name, time.Now().UnixNano())
	c.send(proto.TypeSimAcquire, request, entity, "transient", "12000")
	response := c.waitFor(8*time.Second, func(message proto.Message) bool {
		return message.Arg(0) == request
	}, proto.TypeSimGranted, proto.TypeSimDenied)
	if (response.Type == proto.TypeSimGranted) != expect {
		c.t.Fatalf("%s simulation %s unexpected: %v",
			c.name, entity, response.Args)
	}
}

func TestKCPFaultCoverageForP2State(t *testing.T) {
	if testing.Short() {
		t.Skip("KCP fault integration takes about 10 seconds")
	}
	host, guest, worldID, proxy := openKCPPair(t, true)
	machine := "basemachine:kcp-fault-machine"
	host.acquireSimulation(machine, true)
	host.acquireLease(machine, true)
	host.send(proto.TypeEntityFields, "basemachine", "kcp-fault-machine",
		"kind", "filtration", "water_time", "100", "salt_time", "0")
	host.waitField(8*time.Second, "basemachine", "kcp-fault-machine",
		"water_time", "100")
	guest.waitField(8*time.Second, "basemachine", "kcp-fault-machine",
		"water_time", "100")
	host.send(proto.TypeSimRelease, machine)
	host.send(proto.TypeLeaseRelease, machine)
	time.Sleep(100 * time.Millisecond)
	guest.acquireSimulation(machine, true)
	guest.acquireLease(machine, true)
	guest.send(proto.TypeEntityFields, "basemachine", "kcp-fault-machine",
		"water_time", "222")
	host.waitField(8*time.Second, "basemachine", "kcp-fault-machine",
		"water_time", "222")
	guest.waitField(8*time.Second, "basemachine", "kcp-fault-machine",
		"water_time", "222")
	time.Sleep(2200 * time.Millisecond)
	guest.send(proto.TypeEntityFields, "basemachine", "kcp-fault-machine",
		"salt_time", "1")
	host.waitField(8*time.Second, "basemachine", "kcp-fault-machine",
		"salt_time", "1")

	topology := "seatrucktopology:world"
	host.acquireLease(topology, true)
	host.send(proto.TypeEntityFields, "seatrucktopology", "world",
		"delta", kcpTopologyChain)
	host.waitField(8*time.Second, "seatrucktopology", "world",
		"generation", "1")
	host.send(proto.TypeLeaseRelease, topology)
	time.Sleep(100 * time.Millisecond)
	guest.acquireLease(topology, true)
	guest.send(proto.TypeEntityFields, "seatrucktopology", "world",
		"delta", kcpTopologySplit)
	host.waitField(8*time.Second, "seatrucktopology", "world",
		"generation", "2")
	guest.send(proto.TypeLeaseRelease, topology)
	time.Sleep(100 * time.Millisecond)
	host.acquireLease(topology, true)
	host.send(proto.TypeEntityFields, "seatrucktopology", "world",
		"delta", kcpTopologyRejoin)
	guest.waitField(8*time.Second, "seatrucktopology", "world",
		"generation", "3")

	creature := "creature:kcp-fault-creature"
	host.acquireSimulation(creature, true)
	host.send(proto.TypeCreaturePatch, "patch-0", "kcp-fault-creature",
		"health", "0.8", "maxhealth", "100", "dead", "0",
		"aggression", "0.4", "action", "idle")
	guest.waitField(8*time.Second, "creature", "kcp-fault-creature",
		"health", "0.8")
	result := host.waitFor(8*time.Second, nil, proto.TypeCreatureResult)
	if result.Arg(0) != "patch-0" || result.Arg(1) != "kcp-fault-creature" || result.Arg(2) != "buffered" {
		t.Fatalf("unexpected creature result: %#v", result)
	}
	host.send(proto.TypeSimRelease, creature)
	time.Sleep(100 * time.Millisecond)
	guest.acquireSimulation(creature, true)
	guest.send(proto.TypeCreaturePatch, "patch-1", "kcp-fault-creature",
		"aggression", "0.1")
	host.waitField(8*time.Second, "creature", "kcp-fault-creature",
		"aggression", "0.1")
	time.Sleep(2200 * time.Millisecond)
	guest.send(proto.TypeCreaturePatch, "patch-2", "kcp-fault-creature",
		"health", "0.7")
	host.waitField(8*time.Second, "creature", "kcp-fault-creature",
		"health", "0.7")

	// The same UDP socket carries unreliable raw datagrams. Faults must
	// produce observable loss, while sequence-gated receivers accept only
	// newer samples instead of retransmitting raw state forever.
	for sequence := 1; sequence <= 80; sequence++ {
		payload := fmt.Sprintf("U %d POS %d %d 0 0 0",
			sequence, host.playerID, sequence)
		if err := host.mux.writeRaw([]byte(payload)); err != nil {
			t.Fatal(err)
		}
	}
	time.Sleep(600 * time.Millisecond)
	rawUnique := make(map[uint32]bool)
	rawRepeated := 0
	for {
		select {
		case payload := <-guest.mux.raw:
			parts := strings.Fields(string(payload))
			if len(parts) < 4 || parts[0] != "U" {
				continue
			}
			sequence, err := strconv.ParseUint(parts[1], 10, 32)
			if err != nil {
				continue
			}
			if rawUnique[uint32(sequence)] {
				rawRepeated++
			}
			rawUnique[uint32(sequence)] = true
		default:
			goto rawDone
		}
	}
rawDone:
	if len(rawUnique) == 0 || len(rawUnique) >= 80 {
		t.Fatalf("raw unreliable loss was not exercised: unique=%d repeated=%d",
			len(rawUnique), rawRepeated)
	}

	host.acquireSimulation(machine, false)
	guest.acquireLease(topology, false)
	host.acquireSimulation(creature, false)
	time.Sleep(500 * time.Millisecond)
	restored := guest.restore(worldID)
	machineFields := restored["basemachine:kcp-fault-machine"]
	if machineFields["water_time"] != "222" || machineFields["salt_time"] != "1" {
		t.Fatalf("machine final state diverged: %v", machineFields)
	}
	topologyFields := restored["seatrucktopology:world"]
	if topologyFields["generation"] != "3" ||
		topologyFields["snapshot"] != kcpTopologyChain {
		t.Fatalf("topology final state diverged: %v", topologyFields)
	}
	creatureFields := restored["creature:kcp-fault-creature"]
	if creatureFields["health"] != "0.7" ||
		creatureFields["aggression"] != "0.1" {
		t.Fatalf("creature final state diverged: %v", creatureFields)
	}

	stats := proxy.snapshot()
	if stats.KCPDropped == 0 || stats.RawDropped == 0 ||
		stats.Duplicated == 0 || stats.Delayed == 0 ||
		stats.Retransmissions == 0 {
		t.Fatalf("KCP fault coverage incomplete: %+v", stats)
	}
	report, err := json.Marshal(map[string]any{
		"ok":          true,
		"fault_stats": stats,
		"raw_unreliable": map[string]any{
			"sent": 80, "unique_delivered": len(rawUnique),
			"duplicate_delivered": rawRepeated,
		},
		"final_state": map[string]any{
			"machine":  machineFields,
			"topology": topologyFields,
			"creature": creatureFields,
		},
		"final_owners": map[string]string{
			"machine": "guest", "topology": "host", "creature": "guest",
		},
		"reliable_retry_bounded": true,
	})
	if err != nil {
		t.Fatal(err)
	}
	t.Logf("KCP_FAULT_REPORT=%s", report)
}

func openKCPPair(t *testing.T, faults bool) (*kcpE2EClient, *kcpE2EClient, string, *udpFaultProxy) {
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	srv := New(false)
	srv.SetWorldManager(worldmanager.New(store))

	kcpListener, err := transport.ListenKCP(
		"127.0.0.1:0", srv.HandleRaw)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { kcpListener.Close() })
	tcpListener, err := transport.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { tcpListener.Close() })
	go func() {
		for {
			conn, err := kcpListener.Accept()
			if err != nil {
				return
			}
			go srv.HandleConn(conn)
		}
	}()
	go func() {
		for {
			conn, err := tcpListener.Accept()
			if err != nil {
				return
			}
			go srv.HandleConn(conn)
		}
	}()
	t.Cleanup(func() { srv.Shutdown() })

	addr := kcpListener.Addr().(*net.UDPAddr)
	var proxy *udpFaultProxy
	if faults {
		proxy = startUDPFaultProxy(t, addr)
		t.Cleanup(proxy.close)
		addr = proxy.address()
	}
	host, worldID := helloKCP(
		t, addr, 1, "kcp-host",
		"anon:11111111111111111111111111111111", tcpListener.Addr())
	t.Cleanup(host.close)
	guest := newKCPClient(t, addr, 2, "kcp-guest")
	guest.id = "anon:22222222222222222222222222222222"
	t.Cleanup(guest.close)
	guest.send(proto.TypeHello, "kcp-guest", guest.id,
		strconv.Itoa(proto.ProtocolVersion))
	welcome := guest.waitFor(8*time.Second, nil, proto.TypeWelcome)
	guest.playerID, _ = strconv.Atoi(welcome.Arg(0))

	host.enterWorld(worldID, true)
	// A reply on the same ordered connection proves INWORLD reached dispatch
	// before the second connection tries to join under injected reordering.
	host.send(proto.TypeWorldList)
	host.waitFor(8*time.Second, nil, proto.TypeWorldListEnd)
	guest.send(proto.TypePos, "0", "0", "0", "0", "0")
	guest.send(proto.TypeWorldJoin, worldID)
	joined := guest.waitFor(8*time.Second, nil,
		proto.TypeWorldOpened, proto.TypeWorldError)
	if joined.Type == proto.TypeWorldError {
		t.Fatalf("guest join failed: %v", joined.Args)
	}
	guest.restore(worldID)
	guest.send(proto.TypeInWorld)
	guest.send(proto.TypeWorldList)
	guest.waitFor(8*time.Second, nil, proto.TypeWorldListEnd)

	return host, guest, worldID, proxy
}
