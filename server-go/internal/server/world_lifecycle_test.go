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

func TestKickRevokesIdentityOwnersBeforeBlockedBroadcast(t *testing.T) {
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

	for index := 0; index < 2; index++ {
		released := assertSessionMessage(t, f.host, "")
		if released.Type != proto.TypeSimChanged || released.Arg(1) != "0" {
			t.Fatalf("release %d before kick update = %#v", index, released)
		}
	}
	blocked := assertSessionMessage(t, f.host, "")
	if blocked.Type != proto.TypeWorldMemberUpdated || blocked.Arg(2) != "blocked" {
		t.Fatalf("kick update after cleanup = %#v", blocked)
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

func TestReadOnlyDowngradeRevokesSimulationBeforeRoleUpdate(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	acquireSimulation(t, f, f.member, "sim-readonly",
		"creature:fish-readonly")
	f.acquireLease(t, f.member, "topology-readonly", "seatrucktopology:world")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	f.server.handleWorldMemberRole(f.host, proto.Message{
		Args: []string{f.record.ID, string(f.guest), "readonly"},
	})

	released := assertSessionMessage(t, f.host, "")
	if released.Type != proto.TypeSimChanged || released.Arg(1) != "0" {
		t.Fatalf("simulation was not revoked first: %#v", released)
	}
	updated := assertSessionMessage(t, f.host, "")
	if updated.Type != proto.TypeWorldMemberUpdated ||
		updated.Arg(2) != "readonly" {
		t.Fatalf("role update order = %#v", updated)
	}
	assertWorldLeaseGone(t, f, f.record.ID, "seatrucktopology:world",
		f.guest, f.member.PlayerID)
	f.acquireLease(t, f.host, "topology-after-readonly",
		"seatrucktopology:world")
	acquireSimulation(t, f, f.host, "sim-after-readonly",
		"creature:fish-readonly")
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
