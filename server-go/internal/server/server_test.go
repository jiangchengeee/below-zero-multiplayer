package server

import (
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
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
	assertNextMessage(t, host, "CONT_SYNC 1 container gen-1 0 1")
	assertNextMessage(t, guest, "CONT_SYNC 1 container gen-1 0 1")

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
	assertNextMessage(t, host, "ENERGY_SNAPSHOT 1 energy-1 vehicle 0 battery 42 0.8000")
	assertNextMessage(t, guest, "ENERGY_SNAPSHOT 1 energy-1 vehicle 0 battery 42 0.8000")

	srv.handleEnergy(guest, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"vehicle", "0", "battery", "42", "0.5000"},
	})
	if len(host.Send) != 0 || len(guest.Send) != 0 {
		t.Fatal("电池快照未结束时，电量增量不应提前广播")
	}

	srv.handleEnergySyncEnd(host, proto.Message{Args: []string{"energy-1"}})
	for _, client := range []*hub.Client{host, guest} {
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
