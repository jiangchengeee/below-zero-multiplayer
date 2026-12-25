package server

import (
	"log"
	"strconv"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

// handoffRuntimeWorld transfers an ACTIVE world to another connected member.
// It returns false when no safe successor exists, allowing the caller to use
// the existing freeze/checkpoint/dissolve fallback.
func (s *Server) handoffRuntimeWorld(r *room.Room, departing *hub.Client) bool {
	if s.worlds == nil || s.worldPersistence == nil || departing == nil {
		return false
	}
	from, ok := persistentIdentity(departing)
	if !ok {
		return false
	}
	record, err := s.worlds.Get(r.ID)
	if err != nil || record.Status != world.StatusActive || record.Coordinator != from {
		return false
	}

	for _, member := range r.Members() {
		if member.PlayerID == departing.PlayerID {
			continue
		}
		successor, ok := s.clientOf(member.PlayerID)
		if !ok || successor == nil || successor.Room != r {
			continue
		}
		to, identityOK := persistentIdentity(successor)
		if !identityOK || to == from || !record.IsMember(to) ||
			record.IsReadOnly(to) {
			continue
		}

		epoch, handoffErr := s.worldPersistence.handoff(r.ID, to)
		if handoffErr != nil {
			log.Printf("[世界] 交接前 checkpoint 失败 %s: %v", r.ID, handoffErr)
			return false
		}
		if _, transferErr := s.worlds.TransferCoordinator(from, to, r.ID); transferErr != nil {
			log.Printf("[世界] 协调者持久状态交接失败 %s: %v", r.ID, transferErr)
			return false
		}
		if !r.TransferHost(successor.PlayerID) {
			log.Printf("[世界] 运行时房间交接失败 %s -> player=%d", r.ID, successor.PlayerID)
			return false
		}

		notice := proto.Build(proto.TypeWorldCoordinator, r.ID,
			strconv.Itoa(successor.PlayerID), string(to),
			strconv.FormatUint(epoch, 10), successor.Name)
		// Wake the outgoing connection too when this was an explicit room
		// leave. A disconnected client simply ignores the queued packet.
		departing.SendMessage(notice)
		r.Broadcast(notice, 0)
		left := proto.Build(proto.TypeRoomLeft,
			strconv.Itoa(departing.PlayerID), departing.Name)
		departing.SendMessage(left)
		r.Broadcast(left, 0)
		log.Printf("[世界] 协调者交接 %s: %s(player=%d) -> %s(player=%d), epoch=%d",
			r.ID, from, departing.PlayerID, to, successor.PlayerID, epoch)
		return true
	}
	return false
}
