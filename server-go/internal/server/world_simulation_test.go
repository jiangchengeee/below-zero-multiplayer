package server

import (
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func acquireSimulation(
	t *testing.T, f *worldSessionFixture, client *hub.Client,
	requestID, entity string,
) {
	acquireSimulationKind(t, f, client, requestID, entity, "transient")
}

func acquireSimulationKind(
	t *testing.T, f *worldSessionFixture, client *hub.Client,
	requestID, entity, kind string,
) {
	t.Helper()
	f.server.handleSimAcquire(client, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{requestID, entity, kind, "12000"},
	})
	granted := assertSessionMessage(t, client, "")
	if granted.Type != proto.TypeSimGranted || granted.Arg(0) != requestID ||
		granted.Arg(1) != entity || granted.Arg(3) == "" {
		t.Fatalf("simulation grant = %#v", granted)
	}
	changed := assertSessionMessage(t, client, "")
	if changed.Type != proto.TypeSimChanged || changed.Arg(0) != entity ||
		sessionInt(t, changed, 1) != client.PlayerID ||
		changed.Arg(3) != kind || changed.Arg(4) != granted.Arg(3) {
		t.Fatalf("own simulation change = %#v", changed)
	}
}

func TestVehicleSimulationRequiresExclusiveDriverClaim(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	// Version 1.0.0 clients tried to claim every loaded vehicle with a
	// transient lease. Idle observers must never become vehicle simulators.
	f.server.handleSimAcquire(f.member, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{"idle-observer", "vehicle:truck-1", "transient", "12000"},
	})
	assertSessionMessage(t, f.member,
		"SIM_DENIED idle-observer vehicle:truck-1 invalid_request")

	acquireSimulationKind(
		t, f, f.host, "driver-host", "vehicle:truck-1", "exclusive")
	assertSessionMessage(t, f.member, "")
	f.server.handleSimAcquire(f.member, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{"driver-member", "vehicle:truck-1", "exclusive", "12000"},
	})
	assertSessionMessage(t, f.member,
		"SIM_DENIED driver-member vehicle:truck-1 busy")

	f.server.handleSimRelease(f.host, proto.Message{
		Type: proto.TypeSimRelease,
		Args: []string{"vehicle:truck-1"},
	})
	assertSessionMessage(t, f.host, "")
	assertSessionMessage(t, f.member, "")
	acquireSimulationKind(
		t, f, f.member, "driver-member", "vehicle:truck-1", "exclusive")
	assertSessionMessage(t, f.host, "")
}

