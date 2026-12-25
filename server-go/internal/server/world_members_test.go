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

func TestReadOnlyMemberCannotClaimOrWriteP2Domains(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.server.handleWorldMemberRole(f.host, proto.Message{Args: []string{
		f.record.ID, string(f.guest), string(world.RoleReadOnly),
	}})
	assertSessionMessage(t, f.host, "")
	assertSessionMessage(t, f.member, "")

	for _, call := range []struct {
		msg    proto.Message
		expect string
	}{
		{
			msg: proto.Message{Type: proto.TypeSimAcquire, Args: []string{
				"sim-ro", "creature:fish-1", "transient", "3000",
			}},
			expect: "SIM_DENIED sim-ro creature:fish-1 read_only",
		},
		{
			msg: proto.Message{Type: proto.TypeSimRenew, Args: []string{
				"sim-renew-ro", "basemachine:basemachine:filtration:base:path", "3000",
			}},
			expect: "SIM_DENIED sim-renew-ro basemachine:basemachine:filtration:base:path read_only",
		},
		{
			msg: proto.Message{Type: proto.TypeEntityFields, Args: []string{
				"seatrucktopology", "world", "delta", "bad",
			}},
			expect: "LEASE_DENIED mutation seatrucktopology:world read_only",
		},
		{
			msg: proto.Message{Type: proto.TypeEntityBaseline, Args: []string{
				"MQpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK",
			}},
			expect: "WORLD_ERROR entity read_only",
		},
		{
			msg: proto.Message{Type: proto.TypePlayerState, Args: []string{
				"MVoKSVZOCWl0ZW0JNDIK",
			}},
			expect: "WORLD_ERROR player read_only",
		},
	} {
		switch call.msg.Type {
		case proto.TypeSimAcquire:
			f.server.handleSimAcquire(f.member, call.msg)
		case proto.TypeSimRenew:
			f.server.handleSimRenew(f.member, call.msg)
		case proto.TypeEntityFields:
			f.server.handleEntityFields(f.member, call.msg)
		case proto.TypeEntityBaseline:
			f.server.handleEntityBaseline(f.member, call.msg)
		case proto.TypePlayerState:
			f.server.handlePlayerState(f.member, call.msg)
		}
		assertSessionMessage(t, f.member, call.expect)
	}
}

func TestKickedMemberGetsNotInSessionForNewWriteDomains(t *testing.T) {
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

	f.server.handleSimAcquire(f.member, proto.Message{
		Args: []string{"sim-kicked", "creature:fish-1", "transient", "3000"},
	})
	assertSessionMessage(t, f.member,
		"SIM_DENIED sim-kicked creature:fish-1 not_in_session")

	f.server.handleEntityFields(f.member, proto.Message{
		Args: []string{"seatrucktopology", "world", "delta", "bad"},
	})
	assertSessionMessage(t, f.member,
		"WORLD_ERROR entity not_in_session")

	f.server.handlePlayerState(f.member, proto.Message{
		Args: []string{"MVoKSVZOCWl0ZW0JNDIK"},
	})
	assertSessionMessage(t, f.member,
		"WORLD_ERROR player not_in_session")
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
