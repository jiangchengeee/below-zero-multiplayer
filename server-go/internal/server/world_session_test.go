package server

import (
	"bytes"
	"strconv"
	"strings"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

type worldSessionFixture struct {
	server  *Server
	manager *worldmanager.Manager
	record  world.Record
	creator identity.ID
	guest   identity.ID
	host    *hub.Client
	member  *hub.Client
}

func newWorldSessionFixture(t *testing.T) *worldSessionFixture {
	t.Helper()
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := worldmanager.New(store)
	creator, _ := identity.Development("world-session-creator")
	guest, _ := identity.Development("world-session-guest")
	record, err := manager.Create(creator, "Session World", 4)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := manager.ImportBase(creator, record.ID, bytes.NewReader([]byte("base save")),
		world.BaseFile{Path: "gameinfo.json", Size: 9}); err != nil {
		t.Fatal(err)
	}
	record, err = manager.GetForMember(creator, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	srv := New(false)
	srv.SetWorldManager(manager)
	t.Cleanup(func() {
		p := srv.worldPersistence
		if p != nil {
			for _, id := range p.activeIDs() {
				_ = p.detach(id)
			}
		}
	})
	f := &worldSessionFixture{
		server:  srv,
		manager: manager,
		record:  record,
		creator: creator,
		guest:   guest,
		host: &hub.Client{
			PlayerID: 1, Name: "host", PersistentID: string(creator),
			Send: make(chan []byte, 32), // done is intentionally nil in this unit fixture
		},
		member: &hub.Client{
			PlayerID: 2, Name: "guest", PersistentID: string(guest),
			Send: make(chan []byte, 32),
		},
	}
	srv.clients[f.host.PlayerID] = f.host
	srv.clients[f.member.PlayerID] = f.member
	return f
}

func TestWorldSessionSharesRuntimeAndMemberLeaveDoesNotFreeze(t *testing.T) {
	f := newWorldSessionFixture(t)
	opened := f.openAndRead(t, f.host, false)
	if opened.Arg(0) != f.record.ID || opened.Arg(1) != "ACTIVE" || sessionInt(t, opened, 4) != 1 {
		t.Fatalf("host open = %#v", opened)
	}

	joined := f.openAndRead(t, f.member, true)
	if joined.Arg(0) != f.record.ID || sessionInt(t, joined, 4) != f.host.PlayerID {
		t.Fatalf("member join = %#v", joined)
	}
	if f.host.Room == nil || f.host.Room != f.member.Room {
		t.Fatal("member did not attach to the coordinator's runtime room")
	}
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	record, err := f.manager.GetForMember(f.guest, f.record.ID)
	if err != nil || len(record.Members) != 2 {
		t.Fatalf("membership = %#v, %v", record.Members, err)
	}

	f.acquireLease(t, f.member, "lease-1", "container:container")
	f.server.handleCont(f.member, proto.Message{
		Type: proto.TypeContMove,
		Args: []string{"item", "container", "12"},
	})
	assertSessionMessage(t, f.host, "CONT_MOVE 2 item container 12")

	f.server.leaveRoom(f.member, "left")
	assertSessionMessage(t, f.host, `ROOM_LEFT 2 guest`)
	record, err = f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || record.Status != world.StatusActive {
		t.Fatalf("world after member leave = %#v, %v", record, err)
	}
	if f.host.Room == nil || f.host.Room.Count() != 1 {
		t.Fatal("member leave changed the coordinator runtime")
	}
}

func (f *worldSessionFixture) markRestored(t *testing.T, client *hub.Client) {
	t.Helper()
	f.server.handleWorldRestoreRequest(client, proto.Message{Args: []string{f.record.ID}})
	begin := assertSessionMessage(t, client, "")
	end := assertSessionMessage(t, client, "")
	if begin.Type != proto.TypeWorldRestoreBegin || end.Type != proto.TypeWorldRestoreEnd {
		t.Fatalf("restore markers = %#v / %#v", begin, end)
	}
	f.server.inWorld[client] = true
}

func (f *worldSessionFixture) acquireLease(
	t *testing.T, client *hub.Client, requestID, entity string,
) {
	t.Helper()
	f.server.handleLeaseAcquire(client, proto.Message{Args: []string{
		requestID, entity, "transient", "3000",
	}})
	granted := assertSessionMessage(t, client, "")
	if granted.Type != proto.TypeLeaseGranted || granted.Arg(0) != requestID ||
		granted.Arg(1) != entity {
		t.Fatalf("lease response = %#v", granted)
	}
}

func TestWorldSessionOnlyCoordinatorCanClose(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	f.server.handleWorldClose(f.member, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.member, "WORLD_ERROR close not_coordinator")
	record, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || record.Status != world.StatusActive {
		t.Fatalf("non-coordinator close changed world = %#v, %v", record, err)
	}

	f.server.handleWorldClose(f.host, proto.Message{Args: []string{f.record.ID}})
	closed := assertSessionMessage(t, f.host, "")
	if closed.Type != proto.TypeWorldClosed || closed.Arg(1) != "OFFLINE" {
		t.Fatalf("close response = %#v", closed)
	}
	record, err = f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || record.Status != world.StatusOffline {
		t.Fatalf("closed world = %#v, %v", record, err)
	}
	if _, ok := f.server.worldRuntime.get(f.record.ID); ok {
		t.Fatal("runtime room survived explicit close")
	}
}

func TestCoordinatorDisconnectFreezesAndDissolvesRuntime(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	if _, err := f.manager.DisconnectCoordinator(f.creator); err != nil {
		t.Fatal(err)
	}
	f.server.leaveRoom(f.host, "disconnected")
	assertSessionMessage(t, f.member, "ROOM_DISSOLVED disconnected")
	record, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || record.Status != world.StatusOffline || record.Coordinator != "" {
		t.Fatalf("world after coordinator disconnect = %#v, %v", record, err)
	}
	if f.member.Room != nil {
		t.Fatal("member still references dissolved runtime room")
	}
	if _, ok := f.server.worldRuntime.get(f.record.ID); ok {
		t.Fatal("runtime room survived coordinator disconnect")
	}
}

func TestCoordinatorDisconnectHandsOffToConnectedMember(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	// Real cleanup no longer pre-suspends the world; leaveRoom must hand it off.
	f.server.leaveRoom(f.host, "disconnected")
	notice := assertSessionMessage(t, f.member, "")
	if notice.Type != proto.TypeWorldCoordinator ||
		notice.Arg(0) != f.record.ID || sessionInt(t, notice, 1) != f.member.PlayerID {
		t.Fatalf("coordinator notice = %#v", notice)
	}
	assertSessionMessage(t, f.member, "ROOM_LEFT 1 host")
	record, err := f.manager.GetForMember(f.guest, f.record.ID)
	if err != nil || record.Status != world.StatusActive ||
		record.Coordinator != f.guest {
		t.Fatalf("handoff record = %#v, %v", record, err)
	}
	if f.member.Room == nil || f.member.Room.HostID != f.member.PlayerID ||
		!f.member.Room.IsHost(f.member.PlayerID) {
		t.Fatal("runtime room host was not transferred")
	}
	if _, ok := f.server.worldRuntime.get(f.record.ID); !ok {
		t.Fatal("runtime room disappeared during handoff")
	}

	// New coordinator can close; old connection no longer owns a room.
	f.server.handleWorldClose(f.member, proto.Message{Args: []string{f.record.ID}})
	closed := assertSessionMessage(t, f.member, "")
	if closed.Type != proto.TypeWorldClosed {
		t.Fatalf("new coordinator close = %#v", closed)
	}
}

func TestLegacyRoomDissolveOnWorldFreezesInsteadOfHandoff(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	f.server.handleRoomDissolve(f.host)
	closed := assertSessionMessage(t, f.host, "")
	if closed.Type != proto.TypeWorldClosed {
		t.Fatalf("dissolve response = %#v", closed)
	}
	record, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || record.Status != world.StatusOffline {
		t.Fatalf("world after legacy dissolve = %#v, %v", record, err)
	}
}

func TestStaleActiveWorldIsReclaimedByFirstReconnectingMember(t *testing.T) {
	f := newWorldSessionFixture(t)
	if _, err := f.manager.Join(f.guest, f.record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := f.manager.Open(f.creator, f.record.ID); err != nil {
		t.Fatal(err)
	}

	// A fresh server process has the durable ACTIVE marker but no live room.
	f.server = New(false)
	f.server.SetWorldManager(f.manager)
	opened := f.openAndRead(t, f.member, false)
	if opened.Arg(2) != string(f.guest) || sessionInt(t, opened, 4) != f.member.PlayerID {
		t.Fatalf("reclaimed open = %#v", opened)
	}
	record, err := f.manager.GetForMember(f.guest, f.record.ID)
	if err != nil || record.Coordinator != f.guest || record.Status != world.StatusActive {
		t.Fatalf("reclaimed record = %#v, %v", record, err)
	}
}

func TestWorldRuntimeAcceptsFourMembersAndRejectsFifth(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)

	for index := 3; index <= 5; index++ {
		actor, err := identity.Development("capacity-" + strconv.Itoa(index))
		if err != nil {
			t.Fatal(err)
		}
		client := &hub.Client{
			PlayerID: index, Name: "member-" + strconv.Itoa(index),
			PersistentID: string(actor), Send: make(chan []byte, 32),
		}
		f.server.clients[index] = client
		_, joinErr := f.manager.Join(actor, f.record.ID)
		if index <= 4 && joinErr != nil {
			t.Fatalf("join member %d: %v", index, joinErr)
		}
		if index == 5 && joinErr == nil {
			t.Fatal("fifth persistent member was accepted")
		}
		if index <= 4 {
			f.server.handleWorldJoin(client, proto.Message{Args: []string{f.record.ID}})
			opened := assertSessionMessage(t, client, "")
			if opened.Type != proto.TypeWorldOpened ||
				sessionInt(t, opened, 4) != f.host.PlayerID {
				t.Fatalf("member %d open = %#v", index, opened)
			}
		}
	}
	if f.host.Room == nil || f.host.Room.Count() != 4 {
		t.Fatalf("runtime room count = %d", f.host.Room.Count())
	}
}

func (f *worldSessionFixture) openAndRead(
	t *testing.T, client *hub.Client, join bool,
) proto.Message {
	t.Helper()
	msg := proto.Message{Type: proto.TypeWorldOpen, Args: []string{f.record.ID}}
	if join {
		msg.Type = proto.TypeWorldJoin
		f.server.handleWorldJoin(client, msg)
	} else {
		f.server.handleWorldOpen(client, msg)
	}
	response := assertSessionMessage(t, client, "")
	// Most session fixtures model the normal post-INWORLD path. Discovery and
	// join-gating tests explicitly remove this marker before exercising the
	// preparation window.
	f.server.inWorld[client] = true
	return response
}

func assertSessionMessage(t *testing.T, client *hub.Client, want string) proto.Message {
	t.Helper()
	select {
	case raw := <-client.Send:
		if want != "" && string(raw) != want {
			t.Fatalf("message = %q, want %q", raw, want)
		}
		msg, err := proto.Parse(string(raw))
		if err != nil {
			t.Fatalf("parse %q: %v", raw, err)
		}
		return msg
	case <-time.After(time.Second):
		if want == "" {
			t.Fatal("timed out waiting for server message")
		}
		t.Fatalf("timed out waiting for %q", want)
		return proto.Message{}
	}
}

func sessionInt(t *testing.T, msg proto.Message, index int) int {
	t.Helper()
	value, err := msg.IntArg(index)
	if err != nil {
		t.Fatalf("argument %d of %#v: %v", index, msg, err)
	}
	return value
}

func TestSessionMessageFormattingGuard(t *testing.T) {
	msg := proto.Build(proto.TypeWorldOpened, "world_12345678", "ACTIVE", "steam:1", "0", "7")
	if len(strings.Split(string(msg), " ")) != 6 {
		t.Fatalf("WORLD_OPENED wire shape = %q", msg)
	}
}
