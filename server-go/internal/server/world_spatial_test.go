package server

import (
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestSpatialInterestFiltersArtifactsAndSendsOnCellEntry(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	// Mark the member restored at the original cell.
	f.server.handlePos(f.member, proto.Message{
		Type: proto.TypePos,
		Args: []string{"0", "0", "0", "0", "0"},
	}, 0)
	assertSessionMessage(t, f.host, "POS 2 0 0 0 0")
	f.server.handleWorldRestoreRequest(f.member, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.member, "")
	assertSessionMessage(t, f.member, "")

	sendBase := func(key string, x string) {
		f.acquireLease(t, f.host, "lease-"+key, "base:"+key)
		f.server.handleBase(f.host, proto.Message{
			Type: proto.TypeBase,
			Args: []string{key, x, "0", "0", "0", "0", "0", "1", "ZGF0YQ=="},
		})
		f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"base:" + key}})
	}

	sendBase("near", "10")
	near := assertSessionMessage(t, f.member, "")
	if near.Type != proto.TypeBase || near.Arg(1) != "near" {
		t.Fatalf("near base delivery = %#v", near)
	}

	sendBase("far", "500")
	select {
	case raw := <-f.member.Send:
		t.Fatalf("far base was delivered while observer was at cell 0: %s", raw)
	case <-time.After(50 * time.Millisecond):
	}

	// Crossing into the far cell materializes the artifact that was skipped.
	f.server.handlePos(f.member, proto.Message{
		Type: proto.TypePos,
		Args: []string{"0", "500", "0", "0", "0"},
	}, 0)
	assertSessionMessage(t, f.host, "POS 2 500 0 0 0")
	entered := assertSessionMessage(t, f.member, "")
	if entered.Type != proto.TypeWorldRestoreBase || entered.Arg(3) != "far" {
		t.Fatalf("far cell entry restore = %#v", entered)
	}

	// A near-only update no longer reaches the observer in the far cell.
	sendBase("near", "11")
	select {
	case raw := <-f.member.Send:
		t.Fatalf("near update leaked into far interest: %s", raw)
	case <-time.After(50 * time.Millisecond):
	}

	// Updates and removal for the subscribed cell still flow normally.
	sendBase("far", "501")
	update := assertSessionMessage(t, f.member, "")
	if update.Type != proto.TypeBase || update.Arg(1) != "far" {
		t.Fatalf("far update = %#v", update)
	}
	f.acquireLease(t, f.host, "gone-far", "base:far")
	f.server.handleBaseGone(f.host, proto.Message{Args: []string{"far"}})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"base:far"}})
	gone := assertSessionMessage(t, f.member, "")
	if gone.Type != proto.TypeBaseGone || gone.Arg(1) != "far" {
		t.Fatalf("far removal = %#v", gone)
	}
}

func TestContainerInterestUsesAuthorCellAndRestoresOnEntry(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	f.server.handlePos(f.member, proto.Message{
		Type: proto.TypePos, Args: []string{"0", "0", "0", "0", "0"},
	}, 0)
	assertSessionMessage(t, f.host, "POS 2 0 0 0 0")
	f.server.handlePos(f.host, proto.Message{
		Type: proto.TypePos, Args: []string{"0", "0", "0", "0", "0"},
	}, 0)
	assertSessionMessage(t, f.member, "POS 1 0 0 0 0")
	f.server.handleWorldRestoreRequest(f.member, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.member, "")
	assertSessionMessage(t, f.member, "")

	f.server.handleContSyncBegin(f.host, proto.Message{Args: []string{"near-gen"}})
	assertSessionMessage(t, f.member, "CONT_SYNC_BEGIN 1 near-gen")
	f.server.handleCont(f.host, proto.Message{
		Type: proto.TypeContSync,
		Args: []string{"near-box", "near-gen", "0", "1", "item", "42", ""},
	})
	assertSessionMessage(t, f.member, `CONT_SYNC 1 near-box near-gen 0 1 item 42 `)
	f.server.handleContSyncEnd(f.host, proto.Message{Args: []string{"near-gen"}})
	assertSessionMessage(t, f.member, "CONT_SYNC_END 1 near-gen")

	// Host moves far and publishes another container. Only BEGIN/END travel
	// globally; the chunk itself is filtered away from the origin observer.
	f.server.handlePos(f.host, proto.Message{
		Type: proto.TypePos, Args: []string{"0", "500", "0", "0", "0"},
	}, 0)
	assertSessionMessage(t, f.member, "POS 1 500 0 0 0")
	f.server.handleContSyncBegin(f.host, proto.Message{Args: []string{"far-gen"}})
	assertSessionMessage(t, f.member, "CONT_SYNC_BEGIN 1 far-gen")
	f.server.handleCont(f.host, proto.Message{
		Type: proto.TypeContSync,
		Args: []string{"far-box", "far-gen", "0", "1", "far-item", "43", ""},
	})
	f.server.handleContSyncEnd(f.host, proto.Message{Args: []string{"far-gen"}})
	assertSessionMessage(t, f.member, "CONT_SYNC_END 1 far-gen")

	// Entering the far cell materializes that container's current snapshot.
	f.server.handlePos(f.member, proto.Message{
		Type: proto.TypePos, Args: []string{"0", "500", "0", "0", "0"},
	}, 0)
	entered := assertSessionMessage(t, f.member, "")
	if entered.Type != proto.TypeWorldRestoreCont || entered.Arg(2) != "far-box" {
		t.Fatalf("far container restore = %#v", entered)
	}
}
