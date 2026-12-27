package server

import (
	"bytes"
	"encoding/base64"
	"io"
	"net"
	"strconv"
	"strings"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

func TestValidContainerMessage(t *testing.T) {
	tests := []struct {
		name string
		msg  proto.Message
		want bool
	}{
		{
			name: "move",
			msg:  proto.Message{Type: proto.TypeContMove, Args: []string{"item", "container", "12"}},
			want: true,
		},
		{
			name: "equip",
			msg:  proto.Message{Type: proto.TypeContEquip, Args: []string{"battery", "vehicle", "10", "Module1"}},
			want: true,
		},
		{
			name: "empty snapshot chunk",
			msg:  proto.Message{Type: proto.TypeContSync, Args: []string{"container", "gen-1", "0", "1"}},
			want: true,
		},
		{
			name: "snapshot with one item",
			msg:  proto.Message{Type: proto.TypeContSync, Args: []string{"container", "gen-1", "0", "1", "item", "12", ""}},
			want: true,
		},
		{
			name: "snapshot with incomplete item tuple",
			msg:  proto.Message{Type: proto.TypeContSync, Args: []string{"container", "gen-1", "0", "1", "item", "12"}},
			want: false,
		},
		{
			name: "snapshot chunk index out of range",
			msg:  proto.Message{Type: proto.TypeContSync, Args: []string{"container", "gen-1", "1", "1"}},
			want: false,
		},
		{
			name: "snapshot chunk count too large",
			msg:  proto.Message{Type: proto.TypeContSync, Args: []string{"container", "gen-1", "0", "257"}},
			want: false,
		},
		{
			name: "snapshot chunk too large",
			msg: proto.Message{
				Type: proto.TypeContSync,
				Args: []string{
					"container", "gen-1", "0", "1",
					"1", "1", "", "2", "2", "", "3", "3", "", "4", "4", "", "5", "5", "", "6", "6", "", "7", "7", "", "8", "8", "", "9", "9", "",
				},
			},
			want: false,
		},
		{
			name: "missing equipment slot",
			msg:  proto.Message{Type: proto.TypeContEquip, Args: []string{"battery", "vehicle", "10", ""}},
			want: false,
		},
	}

	for _, test := range tests {
		t.Run(test.name, func(t *testing.T) {
			if got := validContainerMessage(test.msg); got != test.want {
				t.Fatalf("validContainerMessage() = %v, want %v", got, test.want)
			}
		})
	}
}

func TestContainerSnapshotBarrierReplaysDeltasAfterEnd(t *testing.T) {
	srv := New(false)
	registry := room.NewRegistry()
	host := &hub.Client{PlayerID: 1, Name: "host", Send: make(chan []byte, 16)}
	guest := &hub.Client{PlayerID: 2, Name: "guest", Send: make(chan []byte, 16)}
	r, err := registry.Create("ROOM", "room", "host", "save", host.PlayerID, 4,
		room.JoinOpen, true, host)
	if err != nil {
		t.Fatal(err)
	}
	if err := r.AddMember(guest.PlayerID, guest.Name, guest, false); err != nil {
		t.Fatal(err)
	}
	host.Room = r
	guest.Room = r

	srv.handleContSyncBegin(host, proto.Message{
		Type: proto.TypeContSyncBegin,
		Args: []string{"gen-1"},
	})
	assertNextMessage(t, host, "CONT_SYNC_BEGIN 1 gen-1")
	assertNextMessage(t, guest, "CONT_SYNC_BEGIN 1 gen-1")

	srv.handleCont(host, proto.Message{
		Type: proto.TypeContSync,
		Args: []string{"container", "gen-1", "0", "1"},
	})
	if len(host.Send) != 0 || len(guest.Send) != 0 {
		t.Fatal("快照尚未结束并落盘时，分块不应提前公布")
	}

	// A live mutation arrives while the snapshot is open and must be held.
	srv.handleCont(guest, proto.Message{
		Type: proto.TypeContMove,
		Args: []string{"item", "container", "12"},
	})
	if len(host.Send) != 0 || len(guest.Send) != 0 {
		t.Fatal("快照事务未结束时，增量不应提前广播")
	}

	srv.handleContSyncEnd(host, proto.Message{
		Type: proto.TypeContSyncEnd,
		Args: []string{"gen-1"},
	})
	for _, client := range []*hub.Client{host, guest} {
		assertNextMessage(t, client, "CONT_SYNC 1 container gen-1 0 1")
		assertNextMessage(t, client, "CONT_SYNC_END 1 gen-1")
		assertNextMessage(t, client, "CONT_MOVE 2 item container 12")
	}
}

func TestEnergySnapshotBarrierReplaysChargeAfterEnd(t *testing.T) {
	srv := New(false)
	registry := room.NewRegistry()
	host := &hub.Client{PlayerID: 1, Name: "host", Send: make(chan []byte, 16)}
	guest := &hub.Client{PlayerID: 2, Name: "guest", Send: make(chan []byte, 16)}
	r, err := registry.Create("ROOM", "room", "host", "save", host.PlayerID, 4,
		room.JoinOpen, true, host)
	if err != nil {
		t.Fatal(err)
	}
	if err := r.AddMember(guest.PlayerID, guest.Name, guest, false); err != nil {
		t.Fatal(err)
	}
	host.Room = r
	guest.Room = r

	srv.handleEnergySyncBegin(host, proto.Message{Args: []string{"energy-1"}})
	assertNextMessage(t, host, "ENERGY_SYNC_BEGIN 1 energy-1")
	assertNextMessage(t, guest, "ENERGY_SYNC_BEGIN 1 energy-1")

	srv.handleEnergy(host, proto.Message{
		Type: proto.TypeEnergySnapshot,
		Args: []string{"energy-1", "vehicle", "0", "battery", "42", "0.8000"},
	})
	if len(host.Send) != 0 || len(guest.Send) != 0 {
		t.Fatal("电池快照尚未结束并落盘时，分块不应提前公布")
	}

	srv.handleEnergy(guest, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"vehicle", "0", "battery", "42", "0.5000"},
	})
	if len(host.Send) != 0 || len(guest.Send) != 0 {
		t.Fatal("电池快照未结束时，电量增量不应提前广播")
	}

	srv.handleEnergySyncEnd(host, proto.Message{Args: []string{"energy-1"}})
	for _, client := range []*hub.Client{host, guest} {
		assertNextMessage(t, client, "ENERGY_SNAPSHOT 1 energy-1 vehicle 0 battery 42 0.8000")
		assertNextMessage(t, client, "ENERGY_SYNC_END 1 energy-1")
		assertNextMessage(t, client, "ENERGY_SET 2 vehicle 0 battery 42 0.5000")
	}
}