func TestPersistentLegacyVehicleMotionLanesRequireExactDriverOwner(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	ent := proto.Message{
		Type: proto.TypeEnt,
		Args: []string{
			"truck-1", "1", "2", "3", "0", "0", "0", "1", "1",
		},
	}
	health := proto.Message{
		Type: proto.TypeVehHealth,
		Args: []string{"truck-1", "0.8", "0.7"},
	}
	f.server.handleEnt(f.member, ent, 0)
	f.server.handleVehHealth(f.member, health)
	select {
	case raw := <-f.host.Send:
		t.Fatalf("observer published persistent vehicle motion: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}

	acquireSimulationKind(
		t, f, f.host, "driver", "vehicle:truck-1", "exclusive")
	assertSessionMessage(t, f.member, "")
	f.server.handleEnt(f.host, ent, 0)
	if received := assertSessionMessage(t, f.member, ""); received.Type != proto.TypeEnt ||
		received.Arg(0) != "1" || received.Arg(1) != "truck-1" {
		t.Fatalf("authorized ENT broadcast = %#v", received)
	}
	f.server.handleVehHealth(f.host, health)
	if received := assertSessionMessage(t, f.member, ""); received.Type != proto.TypeVehHealth ||
		received.Arg(0) != "1" || received.Arg(1) != "truck-1" {
		t.Fatalf("authorized VEHH broadcast = %#v", received)
	}
}

func TestSimulationOwnershipAuthorizesOnlyCurrentOwner(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	acquireSimulation(t, f, f.member, "sim-member", "creature:fish-1")
	hostChanged := assertSessionMessage(t, f.host, "")
	if hostChanged.Type != proto.TypeSimChanged ||
		hostChanged.Arg(0) != "creature:fish-1" ||
		sessionInt(t, hostChanged, 1) != f.member.PlayerID {
		t.Fatalf("host simulation notice = %#v", hostChanged)
	}

	f.server.handleSimAcquire(f.host, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{"sim-host", "creature:fish-1", "transient", "12000"},
	})
	assertSessionMessage(t, f.host, "SIM_DENIED sim-host creature:fish-1 busy")

	// A non-coordinator simulator needs no second resource lease.
	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"creature", "fish-1", "x", "4", "y", "5", "z", "6",
			"qx", "0", "qy", "0", "qz", "0", "qw", "1",
		},
	})
	if own := assertSessionMessage(t, f.member, ""); own.Type != proto.TypeEntityFields {
		t.Fatalf("owner mutation response = %#v", own)
	}
	assertSessionMessage(t, f.host, "ENTITY_FIELDS 2 creature fish-1 "+
		"qw 1 qx 0 qy 0 qz 0 x 4 y 5 z 6")

	f.acquireLease(t, f.host, "lease-host", "creature:fish-1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"creature", "fish-1", "x", "9", "y", "9", "z", "9",
		},
	})
	assertSessionMessage(t, f.host,
		"WORLD_ERROR entity simulation_not_owned")
	f.server.handleLeaseRelease(f.host, proto.Message{
		Args: []string{"creature:fish-1"},
	})
}

func TestSimulationRenewReleaseAndDisconnectReassignOwnership(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	acquireSimulation(t, f, f.member, "sim-member", "creature:fish-2")
	assertSessionMessage(t, f.host, "")

	f.server.handleSimRenew(f.member, proto.Message{
		Type: proto.TypeSimRenew,
		Args: []string{"renew-member", "creature:fish-2", "12000"},
	})
	renewed := assertSessionMessage(t, f.member, "")
	if renewed.Type != proto.TypeSimGranted || renewed.Arg(3) != "2" {
		t.Fatalf("simulation renewal = %#v", renewed)
	}
	changed := assertSessionMessage(t, f.member, "")
	if changed.Type != proto.TypeSimChanged || changed.Arg(4) != "2" {
		t.Fatalf("renewal broadcast = %#v", changed)
	}
	hostChanged := assertSessionMessage(t, f.host, "")
	if hostChanged.Type != proto.TypeSimChanged || hostChanged.Arg(4) != "2" {
		t.Fatalf("host renewal broadcast = %#v", hostChanged)
	}

	f.server.leaveRoom(f.member, "disconnected")
	released := assertSessionMessage(t, f.host, "")
	if released.Type != proto.TypeSimChanged ||
		released.Arg(0) != "creature:fish-2" ||
		released.Arg(1) != "0" {
		t.Fatalf("disconnect simulation release = %#v", released)
	}
	assertSessionMessage(t, f.host, "ROOM_LEFT 2 guest")

	// Once the previous holder is gone, another connected member can claim it.
	acquireSimulation(t, f, f.host, "sim-host", "creature:fish-2")
}

func TestWorldCloseReleasesAllSimulationOwnership(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	acquireSimulation(t, f, f.member, "sim-member", "creature:fish-close")
	assertSessionMessage(t, f.host, "")

	f.server.handleWorldClose(f.host, proto.Message{Args: []string{f.record.ID}})
	closed := assertSessionMessage(t, f.host, "")
	if closed.Type != proto.TypeWorldClosed {
		t.Fatalf("close response = %#v", closed)
	}
	if leases := f.server.worldSimulations.List(); len(leases) != 0 {
		t.Fatalf("simulation leases survived close: %#v", leases)
	}
}

