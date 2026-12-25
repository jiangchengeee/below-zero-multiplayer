package server

import (
	"strconv"
	"strings"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestHelloRequiresMatchingProtocolVersion(t *testing.T) {
	tests := []struct {
		name string
		args []string
		want string
	}{
		{
			name: "missing",
			args: []string{"player", ""},
			want: "PROTOCOL_REJECTED version_required 0 " +
				strconv.Itoa(proto.ProtocolVersion),
		},
		{
			name: "malformed",
			args: []string{"player", "", "not-a-version"},
			want: "PROTOCOL_REJECTED version_required 0 " +
				strconv.Itoa(proto.ProtocolVersion),
		},
		{
			name: "newer client",
			args: []string{"player", "", strconv.Itoa(proto.ProtocolVersion + 1)},
			want: "PROTOCOL_REJECTED version_mismatch " +
				strconv.Itoa(proto.ProtocolVersion+1) + " " +
				strconv.Itoa(proto.ProtocolVersion),
		},
	}
	for _, test := range tests {
		t.Run(test.name, func(t *testing.T) {
			srv := New(false)
			client := &hub.Client{Send: make(chan []byte, 4)}
			srv.handleHello(client, proto.Message{Args: test.args})
			if got := string(<-client.Send); got != test.want {
				t.Fatalf("rejection = %q, want %q", got, test.want)
			}
			if client.PlayerID != 0 || client.PersistentID != "" {
				t.Fatalf("rejected hello assigned identity: %#v", client)
			}
			select {
			case message := <-client.Send:
				t.Fatalf("rejected hello sent another message: %s", message)
			default:
			}
		})
	}
}

func TestMatchingHelloReturnsServerProtocolVersion(t *testing.T) {
	srv := New(false)
	client := &hub.Client{Send: make(chan []byte, 4)}
	srv.handleHello(client, proto.Message{Args: []string{
		"player", "anon:74f9c1a83bd47e2e9613a6f4d2e8c105",
		strconv.Itoa(proto.ProtocolVersion),
	}})
	parts := strings.Split(string(<-client.Send), " ")
	if len(parts) != 4 || parts[0] != proto.TypeWelcome ||
		parts[3] != strconv.Itoa(proto.ProtocolVersion) {
		t.Fatalf("welcome = %v", parts)
	}
	if client.PlayerID == 0 {
		t.Fatal("matching hello did not assign player id")
	}
}