func TestWorldStateIsHostAuthoritative(t *testing.T) {
	srv := New(false)
	registry := room.NewRegistry()
	host := &hub.Client{PlayerID: 1, Name: "host", Send: make(chan []byte, 8)}
	guest := &hub.Client{PlayerID: 2, Name: "guest", Send: make(chan []byte, 8)}
	r, err := registry.Create("ROOM", "room", "host", "save", host.PlayerID, 4,
		room.JoinOpen, true, host)
	if err != nil {
		t.Fatal(err)
	}
	if err := r.AddMember(guest.PlayerID, guest.Name, guest, false); err != nil {
		t.Fatal(err)
	}
	host.Room = r
	guest.Room = r

	srv.handleWorldState(guest, proto.Message{
		Type: proto.TypeWorldSet,
		Args: []string{"runtime.time", "world", "999"},
	})
	if len(host.Send) != 0 || len(guest.Send) != 0 {
		t.Fatal("非房主不应能发布权威世界状态")
	}

	srv.handleWorldState(host, proto.Message{
		Type: proto.TypeWorldSet,
		Args: []string{"runtime.time", "world", "123"},
	})
	if len(host.Send) != 0 {
		t.Fatal("房主状态不需要回送给自己")
	}
	assertNextMessage(t, guest, "WORLD_SET 1 runtime.time world 123")
}

