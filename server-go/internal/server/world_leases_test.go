package server

import (
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestWorldLeaseArbitratesContainerWriters(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	// A mutation cannot bypass the lease requirement.
	f.server.handleCont(f.member, proto.Message{
		Type: proto.TypeContTake,
		Args: []string{"item-a", "box"},
	})
	assertSessionMessage(t, f.member, "LEASE_DENIED mutation container:box not_owned")

	f.server.handleLeaseAcquire(f.host, proto.Message{Args: []string{
		"host-1", "container:box", "transient", "3000",
	}})
	assertSessionMessage(t, f.host, "")

	f.server.handleLeaseAcquire(f.member, proto.Message{Args: []string{
		"member-1", "container:box", "transient", "3000",
	}})
	assertSessionMessage(t, f.member, "LEASE_DENIED member-1 container:box busy")

	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"container:box"}})
	f.server.handleLeaseAcquire(f.member, proto.Message{Args: []string{
		"member-2", "container:box", "transient", "3000",
	}})
	assertSessionMessage(t, f.member, "")

	// Once granted, the same actor may issue the mutation and release in order.
	f.server.handleCont(f.member, proto.Message{
		Type: proto.TypeContTake,
		Args: []string{"item-a", "box"},
	})
	f.server.handleLeaseRelease(f.member, proto.Message{Args: []string{"container:box"}})
}

func TestWorldLeaseRenewRequiresOwnership(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	f.server.handleLeaseRenew(f.member, proto.Message{Args: []string{
		"renew-1", "container:box", "3000",
	}})
	assertSessionMessage(t, f.member, "LEASE_DENIED renew-1 container:box not_owned")

	f.acquireLease(t, f.host, "acquire-1", "container:box")
	f.server.handleLeaseRenew(f.host, proto.Message{Args: []string{
		"renew-2", "container:box", "5000",
	}})
	granted := assertSessionMessage(t, f.host, "")
	if granted.Type != proto.TypeLeaseGranted || granted.Arg(0) != "renew-2" {
		t.Fatalf("renew response = %#v", granted)
	}
}

func TestBaseAndGhostMutationsRequireLease(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	f.server.handleBase(f.member, proto.Message{
		Type: proto.TypeBase,
		Args: []string{"base-1", "0", "0", "0", "0", "0", "0", "1", "ZGF0YQ=="},
	})
	assertSessionMessage(t, f.member,
		"LEASE_DENIED mutation base:base-1 not_owned")

	f.acquireLease(t, f.member, "base-lease", "base:base-1")
	f.server.handleBase(f.member, proto.Message{
		Type: proto.TypeBase,
		Args: []string{"base-1", "0", "0", "0", "0", "0", "0", "1", "ZGF0YQ=="},
	})
	f.server.handleLeaseRelease(f.member, proto.Message{Args: []string{"base:base-1"}})

	f.server.handleGhostGone(f.member, proto.Message{Args: []string{"ghost-1"}})
	assertSessionMessage(t, f.member,
		"LEASE_DENIED mutation ghost:ghost-1 not_owned")
}

func TestLeavingRuntimeReleasesHeldLeases(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.acquireLease(t, f.member, "member-lease", "container:box")

	f.server.leaveRoom(f.member, "left")
	assertSessionMessage(t, f.host, "ROOM_LEFT 2 guest")
	f.acquireLease(t, f.host, "host-lease", "container:box")
}

func TestJournalWriteFailureIsNotBroadcastAsMutationSuccess(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	state := f.server.worldPersistence.active[f.record.ID]
	if state == nil {
		t.Fatal("persistent world was not opened")
	}
	if err := state.store.Close(); err != nil {
		t.Fatal(err)
	}
	f.acquireLease(t, f.host, "journal-failure", "container:box")
	f.server.handleCont(f.host, proto.Message{
		Type: proto.TypeContMove,
		Args: []string{"item-a", "box", "42"},
	})
	assertSessionMessage(t, f.host, "WORLD_ERROR sync state_write_failed")

	select {
	case message := <-f.member.Send:
		t.Fatalf("failed mutation was broadcast to member: %q", message)
	default:
	}
}

