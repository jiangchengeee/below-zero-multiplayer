package server

import (
	"encoding/base64"
	"strings"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestDurableFireFieldsMergeAndMonotonicExtinguish(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	f.server.handleEntityLoaded(f.host, proto.Message{
		Args: []string{"fire", "fire:box:1"},
	})
	f.server.handleEntityLoaded(f.member, proto.Message{
		Args: []string{"fire", "fire:box:1"},
	})

	f.acquireLease(t, f.host, "fire-1", "fire:fire:box:1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"fire", "fire:box:1", "health", "0.8", "active", "1"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"fire:fire:box:1"}})
	first := assertSessionMessage(t, f.member, "")
	if first.Type != proto.TypeEntityFields ||
		!strings.Contains(strings.Join(first.Args, " "), "health 0.8") {
		t.Fatalf("first fire update = %#v", first)
	}
	drainSessionMessages(f.host)

	f.acquireLease(t, f.host, "fire-out", "fire:fire:box:1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"fire", "fire:box:1", "active", "0", "health", "0"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"fire:fire:box:1"}})
	out := assertSessionMessage(t, f.member, "")
	if out.Type != proto.TypeEntityFields {
		t.Fatalf("extinguish = %#v", out)
	}

	// A delayed snapshot may not reignite an extinguished fire.
	drainSessionMessages(f.host)
	f.acquireLease(t, f.host, "fire-stale", "fire:fire:box:1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"fire", "fire:box:1", "health", "0.9", "active", "1"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"fire:fire:box:1"}})
	select {
	case raw := <-f.member.Send:
		t.Fatalf("extinguished fire reignited: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}

	f.server.handleWorldRestoreRequest(f.member, proto.Message{Args: []string{f.record.ID}})
	begin := assertSessionMessage(t, f.member, "")
	durable := assertSessionMessage(t, f.member, "")
	end := assertSessionMessage(t, f.member, "")
	if begin.Type != proto.TypeWorldRestoreBegin ||
		durable.Type != proto.TypeWorldRestoreEntity ||
		durable.Arg(2) != "fire" || durable.Arg(3) != "fire:box:1" ||
		!strings.Contains(strings.Join(durable.Args, " "), "active 0") ||
		end.Type != proto.TypeWorldRestoreEnd {
		t.Fatalf("fire restore = %#v / %#v / %#v", begin, durable, end)
	}
}

func TestDurableLiveDeltaWaitsForRecipientInWorld(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	f.server.handleEntityLoaded(f.host, proto.Message{
		Args: []string{"fire", "fire:box:1"},
	})
	f.server.handleEntityLoaded(f.member, proto.Message{
		Args: []string{"fire", "fire:box:1"},
	})

	// Restore finished, but the guest is still in Unity WaitScreen and has
	// not sent INWORLD yet.
	delete(f.server.inWorld, f.member)
	f.acquireLease(t, f.host, "fire-wait-1", "fire:fire:box:1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"fire", "fire:box:1", "health", "0.7"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"fire:fire:box:1"}})
	drainSessionMessages(f.host)
	f.acquireLease(t, f.host, "fire-wait-2", "fire:fire:box:1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"fire", "fire:box:1", "active", "1"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"fire:fire:box:1"}})
	drainSessionMessages(f.host)

	select {
	case raw := <-f.member.Send:
		t.Fatalf("loading member received live durable delta: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}

	f.server.handleInWorld(f.member)
	caughtUp := assertSessionMessage(t, f.member, "")
	joined := strings.Join(caughtUp.Args, " ")
	if caughtUp.Type != proto.TypeWorldRestoreEntity ||
		!strings.Contains(joined, "health 0.7") ||
		!strings.Contains(joined, "active 1") {
		t.Fatalf("INWORLD catch-up = %#v", caughtUp)
	}
}

func TestDurableCatchUpUsesCurrentInterestAndTombstone(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	delete(f.server.inWorld, f.member)
	f.server.handleEntityLoaded(f.member, proto.Message{
		Args: []string{"fire"},
	})

	f.acquireLease(t, f.host, "fire-tombstone", "fire:fire:box:1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"fire", "fire:box:1", "health", "0.4", "active", "1"},
	})
	f.server.handleEntityRemove(f.host, proto.Message{
		Type: proto.TypeEntityRemove,
		Args: []string{"fire", "fire:box:1"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"fire:fire:box:1"}})
	drainSessionMessages(f.host)

	// The member explicitly reported no loaded fire entities. INWORLD must
	// not resurrect or send the tombstone until interest is reported.
	f.server.handleInWorld(f.member)
	select {
	case raw := <-f.member.Send:
		t.Fatalf("unloaded durable entity delivered at INWORLD: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}

	f.server.handleEntityLoaded(f.member, proto.Message{
		Args: []string{"fire", "fire:box:1"},
	})
	restored := assertSessionMessage(t, f.member, "")
	if restored.Type != proto.TypeWorldRestoreEntity ||
		restored.Arg(4) != "0" {
		t.Fatalf("interest durable tombstone = %#v", restored)
	}
}

func TestDurableCreatureDeathAndWorldItemIdentityAreMonotonic(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	acquireSimulation(t, f, f.host, "fish-sim", "creature:fish-1")
	f.acquireLease(t, f.host, "creature-1", "creature:fish-1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"creature", "fish-1", "health", "0", "dead", "1"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"creature:fish-1"}})
	drainSessionMessages(f.host)

	f.acquireLease(t, f.host, "creature-2", "creature:fish-1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"creature", "fish-1", "health", "0.7", "dead", "0"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"creature:fish-1"}})
	select {
	case raw := <-f.host.Send:
		t.Fatalf("dead creature resurrected: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}

	f.acquireLease(t, f.host, "item-1", "worlditem:item-1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"worlditem", "item-1", "tech", "42", "kind", "drop",
			"x", "1", "y", "2", "z", "3",
			"qx", "0", "qy", "0", "qz", "0", "qw", "1",
		},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"worlditem:item-1"}})
	drainSessionMessages(f.host)

	// Reusing a UID for a different TechType is rejected.
	f.acquireLease(t, f.host, "item-2", "worlditem:item-1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"worlditem", "item-1", "tech", "99"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"worlditem:item-1"}})
	assertSessionMessage(t, f.host, "WORLD_ERROR entity state_write_failed")
}

func TestCreatureBehaviorFieldsRequireSimulationAuthority(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	f.acquireLease(t, f.member, "member-creature", "creature:fish-behavior")
	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"creature", "fish-behavior",
			"x", "1", "y", "2", "z", "3",
			"qx", "0", "qy", "0", "qz", "0", "qw", "1",
			"vx", "0.5", "vy", "0", "vz", "0",
		},
	})
	assertSessionMessage(t, f.member,
		"WORLD_ERROR entity simulation_not_owned")
	f.server.handleLeaseRelease(f.member, proto.Message{Args: []string{
		"creature:fish-behavior",
	}})

	acquireSimulationKind(
		t, f, f.host, "host-creature-sim",
		"creature:fish-behavior", "exclusive")
	assertSessionMessage(t, f.member, "") // host SIM_CHANGED
	f.acquireLease(t, f.host, "host-creature", "creature:fish-behavior")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"creature", "fish-behavior",
			"x", "1", "y", "2", "z", "3",
			"qx", "0", "qy", "0", "qz", "0", "qw", "1",
			"vx", "0.5", "vy", "0", "vz", "0",
		},
	})
	if message := assertSessionMessage(t, f.host, ""); message.Type != proto.TypeEntityFields {
		t.Fatalf("owner creature behavior response = %#v", message)
	}
}

func TestVehicleClassIsImmutableAndMaxPowerPersists(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	acquireSimulationKind(
		t, f, f.host, "truck-host", "vehicle:truck-1", "exclusive")
	assertSessionMessage(t, f.member, "") // host SIM_CHANGED
	f.acquireLease(t, f.host, "truck-1", "vehicle:truck-1")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"vehicle", "truck-1", "class", "seatruck",
			"power", "0.5", "maxpower", "100",
		},
	})
	assertSessionMessage(t, f.host, "")
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"vehicle:truck-1"}})
	f.server.handleSimRelease(f.host, proto.Message{
		Type: proto.TypeSimRelease,
		Args: []string{"vehicle:truck-1"},
	})
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	acquireSimulationKind(
		t, f, f.member, "truck-member", "vehicle:truck-1", "exclusive")
	f.acquireLease(t, f.member, "truck-2", "vehicle:truck-1")
	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"vehicle", "truck-1", "class", "exosuit"},
	})
	assertSessionMessage(t, f.member,
		"WORLD_ERROR entity state_write_failed")
}

