package server

import (
	"encoding/json"
	"strconv"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
)

func buildArtifactCell(
	entity string, args []string,
) (worldspatial.CellKey, bool) {
	var position worldspatial.Position
	switch {
	case strings.HasPrefix(entity, "base:") && len(args) >= 4:
		position.X, _ = strconv.ParseFloat(args[1], 64)
		position.Y, _ = strconv.ParseFloat(args[2], 64)
		position.Z, _ = strconv.ParseFloat(args[3], 64)
	case strings.HasPrefix(entity, "ghost:") && len(args) >= 6:
		position.X, _ = strconv.ParseFloat(args[3], 64)
		position.Y, _ = strconv.ParseFloat(args[4], 64)
		position.Z, _ = strconv.ParseFloat(args[5], 64)
	default:
		return worldspatial.CellKey{}, false
	}
	if !position.Valid() {
		return worldspatial.CellKey{}, false
	}
	return worldspatial.CellOf(position), true
}

func artifactOutsideInterest(
	entity string, value worlddelta.EntityState, observer worldspatial.Position,
) bool {
	if (value.Kind != "base.snapshot" && value.Kind != "ghost.snapshot") ||
		(!strings.HasPrefix(entity, "base:") && !strings.HasPrefix(entity, "ghost:")) {
		return false
	}
	var artifact persistedBase
	if json.Unmarshal(value.Payload, &artifact) != nil || !artifact.Present {
		return false
	}
	cell, ok := buildArtifactCell(entity, artifact.Args)
	return ok && !worldspatial.Near(observer, cell, worldspatial.DefaultRadius)
}

func (p *worldPersistence) updatePosition(
	worldID string, playerID int, position worldspatial.Position,
) [][]byte {
	if playerID == 0 || !position.Valid() {
		return nil
	}
	cell := worldspatial.CellOf(position)
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil
	}
	state.positions[playerID] = position
	if previous, exists := state.playerCells[playerID]; exists && previous == cell {
		return nil
	}
	state.playerCells[playerID] = cell
	if !state.restored[playerID] {
		return nil
	}

	previous := state.interests[playerID]
	desired := make(map[string]bool)
	revision := state.store.LatestRevision()
	var outgoing [][]byte
	for entity, artifact := range state.artifacts {
		if !artifact.Present {
			continue
		}
		artifactCell, ok := state.artifactCells[entity]
		if !ok || !worldspatial.Near(position, artifactCell, worldspatial.DefaultRadius) {
			continue
		}
		desired[entity] = true
		if previous != nil && previous[entity] {
			continue
		}
		if message := buildArtifactRestore(worldID, revision, entity, artifact); message != nil {
			outgoing = append(outgoing, message)
		}
	}
	state.interests[playerID] = desired
	return outgoing
}

func (p *worldPersistence) forgetPlayer(worldID string, playerID int) {
	p.mu.Lock()
	defer p.mu.Unlock()
	if state := p.active[worldID]; state != nil {
		delete(state.positions, playerID)
		delete(state.playerCells, playerID)
		delete(state.interests, playerID)
		delete(state.restored, playerID)
	}
}

func (p *worldPersistence) shouldDeliverArtifact(
	worldID string, playerID int, entity string,
) bool {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return true
	}
	if !state.restored[playerID] {
		// A live delta sent before the client's full restore can be applied
		// against an empty baseline. The upcoming restore will include it.
		return false
	}
	position, positioned := state.positions[playerID]
	if !positioned {
		return true
	}
	if cell, indexed := state.artifactCells[entity]; indexed {
		return worldspatial.Near(position, cell, worldspatial.DefaultRadius)
	}
	interest := state.interests[playerID]
	return interest == nil || interest[entity]
}

func (p *worldPersistence) noteArtifactDelivery(
	worldID string, playerID int, entity string,
) {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return
	}
	interest := state.interests[playerID]
	if interest == nil {
		interest = make(map[string]bool)
		state.interests[playerID] = interest
	}
	interest[entity] = true
}

func (s *Server) broadcastArtifact(
	r *room.Room, entity string, message []byte, exceptPlayerID int,
) {
	if s.worldPersistence == nil || !s.worldPersistence.isActive(r.ID) {
		r.Broadcast(message, exceptPlayerID)
		return
	}
	for _, member := range r.Members() {
		if member.PlayerID == exceptPlayerID || member.Sender == nil {
			continue
		}
		if s.worldPersistence.shouldDeliverArtifact(r.ID, member.PlayerID, entity) {
			member.Sender.SendMessage(message)
			s.worldPersistence.noteArtifactDelivery(r.ID, member.PlayerID, entity)
		}
	}
}

func positionFromPosMessage(msg proto.Message) (worldspatial.Position, bool) {
	x, errX := strconv.ParseFloat(msg.Arg(1), 64)
	y, errY := strconv.ParseFloat(msg.Arg(2), 64)
	z, errZ := strconv.ParseFloat(msg.Arg(3), 64)
	if errX != nil || errY != nil || errZ != nil {
		return worldspatial.Position{}, false
	}
	position := worldspatial.Position{X: x, Y: y, Z: z}
	return position, position.Valid()
}

func buildArtifactRestore(
	worldID string, revision uint64, entity string, artifact persistedBase,
) []byte {
	present := "0"
	if artifact.Present {
		present = "1"
	}
	args := []string{worldID, strconv.FormatUint(revision, 10), present}
	if len(artifact.Args) == 0 {
		return nil
	}
	args = append(args, artifact.Args...)
	switch {
	case strings.HasPrefix(entity, "base:"):
		return proto.Build(proto.TypeWorldRestoreBase, args...)
	case strings.HasPrefix(entity, "ghost:"):
		return proto.Build(proto.TypeWorldRestoreGhost, args...)
	default:
		return nil
	}
}