func TestPersistentWorldManagementLifecycle(t *testing.T) {
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := worldmanager.New(store)
	srv := New(false)
	srv.SetWorldManager(manager)
	actorID, _ := identity.SteamID64("76561199684220342")
	client := &hub.Client{
		PlayerID:     1,
		PersistentID: string(actorID),
		Send:         make(chan []byte, 16),
	}
	srv.clients[1] = client

	srv.handleWorldCreate(client, proto.Message{
		Type: proto.TypeWorldCreate,
		Args: []string{"Shared World", "4"},
	})
	created := strings.Split(string(<-client.Send), " ")
	if len(created) < 5 || created[0] != "WORLD_CREATED" {
		t.Fatalf("created response = %v", created)
	}
	worldID := created[1]

	if _, err := manager.ImportBase(actorID, worldID, bytes.NewReader([]byte("base save"))); err != nil {
		t.Fatal(err)
	}
	srv.handleWorldList(client, proto.Message{
		Type: proto.TypeWorldList,
		Args: []string{"", "mine"},
	})
	item := strings.Split(string(<-client.Send), " ")
	if item[0] != "WORLD_ITEM" || item[1] != worldID || item[3] != "READY" {
		t.Fatalf("world item = %v", item)
	}
	assertNextMessage(t, client, "WORLD_LIST_END")

	srv.handleWorldOpen(client, proto.Message{Args: []string{worldID}})
	opened := strings.Split(string(<-client.Send), " ")
	if opened[0] != "WORLD_OPENED" || opened[2] != "ACTIVE" {
		t.Fatalf("opened = %v", opened)
	}
	srv.handleWorldClose(client, proto.Message{Args: []string{worldID}})
	closed := strings.Split(string(<-client.Send), " ")
	if closed[0] != "WORLD_CLOSED" || closed[2] != "OFFLINE" {
		t.Fatalf("closed = %v", closed)
	}
	assertNextMessage(t, client, "ROOM_DISSOLVED world%20closed")
	srv.handleWorldDelete(client, proto.Message{Args: []string{worldID}})
	assertNextMessage(t, client, "WORLD_DELETED "+worldID)
}

func TestWorldManagementRequiresPersistentIdentity(t *testing.T) {
	srv := New(false)
	client := &hub.Client{PlayerID: 1, Send: make(chan []byte, 2)}
	srv.handleWorldCreate(client, proto.Message{Args: []string{"World", "4"}})
	assertNextMessage(t, client, "WORLD_ERROR create world_store_unavailable")
}

func TestHelloAnonymousIdentityIsCanonicalAndCannotChange(t *testing.T) {
	srv := New(false)
	client := &hub.Client{Send: make(chan []byte, 4)}
	first := "anon:74f9c1a83bd47e2e9613a6f4d2e8c105"
	second := "anon:00000000000000000000000000000001"

	srv.handleHello(client, proto.Message{
		Args: []string{"Explorer-4C2A", first, strconv.Itoa(proto.ProtocolVersion)},
	})
	welcome := strings.Split(string(<-client.Send), " ")
	if len(welcome) != 4 || welcome[0] != "WELCOME" || welcome[2] != first ||
		welcome[3] != strconv.Itoa(proto.ProtocolVersion) {
		t.Fatalf("welcome = %v", welcome)
	}
	if !client.PersistentIDLocked {
		t.Fatal("identity supplied in HELLO must be locked immediately")
	}

	srv.handleIdentity(client, proto.Message{Args: []string{second}})
	if client.PersistentID != first {
		t.Fatalf("identity changed in-session: %q -> %q", first, client.PersistentID)
	}
}

