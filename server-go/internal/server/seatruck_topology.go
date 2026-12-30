package server

import (
	"log"
	"strconv"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/seatrucktopology"
)

func (s *Server) handleSeaTruckTopologyFields(
	c *hub.Client, actor identity.ID, uid string, fields map[string]string,
) {
	if uid != "world" || len(fields) != 1 || fields["delta"] == "" {
		s.worldError(c, "seatruck", "invalid_topology_delta")
		return
	}
	delta, err := seatrucktopology.ParseDelta(fields["delta"])
	if err != nil {
		s.worldError(c, "seatruck", "invalid_topology_delta")
		return
	}
	current := seatrucktopology.Empty()
	entity, exists := s.worldPersistence.currentDurableEntity(
		c.Room.ID, "seatrucktopology", "world")
	if exists && entity.Present && entity.Fields["snapshot"] != "" {
		parsed, parseErr := seatrucktopology.ParseSnapshot(entity.Fields["snapshot"])
		if parseErr != nil {
			log.Printf("[海蛟号] 拒绝基于损坏权威拓扑的更新 world=%s: %v",
				c.Room.ID, parseErr)
			s.worldError(c, "seatruck", "topology_state_invalid")
			return
		}
		current = parsed
	}
	next, err := seatrucktopology.Apply(current, delta)
	if err != nil {
		s.worldError(c, "seatruck", "invalid_topology_delta")
		return
	}
	snapshot, err := seatrucktopology.EncodeSnapshot(next)
	if err != nil {
		s.worldError(c, "seatruck", "invalid_topology_delta")
		return
	}
	generation := uint64(1)
	if exists && entity.Fields["generation"] != "" {
		if previous, parseErr := strconv.ParseUint(
			entity.Fields["generation"], 10, 64); parseErr == nil {
			generation = previous + 1
		}
	}
	changed, _, err := s.worldPersistence.applyDurableEntity(
		c.Room.ID, actor, "seatrucktopology", "world",
		map[string]string{
			"generation": strconv.FormatUint(generation, 10),
			"snapshot":   snapshot,
		}, false,
	)
	if err != nil || len(changed) == 0 {
		if err != nil {
			log.Printf("[海蛟号] 拓扑持久化失败 world=%s actor=%s: %v",
				c.Room.ID, actor, err)
		}
		s.worldError(c, "seatruck", "state_write_failed")
		return
	}
	message := proto.Build(proto.TypeEntityFields,
		strconv.Itoa(c.PlayerID), "seatrucktopology", "world",
		"generation", strconv.FormatUint(generation, 10),
		"snapshot", snapshot)
	s.broadcastDurableEntity(
		c.Room, "seatrucktopology", "world", message, c.PlayerID)
}
