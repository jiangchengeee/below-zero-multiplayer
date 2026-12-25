package server

import (
	"strconv"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestBaseMachineExclusiveClaimAndRuntimeFields(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	uid := "basemachine:fabricator:base:path"
	entity := "basemachine:" + uid

	acquireSimulation(t, f, f.host, "sim-machine-host", entity)
	if notice := assertSessionMessage(t, f.member, ""); notice.Type != proto.TypeSimChanged {
		t.Fatalf("initial machine owner notice = %#v", notice)
	}
	// Starting a craft on another client uses the exclusive claim path.
	f.server.handleSimAcquire(f.member, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{"sim-machine-member", entity, "exclusive", "12000"},
	})
	memberGrant := assertSessionMessage(t, f.member, "")
	if memberGrant.Type != proto.TypeSimGranted ||
		memberGrant.Arg(3) != "2" {
		t.Fatalf("exclusive grant = %#v", memberGrant)
	}
	memberChanged := assertSessionMessage(t, f.member, "")
	if memberChanged.Type != proto.TypeSimChanged ||
		memberChanged.Arg(3) != "exclusive" ||
		memberChanged.Arg(4) != "2" {
		t.Fatalf("exclusive member change = %#v", memberChanged)
	}
	hostChanged := assertSessionMessage(t, f.host, "")
	if hostChanged.Type != proto.TypeSimChanged ||
		sessionInt(t, hostChanged, 1) != f.member.PlayerID {
		t.Fatalf("preempted owner notice = %#v", hostChanged)
	}

	f.acquireLease(t, f.host, "lease-machine-old", entity)
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"basemachine", uid, "kind", "fabricator",
			"recipe", "42", "progress", "0.25",
			"in_progress", "1", "craft_duration", "8",
		},
	})
	assertSessionMessage(t, f.host,
		"WORLD_ERROR entity simulation_not_owned")
	f.server.handleLeaseRelease(f.host, proto.Message{
		Args: []string{entity},
	})

	f.acquireLease(t, f.member, "lease-machine-new", entity)
	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"basemachine", uid, "kind", "fabricator",
			"recipe", "42", "progress", "0.25",
			"in_progress", "1", "craft_duration", "8",
			"num_crafted", "1",
		},
	})
	if own := assertSessionMessage(t, f.member, ""); own.Type != proto.TypeEntityFields {
		t.Fatalf("machine owner response = %#v", own)
	}
	if host := assertSessionMessage(t, f.host, ""); host.Type != proto.TypeEntityFields {
		t.Fatalf("machine broadcast = %#v", host)
	}

	f.server.worldPersistence.mu.Lock()
	saved := f.server.worldPersistence.active[f.record.ID].durableEntities[durableEntityKey("basemachine", uid)]
	f.server.worldPersistence.mu.Unlock()
	if !saved.Present || saved.Fields["recipe"] != "42" ||
		saved.Fields["progress"] != "0.25" ||
		saved.Fields["craft_duration"] != "8" ||
		saved.Fields["num_crafted"] != "1" {
		t.Fatalf("persisted machine = %#v", saved)
	}
}

func TestBaseMachineContinuousFieldsCoalesceButRecipeTransitionsDoNot(t *testing.T) {
	next := persistedDurableEntity{
		Kind: "basemachine", UID: "filtration:base:path", Present: true,
		Fields: map[string]string{
			"kind": "filtration", "water_time": "10", "salt_time": "20",
		},
	}
	if !durableFieldCoalesces("basemachine", next,
		map[string]string{"water_time": "10"}) {
		t.Fatal("continuous filtration timer should coalesce")
	}
	fabricator := persistedDurableEntity{
		Kind: "basemachine", UID: "fabricator:base:path", Present: true,
		Fields: map[string]string{
			"kind": "fabricator", "recipe": "42",
			"in_progress": "1", "progress": "0.5",
		},
	}
	if !durableFieldCoalesces("basemachine", fabricator,
		map[string]string{"progress": "0.5"}) {
		t.Fatal("in-flight craft progress should coalesce")
	}
	if durableFieldCoalesces("basemachine", fabricator,
		map[string]string{"recipe": "42"}) {
		t.Fatal("recipe start/change must persist immediately")
	}
	if durableFieldCoalesces("basemachine", fabricator,
		map[string]string{"in_progress": "0"}) {
		t.Fatal("craft completion must persist immediately")
	}
}

func TestBaseMachineDirtyBatchBoundsRevisionsAndFsyncs(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.markRestored(t, f.host)
	uid := "basemachine:filtration:dirty-batch"
	entity := "basemachine:" + uid
	acquireSimulation(t, f, f.host, "sim-dirty-batch", entity)
	f.acquireLease(t, f.host, "lease-dirty-batch", entity)

	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"basemachine", uid, "kind", "filtration", "water_time", "0",
		},
	})
	if own := assertSessionMessage(t, f.host, ""); own.Type != proto.TypeEntityFields {
		t.Fatalf("initial machine write = %#v", own)
	}
	revision := func() uint64 {
		f.server.worldPersistence.mu.Lock()
		state := f.server.worldPersistence.active[f.record.ID]
		store := state.store
		f.server.worldPersistence.mu.Unlock()
		return store.LatestRevision()
	}
	startRevision := revision()

	for value := 1; value <= 100; value++ {
		f.server.handleEntityFields(f.host, proto.Message{
			Type: proto.TypeEntityFields,
			Args: []string{
				"basemachine", uid,
				"water_time", strconv.Itoa(value),
			},
		})
		message := assertSessionMessage(t, f.host, "")
		if message.Type != proto.TypeEntityFields {
			t.Fatalf("continuous broadcast %d = %#v", value, message)
		}
	}
	if got := revision(); got != startRevision {
		t.Fatalf("100 continuous updates advanced revision %d -> %d",
			startRevision, got)
	}

	time.Sleep(2100 * time.Millisecond)
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"basemachine", uid, "water_time", "101",
		},
	})
	assertSessionMessage(t, f.host, "")
	if got := revision(); got != startRevision+1 {
		t.Fatalf("dirty flush revision = %d, want %d",
			got, startRevision+1)
	}

	criticalRevision := revision()
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"basemachine", uid,
			"recipe", "42", "in_progress", "1",
		},
	})
	assertSessionMessage(t, f.host, "")
	if got := revision(); got != criticalRevision+1 {
		t.Fatalf("critical machine transition revision = %d, want %d",
			got, criticalRevision+1)
	}

	f.server.worldPersistence.mu.Lock()
	state := f.server.worldPersistence.active[f.record.ID]
	persisted := state.durableEntities[durableEntityKey("basemachine", uid)]
	f.server.worldPersistence.mu.Unlock()
	if persisted.Fields["water_time"] != "101" ||
		persisted.Fields["recipe"] != "42" ||
		persisted.Fields["in_progress"] != "1" {
		t.Fatalf("persisted dirty batch = %#v", persisted)
	}
}
