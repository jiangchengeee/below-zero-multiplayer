package room

import "testing"

func TestTransferHostMovesOnlyLiveAuthority(t *testing.T) {
	registry := NewRegistry()
	host := &testSender{}
	guest := &testSender{}
	r, err := registry.Create("ROOM", "Room", "host", "", 1, 4,
		JoinOpen, false, host)
	if err != nil {
		t.Fatal(err)
	}
	if err := r.AddMember(2, "guest", guest, false); err != nil {
		t.Fatal(err)
	}
	if !r.TransferHost(2) {
		t.Fatal("transfer returned false")
	}
	if r.IsHost(1) || !r.IsHost(2) || r.HostID != 2 || r.HostName != "guest" {
		t.Fatalf("room after transfer: %#v", r.Info())
	}
	if r.TransferHost(99) {
		t.Fatal("transfer to non-member succeeded")
	}
}

type testSender struct{}

func (*testSender) SendMessage([]byte) {}
