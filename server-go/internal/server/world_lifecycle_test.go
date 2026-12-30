package server

import (
	"errors"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldlease"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldsim"
)

func assertWorldLeaseGone(
	t *testing.T, f *worldSessionFixture, worldID, entity string,
	holder identity.ID, playerID int,
) {
	t.Helper()
	key := scopedLeaseEntity(worldID, entity)
	err := f.server.worldLeases.Authorize(key, holder, playerID)
	if !errors.Is(err, worldlease.ErrNoLease) {
		t.Fatalf("lease %q still writable: %v", key, err)
	}
}

func TestMemberDisconnectRevokesOnlyCurrentWorldAndConnection(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	acquireSimulation(t, f, f.member, "sim-leave", "creature:fish-leave")
	f.acquireLease(t, f.member, "topology-leave", "seatrucktopology:world")

	otherWorldKey := scopedLeaseEntity("world-other", "seatrucktopology:world")
	if _, err := f.server.worldLeases.Acquire(
		otherWorldKey, f.guest, f.member.PlayerID,
		worldlease.Transient, time.Minute,
	); err != nil {
		t.Fatal(err)
	}

	f.server.leaveRoom(f.member, "disconnected")

	simKey := scopedLeaseEntity(f.record.ID, "creature:fish-leave")
	if _, owned := f.server.worldSimulations.Get(simKey); owned {
		t.Fatal("disconnected player still owns simulation")
	}
	assertWorldLeaseGone(t, f, f.record.ID, "seatrucktopology:world",
		f.guest, f.member.PlayerID)
	if err := f.server.worldLeases.Authorize(
		otherWorldKey, f.guest, f.member.PlayerID,
	); err != nil {
		t.Fatalf("disconnect cleared another World: %v", err)
	}
	drainSessionMessages(f.host)
	f.acquireLease(t, f.host, "topology-after-leave", "seatrucktopology:world")
}

func TestKickRevokesIdentityOwnersBeforeRemovalBroadcast(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	acquireSimulation(t, f, f.member, "sim-kick", "creature:fish-kick")
	f.acquireLease(t, f.member, "topology-kick", "seatrucktopology:world")

	secondSim := scopedLeaseEntity(f.record.ID, "creature:fish-kick-stale")
	secondLease := scopedLeaseEntity(f.record.ID, "container:kick-stale")
	if _, err := f.server.worldSimulations.Acquire(
		secondSim, string(f.guest), f.member.PlayerID+10,
		worldsim.Transient, 30*time.Second,
	); err != nil {
		t.Fatal(err)
	}
	if _, err := f.server.worldLeases.Acquire(
		secondLease, f.guest, f.member.PlayerID+10,
		worldlease.Transient, time.Minute,
	); err != nil {
		t.Fatal(err)
	}
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	f.server.handleWorldMemberKick(f.host, proto.Message{
		Args: []string{f.record.ID, string(f.guest)},
	})

	releasedSimulations := 0
	sawRoomLeft := false
	for releasedSimulations < 2 {
		released := assertSessionMessage(t, f.host, "")
		switch released.Type {
		case proto.TypeSimChanged:
			if released.Arg(1) != "0" {
				t.Fatalf("release %d after kick = %#v", releasedSimulations, released)
			}
			releasedSimulations++
		case proto.TypeRoomLeft:
			sawRoomLeft = true
		default:
			t.Fatalf("unexpected message before all kick releases = %#v", released)
		}
	}
	if !sawRoomLeft {
		left := assertSessionMessage(t, f.host, "")
		if left.Type != proto.TypeRoomLeft {
			t.Fatalf("kick room leave after cleanup = %#v", left)
		}
	}
	kicked := assertSessionMessage(t, f.host, "")
	if kicked.Type != proto.TypeWorldMemberUpdated || kicked.Arg(2) != "kicked" {
		t.Fatalf("kick update after cleanup = %#v", kicked)
	}
	if _, owned := f.server.worldSimulations.Get(secondSim); owned {
		t.Fatal("stale connection simulation survived identity kick")
	}
	assertWorldLeaseGone(t, f, f.record.ID, "container:kick-stale",
		f.guest, f.member.PlayerID+10)
	assertWorldLeaseGone(t, f, f.record.ID, "seatrucktopology:world",
		f.guest, f.member.PlayerID)
	if f.member.Room != nil {
		t.Fatal("kicked client remained attached")
	}
}

