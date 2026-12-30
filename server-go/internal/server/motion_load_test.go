package server

import (
	"fmt"
	"slices"
	"strings"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestLateCreatureBurst(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	p := f.server.worldPersistence
	const n = 240
	var rows []persistedDurableEntity
	for i := 0; i < n; i++ {
		rows = append(rows, persistedDurableEntity{Kind: "creature", UID: fmt.Sprintf("fish-%d", i), Present: true, Fields: map[string]string{"dead": "0", "health": "1", "x": "0"}})
	}
	if err := p.applyDurableBaseline(f.record.ID, f.creator, rows); err != nil {
		t.Fatal(err)
	}
	state := p.active[f.record.ID]
	time.Sleep(2100 * time.Millisecond)
	start := time.Now()
	before := state.store.LatestRevision()
	for _, row := range rows {
		if _, _, err := p.applyDurableEntity(f.record.ID, f.creator, row.Kind, row.UID, map[string]string{"x": "2"}, false); err != nil {
			t.Fatal(err)
		}
	}
	t.Logf("240 late updates: %v, synchronous revisions %d", time.Since(start), state.store.LatestRevision()-before)
	if state.store.LatestRevision() != before {
		t.Fatal("continuous updates forced disk writes")
	}
	deadline := time.Now().Add(4 * time.Second)
	for state.store.LatestRevision() == before && time.Now().Before(deadline) {
		time.Sleep(20 * time.Millisecond)
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	if state.store.LatestRevision() != before+1 || len(state.durableDirty) != 0 {
		t.Fatal("idle world did not commit one batch")
	}
}

func TestMotionCoalescesOnlyCompleteSamples(t *testing.T) {
	f := newWorldSessionFixture(t)
	q := &f.server.motion
	for i := 1; i <= 300; i++ {
		started := q.push(f.host, proto.Message{Type: proto.TypePos}, uint32(i))
		if started != (i == 1) {
			t.Fatal("unexpected second worker")
		}
	}
	q.push(f.host, proto.Message{Type: proto.TypePos}, 2)
	q.push(f.host, proto.Message{Type: proto.TypeAnim}, 301)
	q.push(f.host, proto.Message{Type: proto.TypeAnim}, 302)
	q.push(f.member, proto.Message{Type: proto.TypePos}, 1)
	if len(q.packets) != 4 || q.packets[0].seq != 300 {
		t.Fatal("lost latest position or an animation delta")
	}
	q.discard(f.host)
	if len(q.packets) != 1 || q.packets[0].client != f.member {
		t.Fatal("old session packets survived")
	}
}

// This uses accelerated server samples, not Unity physics or network timings.
func TestLoadedSeaTruckHandoffs(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	p, id := f.server.worldPersistence, f.record.ID
	if _, _, err := p.applyDurableEntity(id, f.creator, "vehicle", "cab", map[string]string{"class": "seatruck", "docked": "0"}, false); err != nil {
		t.Fatal(err)
	}
	driver, other := f.host, f.member
	motion := func(x string) proto.Message {
		return proto.Message{Type: proto.TypeEnt, Args: []string{"cab", x, "-5", "1", "0", "0", "0", "1", "1"}}
	}
	for leg := 0; leg <= 20; leg++ {
		drainSessionMessages(driver)
		acquireSimulationKind(t, f, driver, fmt.Sprintf("drive-%d", leg), "vehicle:cab", "exclusive")
		drainSessionMessages(other)
		for i := 0; i < 240; i++ {
			if _, _, err := p.applyDurableEntity(id, f.creator, "creature", fmt.Sprintf("fish-%d", i), map[string]string{"dead": "0", "health": "1", "x": fmt.Sprint(leg)}, false); err != nil {
				t.Fatal(err)
			}
			if i%24 != 0 {
				continue
			}
			x := fmt.Sprint(leg*50 + i/24*5 + 5)
			f.server.handleEnt(driver, motion(x), uint32(leg*240+i+1))
			if msg := assertSessionMessage(t, other, ""); msg.Type != proto.TypeEnt || msg.Arg(2) != x {
				t.Fatalf("unexpected motion %v", msg)
			}
		}
		f.server.handleSimRelease(driver, proto.Message{Args: []string{"vehicle:cab"}})
		f.server.handleEnt(driver, motion("9999"), 0)
		driver, other = other, driver
	}
	p.finish(id)
	if err := p.prepare(id, 0); err != nil {
		t.Fatal(err)
	}
	cab, _ := p.currentDurableEntity(id, "vehicle", "cab")
	if cab.Fields["x"] != "1050" || cab.Fields["pose_rev"] != "2" {
		t.Fatalf("parked pose %v", cab.Fields)
	}
	for i := 0; i < 240; i++ {
		fish, _ := p.currentDurableEntity(id, "creature", fmt.Sprintf("fish-%d", i))
		if fish.Fields["x"] != "20" {
			t.Fatalf("lost dirty entity %d", i)
		}
	}
}

// The host sends a full burst before every seat request. Measure over
// loopback KCP, including the raw UDP side channel, with no Unity clocks.
func TestKCPMotionUnderLoad(t *testing.T) {
	if testing.Short() {
		t.Skip("real-time KCP motion")
	}
	host, guest, _, _ := openKCPPair(t, false)
	results := 0
	wait := func(c *kcpE2EClient, kind string) {
		t.Helper()
		deadline := time.After(3 * time.Second)
		for {
			select {
			case msg := <-c.lines:
				if msg.Type == proto.TypeCreatureResult {
					if msg.Arg(2) != "buffered" {
						t.Fatal(msg.Args)
					}
					results++
				}
				switch msg.Type {
				case kind:
					return
				case proto.TypeSimDenied, proto.TypeWorldError:
					t.Fatalf("%s %s", msg.Type, msg.Args)
				}
			case <-deadline:
				t.Fatalf("missing %s", kind)
			}
		}
	}
	const n = 240
	for i := 0; i < n; i++ {
		host.send(proto.TypeSimAcquire, fmt.Sprint(i), fmt.Sprintf("creature:fish-%d", i), "transient", "30000")
	}
	for i := 0; i < n; i++ {
		wait(host, proto.TypeSimGranted)
	}
	driver, other := host, guest
	var grant, relay []time.Duration
	for leg := 0; leg < 21; leg++ {
		for i := 0; i < n; i++ {
			host.send(proto.TypeCreaturePatch, fmt.Sprintf("p-%d-%d", leg, i), fmt.Sprintf("fish-%d", i), "health", "1", "maxhealth", "10", "dead", "0", "x", fmt.Sprint(leg))
		}
		start := time.Now()
		driver.send(proto.TypeSimAcquire, fmt.Sprintf("drive-%d", leg), "vehicle:cab", "exclusive", "12000")
		results = 0
		wait(driver, proto.TypeSimGranted)
		grant = append(grant, time.Since(start))
		for i := 0; i < 10; i++ {
			start = time.Now()
			seq := leg*10 + i + 1
			if err := driver.mux.writeRaw([]byte(fmt.Sprintf("U %d ENT cab %d -5 1 0 0 0 1 1", seq, seq*5))); err != nil {
				t.Fatal(err)
			}
			select {
			case msg := <-other.mux.raw:
				if !strings.HasPrefix(string(msg), fmt.Sprintf("U %d ENT %d cab %d ", seq, driver.playerID, seq*5)) {
					t.Fatal(string(msg))
				}
				relay = append(relay, time.Since(start))
			case <-time.After(time.Second):
				t.Fatal("lost local motion")
			}
			time.Sleep(time.Second / 30)
		}
		for results < n {
			wait(host, proto.TypeCreatureResult)
		}
		driver.send(proto.TypeSimRelease, "vehicle:cab")
		driver.send(proto.TypeWorldList)
		wait(driver, proto.TypeWorldListEnd)
		driver, other = other, driver
	}
	for name, v := range map[string][]time.Duration{"seat": grant, "motion": relay} {
		slices.Sort(v)
		t.Logf("%s n=%d median=%v p95=%v peak=%v", name, len(v), v[len(v)/2], v[(95*len(v)-1)/100], v[len(v)-1])
	}
}
