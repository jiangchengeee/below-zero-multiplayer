package server

import (
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

func setJoinMode(t *testing.T, f *worldSessionFixture, mode world.JoinMode) {
	t.Helper()
	if _, err := f.manager.Store().Update(f.record.ID, func(current *world.Record) error {
		current.JoinMode = mode
		return current.Validate()
	}); err != nil {
		t.Fatal(err)
	}
}

func waitForType(t *testing.T, client *hub.Client, messageType string) proto.Message {
	t.Helper()
	for {
		message := assertSessionMessage(t, client, "")
		if message.Type == messageType {
			return message
		}
	}
}

func TestMembersListContainsOnlyCreatorMemberAndPendingApplicant(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	setJoinMode(t, f, world.JoinApply)
	if _, pending, err := f.manager.RequestJoin(f.guest, f.record.ID); err != nil || !pending {
		t.Fatalf("application = pending:%v err:%v", pending, err)
	}

	f.server.handleWorldMembers(f.host, proto.Message{Args: []string{f.record.ID}})
	member := assertSessionMessage(t, f.host, "")
	if member.Type != proto.TypeWorldMember ||
		member.Arg(1) != string(f.creator) || member.Arg(2) != "creator" {
		t.Fatalf("creator member row = %#v", member)
	}
	applicant := assertSessionMessage(t, f.host, "")
	if applicant.Type != proto.TypeWorldApplicant ||
		applicant.Arg(0) != f.record.ID || applicant.Arg(1) != string(f.guest) {
		t.Fatalf("applicant row = %#v", applicant)
	}
	assertSessionMessage(t, f.host, "WORLD_MEMBERS_END "+f.record.ID)

	f.server.handleWorldMembers(f.member, proto.Message{Args: []string{f.record.ID}})
	preview := assertSessionMessage(t, f.member, "")
	if preview.Type != proto.TypeWorldMember ||
		preview.Arg(1) != string(f.creator) || preview.Arg(2) != "creator" {
		t.Fatalf("applicant preview member = %#v", preview)
	}
	assertSessionMessage(t, f.member, "WORLD_MEMBERS_END "+f.record.ID)
}

func TestCreatorApprovesApplicationAndApplicantCanJoin(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	setJoinMode(t, f, world.JoinApply)
	if _, pending, err := f.manager.RequestJoin(f.guest, f.record.ID); err != nil || !pending {
		t.Fatalf("application = pending:%v err:%v", pending, err)
	}

	f.server.handleWorldMemberApprove(f.host, proto.Message{
		Args: []string{f.record.ID, string(f.guest)},
	})
	decided := assertSessionMessage(t, f.host, "")
	if decided.Type != proto.TypeWorldApplicantDecided ||
		decided.Arg(2) != "accepted" {
		t.Fatalf("approval acknowledgement = %#v", decided)
	}
	update := assertSessionMessage(t, f.host, "")
	if update.Type != proto.TypeWorldMemberUpdated ||
		update.Arg(1) != string(f.guest) || update.Arg(2) != "member" {
		t.Fatalf("approval member update = %#v", update)
	}
	accepted := assertSessionMessage(t, f.member, "")
	if accepted.Type != proto.TypeWorldJoinAccepted || accepted.Arg(0) != f.record.ID {
		t.Fatalf("applicant acceptance = %#v", accepted)
	}

	f.server.handleWorldJoin(f.member, proto.Message{Args: []string{f.record.ID}})
	opened := assertSessionMessage(t, f.member, "")
	if opened.Type != proto.TypeWorldOpened {
		t.Fatalf("approved join = %#v", opened)
	}
}

func TestCreatorRejectsApplication(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	setJoinMode(t, f, world.JoinApply)
	if _, pending, err := f.manager.RequestJoin(f.guest, f.record.ID); err != nil || !pending {
		t.Fatalf("application = pending:%v err:%v", pending, err)
	}
	f.server.handleWorldMemberReject(f.host, proto.Message{
		Args: []string{f.record.ID, string(f.guest)},
	})
	decided := assertSessionMessage(t, f.host, "")
	if decided.Type != proto.TypeWorldApplicantDecided ||
		decided.Arg(2) != "rejected" {
		t.Fatalf("rejection acknowledgement = %#v", decided)
	}
	rejected := assertSessionMessage(t, f.member, "")
	if rejected.Type != proto.TypeWorldJoinRejected || rejected.Arg(0) != f.record.ID {
		t.Fatalf("applicant rejection = %#v", rejected)
	}
	record, _ := f.manager.Get(f.record.ID)
	if record.HasApplication(f.guest) || record.IsMember(f.guest) {
		t.Fatalf("rejected application remained = %#v", record)
	}
}

func TestNonCreatorCannotApproveOrReject(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	thirdID, _ := identity.Development("world-session-third")
	third := &hub.Client{
		PlayerID: 3, Name: "third", PersistentID: string(thirdID),
		Send: make(chan []byte, 8),
	}
	f.server.clients[third.PlayerID] = third
	setJoinMode(t, f, world.JoinApply)
	if _, pending, err := f.manager.RequestJoin(thirdID, f.record.ID); err != nil || !pending {
		t.Fatalf("third application = pending:%v err:%v", pending, err)
	}

	f.server.handleWorldMemberApprove(f.member, proto.Message{
		Args: []string{f.record.ID, string(thirdID)},
	})
	assertSessionMessage(t, f.member, "WORLD_ERROR approve not_creator")
	f.server.handleWorldMemberReject(f.member, proto.Message{
		Args: []string{f.record.ID, string(thirdID)},
	})
	assertSessionMessage(t, f.member, "WORLD_ERROR reject not_creator")
	record, _ := f.manager.Get(f.record.ID)
	if !record.HasApplication(thirdID) {
		t.Fatal("unauthorized decision changed application")
	}
}

func TestKickRevokesSessionAndAllowsCleanRejoin(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	f.server.handleWorldMemberKick(f.host, proto.Message{
		Args: []string{f.record.ID, string(f.guest)},
	})
	assertSessionMessage(t, f.host, "ROOM_LEFT 2 guest")
	update := assertSessionMessage(t, f.host, "")
	if update.Type != proto.TypeWorldMemberUpdated ||
		update.Arg(1) != string(f.guest) || update.Arg(2) != "kicked" {
		t.Fatalf("kick update = %#v", update)
	}
	direct := assertSessionMessage(t, f.member, "")
	if direct.Type != proto.TypeWorldMemberUpdated ||
		direct.Arg(1) != string(f.guest) || direct.Arg(2) != "kicked" {
		t.Fatalf("kicked client notice = %#v", direct)
	}
	record, _ := f.manager.Get(f.record.ID)
	if record.IsMember(f.guest) || len(record.Blocked) != 0 {
		t.Fatalf("kicked record retained access = %#v", record)
	}

	f.server.handleLeaseAcquire(f.member, proto.Message{Args: []string{
		"kicked-lease", "container:box", "transient", "3000",
	}})
	assertSessionMessage(t, f.member,
		"LEASE_DENIED kicked-lease container:box invalid_request")

	f.server.handleWorldJoin(f.member, proto.Message{Args: []string{f.record.ID}})
	rejoined := assertSessionMessage(t, f.member, "")
	if rejoined.Type != proto.TypeWorldOpened {
		t.Fatalf("rejoin after kick = %#v", rejoined)
	}
}

func TestCreatorCanKickActiveCoordinatorAfterAutomaticHandoff(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.server.leaveRoom(f.host, "disconnected")
	drainSessionMessages(f.host)
	drainSessionMessages(f.member)

	// The creator reconnects as an ordinary room member while the guest holds
	// live coordinator responsibility.
	f.server.handleWorldJoin(f.host, proto.Message{Args: []string{f.record.ID}})
	reopened := assertSessionMessage(t, f.host, "")
	if reopened.Type != proto.TypeWorldOpened {
		t.Fatalf("creator reconnect = %#v", reopened)
	}
	drainSessionMessages(f.member)
	drainSessionMessages(f.host)

	f.server.handleWorldMemberKick(f.host, proto.Message{
		Args: []string{f.record.ID, string(f.guest)},
	})
	update := waitForType(t, f.host, proto.TypeWorldMemberUpdated)
	if update.Arg(2) != "kicked" {
		t.Fatalf("coordinator kick update = %#v", update)
	}
	record, err := f.manager.Get(f.record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if record.IsMember(f.guest) || record.Status != world.StatusActive ||
		record.Coordinator != f.creator {
		t.Fatalf("world after coordinator kick = %#v", record)
	}
}