func TestCoordinatorHandoffKeepsSurvivorAndRevokesDepartingAuthority(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	acquireSimulation(t, f, f.host, "sim-host", "creature:fish-host")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)
	acquireSimulation(t, f, f.member, "sim-member", "creature:fish-member")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)
	f.acquireLease(t, f.member, "topology-member", "seatrucktopology:world")
	f.acquireLease(t, f.host, "host-box", "container:handoff-host")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	f.server.leaveRoom(f.host, "disconnected")

	released := assertSessionMessage(t, f.member, "")
	if released.Type != proto.TypeSimChanged ||
		released.Arg(0) != "creature:fish-host" || released.Arg(1) != "0" {
		t.Fatalf("departing simulation release = %#v", released)
	}
	handoff := assertSessionMessage(t, f.member, "")
	if handoff.Type != proto.TypeWorldCoordinator ||
		sessionInt(t, handoff, 1) != f.member.PlayerID {
		t.Fatalf("handoff notice = %#v", handoff)
	}
	left := assertSessionMessage(t, f.member, "")
	if left.Type != proto.TypeRoomLeft || sessionInt(t, left, 0) != f.host.PlayerID {
		t.Fatalf("departing room notice = %#v", left)
	}
	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.Coordinator != f.guest ||
		f.member.Room == nil || !f.member.Room.IsHost(f.member.PlayerID) {
		t.Fatalf("handoff state = %#v, %v", record, err)
	}
	if err := f.server.worldSimulations.Authorize(
		scopedLeaseEntity(f.record.ID, "creature:fish-member"),
		string(f.guest), f.member.PlayerID,
	); err != nil {
		t.Fatalf("survivor simulation was revoked: %v", err)
	}
	if err := f.server.worldLeases.Authorize(
		scopedLeaseEntity(f.record.ID, "seatrucktopology:world"),
		f.guest, f.member.PlayerID,
	); err != nil {
		t.Fatalf("survivor topology lease was revoked: %v", err)
	}
	if _, owned := f.server.worldSimulations.Get(
		scopedLeaseEntity(f.record.ID, "creature:fish-host"),
	); owned {
		t.Fatal("departing coordinator simulation survived handoff")
	}
	assertWorldLeaseGone(t, f, f.record.ID, "container:handoff-host",
		f.creator, f.host.PlayerID)
	f.acquireLease(t, f.member, "member-host-box", "container:handoff-host")
	acquireSimulation(t, f, f.member, "member-host-sim", "creature:fish-host")
}

func TestWorldCloseRevokesWholeScopeBeforeAcknowledgement(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	acquireSimulation(t, f, f.member, "sim-close", "creature:fish-close")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)
	acquireSimulation(t, f, f.host, "sim-close-host", "creature:fish-close-host")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)
	f.acquireLease(t, f.member, "topology-close", "seatrucktopology:world")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	f.server.handleWorldClose(f.host, proto.Message{
		Args: []string{f.record.ID},
	})

	closed := assertSessionMessage(t, f.host, "")
	if closed.Type != proto.TypeWorldClosed {
		t.Fatalf("first close acknowledgement = %#v", closed)
	}
	if leases := f.server.worldSimulations.List(); len(leases) != 0 {
		t.Fatalf("simulation owners survived close: %#v", leases)
	}
	if leases := f.server.worldLeases.List(); len(leases) != 0 {
		t.Fatalf("resource/topology leases survived close: %#v", leases)
	}
}