func TestLegacyIdentityReportCanReplaceFallbackOnlyBeforeUse(t *testing.T) {
	srv := New(false)
	client := &hub.Client{Send: make(chan []byte, 4)}
	srv.handleHello(client, proto.Message{
		Args: []string{"Legacy", "", strconv.Itoa(proto.ProtocolVersion)},
	})
	<-client.Send
	if client.PersistentIDLocked || !strings.HasPrefix(client.PersistentID, "dev:") {
		t.Fatalf("legacy fallback = %q locked=%v",
			client.PersistentID, client.PersistentIDLocked)
	}

	anon := "anon:74f9c1a83bd47e2e9613a6f4d2e8c105"
	srv.handleIdentity(client, proto.Message{Args: []string{anon}})
	if client.PersistentID != anon || !client.PersistentIDLocked {
		t.Fatalf("legacy identity report = %q locked=%v",
			client.PersistentID, client.PersistentIDLocked)
	}

	srv.handleIdentity(client, proto.Message{
		Args: []string{"anon:00000000000000000000000000000001"},
	})
	if client.PersistentID != anon {
		t.Fatalf("late identity changed after lock: %q", client.PersistentID)
	}

	used := &hub.Client{Send: make(chan []byte, 4)}
	srv.handleHello(used, proto.Message{
		Args: []string{"Legacy world creator", "", strconv.Itoa(proto.ProtocolVersion)},
	})
	<-used.Send
	fallback, ok := persistentIdentity(used)
	if !ok {
		t.Fatal("legacy fallback was not readable")
	}
	srv.handleIdentity(used, proto.Message{
		Args: []string{"anon:00000000000000000000000000000002"},
	})
	if used.PersistentID != string(fallback) {
		t.Fatalf("identity changed after fallback participated in world state: %q -> %q",
			fallback, used.PersistentID)
	}
}

type worldUploadConn struct {
	messages [][]byte
	written  [][]byte
}

func (c *worldUploadConn) ReadMessage() ([]byte, error) {
	if len(c.messages) == 0 {
		return nil, io.EOF
	}
	msg := c.messages[0]
	c.messages = c.messages[1:]
	return msg, nil
}
func (c *worldUploadConn) WriteMessage(msg []byte) error {
	c.written = append(c.written, append([]byte(nil), msg...))
	return nil
}
func (c *worldUploadConn) Close() error         { return nil }
func (c *worldUploadConn) RemoteAddr() net.Addr { return nil }