func TestVehicleDockingFieldsPersistAndValidate(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.acquireLease(t, f.host, "truck-dock", "vehicle:truck-dock")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"vehicle", "truck-dock", "class", "seatruck",
			"docked", "1", "dock_bay", "bay-1", "dock_type", "1",
		},
	})
	assertSessionMessage(t, f.host, "")
	f.server.worldPersistence.mu.Lock()
	entity := f.server.worldPersistence.active[f.record.ID].
		durableEntities[durableEntityKey("vehicle", "truck-dock")]
	f.server.worldPersistence.mu.Unlock()
	if entity.Fields["docked"] != "1" ||
		entity.Fields["dock_bay"] != "bay-1" ||
		entity.Fields["dock_type"] != "1" {
		t.Fatalf("docking fields were not persisted: %#v", entity.Fields)
	}

	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"vehicle", "truck-dock", "dock_type", "9"},
	})
	assertSessionMessage(t, f.host,
		"WORLD_ERROR entity invalid_entity_fields")
}

func TestAttachedSeaTruckModulesCannotPublishIndependentPose(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.markRestored(t, f.host)

	f.acquireLease(t, f.host, "topology", "seatrucktopology:world")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"seatrucktopology", "world", "delta", serverTopologyChain,
		},
	})
	assertSessionMessage(t, f.host, "")
	f.server.handleLeaseRelease(f.host, proto.Message{
		Args: []string{"seatrucktopology:world"},
	})

	acquireSimulationKind(
		t, f, f.host, "main-driver", "vehicle:A", "exclusive")
	f.acquireLease(t, f.host, "main-pose", "vehicle:A")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"vehicle", "A", "class", "seatruck",
			"x", "10", "y", "20", "z", "30",
			"qx", "0", "qy", "0", "qz", "0", "qw", "1",
			"pose_rev", "2",
		},
	})
	if message := assertSessionMessage(t, f.host, ""); message.Type != proto.TypeEntityFields {
		t.Fatalf("main cab pose response = %#v", message)
	}
	f.server.handleLeaseRelease(f.host, proto.Message{
		Args: []string{"vehicle:A"},
	})

	f.server.handleSimAcquire(f.host, proto.Message{
		Type: proto.TypeSimAcquire,
		Args: []string{
			"module-driver", "vehicle:B", "exclusive", "12000",
		},
	})
	assertSessionMessage(t, f.host,
		"SIM_DENIED module-driver vehicle:B invalid_request")
	f.acquireLease(t, f.host, "module-pose", "vehicle:B")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"vehicle", "B", "class", "seatruck",
			"x", "999", "y", "999", "z", "999",
			"qx", "0", "qy", "0", "qz", "0", "qw", "1",
			"pose_rev", "2",
		},
	})
	assertSessionMessage(t, f.host,
		"WORLD_ERROR entity simulation_not_owned")
}

