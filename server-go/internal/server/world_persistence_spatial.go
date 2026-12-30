package server

import (
	"encoding/json"
	"log"
	"sort"
	"strconv"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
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

	entities := make([]string, 0, len(state.artifacts)+len(state.containers))
	for entity, artifact := range state.artifacts {
		if artifact.Present {
			entities = append(entities, entity)
		}
	}
	for uid := range state.containers {
		entities = append(entities, "container:"+uid)
	}
	for key, slot := range state.energy {
		if slot.Exists {
			entities = append(entities, energyEntity(key))
		}
	}
	for entity, durable := range state.durableEntities {
		if durable.Present {
			entities = append(entities, entity)
		}
	}
	sort.Strings(entities)
	for _, entity := range entities {
		if strings.HasPrefix(entity, "entity:") {
			if reported, loaded := explicitEntityLoaded(
				entity, state.loadedEntities[playerID], state.loadedKinds[playerID],
			); reported && !loaded && state.durableEntities[entity].Fields["build"] == "" {
				continue
			}
			key := strings.TrimPrefix(entity, "entity:")
			if cell, known := state.durableCells[key]; known &&
				!worldspatial.Near(position, cell, worldspatial.DefaultRadius) {
				continue
			}
			desired[entity] = true
			if previous != nil && previous[entity] {
				continue
			}
			durable := state.durableEntities[entity]
			if !durable.Present {
				continue
			}
			outgoing = append(outgoing, buildRestoreDurableEntityMessage(
				worldID, revision, durable))
			continue
		}
		if strings.HasPrefix(entity, "container:") {
			if reported, loaded := explicitEntityLoaded(
				entity, state.loadedEntities[playerID], state.loadedKinds[playerID],
			); reported && !loaded {
				continue
			}
			uid := strings.TrimPrefix(entity, "container:")
			entityCell, known := state.containerCells[uid]
			if known && !worldspatial.Near(position, entityCell, worldspatial.DefaultRadius) {
				continue
			}
			// Unknown cells remain global until a positioned writer/snapshot
			// gives them a stable coarse cell.
			desired[entity] = true
			if known && previous != nil && previous[entity] {
				continue
			}
			if !known && previous != nil && previous[entity] {
				continue
			}
			outgoing = append(outgoing, buildRestoreContainerMessages(
				worldID, revision, uid, mapToSortedItems(state.containers[uid]),
			)...)
			continue
		}
		if strings.HasPrefix(entity, "energy:") {
			if reported, loaded := explicitEntityLoaded(
				entity, state.loadedEntities[playerID], state.loadedKinds[playerID],
			); reported && !loaded {
				continue
			}
			key := strings.TrimPrefix(entity, "energy:")
			slot := state.energy[key]
			entityCell, known := state.energyCells[key]
			if known && !worldspatial.Near(position, entityCell, worldspatial.DefaultRadius) {
				continue
			}
			desired[entity] = true
			if previous != nil && previous[entity] {
				continue
			}
			payload, _ := json.Marshal(slot)
			if message := buildRestoreEnergy(worldID, revision, payload); message != nil {
				outgoing = append(outgoing, message)
			}
			continue
		}
		artifact := state.artifacts[entity]
		if reported, loaded := explicitEntityLoaded(
			entity, state.loadedEntities[playerID], state.loadedKinds[playerID],
		); reported && !loaded {
			continue
		}
		artifactCell, ok := state.artifactCells[entity]
		if ok && !worldspatial.Near(position, artifactCell, worldspatial.DefaultRadius) {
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

func mapToSortedItems(items map[string]persistedContainerItem) []persistedContainerItem {
	sorted := make([]persistedContainerItem, 0, len(items))
	for _, item := range items {
		sorted = append(sorted, item)
	}
	sort.Slice(sorted, func(i, j int) bool { return sorted[i].ItemUID < sorted[j].ItemUID })
	return sorted
}

func (p *worldPersistence) forgetPlayer(worldID string, playerID int) {
	p.mu.Lock()
	defer p.mu.Unlock()
	if state := p.active[worldID]; state != nil {
		delete(state.positions, playerID)
		delete(state.playerCells, playerID)
		delete(state.loadedEntities, playerID)
		delete(state.loadedKinds, playerID)
		delete(state.interests, playerID)
		delete(state.restored, playerID)
	}
}

func (p *worldPersistence) shouldDeliverEntity(
	worldID string, playerID int, entity string, present bool,
) bool {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	return p.shouldDeliverEntityLocked(state, playerID, entity, present)
}

func (p *worldPersistence) shouldDeliverEntityLocked(
	state *persistentWorldState,
	playerID int,
	entity string,
	present bool,
) bool {
	if state == nil {
		return true
	}
	if !state.restored[playerID] {
		// A live delta sent before the client's full restore can be applied
		// against an empty baseline. The upcoming restore will include it.
		return false
	}
	if reported, loaded := explicitEntityLoaded(
		entity, state.loadedEntities[playerID], state.loadedKinds[playerID],
	); reported && state.durableEntities[entity].Fields["build"] == "" {
		return loaded
	}
	position, positioned := state.positions[playerID]
	if !positioned {
		return true
	}
	if strings.HasPrefix(entity, "entity:") {
		key := strings.TrimPrefix(entity, "entity:")
		if cell, indexed := state.durableCells[key]; indexed {
			return worldspatial.Near(position, cell, worldspatial.DefaultRadius)
		}
		if present {
			return true
		}
		interest := state.interests[playerID]
		return interest == nil || interest[entity]
	}
	if strings.HasPrefix(entity, "container:") {
		if cell, indexed := state.containerCells[strings.TrimPrefix(entity, "container:")]; indexed {
			return worldspatial.Near(position, cell, worldspatial.DefaultRadius)
		}
		if present {
			return true
		}
		interest := state.interests[playerID]
		return interest == nil || interest[entity]
	}
	if strings.HasPrefix(entity, "energy:") {
		key := strings.TrimPrefix(entity, "energy:")
		if cell, indexed := state.energyCells[key]; indexed {
			return worldspatial.Near(position, cell, worldspatial.DefaultRadius)
		}
		if present {
			return true
		}
		interest := state.interests[playerID]
		return interest == nil || interest[entity]
	}
	if cell, indexed := state.artifactCells[entity]; indexed {
		return worldspatial.Near(position, cell, worldspatial.DefaultRadius)
	}
	if present {
		return true
	}
	interest := state.interests[playerID]
	return interest == nil || interest[entity]
}

func loadedEntityPrefix(kind string) string {
	switch kind {
	case "container", "energy", "base", "ghost",
		"fire", "creature", "baseruntime", "vehicle", "worlditem", "basemachine":
		return kind + ":"
	default:
		return ""
	}
}

func explicitEntityLoaded(
	entity string, loaded map[string]bool, kinds map[string]bool,
) (reported bool, active bool) {
	entity = loadedPresenceEntity(entity)
	split := strings.IndexByte(entity, ':')
	if split <= 0 {
		return false, false
	}
	kind := entity[:split]
	if !kinds[kind] {
		return false, false
	}
	return true, loaded[entity]
}

func loadedPresenceEntity(entity string) string {
	if strings.HasPrefix(entity, "basemeta:") {
		return "base:" + strings.TrimPrefix(entity, "basemeta:")
	}
	if strings.HasPrefix(entity, "entity:") {
		return strings.TrimPrefix(entity, "entity:")
	}
	return entity
}

func durablePresenceEntity(entity string) bool {
	for _, prefix := range []string{
		"fire:", "creature:", "baseruntime:", "vehicle:",
		"worlditem:", "basemachine:",
	} {
		if strings.HasPrefix(entity, prefix) {
			return true
		}
	}
	return false
}

func copyLoadedMaps(
	loaded, kinds map[string]bool,
) (map[string]bool, map[string]bool) {
	loadedCopy := make(map[string]bool, len(loaded))
	for entity, active := range loaded {
		loadedCopy[entity] = active
	}
	kindsCopy := make(map[string]bool, len(kinds))
	for kind, reported := range kinds {
		kindsCopy[kind] = reported
	}
	return loadedCopy, kindsCopy
}

func (p *worldPersistence) reportLoadedEntities(
	worldID string, c *hub.Client, kind string, uids []string,
	durableReady bool,
) {
	if c == nil || c.PlayerID == 0 {
		return
	}
	prefix := loadedEntityPrefix(kind)
	if prefix == "" {
		return
	}

	p.mu.Lock()
	state := p.active[worldID]
	if state == nil {
		p.mu.Unlock()
		return
	}
	old := state.loadedEntities[c.PlayerID]
	next := make(map[string]bool, len(old)+len(uids))
	for entity, active := range old {
		if !strings.HasPrefix(entity, prefix) {
			next[entity] = active
		}
	}
	for _, uid := range uids {
		next[prefix+uid] = true
	}
	changed := false
	for entity := range old {
		if strings.HasPrefix(entity, prefix) && !next[entity] {
			changed = true
			break
		}
	}
	if !changed {
		for entity := range next {
			if strings.HasPrefix(entity, prefix) && !old[entity] {
				changed = true
				break
			}
		}
	}
	kinds := state.loadedKinds[c.PlayerID]
	if kinds == nil {
		kinds = make(map[string]bool)
		state.loadedKinds[c.PlayerID] = kinds
	}
	kinds[kind] = true
	state.loadedEntities[c.PlayerID] = next
	if changed {
		count := 0
		for entity := range next {
			if strings.HasPrefix(entity, prefix) {
				count++
			}
		}
		log.Printf("[空间] player=%d kind=%s active=%d", c.PlayerID, kind, count)
	}

	var outgoing [][]byte
	if state.restored[c.PlayerID] {
		added := make([]string, 0)
		for entity := range next {
			if strings.HasPrefix(entity, prefix) && !old[entity] {
				added = append(added, entity)
			}
		}
		sort.Strings(added)
		revision := state.store.LatestRevision()
		interest := state.interests[c.PlayerID]
		if interest == nil {
			interest = make(map[string]bool)
			state.interests[c.PlayerID] = interest
		}
		for _, entity := range added {
			restoreEntity := entity
			if durablePresenceEntity(entity) {
				restoreEntity = "entity:" + entity
			}
			if strings.HasPrefix(restoreEntity, "entity:") && !durableReady {
				// Durable catch-up is generated once from current
				// materialized state when this client sends INWORLD.
				continue
			}
			messages := loadedEntityRestoreMessages(
				state, worldID, revision, restoreEntity,
			)
			if len(messages) == 0 {
				continue
			}
			outgoing = append(outgoing, messages...)
			interest[restoreEntity] = true
		}
	}
	p.mu.Unlock()

	for _, message := range outgoing {
		c.SendMessage(message)
	}
}

func loadedEntityRestoreMessages(
	state *persistentWorldState, worldID string, revision uint64, entity string,
) [][]byte {
	switch {
	case strings.HasPrefix(entity, "entity:"):
		durable, persisted := state.durableEntities[entity]
		if !persisted {
			return nil
		}
		if message := buildRestoreDurableEntityMessage(
			worldID, revision, durable,
		); message != nil {
			return [][]byte{message}
		}
	case strings.HasPrefix(entity, "container:"):
		uid := strings.TrimPrefix(entity, "container:")
		items, persisted := state.containers[uid]
		if !persisted {
			return nil
		}
		return buildRestoreContainerMessages(
			worldID, revision, uid, mapToSortedItems(items))
	case strings.HasPrefix(entity, "energy:"):
		key := strings.TrimPrefix(entity, "energy:")
		slot, persisted := state.energy[key]
		if !persisted {
			return nil
		}
		payload, _ := json.Marshal(slot)
		if message := buildRestoreEnergy(worldID, revision, payload); message != nil {
			return [][]byte{message}
		}
	case strings.HasPrefix(entity, "base:"), strings.HasPrefix(entity, "ghost:"):
		artifact, persisted := state.artifacts[entity]
		if !persisted {
			return nil
		}
		if message := buildArtifactRestore(worldID, revision, entity, artifact); message != nil {
			return [][]byte{message}
		}
	}
	return nil
}

func (p *worldPersistence) durableCatchUpMessages(
	worldID string, playerID int,
) [][]byte {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil
	}
	keys := make([]string, 0, len(state.durableEntities))
	for entity := range state.durableEntities {
		keys = append(keys, entity)
	}
	sort.Strings(keys)
	revision := state.store.LatestRevision()
	interest := state.interests[playerID]
	if interest == nil {
		interest = make(map[string]bool)
		state.interests[playerID] = interest
	}
	outgoing := make([][]byte, 0, len(keys))
	for _, entity := range keys {
		durable := state.durableEntities[entity]
		if !p.shouldDeliverEntityLocked(
			state, playerID, entity, durable.Present,
		) {
			continue
		}
		if message := buildRestoreDurableEntityMessage(
			worldID, revision, durable,
		); message != nil {
			outgoing = append(outgoing, message)
			interest[entity] = true
		}
	}
	return outgoing
}

func (p *worldPersistence) noteEntityDelivery(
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

func (p *worldPersistence) reportEntityCells(
	worldID string, actor identity.ID, samples []reportedEntityCell,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil || len(samples) == 0 {
		return nil
	}
	containerUpdates := make(map[string]worldspatial.CellKey)
	energyUpdates := make(map[string]worldspatial.CellKey)
	artifactUpdates := make(map[string]worldspatial.CellKey)
	durableUpdates := make(map[string]worldspatial.CellKey)
	for _, sample := range samples {
		cell := worldspatial.CellOf(sample.Position)
		switch sample.Kind {
		case "container":
			containerUpdates[sample.UID] = cell
		case "energy":
			split := strings.LastIndexByte(sample.UID, '|')
			if split <= 0 || split == len(sample.UID)-1 {
				continue
			}
			if _, err := strconv.Atoi(sample.UID[split+1:]); err != nil {
				continue
			}
			energyUpdates[sample.UID] = cell
		case "base":
			artifactUpdates["base:"+sample.UID] = cell
		case "fire", "creature", "baseruntime", "vehicle", "worlditem", "basemachine":
			durableUpdates[sample.Kind+":"+sample.UID] = cell
		}
	}

	changes := make([]worlddelta.Change, 0, len(containerUpdates)+len(energyUpdates))
	for uid, cell := range containerUpdates {
		if previous, exists := state.containerCells[uid]; exists && previous == cell {
			continue
		}
		if items, persisted := state.containers[uid]; persisted {
			changes = append(changes, containerChange(uid, items, cell, true))
		}
	}
	updatedEnergy := make(map[string]persistedEnergySlot)
	for key, cell := range energyUpdates {
		if previous, exists := state.energyCells[key]; exists && previous == cell {
			continue
		}
		if slot, persisted := state.energy[key]; persisted {
			slot.Cell = cell.String()
			updatedEnergy[key] = slot
			payload, _ := json.Marshal(slot)
			changes = append(changes, worlddelta.Change{
				Entity: energyEntity(key), Kind: "energy.slot", Payload: payload,
			})
		}
	}
	for entity, cell := range artifactUpdates {
		state.artifactCells[entity] = cell
	}
	if state.durableCells == nil {
		state.durableCells = make(map[string]worldspatial.CellKey)
	}
	for entity, cell := range durableUpdates {
		// A durable pose written by the current simulation owner is
		// authoritative. Observers may discover an entity before its first
		// authoritative pose, but a delayed follower report must not pull an
		// already indexed vehicle/creature back into an old spatial cell.
		if _, indexed := state.durableCells[entity]; !indexed {
			state.durableCells[entity] = cell
		}
	}

	var revision uint64
	if len(changes) > 0 {
		result, err := state.store.Apply(
			state.nextActionID("spatial-cells"), actor, state.epoch, changes,
		)
		if err != nil {
			return err
		}
		state.nextMutation++
		revision = result.Revision
	}
	for uid, cell := range containerUpdates {
		state.containerCells[uid] = cell
	}
	for key, cell := range energyUpdates {
		state.energyCells[key] = cell
	}
	for key, slot := range updatedEnergy {
		state.energy[key] = slot
	}
	if len(changes) > 0 {
		return p.recordMutationLocked(worldID, state, revision)
	}
	return nil
}

func (s *Server) broadcastArtifact(
	r *room.Room, entity string, present bool, message []byte, exceptPlayerID int,
) {
	if s.worldPersistence == nil || !s.worldPersistence.isActive(r.ID) {
		r.Broadcast(message, exceptPlayerID)
		return
	}
	for _, member := range r.Members() {
		if member.PlayerID == exceptPlayerID || member.Sender == nil {
			continue
		}
		if s.worldPersistence.shouldDeliverEntity(r.ID, member.PlayerID, entity, present) {
			member.Sender.SendMessage(message)
			s.worldPersistence.noteEntityDelivery(r.ID, member.PlayerID, entity)
		}
	}
}

func (s *Server) broadcastContainer(
	r *room.Room, containerUID string, senderPlayerID int, message []byte,
) {
	if s.worldPersistence == nil || !s.worldPersistence.isActive(r.ID) {
		r.Broadcast(message, 0)
		return
	}
	entity := "container:" + containerUID
	for _, member := range r.Members() {
		if member.Sender == nil {
			continue
		}
		// Sender needs its own ordered transition echo for convergence.
		if member.PlayerID == senderPlayerID ||
			s.worldPersistence.shouldDeliverEntity(r.ID, member.PlayerID, entity, true) {
			member.Sender.SendMessage(message)
			s.worldPersistence.noteEntityDelivery(r.ID, member.PlayerID, entity)
		}
	}
}

func (s *Server) broadcastEnergy(
	r *room.Room, ownerUID string, index int, senderPlayerID int, message []byte,
) {
	if s.worldPersistence == nil || !s.worldPersistence.isActive(r.ID) {
		r.Broadcast(message, 0)
		return
	}
	entity := energyEntity(energyKey(ownerUID, index))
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

// A repair is a point read. Do not reset interest, replay private state or
// mark a loading connection as restored. Missing data is not a tombstone.
func (s *Server) handleWorldRepair(c *hub.Client, msg proto.Message) {
	worldID, entity := msg.Arg(0), msg.Arg(1)
	actor, code := s.sessionActor(c)
	if code != "" || c.Room.ID != worldID || !s.inWorld[c] {
		s.worldError(c, "repair", "not_in_session")
		return
	}
	kind, uid, ok := strings.Cut(entity, ":")
	if !ok || !validDurableUID(uid) || (kind != "container" && kind != "worlditem" && kind != "creature") ||
		(len(msg.Args) > 2 && (kind != "worlditem" || msg.Arg(2) != "inventory")) {
		s.worldError(c, "repair", "invalid_entity_kind")
		return
	}
	if kind != "container" {
		entity = durableEntityKey(kind, uid)
	}
	p := s.worldPersistence
	p.mu.Lock()
	state := p.active[worldID]
	var messages [][]byte
	if state != nil && p.shouldDeliverEntityLocked(state, c.PlayerID, entity, true) {
		revision := state.store.LatestRevision()
		messages = loadedEntityRestoreMessages(state, worldID, revision, entity)
		if len(messages) > 0 && kind == "worlditem" && msg.Arg(2) == "inventory" {
			// A tombstone alone cannot distinguish winner from loser. Only
			// the requester receives its own inventory before the item reply.
			player := state.playerStates[playerStateEntity(actor)]
			if !player.Present {
				messages = nil
			} else {
				own := proto.Build(proto.TypeWorldRestorePlayerState, worldID, strconv.FormatUint(revision, 10), "1", player.Payload, uid)
				messages = append([][]byte{own}, messages...)
			}
		}
	}
	p.mu.Unlock()
	if len(messages) == 0 {
		s.worldError(c, "repair", "state_unavailable")
		return
	}
	for _, message := range messages {
		c.SendMessage(message)
	}
}