func TestGracefulShutdownRevokesEveryWritableOwner(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	acquireSimulation(t, f, f.member, "sim-stop", "creature:fish-stop")
	f.acquireLease(t, f.member, "topology-stop", "seatrucktopology:world")

	f.server.Shutdown()

	if leases := f.server.worldSimulations.List(); len(leases) != 0 {
		t.Fatalf("simulation owners survived shutdown: %#v", leases)
	}
	if leases := f.server.worldLeases.List(); len(leases) != 0 {
		t.Fatalf("resource/topology leases survived shutdown: %#v", leases)
	}
	if f.server.worldPersistence.isActive(f.record.ID) {
		t.Fatal("persistent session survived shutdown")
	}
	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.Status != "OFFLINE" {
		t.Fatalf("world after shutdown = %#v, %v", record, err)
	}
}

func TestStaleCleanupCannotRevokeReconnectedConnection(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	reconnectedPlayerID := f.member.PlayerID + 99
	simKey := scopedLeaseEntity(f.record.ID, "creature:fish-reconnected")
	leaseKey := scopedLeaseEntity(f.record.ID, "seatrucktopology:world")
	if _, err := f.server.worldSimulations.Acquire(
		simKey, string(f.guest), reconnectedPlayerID,
		worldsim.Transient, 30*time.Second,
	); err != nil {
		t.Fatal(err)
	}
	if _, err := f.server.worldLeases.Acquire(
		leaseKey, f.guest, reconnectedPlayerID,
		worldlease.Transient, time.Minute,
	); err != nil {
		t.Fatal(err)
	}

	f.server.revokeClientWorldAuthority(
		f.record.ID, f.guest, f.member.PlayerID)

	if err := f.server.worldSimulations.Authorize(
		simKey, string(f.guest), reconnectedPlayerID,
	); err != nil {
		t.Fatalf("stale cleanup revoked simulation: %v", err)
	}
	if err := f.server.worldLeases.Authorize(
		leaseKey, f.guest, reconnectedPlayerID,
	); err != nil {
		t.Fatalf("stale cleanup revoked resource lease: %v", err)
	}
	f.server.revokeClientWorldAuthority(
		f.record.ID, f.guest, reconnectedPlayerID)
	if _, owned := f.server.worldSimulations.Get(simKey); owned {
		t.Fatal("current connection simulation was not revoked")
	}
	if err := f.server.worldLeases.Authorize(
		leaseKey, f.guest, reconnectedPlayerID,
	); !errors.Is(err, worldlease.ErrNoLease) {
		t.Fatalf("current connection resource lease was not revoked: %v", err)
	}
}