func TestWorldImportTicketStreamsBaseSaveIntoStore(t *testing.T) {
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := worldmanager.New(store)
	srv := New(false)
	srv.SetWorldManager(manager)
	actorID, _ := identity.SteamID64("76561199684220342")
	record, err := manager.Create(actorID, "Import World", 4)
	if err != nil {
		t.Fatal(err)
	}
	client := &hub.Client{
		PlayerID:     1,
		PersistentID: string(actorID),
		Send:         make(chan []byte, 8),
	}
	blob := []byte("compressed-save-blob")
	srv.handleWorldImportBegin(client, proto.Message{Args: []string{
		record.ID, strconv.Itoa(len(blob)), "1",
	}})
	srv.handleWorldImportFile(client, proto.Message{Args: []string{
		record.ID, "gameinfo.json", "123",
	}})
	srv.handleWorldImportReady(client, proto.Message{Args: []string{record.ID}})
	ticket := strings.Split(string(<-client.Send), " ")
	if len(ticket) != 3 || ticket[0] != "WORLD_IMPORT_READY" || len(ticket[2]) != 32 {
		t.Fatalf("ticket = %v", ticket)
	}
	conn := &worldUploadConn{messages: [][]byte{
		proto.Build("UDATA", "0", base64.RawURLEncoding.EncodeToString(blob)),
		[]byte("UDATA_END"),
	}}
	srv.serveWorldUpTCP(conn, ticket[2]+" "+strconv.Itoa(len(blob)))
	done := strings.Split(string(<-client.Send), " ")
	if len(done) != 3 || done[0] != "WORLD_IMPORT_DONE" || done[1] != record.ID {
		t.Fatalf("done = %v", done)
	}
	updated, err := store.Get(record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if updated.Status != world.StatusReady || len(updated.BaseFiles) != 1 {
		t.Fatalf("updated record = %#v", updated)
	}
}

func TestWorldDownloadTicketStreamsStoredBaseSave(t *testing.T) {
	store, _ := worldstore.Open(t.TempDir())
	manager := worldmanager.New(store)
	srv := New(false)
	srv.SetWorldManager(manager)
	actorID, _ := identity.SteamID64("76561199684220342")
	record, _ := manager.Create(actorID, "Download World", 4)
	blob := []byte("saved base bytes for download")
	if _, err := manager.ImportBase(actorID, record.ID, bytes.NewReader(blob),
		world.BaseFile{Path: "gameinfo.json", Size: len(blob)}); err != nil {
		t.Fatal(err)
	}
	client := &hub.Client{PlayerID: 1, PersistentID: string(actorID), Send: make(chan []byte, 4)}
	srv.handleWorldDownloadRequest(client, proto.Message{Args: []string{record.ID}})
	fileLine := strings.Split(string(<-client.Send), " ")
	if len(fileLine) != 4 || fileLine[0] != "WORLD_DOWNLOAD_FILE" || fileLine[2] != "gameinfo.json" {
		t.Fatalf("file = %v", fileLine)
	}
	ready := strings.Split(string(<-client.Send), " ")
	if len(ready) != 5 || ready[0] != "WORLD_DOWNLOAD_READY" || len(ready[2]) != 32 {
		t.Fatalf("ready = %v", ready)
	}
	conn := &worldUploadConn{}
	srv.serveWorldDownTCP(conn, ready[2])
	var got []byte
	for _, raw := range conn.written {
		msg, err := proto.Parse(string(raw))
		if err != nil {
			t.Fatal(err)
		}
		if msg.Type == proto.TypeWorldDataEnd {
			break
		}
		if msg.Type != proto.TypeWorldData {
			t.Fatalf("unexpected message %q", msg.Type)
		}
		part, err := base64.RawURLEncoding.DecodeString(msg.Arg(1))
		if err != nil {
			t.Fatal(err)
		}
		got = append(got, part...)
	}
	if !bytes.Equal(got, blob) {
		t.Fatalf("download = %q, want %q", got, blob)
	}
}

func assertNextMessage(t *testing.T, client *hub.Client, want string) {
	t.Helper()
	select {
	case msg := <-client.Send:
		if string(msg) != want {
			t.Fatalf("消息 = %q，想要 %q", msg, want)
		}
	default:
		t.Fatalf("没有收到消息 %q", want)
	}
}

func TestValidEnergyMessage(t *testing.T) {
	tests := []struct {
		name string
		msg  proto.Message
		want bool
	}{
		{
			name: "set",
			msg:  proto.Message{Type: proto.TypeEnergySet, Args: []string{"vehicle", "0", "battery", "42", "0.75"}},
			want: true,
		},
		{
			name: "clear",
			msg:  proto.Message{Type: proto.TypeEnergyClear, Args: []string{"vehicle", "1"}},
			want: true,
		},
		{
			name: "empty snapshot slot",
			msg:  proto.Message{Type: proto.TypeEnergySnapshot, Args: []string{"gen", "vehicle", "0", "", "-1", "0"}},
			want: true,
		},
		{
			name: "charge out of range",
			msg:  proto.Message{Type: proto.TypeEnergySet, Args: []string{"vehicle", "0", "battery", "42", "1.2"}},
			want: false,
		},
		{
			name: "negative component index",
			msg:  proto.Message{Type: proto.TypeEnergyClear, Args: []string{"vehicle", "-1"}},
			want: false,
		},
		{
			name: "snapshot missing charge",
			msg:  proto.Message{Type: proto.TypeEnergySnapshot, Args: []string{"gen", "vehicle", "0", "battery", "42"}},
			want: false,
		},
	}
	for _, test := range tests {
		t.Run(test.name, func(t *testing.T) {
			if got := validEnergyMessage(test.msg); got != test.want {
				t.Fatalf("validEnergyMessage() = %v, want %v", got, test.want)
			}
		})
	}
}
