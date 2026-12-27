package server

import (
	"encoding/base64"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestWorldBatchPersistsInOneRevisionAndBroadcastsEntries(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	payload := "1\n" +
		"SET\truntime.time\tworld\t42|1\n" +
		"SET\truntime.base\tbase-a\t80|100|1|10|0\n" +
		"SET\tprogress.encyclopedia\tfish\t1\n"
	encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
	f.server.handleWorldBatch(f.host, proto.Message{
		Type: proto.TypeWorldBatch, Args: []string{encoded},
	})
	for i := 0; i < 3; i++ {
		message := assertSessionMessage(t, f.member, "")
		if message.Type != proto.TypeWorldSet {
			t.Fatalf("batch broadcast = %#v", message)
		}
	}
	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.LatestRevision != 1 {
		t.Fatalf("batch revision = %#v, %v", record, err)
	}
}

func TestWorldBatchRejectsDuplicateEntityWithoutBroadcast(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	payload := "1\n" +
		"SET\truntime.time\tworld\t42|1\n" +
		"SET\truntime.time\tworld\t99|1\n"
	encoded := base64.RawURLEncoding.EncodeToString([]byte(payload))
	f.server.handleWorldBatch(f.host, proto.Message{
		Type: proto.TypeWorldBatch, Args: []string{encoded},
	})
	assertSessionMessage(t, f.host,
		"WORLD_ERROR sync invalid_world_batch")
	select {
	case raw := <-f.member.Send:
		t.Fatalf("duplicate batch was partially broadcast: %s", raw)
	default:
	}
	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.LatestRevision != 0 {
		t.Fatalf("duplicate batch advanced revision: %#v, %v", record, err)
	}
}
