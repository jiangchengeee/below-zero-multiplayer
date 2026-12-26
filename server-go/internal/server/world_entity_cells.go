package server

import (
	"strconv"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
)

const maxEntityCellsPerMessage = 8

type reportedEntityCell struct {
	Kind     string
	UID      string
	Position worldspatial.Position
}

func (s *Server) handleEntityCells(c *hub.Client, msg proto.Message) {
	actor, ok := s.leaseActor(c)
	if !ok || len(msg.Args) < 5 || len(msg.Args) > 1+maxEntityCellsPerMessage*4 ||
		(len(msg.Args)-1)%4 != 0 {
		if c != nil && c.Room != nil {
			s.worldError(c, "spatial", "invalid_entity_cells")
		}
		return
	}
	kind := msg.Arg(0)
	if kind != "container" && kind != "energy" && kind != "base" &&
		kind != "fire" && kind != "creature" && kind != "baseruntime" &&
		kind != "vehicle" && kind != "worlditem" && !validDurableKind(kind) {
		s.worldError(c, "spatial", "invalid_entity_kind")
		return
	}
	samples := make([]reportedEntityCell, 0, (len(msg.Args)-1)/4)
	for index := 1; index+3 < len(msg.Args); index += 4 {
		uid := msg.Arg(index)
		x, errX := strconv.ParseFloat(msg.Arg(index+1), 64)
		y, errY := strconv.ParseFloat(msg.Arg(index+2), 64)
		z, errZ := strconv.ParseFloat(msg.Arg(index+3), 64)
		position := worldspatial.Position{X: x, Y: y, Z: z}
		if uid == "" || len(uid) > 128 || errX != nil || errY != nil || errZ != nil ||
			!position.Valid() {
			s.worldError(c, "spatial", "invalid_entity_cell")
			return
		}
		samples = append(samples, reportedEntityCell{
			Kind: kind, UID: uid, Position: position,
		})
	}
	if err := s.worldPersistence.reportEntityCells(c.Room.ID, actor, samples); err != nil {
		s.worldError(c, "spatial", "state_write_failed")
	}
}