func TestEnergyMutationRequiresLeaseAndIsNotBroadcastOnFailure(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	f.server.handleEnergy(f.member, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"vehicle-1", "0", "battery-1", "42", "0.75"},
	})
	assertSessionMessage(t, f.member,
		"LEASE_DENIED mutation energy:vehicle-1 not_owned")
	select {
	case raw := <-f.host.Send:
		t.Fatalf("unleased energy mutation was broadcast: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}

	f.acquireLease(t, f.member, "energy-owner", "energy:vehicle-1")
	f.server.handleEnergy(f.member, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"vehicle-1", "0", "battery-1", "42", "0.75"},
	})
	assertSessionMessage(t, f.member,
		"ENERGY_SET 2 vehicle-1 0 battery-1 42 0.75")
	assertSessionMessage(t, f.host,
		"ENERGY_SET 2 vehicle-1 0 battery-1 42 0.75")
}

func TestBatteryHasOneAuthoritativeEnergyOrContainerOwner(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	f.acquireLease(t, f.host, "initial-energy", "energy:owner-1")
	f.server.handleEnergy(f.host, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"owner-1", "0", "battery-1", "42", "0.75"},
	})
	f.server.handleEnergy(f.host, proto.Message{
		Type: proto.TypeEnergySet, Args: []string{"owner-1", "0", "battery-1", "42", "0.65"},
	})
	if len(f.server.worldPersistence.active[f.record.ID].energyDirty) != 1 {
		t.Fatal("test did not buffer a charge update")
	}
	f.server.handleLeaseRelease(f.host, proto.Message{
		Args: []string{"energy:owner-1"},
	})
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	// A writer holding both leases may move the battery without a conflict.
	f.acquireLease(t, f.member, "move-energy", "energy:owner-1")
	f.acquireLease(t, f.member, "move-container", "container:box")
	f.server.handleCont(f.member, proto.Message{
		Type: proto.TypeContMove,
		Args: []string{"battery-1", "box", "42"},
	})
	f.server.handleLeaseRelease(f.member, proto.Message{
		Args: []string{"energy:owner-1"},
	})
	f.server.handleLeaseRelease(f.member, proto.Message{
		Args: []string{"container:box"},
	})
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	if err := f.server.worldPersistence.checkpoint(f.record.ID); err != nil {
		t.Fatal(err)
	}
	state := f.server.worldPersistence.active[f.record.ID]
	f.server.worldPersistence.mu.Lock()
	energyAfterMove := state.energy[energyKey("owner-1", 0)]
	_, stillInBox := state.containers["box"]["battery-1"]
	f.server.worldPersistence.mu.Unlock()
	if energyAfterMove.Exists || !stillInBox {
		t.Fatalf("battery move to container was not atomic: energy=%#v box=%v",
			energyAfterMove, stillInBox)
	}

	f.acquireLease(t, f.member, "install-energy", "energy:owner-2")
	f.acquireLease(t, f.member, "install-container", "container:box")
	f.server.handleEnergy(f.member, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"owner-2", "0", "battery-1", "42", "0.60"},
	})

	f.server.worldPersistence.mu.Lock()
	installed := state.energy[energyKey("owner-2", 0)]
	_, remainsInBox := state.containers["box"]["battery-1"]
	f.server.worldPersistence.mu.Unlock()
	if !installed.Exists || installed.BatteryUID != "battery-1" ||
		remainsInBox {
		t.Fatalf("battery install did not claim one owner: energy=%#v box=%v",
			installed, remainsInBox)
	}
}

