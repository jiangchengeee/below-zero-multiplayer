package server

import (
	"encoding/json"
	"fmt"
	"log"
	"sort"
	"strconv"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
)

func sameBaseMeta(a, b baseGeometryMeta) bool {
	return a.Key == b.Key &&
		a.PX == b.PX && a.PY == b.PY && a.PZ == b.PZ &&
		a.QX == b.QX && a.QY == b.QY && a.QZ == b.QZ && a.QW == b.QW &&
		a.ShapeX == b.ShapeX && a.ShapeY == b.ShapeY && a.ShapeZ == b.ShapeZ &&
		a.OffsetX == b.OffsetX && a.OffsetY == b.OffsetY && a.OffsetZ == b.OffsetZ &&
		a.AnchorX == b.AnchorX && a.AnchorY == b.AnchorY && a.AnchorZ == b.AnchorZ
}

func sameBaseCell(a, b persistedBaseCell) bool {
	if a.Present != b.Present || a.BaseKey != b.BaseKey ||
		a.X != b.X || a.Y != b.Y || a.Z != b.Z {
		return false
	}
	if !a.Present {
		return true
	}
	if a.CellType != b.CellType || a.Link != b.Link || a.Mask != b.Mask ||
		a.IsGlass != b.IsGlass || a.Unpowered != b.Unpowered ||
		len(a.Faces) != len(b.Faces) {
		return false
	}
	for i := range a.Faces {
		if a.Faces[i] != b.Faces[i] {
			return false
		}
	}
	return true
}

func (p *worldPersistence) applyBaseDelta(
	worldID string, actor identity.ID, incomingMeta baseGeometryMeta,
	incomingCells []decodedBaseCell,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return fmt.Errorf("world persistence session is not active")
	}
	key := incomingMeta.Key
	currentMetadata, exists := state.baseMeta[key]
	nextMeta := incomingMeta
	if exists && currentMetadata.Present {
		merged, err := mergeBaseMeta(currentMetadata.Meta, incomingMeta)
		if err != nil {
			return err
		}
		nextMeta = merged
	}
	changes := make([]worlddelta.Change, 0, 1+len(incomingCells))
	if !exists || !currentMetadata.Present || !sameBaseMeta(currentMetadata.Meta, nextMeta) {
		payload, err := json.Marshal(persistedBaseMetadata{
			Present: true,
			Meta:    nextMeta,
		})
		if err != nil {
			return err
		}
		changes = append(changes, worlddelta.Change{
			Entity:  baseMetaEntity(key),
			Kind:    "base.meta",
			Payload: payload,
		})
	}

	cells := state.baseCells[key]
	nextCells := make(map[string]persistedBaseCell, len(cells)+len(incomingCells))
	for cellKey, cell := range cells {
		nextCells[cellKey] = cell
	}
	for _, incoming := range incomingCells {
		if !baseCellInside(nextMeta, incoming.X, incoming.Y, incoming.Z) {
			return fmt.Errorf("base cell outside merged shape")
		}
		cellKey := baseCellKey(incoming.X, incoming.Y, incoming.Z)
		previous, hadPrevious := nextCells[cellKey]
		next := persistedBaseCell{
			Present: !incoming.Removed,
			BaseKey: key,
			X:       incoming.X,
			Y:       incoming.Y,
			Z:       incoming.Z,
		}
		if next.Present {
			next.CellType = incoming.CellType
			next.Link = incoming.Link
			next.Mask = incoming.Mask
			next.IsGlass = incoming.IsGlass
			next.Unpowered = incoming.Unpowered
			next.Faces = append([]byte(nil), incoming.Faces[:]...)
		}
		if hadPrevious && sameBaseCell(previous, next) {
			continue
		}
		if !hadPrevious && !next.Present {
			continue
		}
		payload, err := json.Marshal(next)
		if err != nil {
			return err
		}
		changes = append(changes, worlddelta.Change{
			Entity:  baseCellEntity(key, next),
			Kind:    "base.cell",
			Payload: payload,
		})
		nextCells[cellKey] = next
	}
	if len(changes) == 0 {
		return nil
	}
	result, err := state.store.Apply(
		state.nextActionID("base-delta"), actor, state.epoch, changes,
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	state.baseMeta[key] = persistedBaseMetadata{Present: true, Meta: nextMeta}
	state.baseCells[key] = nextCells
	if position := baseMetadataPosition(nextMeta); position.Valid() {
		state.artifactCells["base:"+key] = worldspatial.CellOf(position)
	}
	return p.recordMutationLocked(worldID, state, result.Revision)
}