func TestDockedVehicleCannotPersistFreePose(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.markRestored(t, f.host)
	acquireSimulationKind(
		t, f, f.host, "exo-driver", "vehicle:exo-dock", "exclusive")
	f.acquireLease(t, f.host, "exo-lease", "vehicle:exo-dock")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"vehicle", "exo-dock", "class", "exosuit",
			"docked", "1", "dock_bay", "bay-1", "dock_type", "3",
		},
	})
	if message := assertSessionMessage(t, f.host, ""); message.Type != proto.TypeEntityFields {
		t.Fatalf("dock response = %#v", message)
	}
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"vehicle", "exo-dock",
			"x", "0", "y", "0", "z", "0",
			"qx", "0", "qy", "0", "qz", "0", "qw", "1",
		},
	})
	assertSessionMessage(t, f.host,
		"WORLD_ERROR entity state_write_failed")
}

func TestLegacyVehiclePosesAreDroppedOnLoad(t *testing.T) {
	state := &persistentWorldState{
		durableEntities: map[string]persistedDurableEntity{
			durableEntityKey("seatrucktopology", "world"): {
				Kind: "seatrucktopology", UID: "world", Present: true,
				Fields: map[string]string{
					"snapshot": serverTopologyChain,
				},
			},
			durableEntityKey("vehicle", "A"): {
				Kind: "vehicle", UID: "A", Present: true,
				Fields: map[string]string{
					"class": "seatruck", "docked": "0",
					"x": "100", "y": "0", "z": "100",
					"qx": "0", "qy": "0", "qz": "0", "qw": "1",
				},
			},
			durableEntityKey("vehicle", "B"): {
				Kind: "vehicle", UID: "B", Present: true,
				Fields: map[string]string{
					"class": "seatruck", "docked": "0",
					"x": "101", "y": "0", "z": "100",
					"qx": "0", "qy": "0", "qz": "0", "qw": "1",
				},
			},
			durableEntityKey("vehicle", "exo"): {
				Kind: "vehicle", UID: "exo", Present: true,
				Fields: map[string]string{
					"class": "exosuit", "docked": "1",
					"x": "0", "y": "0", "z": "0",
					"qx": "0", "qy": "0", "qz": "0", "qw": "1",
				},
			},
		},
	}
	sanitizeLoadedVehicleEntities(state)
	for _, uid := range []string{"A", "B", "exo"} {
		fields := state.durableEntities[durableEntityKey("vehicle", uid)].Fields
		if hasVehiclePose(fields) {
			t.Fatalf("legacy vehicle %s kept untrusted pose: %#v", uid, fields)
		}
	}
}