func TestBatterySnapshotsPreserveOneAuthoritativeOwner(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	f.acquireLease(t, f.host, "snapshot-energy", "energy:owner-1")
	f.server.handleEnergy(f.host, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"owner-1", "0", "battery-snap", "42", "0.8"},
	})
	f.server.handleEnergy(f.host, proto.Message{
		Type: proto.TypeEnergySet, Args: []string{"owner-1", "0", "battery-snap", "42", "0.65"},
	})
	if len(f.server.worldPersistence.active[f.record.ID].energyDirty) != 1 {
		t.Fatal("test did not buffer a charge update")
	}
	f.server.handleLeaseRelease(f.host, proto.Message{
		Args: []string{"energy:owner-1"},
	})
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	f.server.handleContSyncBegin(f.host, proto.Message{
		Args: []string{"box-snap"},
	})
	assertSessionMessage(t, f.host, "CONT_SYNC_BEGIN 1 box-snap")
	assertSessionMessage(t, f.member, "CONT_SYNC_BEGIN 1 box-snap")
	f.server.handleCont(f.host, proto.Message{
		Type: proto.TypeContSync,
		Args: []string{
			"box", "box-snap", "0", "1", "battery-snap", "42", "",
		},
	})
	f.server.handleContSyncEnd(f.host, proto.Message{
		Args: []string{"box-snap"},
	})
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	if err := f.server.worldPersistence.checkpoint(f.record.ID); err != nil {
		t.Fatal(err)
	}
	state := f.server.worldPersistence.active[f.record.ID]
	f.server.worldPersistence.mu.Lock()
	energyAfterContainer := state.energy[energyKey("owner-1", 0)]
	_, inBox := state.containers["box"]["battery-snap"]
	f.server.worldPersistence.mu.Unlock()
	if energyAfterContainer.Exists || !inBox {
		t.Fatalf("container snapshot left duplicate battery: energy=%#v box=%v",
			energyAfterContainer, inBox)
	}

	f.server.handleEnergySyncBegin(f.host, proto.Message{
		Args: []string{"energy-snap"},
	})
	assertSessionMessage(t, f.host, "ENERGY_SYNC_BEGIN 1 energy-snap")
	assertSessionMessage(t, f.member, "ENERGY_SYNC_BEGIN 1 energy-snap")
	f.server.handleEnergy(f.host, proto.Message{
		Type: proto.TypeEnergySnapshot,
		Args: []string{
			"energy-snap", "owner-2", "0", "battery-snap", "42", "0.7",
		},
	})
	f.server.handleEnergySyncEnd(f.host, proto.Message{
		Args: []string{"energy-snap"},
	})

	f.server.worldPersistence.mu.Lock()
	installed := state.energy[energyKey("owner-2", 0)]
	_, remainsInBox := state.containers["box"]["battery-snap"]
	f.server.worldPersistence.mu.Unlock()
	if !installed.Exists || remainsInBox {
		t.Fatalf("energy snapshot left duplicate battery: energy=%#v box=%v",
			installed, remainsInBox)
	}
}

func TestContainerSnapshotFailureWithholdsChunksAndEnd(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	f.server.handleContSyncBegin(f.host, proto.Message{
		Args: []string{"failing-snapshot"},
	})
	assertSessionMessage(t, f.host, "CONT_SYNC_BEGIN 1 failing-snapshot")
	assertSessionMessage(t, f.member, "CONT_SYNC_BEGIN 1 failing-snapshot")
	f.server.handleCont(f.host, proto.Message{
		Type: proto.TypeContSync,
		Args: []string{
			"box", "failing-snapshot", "0", "1", "item", "42", "",
		},
	})
	select {
	case raw := <-f.member.Send:
		t.Fatalf("snapshot chunk exposed before persistence: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}

	state := f.server.worldPersistence.active[f.record.ID]
	if state == nil {
		t.Fatal("persistent world was not opened")
	}
	if err := state.store.Close(); err != nil {
		t.Fatal(err)
	}
	f.server.handleContSyncEnd(f.host, proto.Message{
		Args: []string{"failing-snapshot"},
	})
	assertSessionMessage(t, f.host, "WORLD_ERROR sync state_write_failed")
	select {
	case raw := <-f.member.Send:
		t.Fatalf("failed snapshot was exposed to guest: %s", raw)
	case <-time.After(30 * time.Millisecond):
	}
	if f.server.containerSyncs[f.record.ID] == nil {
		t.Fatal("failed snapshot barrier was discarded before retry")
	}
}

func TestGhostPersistenceKeepsHighestProgress(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	ghost := func(progress string) proto.Message {
		return proto.Message{Type: proto.TypeGhost, Args: []string{
			"ghost-progress", "42", progress, "10", "20", "30",
			"0", "0", "0", "1", "", "Z2hvc3Q=", "Z2Jhc2U=",
		}}
	}

	f.acquireLease(t, f.host, "ghost-1", "ghost:ghost-progress")
	f.server.handleGhost(f.host, ghost("0.8"))
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"ghost:ghost-progress"}})
	first, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || first.LatestRevision != 1 {
		t.Fatalf("after first ghost = %#v, %v", first, err)
	}

	f.acquireLease(t, f.host, "ghost-2", "ghost:ghost-progress")
	f.server.handleGhost(f.host, ghost("0.5"))
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"ghost:ghost-progress"}})
	second, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || second.LatestRevision != first.LatestRevision {
		t.Fatalf("lower ghost created a revision: %#v, %v", second, err)
	}

	changedIdentity := ghost("0.9")
	changedIdentity.Args[1] = "43"
	f.acquireLease(t, f.host, "ghost-3", "ghost:ghost-progress")
	f.server.handleGhost(f.host, changedIdentity)
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"ghost:ghost-progress"}})
	assertSessionMessage(t, f.host, "WORLD_ERROR sync state_write_failed")
	third, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || third.LatestRevision != first.LatestRevision {
		t.Fatalf("identity-changing ghost was accepted: %#v, %v", third, err)
	}
}

