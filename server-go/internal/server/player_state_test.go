package server

import (
	"encoding/base64"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestPlayerStateIsPrivateAndRestoresOnlyToSameIdentity(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	payload := "1\nINV\titem-1\t42\nEQUIP\ttank-1\t43\tTank\nQUICK\t0\titem-1\nVITALS\t0.8\t50\t45\t37\t40\nOXYGEN\t75\t90\nRESPAWN\t-170.5\t-6\t-488.2\t1\tbase-1\n"
	encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
	f.server.handlePlayerState(f.host, proto.Message{
		Type: proto.TypePlayerState, Args: []string{encoded},
	})

	f.server.handleWorldRestoreRequest(f.host, proto.Message{Args: []string{f.record.ID}})
	begin := assertSessionMessage(t, f.host, "")
	state := assertSessionMessage(t, f.host, "")
	end := assertSessionMessage(t, f.host, "")
	if begin.Type != proto.TypeWorldRestoreBegin ||
		state.Type != proto.TypeWorldRestorePlayerState ||
		state.Arg(2) != "1" || state.Arg(3) != encoded ||
		end.Type != proto.TypeWorldRestoreEnd {
		t.Fatalf("host player state restore = %#v / %#v / %#v", begin, state, end)
	}

	f.server.handleWorldRestoreRequest(f.member, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.member, "")
	assertSessionMessage(t, f.member, "")
	// The two boundary markers prove member received no host player state.

	f.server.worldPersistence.finish(f.record.ID)
	record, err := f.manager.Get(f.record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if err := f.server.worldPersistence.prepare(f.record.ID, record.LatestRevision); err != nil {
		t.Fatal(err)
	}
	f.server.handleWorldRestoreRequest(f.host, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.host, "")
	restored := assertSessionMessage(t, f.host, "")
	if restored.Type != proto.TypeWorldRestorePlayerState ||
		restored.Arg(3) != encoded {
		t.Fatalf("restored after reopen = %#v", restored)
	}
}

func TestPlayerStateRejectsMalformedPayload(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	bad := base64.RawURLEncoding.EncodeToString([]byte("1\nINV\titem\tnot-tech\n"))
	f.server.handlePlayerState(f.host, proto.Message{
		Type: proto.TypePlayerState, Args: []string{bad},
	})
	assertSessionMessage(t, f.host, "WORLD_ERROR player state_write_failed")
}

func TestPlayerStateRejectsInvalidOxygenAndRespawn(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	for _, payload := range []string{
		"1\nOXYGEN\t100\t90\n",
		"1\nRESPAWN\t0\t0\t0\tmaybe\tbase-1\n",
		"1\nRESPAWN\t99999999\t0\t0\t1\tbase-1\n",
	} {
		encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
		f.server.handlePlayerState(f.host, proto.Message{
			Type: proto.TypePlayerState, Args: []string{encoded},
		})
		assertSessionMessage(t, f.host, "WORLD_ERROR player state_write_failed")
	}
}

func TestPrivateItemTransferSurvivesStaleSnapshotAndRestart(t *testing.T) {
	for _, domain := range []string{"container", "energy", "worlditem"} {
		t.Run(domain, func(t *testing.T) {
			f := newWorldSessionFixture(t)
			f.openAndRead(t, f.host, false)
			f.markRestored(t, f.host)
			p, id := f.server.worldPersistence, f.record.ID
			inventory := []byte("1\nINV\tbattery\t42\nINV\tkeep\t7\nQUICK\t0\tbattery\nQUICK\t1\tkeep\n")
			if err := p.applyPlayerState(id, f.creator, inventory); err != nil {
				t.Fatal(err)
			}
			var err error
			switch domain {
			case "container":
				f.acquireLease(t, f.host, "claim", "container:box")
				err = p.processContainerMutation(id, f.creator, f.host.PlayerID, proto.Message{Type: proto.TypeContMove, Args: []string{"battery", "box", "42"}}, containerWrite{})
			case "energy":
				err = p.applyEnergy(id, f.creator, f.host.PlayerID, proto.Message{Type: proto.TypeEnergySet, Args: []string{"lamp", "0", "battery", "42", "0.5"}})
			case "worlditem":
				_, _, err = p.applyDurableEntity(id, f.creator, "worlditem", "battery", map[string]string{"tech": "42", "kind": "drop", "x": "1", "y": "2", "z": "3", "qx": "0", "qy": "0", "qz": "0", "qw": "1"}, false)
			}
			if err != nil {
				t.Fatal(err)
			}
			assertInventory := func() {
				t.Helper()
				snap := p.active[id].playerStates[playerStateEntity(f.creator)]
				raw, _ := base64.RawURLEncoding.DecodeString(snap.Payload)
				if string(raw) != "1\nINV\tkeep\t7\nQUICK\t1\tkeep\n" {
					t.Fatalf("unexpected inventory after transfer: %q", raw)
				}
			}
			assertInventory()
			if err := p.applyPlayerState(id, f.creator, inventory); err == nil {
				t.Fatal("stale snapshot reintroduced the item")
			}
			p.finish(id)
			if err := p.prepare(id, 0); err != nil {
				t.Fatal(err)
			}
			assertInventory()
		})
	}
}

func TestStalePrivateClaimDoesNotRollbackUnrelatedItems(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	p, id := f.server.worldPersistence, f.record.ID
	raw := "1\nINV\tbattery\t42\n"
	if err := p.applyPlayerState(id, f.creator, []byte(raw)); err != nil {
		t.Fatal(err)
	}
	encoded := base64.RawURLEncoding.EncodeToString([]byte(raw + "INV\tnew\t7\nQUICK\t0\tbattery\nQUICK\t1\tnew\n"))
	f.server.handlePlayerState(f.member, proto.Message{Args: []string{encoded}})
	msg := assertSessionMessage(t, f.member, "")
	restored, _ := base64.RawURLEncoding.DecodeString(msg.Arg(3))
	if msg.Type != proto.TypeWorldRestorePlayerState || string(restored) != "1\nINV\tnew\t7\nQUICK\t1\tnew\n" {
		t.Fatalf("unrelated inventory changed: %q %q", msg.Type, restored)
	}
	assertSessionMessage(t, f.member, "WORLD_ERROR player item_claimed")
	if len(f.host.Send) != 0 {
		t.Fatal("sent private correction to another player")
	}
}

func TestInventoryDropAfterPickup(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.markRestored(t, f.host)
	p, id := f.server.worldPersistence, f.record.ID
	if _, _, err := p.applyDurableEntity(id, f.creator, "worlditem", "ore", nil, true); err != nil {
		t.Fatal(err)
	}
	raw := []byte("1\nINV\tore\t42\nQUICK\t0\tore\n")
	if err := p.applyPlayerState(id, f.creator, raw); err != nil {
		t.Fatal(err)
	}
	drop := map[string]string{"kind": "drop", "tech": "42", "x": "1", "y": "2", "z": "3", "qx": "0", "qy": "0", "qz": "0", "qw": "1"}
	if changed, _, _ := p.applyDurableEntity(id, f.creator, "worlditem", "ore", drop, false); len(changed) > 0 {
		t.Fatal("stale drop revived pickup")
	}
	f.acquireLease(t, f.host, "drop", "worlditem:ore")
	send := func(tech string) {
		f.server.handleEntityFields(f.host, proto.Message{Type: proto.TypeEntityFields, Args: []string{"worlditem", "ore", "transfer", "inventory", "kind", "drop", "tech", tech, "x", "1", "y", "2", "z", "3", "qx", "0", "qy", "0", "qz", "0", "qw", "1"}})
	}
	check := func(present bool) {
		p.mu.Lock()
		defer p.mu.Unlock()
		st := p.active[id]
		v := st.durableEntities["entity:worlditem:ore"]
		if v.Present != present || st.playerStates[playerStateEntity(f.creator)].items["ore"] == present || v.Fields["transfer"] != "" {
			t.Fatalf("expected drop=%v, got %+v", present, v)
		}
	}
	send("43")
	check(false)
	send("42")
	check(true)
	if _, _, err := p.applyDurableEntity(id, f.creator, "worlditem", "ore", nil, true); err != nil {
		t.Fatal(err)
	}
	send("42")
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.active[id].durableEntities["entity:worlditem:ore"].Present {
		t.Fatal("replayed drop")
	}
}

// Both clients predict the pickup. The guest also queues a deposit before
// learning the result. Handoff may only move the winning guest's own item.
func TestPickupRaceAndPendingDepositDuringHandoff(t *testing.T) {
	for _, winner := range []string{"host", "guest"} {
		t.Run(winner, func(t *testing.T) {
			f := newWorldSessionFixture(t)
			f.openAndRead(t, f.host, false)
			f.openAndRead(t, f.member, true)
			f.markRestored(t, f.host)
			f.markRestored(t, f.member)
			s, id := f.server, f.record.ID
			p := s.worldPersistence
			first, second := f.creator, f.guest
			if winner == "guest" {
				first, second = second, first
			}
			drop := map[string]string{"kind": "drop", "tech": "42", "x": "1", "y": "2", "z": "3", "qx": "0", "qy": "0", "qz": "0", "qw": "1"}
			if _, _, err := p.applyDurableEntity(id, first, "worlditem", "ore", drop, false); err != nil {
				t.Fatal(err)
			}
			if _, _, err := p.applyDurableEntity(id, first, "worlditem", "ore", nil, true); err != nil {
				t.Fatal(err)
			}
			f.acquireLease(t, f.member, "deposit", "container:box")
			s.handleContSyncBegin(f.host, proto.Message{Args: []string{"partial"}})
			s.handleCont(f.member, proto.Message{Type: proto.TypeContMove, Args: []string{"ore", "box", "42"}})
			s.handleLeaseRelease(f.member, proto.Message{Args: []string{"container:box", "deposit"}})
			if len(s.containerSyncs[id].worldMutations) != 1 {
				t.Fatal("deposit not buffered")
			}
			inv := []byte("1\nINV\tore\t42\n")
			if err := p.applyPlayerState(id, first, inv); err != nil {
				t.Fatal(err)
			}
			if err := p.applyPlayerState(id, second, inv); err != errItemClaimed {
				t.Fatalf("competing claim: %v", err)
			}
			drainSessionMessages(f.member)
			s.leaveRoom(f.host, "disconnected")
			if f.member.Room == nil || !f.member.Room.IsHost(f.member.PlayerID) {
				t.Fatal("missing handoff")
			}
			check := func() {
				t.Helper()
				st := p.active[id]
				_, box := st.containers["box"]["ore"]
				host := st.playerStates[playerStateEntity(f.creator)].items["ore"]
				guest := st.playerStates[playerStateEntity(f.guest)].items["ore"]
				item, ok := st.durableEntities[durableEntityKey("worlditem", "ore")]
				if !ok || item.Present || guest || host != (winner == "host") || box != (winner == "guest") {
					t.Fatalf("ownership mismatch ground=%v host=%v guest=%v box=%v", item.Present, host, guest, box)
				}
			}
			check()
			rev := p.active[id].store.LatestRevision()
			if err := p.detach(id); err != nil {
				t.Fatal(err)
			}
			if err := p.prepare(id, rev); err != nil {
				t.Fatal(err)
			}
			check()
			if err := p.applyPlayerState(id, second, inv); err != errItemClaimed {
				t.Fatalf("late losing claim: %v", err)
			}
			check()
		})
	}
}

func TestConcurrentInventoryClaimsAcrossHandoff(t *testing.T) {
	f := newWorldSessionFixture(t)
	clients := []*hub.Client{f.host, f.member}
	for _, name := range []string{"third", "fourth"} {
		id, err := identity.Development(name)
		if err != nil {
			t.Fatal(err)
		}
		c := &hub.Client{PlayerID: len(clients) + 1, Name: name, PersistentID: string(id), Send: make(chan []byte, 64)}
		f.server.clients[c.PlayerID] = c
		clients = append(clients, c)
	}
	for i, c := range clients {
		f.openAndRead(t, c, i != 0)
		f.markRestored(t, c)
	}
	p, id := f.server.worldPersistence, f.record.ID
	inv := []byte("1\nINV\tore\t42\n")
	type claim struct {
		actor identity.ID
		err   error
	}
	results := make(chan claim, len(clients))
	start := make(chan struct{})
	for _, c := range clients {
		actor := identity.ID(c.PersistentID)
		go func() {
			<-start
			results <- claim{actor, p.applyPlayerState(id, actor, inv)}
		}()
	}
	close(start)
	f.server.leaveRoom(f.host, "disconnected")
	var winner identity.ID
	for range clients {
		r := <-results
		if r.err == errItemClaimed {
			continue
		}
		if r.err != nil {
			t.Fatalf("unexpected claim result: %v", r)
		}
		if winner != "" {
			t.Fatal("multiple successful claimants")
		}
		winner = r.actor
	}
	hosts := 0
	for _, c := range clients[1:] {
		if c.Room != nil && c.Room.IsHost(c.PlayerID) {
			hosts++
		}
	}
	if winner == "" || hosts != 1 {
		t.Fatal("missing winner or handoff")
	}
	check := func() {
		for _, c := range clients {
			actor := identity.ID(c.PersistentID)
			if p.active[id].playerStates[playerStateEntity(actor)].items["ore"] != (actor == winner) {
				t.Fatalf("incorrect ownership for %s", c.Name)
			}
		}
	}
	check()
	rev := p.active[id].store.LatestRevision()
	if err := p.detach(id); err != nil {
		t.Fatal(err)
	}
	if err := p.prepare(id, rev); err != nil {
		t.Fatal(err)
	}
	check()
}

func TestCabinExitRequiresOneRespawnAndNoInterior(t *testing.T) {
	const bed = "RESPAWN\t1\t-5\t3\t1\tcab-1\n"
	const exit = "CABIN_EXIT\n"
	const inside = "CABIN\tcab-1\n"
	for _, rows := range []string{exit + bed, bed + exit, inside + bed, bed, inside} {
		if err := validatePlayerState([]byte("1\n" + rows)); err != nil {
			t.Fatalf("valid %q: %v", rows, err)
		}
	}
	for _, rows := range []string{exit, exit + inside + bed, exit + exit + bed, exit + bed + bed,
		exit + "RESPAWN\t1\t-5\t3\t0\tcab-1\n", exit + "RESPAWN\t1\t-5\t3\t1\t\n",
		"CABIN_EXIT\t1\n" + bed} {
		if validatePlayerState([]byte("1\n"+rows)) == nil {
			t.Fatalf("accepted %q", rows)
		}
	}
}
