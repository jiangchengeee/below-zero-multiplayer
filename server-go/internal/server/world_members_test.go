package server

import (
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

func TestReadOnlyMemberCannotAcquireLeaseOrMutate(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.server.handleWorldMemberRole(f.host, proto.Message{Args: []string{
		f.record.ID, string(f.guest), string(world.RoleReadOnly),
	}})
	assertSessionMessage(t, f.host, "")
	assertSessionMessage(t, f.member, "")

	f.server.handleLeaseAcquire(f.member, proto.Message{Args: []string{
		"readonly-1", "container:box", "transient", "3000",
	}})
	assertSessionMessage(t, f.member,
		"LEASE_DENIED readonly-1 container:box read_only")
	f.server.handleCont(f.member, proto.Message{
		Type: proto.TypeContMove,
		Args: []string{"item", "box", "42"},
	})
	assertSessionMessage(t, f.member,
		"LEASE_DENIED mutation container:box read_only")
}

func TestKickBlocksRejoinUntilCreatorUnblocks(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	f.server.handleWorldMemberKick(f.host, proto.Message{Args: []string{
		f.record.ID, string(f.guest),
	}})
	assertSessionMessage(t, f.host,
		"WORLD_MEMBER_UPDATED "+f.record.ID+" "+string(f.guest)+" blocked")
	assertSessionMessage(t, f.member,
		"WORLD_MEMBER_UPDATED "+f.record.ID+" "+string(f.guest)+" blocked")
	assertSessionMessage(t, f.host, "ROOM_LEFT 2 guest")
	select {
	case message := <-f.member.Send:
		if string(message) != "ROOM_LEFT 2 guest" {
			t.Fatalf("unexpected member message after kick: %q", message)
		}
	default:
	}

	f.server.handleWorldJoin(f.member, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.member, "WORLD_ERROR join blocked")

	f.server.handleWorldMemberUnblock(f.host, proto.Message{Args: []string{
		f.record.ID, string(f.guest),
	}})
	assertSessionMessage(t, f.host,
		"WORLD_MEMBER_UPDATED "+f.record.ID+" "+string(f.guest)+" unblocked")
	f.server.handleWorldJoin(f.member, proto.Message{Args: []string{f.record.ID}})
	joined := assertSessionMessage(t, f.member, "")
	if joined.Type != proto.TypeWorldOpened {
		t.Fatalf("rejoined message = %#v", joined)
	}
}

func TestHandoffSkipsReadOnlyMembers(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.server.handleWorldMemberRole(f.host, proto.Message{Args: []string{
		f.record.ID, string(f.guest), string(world.RoleReadOnly),
	}})
	assertSessionMessage(t, f.host, "")
	assertSessionMessage(t, f.member, "")

	f.server.leaveRoom(f.host, "disconnected")
	dissolved := assertSessionMessage(t, f.member, "")
	if dissolved.Type != proto.TypeRoomDissolved {
		t.Fatalf("readonly successor message = %#v", dissolved)
	}
	record, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || record.Status != world.StatusOffline {
		t.Fatalf("world after readonly-only handoff = %#v, %v", record, err)
	}
}
