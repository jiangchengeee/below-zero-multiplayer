package server

import (
	"encoding/base64"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestPlayerStateIsPrivateAndRestoresOnlyToSameIdentity(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	payload := "1\nINV\titem-1\t42\nEQUIP\ttank-1\t43\tTank\nQUICK\t0\titem-1\nVITALS\t0.8\t50\t45\t37\t40\nOXYGEN\t75\t90\nRESPAWN\t-170.5\t-6\t-488.2\t1\tbase-1\n"
	encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
	f.server.handlePlayerState(f.host, proto.Message{
		Type: proto.TypePlayerState, Args: []string{encoded},
	})

	f.server.handleWorldRestoreRequest(f.host, proto.Message{Args: []string{f.record.ID}})
	begin := assertSessionMessage(t, f.host, "")
	state := assertSessionMessage(t, f.host, "")
	end := assertSessionMessage(t, f.host, "")
	if begin.Type != proto.TypeWorldRestoreBegin ||
		state.Type != proto.TypeWorldRestorePlayerState ||
		state.Arg(2) != "1" || state.Arg(3) != encoded ||
		end.Type != proto.TypeWorldRestoreEnd {
		t.Fatalf("host player state restore = %#v / %#v / %#v", begin, state, end)
	}

	f.server.handleWorldRestoreRequest(f.member, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.member, "")
	assertSessionMessage(t, f.member, "")
	// The two boundary markers prove member received no host player state.

	f.server.worldPersistence.finish(f.record.ID)
	record, err := f.manager.Get(f.record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if err := f.server.worldPersistence.prepare(f.record.ID, record.LatestRevision); err != nil {
		t.Fatal(err)
	}
	f.server.handleWorldRestoreRequest(f.host, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.host, "")
	restored := assertSessionMessage(t, f.host, "")
	if restored.Type != proto.TypeWorldRestorePlayerState ||
		restored.Arg(3) != encoded {
		t.Fatalf("restored after reopen = %#v", restored)
	}
}

func TestPlayerStateRejectsMalformedPayload(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	bad := base64.RawURLEncoding.EncodeToString([]byte("1\nINV\titem\tnot-tech\n"))
	f.server.handlePlayerState(f.host, proto.Message{
		Type: proto.TypePlayerState, Args: []string{bad},
	})
	assertSessionMessage(t, f.host, "WORLD_ERROR player state_write_failed")
}

func TestPlayerStateRejectsInvalidOxygenAndRespawn(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	for _, payload := range []string{
		"1\nOXYGEN\t100\t90\n",
		"1\nRESPAWN\t0\t0\t0\tmaybe\tbase-1\n",
		"1\nRESPAWN\t99999999\t0\t0\t1\tbase-1\n",
	} {
		encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
		f.server.handlePlayerState(f.host, proto.Message{
			Type: proto.TypePlayerState, Args: []string{encoded},
		})
		assertSessionMessage(t, f.host, "WORLD_ERROR player state_write_failed")
	}
}