func TestCreatureBLiteSemanticsAreOwnerAuthoritativeAndPersisted(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	acquireSimulation(t, f, f.member, "sim-semantics", "creature:cryptosuchus-1")
	assertSessionMessage(t, f.host, "")

	f.acquireLease(t, f.member, "lease-semantics",
		"creature:cryptosuchus-1")
	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"creature", "cryptosuchus-1",
			"target_kind", "player", "target_uid", "not-a-player",
			"target_locked", "1", "aggression", "0.75",
		},
	})
	assertSessionMessage(t, f.member,
		"WORLD_ERROR entity state_write_failed")

	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"creature", "cryptosuchus-1",
			"target_kind", "player", "target_uid", "1",
			"target_locked", "1", "aggression", "0.75",
			"action", "attack", "home_x", "10", "home_y", "-2", "home_z", "3.5",
		},
	})
	own := assertSessionMessage(t, f.member, "")
	if own.Type != proto.TypeEntityFields {
		t.Fatalf("semantic owner response = %#v", own)
	}
	received := assertSessionMessage(t, f.host, "")
	if received.Type != proto.TypeEntityFields ||
		received.Arg(2) != "cryptosuchus-1" {
		t.Fatalf("semantic broadcast = %#v", received)
	}
	f.server.handleLeaseRelease(f.member, proto.Message{
		Args: []string{"creature:cryptosuchus-1"},
	})

	f.server.worldPersistence.mu.Lock()
	state := f.server.worldPersistence.active[f.record.ID]
	entity := state.durableEntities[durableEntityKey("creature", "cryptosuchus-1")]
	f.server.worldPersistence.mu.Unlock()
	if !entity.Present || entity.Fields["target_kind"] != "player" ||
		entity.Fields["target_uid"] != "1" ||
		entity.Fields["target_locked"] != "1" ||
		entity.Fields["aggression"] != "0.75" ||
		entity.Fields["action"] != "attack" ||
		entity.Fields["home_x"] != "10" {
		t.Fatalf("persisted B-lite semantics = %#v", entity)
	}
}

func TestSimulationExclusiveCannotBeDowngradedByTransientRequest(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	entity := "basemachine:basemachine:filtration:base:path"
	f.server.handleSimAcquire(f.member, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{"sim-exclusive", entity, "exclusive", "12000"},
	})
	granted := assertSessionMessage(t, f.member, "")
	if granted.Type != proto.TypeSimGranted {
		t.Fatalf("exclusive grant = %#v", granted)
	}
	assertSessionMessage(t, f.member, "") // own SIM_CHANGED
	assertSessionMessage(t, f.host, "")   // preempted old owner

	f.server.handleSimAcquire(f.member, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{"sim-downgrade", entity, "transient", "12000"},
	})
	assertSessionMessage(t, f.member,
		"SIM_DENIED sim-downgrade "+entity+" kind_change")
}

func TestSeaTruckDriverMotionSurvivesRestart(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	p, id := f.server.worldPersistence, f.record.ID
	if _, _, err := p.applyDurableEntity(id, f.creator, "vehicle", "cab", map[string]string{"class": "seatruck", "docked": "0"}, false); err != nil {
		t.Fatal(err)
	}
	acquireSimulationKind(t, f, f.host, "drive", "vehicle:cab", "exclusive")
	move := func(x, q string) proto.Message {
		return proto.Message{Type: proto.TypeEnt, Args: []string{"cab", x, "-5", "1", "0", "0", "0", q, "1"}}
	}
	f.server.handleEnt(f.host, move("32", "1"), 1)
	f.server.handleEnt(f.host, move("141", "1"), 0)
	f.server.handleEnt(f.host, move("999", "0"), 0)
	f.server.handleEnt(f.member, move("999", "1"), 0)
	f.server.handleSimRelease(f.host, proto.Message{Args: []string{"vehicle:cab"}})
	f.server.handleEnt(f.host, move("999", "1"), 0)
	p.finish(id)
	if err := p.prepare(id, 0); err != nil {
		t.Fatal(err)
	}
	saved, _ := p.currentDurableEntity(id, "vehicle", "cab")
	if saved.Fields["x"] != "141" || saved.Fields["pose_rev"] != "2" {
		t.Fatalf("parked pose lost or overwritten: %v", saved.Fields)
	}
}