func TestHandoffDuringSnapshots(t *testing.T) {
	for _, route := range []string{"box-last", "tool-last", "released"} {
		t.Run(route, func(t *testing.T) {
			f := newWorldSessionFixture(t)
			f.openAndRead(t, f.host, false)
			f.openAndRead(t, f.member, true)
			f.markRestored(t, f.host)
			f.markRestored(t, f.member)
			f.acquireLease(t, f.member, "box", "container:box")
			f.acquireLease(t, f.member, "tool", "energy:tool")
			s, id := f.server, f.record.ID
			begin := proto.Message{Args: []string{"pending"}}
			s.handleContSyncBegin(f.host, begin)
			s.handleEnergySyncBegin(f.host, begin)
			s.handleCont(f.host, proto.Message{Type: proto.TypeContSync,
				Args: []string{"old", "pending", "0", "1", "stale", "42", ""}})
			s.handleEnergy(f.host, proto.Message{Type: proto.TypeEnergySnapshot,
				Args: []string{"pending", "old", "0", "stale-cell", "42", "0.5"}})
			box := proto.Message{Type: proto.TypeContMove, Args: []string{"cell", "box", "42"}}
			tool := proto.Message{Type: proto.TypeEnergySet, Args: []string{"tool", "0", "cell", "42", "0.7"}}
			if route == "box-last" {
				s.handleEnergy(f.member, tool)
				s.handleCont(f.member, box)
			} else {
				s.handleCont(f.member, box)
				s.handleEnergy(f.member, tool)
			}
			if route == "released" {
				for _, key := range []string{"container:box", "energy:tool"} {
					s.handleLeaseRelease(f.member, proto.Message{Args: []string{key}})
				}
			}
			state := s.worldPersistence.active[id]
			if len(state.containerSyncs) != 1 || len(state.energySyncs) != 1 || len(s.containerSyncs[id].buffered) != 1 || len(s.energySyncs[id].buffered) != 1 {
				t.Fatal("missing snapshot or queued mutation before handoff")
			}
			drainSessionMessages(f.member)
			s.leaveRoom(f.host, "disconnected")
			if !f.member.Room.IsHost(f.member.PlayerID) || s.containerSyncs[id] != nil || s.energySyncs[id] != nil || len(state.containerSyncs)+len(state.energySyncs) != 0 {
				t.Fatal("handoff left the old snapshot barriers active")
			}
			first, second := box.Type, tool.Type
			switch route {
			case "box-last":
				first, second = second, first
			case "released":
				first, second = proto.TypeLeaseDenied, proto.TypeLeaseDenied
			}
			for _, want := range []string{first, second, proto.TypeWorldCoordinator, proto.TypeRoomLeft} {
				if got := assertSessionMessage(t, f.member, ""); got.Type != want {
					t.Fatalf("got %v, want %s", got, want)
				}
			}
			check := func() {
				t.Helper()
				state := s.worldPersistence.active[id]
				_, inBox := state.containers["box"]["cell"]
				slot := state.energy[energyKey("tool", 0)]
				if inBox != (route == "box-last") || slot.Exists != (route == "tool-last") ||
					(slot.Exists && slot.BatteryUID != "cell") || len(state.containers["old"]) != 0 ||
					state.energy[energyKey("old", 0)].Exists {
					t.Fatalf("unexpected state after handoff: box=%v slot=%+v", inBox, slot)
				}
			}
			check()
			revision := state.store.LatestRevision()
			if err := s.worldPersistence.detach(id); err != nil {
				t.Fatal(err)
			}
			if err := s.worldPersistence.prepare(id, revision); err != nil {
				t.Fatal(err)
			}
			check()
		})
	}
}

func TestHandoffPreservesOrderedItemTransfer(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	s, id := f.server, f.record.ID
	f.acquireLease(t, f.member, "source", "container:source")
	f.acquireLease(t, f.member, "dest", "container:dest")
	f.acquireLease(t, f.host, "third", "container:third")
	move := func(to string) proto.Message {
		return proto.Message{Type: proto.TypeContMove, Args: []string{"item", to, "42"}}
	}
	s.handleCont(f.member, move("source"))
	s.handleContSyncBegin(f.host, proto.Message{Args: []string{"partial"}})
	s.handleCont(f.member, proto.Message{Type: proto.TypeContTake, Args: []string{"item", "source"}})
	s.handleLeaseRelease(f.member, proto.Message{Args: []string{"container:source", "source"}})
	drainSessionMessages(f.host)
	s.handleCont(f.host, move("third"))
	if got := assertSessionMessage(t, f.host, ""); got.Type != proto.TypeLeaseDenied {
		t.Fatal("another player used pending take")
	}
	s.handleCont(f.member, move("dest"))
	s.handleLeaseRelease(f.member, proto.Message{Args: []string{"container:dest", "dest"}})
	if len(s.containerSyncs[id].worldMutations) != 2 {
		t.Fatal("valid take/move not queued")
	}
	drainSessionMessages(f.member)
	s.leaveRoom(f.host, "disconnected")
	for _, kind := range []string{proto.TypeContTake, proto.TypeContMove, proto.TypeWorldCoordinator} {
		if got := assertSessionMessage(t, f.member, ""); got.Type != kind {
			t.Fatalf("got %v want %s", got, kind)
		}
	}
	boxes := s.worldPersistence.active[id].containers
	if _, ok := boxes["dest"]["item"]; !ok || len(boxes["source"])+len(boxes["third"]) != 0 {
		t.Fatal("incorrect final item owner")
	}
}