func TestBaseModuleBooleanStatePersists(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.acquireLease(t, f.host, "module-1", "basemodule:hatch:base/path")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"basemodule", "hatch:base/path", "open", "1", "sealed", "0",
		},
	})
	assertSessionMessage(t, f.host, "")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"basemodule", "hatch:base/path", "open", "2"},
	})
	assertSessionMessage(t, f.host, "WORLD_ERROR entity invalid_entity_fields")
}

func TestDurableBaselineNeverOverwritesAuthorityOrResurrectsTombstone(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	acquireSimulation(t, f, f.host, "fish-2-sim", "creature:fish-2")
	f.acquireLease(t, f.host, "creature-dead", "creature:fish-2")
	f.server.handleEntityFields(f.host, proto.Message{
		Args: []string{"creature", "fish-2", "health", "0", "dead", "1"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"creature:fish-2"}})
	drainSessionMessages(f.host)
	f.acquireLease(t, f.host, "item-add", "worlditem:item-2")
	f.server.handleEntityFields(f.host, proto.Message{
		Args: []string{"worlditem", "item-2", "tech", "42", "kind", "drop",
			"x", "1", "y", "2", "z", "3", "qx", "0", "qy", "0", "qz", "0", "qw", "1"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"worlditem:item-2"}})
	drainSessionMessages(f.host)
	f.acquireLease(t, f.host, "item-remove", "worlditem:item-2")
	f.server.handleEntityRemove(f.host, proto.Message{
		Args: []string{"worlditem", "item-2"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"worlditem:item-2"}})

	payload := "1\n" +
		"creature\tfish-2\thealth\t0.9\tdead\t0\n" +
		"worlditem\titem-2\ttech\t42\tkind\tdrop\tx\t1\ty\t2\tz\t3\n"
	encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
	f.server.handleEntityBaseline(f.host, proto.Message{Args: []string{encoded}})

	f.server.worldPersistence.mu.Lock()
	state := f.server.worldPersistence.active[f.record.ID]
	creature := state.durableEntities[durableEntityKey("creature", "fish-2")]
	item := state.durableEntities[durableEntityKey("worlditem", "item-2")]
	f.server.worldPersistence.mu.Unlock()
	if creature.Fields["dead"] != "1" || creature.Fields["health"] != "0" {
		t.Fatalf("baseline overwrote creature death: %#v", creature)
	}
	if creature.Fields["maxhealth"] != "" {
		// Baseline only fills missing fields; maxhealth was absent from both.
		t.Fatalf("unexpected baseline field: %#v", creature)
	}
	if item.Present {
		t.Fatalf("baseline resurrected tombstone: %#v", item)
	}
}

