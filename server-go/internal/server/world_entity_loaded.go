package server

import (
	"strconv"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

const maxEntityLoadedPerMessage = 512

// handleEntityLoaded replaces one player's active/loaded set for one entity
// kind. Active Unity objects may be hundreds of metres from the player (for
// example a time capsule in Essentials), so geometry is only a fallback for
// clients that do not provide this explicit subscription.
func (s *Server) handleEntityLoaded(c *hub.Client, msg proto.Message) {
	if _, ok := s.leaseActor(c); !ok {
		return
	}
	if len(msg.Args) < 1 || len(msg.Args) > 1+maxEntityLoadedPerMessage {
		s.worldError(c, "spatial", "invalid_entity_loaded")
		return
	}
	kind := msg.Arg(0)
	if kind != "container" && kind != "energy" && kind != "base" && kind != "ghost" &&
		!validDurableKind(kind) {
		s.worldError(c, "spatial", "invalid_entity_kind")
		return
	}
	uids := make([]string, 0, len(msg.Args)-1)
	for index := 1; index < len(msg.Args); index++ {
		uid := msg.Arg(index)
		if uid == "" || len(uid) > 128 || !validLoadedUID(kind, uid) {
			s.worldError(c, "spatial", "invalid_entity_loaded")
			return
		}
		uids = append(uids, uid)
	}
	s.worldPersistence.reportLoadedEntities(
		c.Room.ID, c, kind, uids, s.inWorld[c],
	)
}

func validLoadedUID(kind, uid string) bool {
	if kind != "energy" {
		return true
	}
	split := strings.LastIndexByte(uid, '|')
	if split <= 0 || split == len(uid)-1 {
		return false
	}
	_, err := strconv.Atoi(uid[split+1:])
	return err == nil
}