func TestBatteryTransferRespectsActiveSourceLease(t *testing.T) {
	for _, route := range []string{"energy-box", "energy-energy", "box-energy"} {
		t.Run(route, func(t *testing.T) {
			f := newWorldSessionFixture(t)
			f.openAndRead(t, f.host, false)
			f.openAndRead(t, f.member, true)
			source, target := "energy:tool", "energy:sub"
			if route == "box-energy" {
				source = "container:box"
			}
			if route == "energy-box" {
				target = "container:box"
			}
			f.acquireLease(t, f.host, "source", source)
			f.acquireLease(t, f.member, "target", target)
			move := proto.Message{Type: proto.TypeContMove, Args: []string{"bat", "box", "42"}}
			install := proto.Message{Type: proto.TypeEnergySet, Args: []string{"tool", "0", "bat", "42", "0.7"}}
			if source == "container:box" {
				f.server.handleCont(f.host, move)
			} else {
				f.server.handleEnergy(f.host, install)
			}
			install.Args[0] = "sub"
			try := func() {
				if target == "container:box" {
					f.server.handleCont(f.member, move)
				} else {
					f.server.handleEnergy(f.member, install)
				}
			}
			drainSessionMessages(f.host)
			drainSessionMessages(f.member)
			state := f.server.worldPersistence.active[f.record.ID]
			p := f.server.worldPersistence
			assertOwner := func(want string) {
				t.Helper()
				p.mu.Lock()
				defer p.mu.Unlock()
				current := p.active[f.record.ID]
				var owners []string
				for box, items := range current.containers {
					if _, ok := items["bat"]; ok {
						owners = append(owners, "container:"+box)
					}
				}
				for _, slot := range current.energy {
					if slot.Exists && slot.BatteryUID == "bat" {
						owners = append(owners, "energy:"+slot.OwnerUID)
					}
				}
				if len(owners) != 1 || owners[0] != want {
					t.Fatalf("battery owners %v, want only %s", owners, want)
				}
			}
			assertOwner(source)
			before := state.store.LatestRevision()
			try()
			if state.store.LatestRevision() != before || len(f.host.Send) > 0 {
				t.Fatal("active source was modified or broadcast")
			}
			assertSessionMessage(t, f.member, "LEASE_DENIED mutation "+target+" busy")
			assertOwner(source)
			f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{source}})
			try()
			if state.store.LatestRevision() <= before {
				t.Fatal("source release did not unblock transfer")
			}
			assertOwner(target)
			if err := p.checkpoint(f.record.ID); err != nil {
				t.Fatal(err)
			}
			revision := state.store.LatestRevision()
			if err := p.detach(f.record.ID); err != nil {
				t.Fatal(err)
			}
			if err := p.prepare(f.record.ID, revision); err != nil {
				t.Fatal(err)
			}
			assertOwner(target)
		})
	}
}