func TestDurableBaselineRequiresWorldCoordinator(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	payload := "1\nfire\tfire-guest\thealth\t0.9\tactive\t1\n"
	encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
	f.server.handleEntityBaseline(f.member, proto.Message{
		Args: []string{encoded},
	})
	assertSessionMessage(t, f.member,
		"WORLD_ERROR entity not_coordinator")
}

func TestDurableVolatileFieldsCoalesceButFlushOnClose(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	payload := "1\nfire\tfire-hot\thealth\t0.9\tactive\t1\n"
	encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
	f.server.handleEntityBaseline(f.host, proto.Message{Args: []string{encoded}})
	baseline, err := f.manager.Get(f.record.ID)
	if err != nil || baseline.LatestRevision != 1 {
		t.Fatalf("baseline revision = %#v, %v", baseline, err)
	}

	for _, health := range []string{"0.8", "0.7"} {
		f.acquireLease(t, f.host, "fire-"+health, "fire:fire-hot")
		f.server.handleEntityFields(f.host, proto.Message{
			Args: []string{"fire", "fire-hot", "health", health},
		})
		f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"fire:fire-hot"}})
		drainSessionMessages(f.host)
	}
	coalesced, err := f.manager.Get(f.record.ID)
	if err != nil || coalesced.LatestRevision != 1 {
		t.Fatalf("volatile fields were not coalesced: %#v, %v", coalesced, err)
	}
	f.server.worldPersistence.finish(f.record.ID)
	flushed, err := f.manager.Get(f.record.ID)
	if err != nil || flushed.LatestRevision != 2 {
		t.Fatalf("close did not flush volatile fields: %#v, %v", flushed, err)
	}
}

func TestRemovingBaseSaveWorldItemCreatesDurableTombstone(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.acquireLease(t, f.host, "remove-base-resource", "worlditem:base-resource")
	f.server.handleEntityRemove(f.host, proto.Message{
		Args: []string{"worlditem", "base-resource"},
	})
	f.server.handleLeaseRelease(f.host, proto.Message{
		Args: []string{"worlditem:base-resource"},
	})
	message := assertSessionMessage(t, f.host, "")
	if message.Type != proto.TypeEntityRemove || message.Arg(2) != "base-resource" {
		t.Fatalf("remove tombstone broadcast = %#v", message)
	}
	f.server.worldPersistence.mu.Lock()
	tombstone := f.server.worldPersistence.active[f.record.ID].
		durableEntities[durableEntityKey("worlditem", "base-resource")]
	f.server.worldPersistence.mu.Unlock()
	if tombstone.Present || tombstone.Kind != "worlditem" {
		t.Fatalf("base-save item tombstone = %#v", tombstone)
	}
}

