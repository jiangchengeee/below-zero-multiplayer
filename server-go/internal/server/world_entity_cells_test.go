package server

import (
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestEntityCellsAcceptsDurableBaseMachineKind(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.server.handleEntityCells(f.host, proto.Message{Args: []string{
		"basemachine", "basemachine:filtration:base:path", "1", "2", "3",
	}})
	select {
	case raw := <-f.host.Send:
		t.Fatalf("basemachine spatial report was rejected: %s", raw)
	default:
	}
}
