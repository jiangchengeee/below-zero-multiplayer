package server

import (
	"testing"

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