func (p *worldPersistence) applyBaseRemovalDelta(
	worldID string, actor identity.ID, key string,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil || !validBaseKey(key) {
		return nil
	}
	current, exists := state.baseMeta[key]
	if !exists || !current.Present {
		return nil
	}
	changes := make([]worlddelta.Change, 0, 2)
	removedMeta := persistedBaseMetadata{Present: false, Meta: current.Meta}
	payload, _ := json.Marshal(removedMeta)
	changes = append(changes, worlddelta.Change{
		Entity: baseMetaEntity(key), Kind: "base.meta", Payload: payload,
	})
	nextCells := make(map[string]persistedBaseCell)
	for cellKey, previous := range state.baseCells[key] {
		if !previous.Present {
			nextCells[cellKey] = previous
			continue
		}
		removed := persistedBaseCell{Present: false, BaseKey: key,
			X: previous.X, Y: previous.Y, Z: previous.Z}
		payload, _ := json.Marshal(removed)
		changes = append(changes, worlddelta.Change{
			Entity: baseCellEntity(key, removed), Kind: "base.cell", Payload: payload,
		})
		nextCells[cellKey] = removed
	}
	result, err := state.store.Apply(
		state.nextActionID("base-delta"), actor, state.epoch, changes,
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	state.baseMeta[key] = removedMeta
	state.baseCells[key] = nextCells
	delete(state.artifactCells, "base:"+key)
	return p.recordMutationLocked(worldID, state, result.Revision)
}

func sendRestoreBaseDelta(
	c *hub.Client, worldID string, revision uint64,
	metadata persistedBaseMetadata, cells map[string]persistedBaseCell,
) {
	if metadata.Meta.Key == "" {
		return
	}
	present := "0"
	args := []string{worldID, strconv.FormatUint(revision, 10), present, metadata.Meta.Key}
	if metadata.Present {
		present = "1"
		args[2] = present
		encoded := baseMetaArgs(metadata.Meta, sortedBaseCells(cells))
		// args already carries world/revision/present/key; append placement,
		// grid metadata and the base64 cell payload.
		args = append(args, encoded[1:]...)
	}
	c.SendMessage(proto.Build(proto.TypeWorldRestoreBaseDelta, args...))
}

func baseMetadataPosition(meta baseGeometryMeta) worldspatial.Position {
	return worldspatial.Position{X: meta.PX, Y: meta.PY, Z: meta.PZ}
}

func (s *Server) handleBaseDelta(c *hub.Client, msg proto.Message) {
	if len(msg.Args) != 18 {
		return
	}
	if c.Room == nil {
		s.worldError(c, "base", "not_in_session")
		return
	}
	key := msg.Arg(0)
	actor, ok := s.requireLease(c, "base:"+key)
	if !ok {
		return
	}
	meta, cells, err := parseBaseMeta(msg.Args)
	if err != nil {
		s.worldError(c, "base", "invalid_base_delta")
		return
	}
	if err := s.worldPersistence.applyBaseDelta(c.Room.ID, actor, meta, cells); err != nil {
		log.Printf("[世界] 基地增量写入失败 room=%s base=%s: %v",
			c.Room.ID, key, err)
		s.worldError(c, "base", "state_write_failed")
		return
	}
	args := make([]string, 0, len(msg.Args)+1)
	args = append(args, strconv.Itoa(c.PlayerID))
	args = append(args, msg.Args...)
	out := proto.Build(proto.TypeBaseDelta, args...)
	s.broadcastBaseDelta(c.Room, key, out, c.PlayerID)
}

func (s *Server) broadcastBaseDelta(
	r *room.Room, key string, message []byte, senderPlayerID int,
) {
	if s.worldPersistence == nil || !s.worldPersistence.isActive(r.ID) {
		r.Broadcast(message, 0)
		return
	}
	entity := "base:" + key
	for _, member := range r.Members() {
		if member.Sender == nil {
			continue
		}
		if member.PlayerID == senderPlayerID ||
			s.worldPersistence.shouldDeliverEntity(r.ID, member.PlayerID, entity, true) {
			member.Sender.SendMessage(message)
			s.worldPersistence.noteEntityDelivery(r.ID, member.PlayerID, entity)
		}
	}
}

func sortedBaseCells(cells map[string]persistedBaseCell) []persistedBaseCell {
	result := make([]persistedBaseCell, 0, len(cells))
	for _, cell := range cells {
		result = append(result, cell)
	}
	sort.Slice(result, func(i, j int) bool {
		return baseCellKey(result[i].X, result[i].Y, result[i].Z) <
			baseCellKey(result[j].X, result[j].Y, result[j].Z)
	})
	return result
}