func TestCreatureOwnerDoesNotWaitForFormerResourceLease(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	const entity = "creature:handoff"
	f.acquireLease(t, f.host, "old-resource", entity)
	acquireSimulation(t, f, f.member, "current-owner", entity)
	drainSessionMessages(f.host)
	f.server.handleEntityFields(f.member, proto.Message{Args: []string{"creature", "handoff", "health", "0.8"}})
	if got := assertSessionMessage(t, f.member, ""); got.Type != proto.TypeEntityFields {
		t.Fatalf("current owner blocked by unrelated lease: %#v", got)
	}
	drainSessionMessages(f.host)
	f.server.handleEntityFields(f.host, proto.Message{Args: []string{"creature", "handoff", "maxhealth", "200"}})
	assertSessionMessage(t, f.host, "WORLD_ERROR entity simulation_not_owned")
	f.server.handleEntityRemove(f.host, proto.Message{Args: []string{"creature", "handoff"}})
	assertSessionMessage(t, f.host, "WORLD_ERROR entity simulation_not_owned")
	value, ok := f.server.worldPersistence.currentDurableEntity(f.record.ID, "creature", "handoff")
	if !ok || !value.Present || value.Fields["maxhealth"] != "" {
		t.Fatalf("stale owner changed entity: %#v", value)
	}
}

func TestCreatureMaxHealthRequiresOwnerEvenOnBaseline(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	raw := base64.RawURLEncoding.EncodeToString([]byte("1\ncreature\tfish\tmaxhealth\t100\n"))
	f.server.handleEntityBaseline(f.host, proto.Message{Args: []string{raw}})
	if _, ok := f.server.worldPersistence.currentDurableEntity(f.record.ID, "creature", "fish"); ok {
		t.Fatal("ownerless baseline inserted creature")
	}
}

func TestCreaturePatchResultTracksSampleAndDurability(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	acquireSimulation(t, f, f.host, "owner", "creature:fish")
	patch := func(id, code string, fields ...string) {
		t.Helper()
		drainSessionMessages(f.host)
		f.server.handleEntityFields(f.host, proto.Message{Type: proto.TypeCreaturePatch, Args: append([]string{id, "fish"}, fields...)})
		assertSessionMessage(t, f.host, "CREATURE_RESULT "+id+" fish "+code)
	}
	patch("first", "buffered", "health", "1", "maxhealth", "100", "dead", "0", "x", "1", "y", "2", "z", "3", "qx", "0", "qy", "0", "qz", "0", "qw", "1", "vx", "0", "vy", "0", "vz", "0", "home_x", "1", "home_y", "2", "home_z", "3", "action", "idle")
	patch("same", "unchanged", "x", "1")
	patch("next", "buffered", "x", "4")
	patch("invalid", "invalid_entity_fields", "x", "5", "x", "6")
	patch("death", "persisted", "health", "0", "dead", "1")
}

func TestRestoreIncludesBufferedCreaturePatch(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	acquireSimulation(t, f, f.host, "owner", "creature:fish")
	for _, health := range []string{"0.73", "0.77"} {
		f.server.handleEntityFields(f.host, proto.Message{Type: proto.TypeCreaturePatch, Args: []string{"sample" + health, "fish", "health", health}})
	}
	drainSessionMessages(f.host)
	f.server.handleWorldRestoreRequest(f.host, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.host, "")
	row := assertSessionMessage(t, f.host, "")
	if !strings.Contains(strings.Join(row.Args, " "), "health 0.77") {
		t.Fatalf("stale creature restore: %v", row.Args)
	}
}

func TestRestoreFlushFailureRetainsPendingState(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	state := f.server.worldPersistence.active[f.record.ID]
	key := durableEntityKey("creature", "fish")
	state.durableDirty[key] = dirtyDurableEntity{Entity: key, Actor: f.creator, State: persistedDurableEntity{
		Kind: "creature", UID: "fish", Present: true, Fields: map[string]string{"health": "0.77"},
	}}
	if err := state.store.Close(); err != nil {
		t.Fatal(err)
	}
	drainSessionMessages(f.host)
	f.server.handleWorldRestoreRequest(f.host, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.host, "WORLD_ERROR restore state_write_failed")
	if len(state.durableDirty) != 1 || state.restored[f.host.PlayerID] || len(f.host.Send) != 0 {
		t.Fatal("failed restore acknowledged or discarded pending state")
	}
}
