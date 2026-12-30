package server

import (
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldlease"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
)

const (
	restoreChunkItems        = 8
	checkpointEveryMutations = 128
)

type worldPersistence struct {
	manager *worldmanager.Manager
	leases  *worldlease.Registry
	mu      sync.Mutex
	active  map[string]*persistentWorldState
}

type persistentWorldState struct {
	store                    *worlddelta.Store
	epoch                    uint64
	nextMutation             uint64
	containers               map[string]map[string]persistedContainerItem
	containerSyncs           map[string]*containerSnapshotAssembly
	energy                   map[string]persistedEnergySlot
	energySyncs              map[string]*energySnapshotAssembly
	energyDirty              map[string]dirtyEnergySlot
	artifacts                map[string]persistedBase
	artifactCells            map[string]worldspatial.CellKey
	baseMeta                 map[string]persistedBaseMetadata
	baseCells                map[string]map[string]persistedBaseCell
	durableCells             map[string]worldspatial.CellKey
	durableEntities          map[string]persistedDurableEntity
	playerStates             map[string]persistedPlayerState
	durableDirty             map[string]dirtyDurableEntity
	containerCells           map[string]worldspatial.CellKey
	energyCells              map[string]worldspatial.CellKey
	positions                map[int]worldspatial.Position
	playerCells              map[int]worldspatial.CellKey
	loadedEntities           map[int]map[string]bool
	loadedKinds              map[int]map[string]bool
	interests                map[int]map[string]bool
	restored                 map[int]bool
	flushTimer               *time.Timer
	mutationsSinceCheckpoint int
}

type persistedContainerItem struct {
	ItemUID  string `json:"item_uid"`
	TechType int    `json:"tech_type"`
	Slot     string `json:"slot,omitempty"`
}

type persistedContainer struct {
	Items []persistedContainerItem `json:"items"`
	Cell  string                   `json:"cell,omitempty"`
}

type persistedRuntimeValue struct {
	Exists bool   `json:"exists"`
	Value  string `json:"value,omitempty"`
}

type dirtyDurableEntity struct {
	Entity string
	State  persistedDurableEntity
	Actor  identity.ID
}

type containerSnapshotAssembly struct {
	Containers map[string]*containerSnapshotChunks
}

type containerSnapshotChunks struct {
	Count int
	Parts map[int][]persistedContainerItem
}

type bufferedContainerMutation struct {
	grant  *worldlease.PendingGrant
	order  uint64
	Client *hub.Client
	Msg    proto.Message
}

func newWorldPersistence(
	manager *worldmanager.Manager, leases *worldlease.Registry,
) *worldPersistence {
	return &worldPersistence{
		manager: manager,
		leases:  leases,
		active:  make(map[string]*persistentWorldState),
	}
}

func (p *worldPersistence) prepare(worldID string, manifestRevision uint64) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	if _, exists := p.active[worldID]; exists {
		return nil
	}
	store, err := worlddelta.Open(p.manager.Store().WorldDir(worldID), worlddelta.Options{
		// Session shutdown is the checkpoint boundary. Keeping the automatic
		// threshold high avoids blocking a live mutation on snapshot I/O.
		CheckpointInterval: 1 << 30,
	})
	if err != nil {
		return err
	}
	snapshot := store.Snapshot()
	if snapshot.Revision < manifestRevision {
		_ = store.Close()
		return fmt.Errorf("delta revision %d is behind manifest %d",
			snapshot.Revision, manifestRevision)
	}
	if _, err := p.manager.SyncRevisions(worldID, snapshot.Revision, 0); err != nil {
		_ = store.Close()
		return err
	}
	state := &persistentWorldState{
		store:           store,
		epoch:           snapshot.LastEpoch + 1,
		containers:      make(map[string]map[string]persistedContainerItem),
		containerSyncs:  make(map[string]*containerSnapshotAssembly),
		energy:          make(map[string]persistedEnergySlot),
		energySyncs:     make(map[string]*energySnapshotAssembly),
		energyDirty:     make(map[string]dirtyEnergySlot),
		artifacts:       make(map[string]persistedBase),
		artifactCells:   make(map[string]worldspatial.CellKey),
		baseMeta:        make(map[string]persistedBaseMetadata),
		baseCells:       make(map[string]map[string]persistedBaseCell),
		durableCells:    make(map[string]worldspatial.CellKey),
		durableEntities: make(map[string]persistedDurableEntity),
		playerStates:    make(map[string]persistedPlayerState),
		durableDirty:    make(map[string]dirtyDurableEntity),
		containerCells:  make(map[string]worldspatial.CellKey),
		energyCells:     make(map[string]worldspatial.CellKey),
		positions:       make(map[int]worldspatial.Position),
		playerCells:     make(map[int]worldspatial.CellKey),
		loadedEntities:  make(map[int]map[string]bool),
		loadedKinds:     make(map[int]map[string]bool),
		interests:       make(map[int]map[string]bool),
		restored:        make(map[int]bool),
	}
	for entity, value := range snapshot.Entities {
		switch value.Kind {
		case "container.snapshot":
			var container persistedContainer
			if err := json.Unmarshal(value.Payload, &container); err != nil {
				_ = store.Close()
				return fmt.Errorf("decode container %q: %w", entity, err)
			}
			uid := strings.TrimPrefix(entity, "container:")
			items := make(map[string]persistedContainerItem, len(container.Items))
			for _, item := range container.Items {
				items[item.ItemUID] = item
			}
			state.containers[uid] = items
			if cell, ok := worldspatial.ParseCellKey(container.Cell); ok {
				state.containerCells[uid] = cell
			}
		case "base.snapshot", "base.removed", "ghost.snapshot", "ghost.removed":
			var artifact persistedBase
			if err := json.Unmarshal(value.Payload, &artifact); err != nil {
				_ = store.Close()
				return fmt.Errorf("decode build artifact %q: %w", entity, err)
			}
			state.artifacts[entity] = artifact
			if artifact.Present {
				if cell, ok := buildArtifactCell(entity, artifact.Args); ok {
					state.artifactCells[entity] = cell
				}
			}
		case "base.meta":
			var metadata persistedBaseMetadata
			if err := json.Unmarshal(value.Payload, &metadata); err != nil {
				_ = store.Close()
				return fmt.Errorf("decode base metadata %q: %w", entity, err)
			}
			state.baseMeta[metadata.Meta.Key] = metadata
		case "base.cell":
			var cell persistedBaseCell
			if err := json.Unmarshal(value.Payload, &cell); err != nil {
				_ = store.Close()
				return fmt.Errorf("decode base cell %q: %w", entity, err)
			}
			cells := state.baseCells[cell.BaseKey]
			if cells == nil {
				cells = make(map[string]persistedBaseCell)
				state.baseCells[cell.BaseKey] = cells
			}
			cells[baseCellKey(cell.X, cell.Y, cell.Z)] = cell
		case "player.state":
			playerState, err := decodePersistedPlayerState(value.Payload)
			if err != nil {
				_ = store.Close()
				return fmt.Errorf("decode player state %q: %w", entity, err)
			}
			state.playerStates[entity] = playerState
		default:
			// Durable entity kinds are domain-extensible. Loading by wrapper
			// prefix avoids a second registry that silently drops new kinds
			// after restart; decodePersistedDurableEntity enforces the schema.
			if strings.HasPrefix(value.Kind, "entity.") {
				durable, err := decodePersistedDurableEntity(value.Payload)
				if err != nil {
					_ = store.Close()
					return fmt.Errorf("decode durable entity %q: %w", entity, err)
				}
				state.durableEntities[entity] = durable
			}
		}
	}
	if err := loadPersistedEnergy(snapshot, state); err != nil {
		_ = store.Close()
		return err
	}
	sanitizeLoadedVehicleEntities(state)
	p.active[worldID] = state
	return nil
}

// Callers hold dispatchMu across checkpoint and the manifest state transition.
// On failure keep the journal and pending samples available for retry.
func (p *worldPersistence) checkpoint(worldID string) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return errors.New("world persistence session is not active")
	}
	return p.checkpointLocked(worldID, state)
}

// Arm once on the first continuous change. Later samples never postpone
// the deadline or force a synchronous flush just because an entity was idle.
// All dirty maps and timer changes are protected by p.mu.
func (p *worldPersistence) scheduleFlushLocked(worldID string, state *persistentWorldState) {
	if state.flushTimer != nil {
		return
	}
	state.flushTimer = time.AfterFunc(2*time.Second, func() {
		p.mu.Lock()
		defer p.mu.Unlock()
		if p.active[worldID] != state {
			return
		}
		state.flushTimer = nil
		n, e := len(state.durableDirty), len(state.energyDirty)
		if n+e == 0 {
			return
		}
		start := time.Now()
		if err := p.flushPendingLocked(worldID, state); err != nil {
			log.Printf("[batch] flush failed, retrying: %v", err)
			p.scheduleFlushLocked(worldID, state)
			return
		}
		if elapsed := time.Since(start); elapsed > 50*time.Millisecond || n >= 100 {
			log.Printf("[batch] entities=%d energy=%d elapsed=%v", n, e, elapsed)
		}
	})
}

func (p *worldPersistence) flushPendingLocked(worldID string, state *persistentWorldState) error {
	if err := p.flushDirtyEnergyLocked(worldID, state); err != nil {
		return fmt.Errorf("flush energy: %w", err)
	}
	if err := p.flushDirtyDurableLocked(worldID, state); err != nil {
		return fmt.Errorf("flush entities: %w", err)
	}
	return nil
}

func (p *worldPersistence) checkpointLocked(worldID string, state *persistentWorldState) error {
	if err := p.flushPendingLocked(worldID, state); err != nil {
		return err
	}
	if err := state.store.Checkpoint(); err != nil {
		return fmt.Errorf("checkpoint: %w", err)
	}
	revision := state.store.LatestRevision()
	if _, err := p.manager.SyncRevisions(worldID, revision, revision); err != nil {
		return fmt.Errorf("manifest: %w", err)
	}
	state.mutationsSinceCheckpoint = 0
	return nil
}

func (p *worldPersistence) detach(worldID string) error {
	p.mu.Lock()
	state := p.active[worldID]
	if state != nil && state.flushTimer != nil {
		state.flushTimer.Stop()
	}
	delete(p.active, worldID)
	p.mu.Unlock()
	if p.leases != nil {
		p.leases.ReleaseScope(worldID + "\x00")
	}
	if state == nil {
		return nil
	}
	return state.store.Close()
}

// Fallback for a dissolved room or an unsuccessful runtime attach.
func (p *worldPersistence) finish(worldID string) {
	if !p.isActive(worldID) {
		return
	}
	if err := p.checkpoint(worldID); err != nil {
		log.Printf("[世界] 保存失败，保留待重试状态 %s: %v", worldID, err)
		return
	}
	if err := p.detach(worldID); err != nil {
		log.Printf("[世界] 关闭 journal 失败 %s: %v", worldID, err)
	}
}

func (p *worldPersistence) currentDurableEntity(
	worldID, kind, uid string,
) (persistedDurableEntity, bool) {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return persistedDurableEntity{}, false
	}
	entity, ok := state.durableEntities[durableEntityKey(kind, uid)]
	return entity, ok
}

// handoff checkpoints the outgoing coordinator's state and advances the
// simulation epoch without tearing down the live materialized session.
func (p *worldPersistence) handoff(
	worldID string, newCoordinator identity.ID,
) (uint64, error) {
	if !newCoordinator.Valid() {
		return 0, worldmanager.ErrInvalidInput
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return 0, errors.New("world persistence session is not active")
	}
	if err := p.checkpointLocked(worldID, state); err != nil {
		return 0, err
	}
	state.epoch++
	return state.epoch, nil
}

func (p *worldPersistence) recordMutationLocked(
	worldID string, state *persistentWorldState, revision uint64,
) error {
	if _, err := p.manager.SyncRevisions(worldID, revision, 0); err != nil {
		return err
	}
	state.mutationsSinceCheckpoint++
	if state.mutationsSinceCheckpoint < checkpointEveryMutations {
		return nil
	}
	if err := state.store.Checkpoint(); err != nil {
		log.Printf("[世界] 自动 checkpoint 失败 %s: %v", worldID, err)
		return nil
	}
	latest := state.store.LatestRevision()
	if _, err := p.manager.SyncRevisions(worldID, latest, latest); err != nil {
		log.Printf("[世界] 自动 checkpoint 后同步 revision 失败 %s: %v", worldID, err)
		return nil
	}
	state.mutationsSinceCheckpoint = 0
	return nil
}

func (p *worldPersistence) isActive(worldID string) bool {
	p.mu.Lock()
	defer p.mu.Unlock()
	_, ok := p.active[worldID]
	return ok
}

func (p *worldPersistence) activeIDs() []string {
	p.mu.Lock()
	defer p.mu.Unlock()
	result := make([]string, 0, len(p.active))
	for worldID := range p.active {
		result = append(result, worldID)
	}
	return result
}

func (p *worldPersistence) applyRuntime(
	worldID string, actor identity.ID, msg proto.Message,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return errors.New("world persistence session is not active")
	}
	domain, key := msg.Arg(0), msg.Arg(1)
	value := persistedRuntimeValue{}
	kind := "world.remove"
	if msg.Type == proto.TypeWorldSet {
		value.Exists = true
		value.Value = msg.Arg(2)
		kind = "world.set"
	}
	payload, _ := json.Marshal(value)
	result, err := state.store.Apply(
		state.nextActionID("runtime"), actor, state.epoch,
		[]worlddelta.Change{{
			Entity:  "runtime:" + domain + ":" + key,
			Kind:    kind,
			Payload: payload,
		}},
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	return p.recordMutationLocked(worldID, state, result.Revision)
}

func (p *worldPersistence) observeContainerSnapshot(
	worldID string, senderPlayerID int, msg proto.Message,
) {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return
	}
	generation := msg.Arg(1)
	assembly := state.containerSyncs[generation]
	if assembly == nil {
		assembly = &containerSnapshotAssembly{
			Containers: make(map[string]*containerSnapshotChunks),
		}
		state.containerSyncs[generation] = assembly
	}
	containerUID := msg.Arg(0)
	if _, indexed := state.containerCells[containerUID]; !indexed {
		if senderPosition, positioned := state.positions[senderPlayerID]; positioned {
			state.containerCells[containerUID] = worldspatial.CellOf(senderPosition)
		}
	}
	chunks := assembly.Containers[containerUID]
	if chunks == nil {
		count, _ := msg.IntArg(3)
		chunks = &containerSnapshotChunks{
			Count: count,
			Parts: make(map[int][]persistedContainerItem),
		}
		assembly.Containers[containerUID] = chunks
	}
	index, errIndex := msg.IntArg(2)
	if errIndex != nil || index < 0 || index >= chunks.Count {
		return
	}
	items := make([]persistedContainerItem, 0, (len(msg.Args)-4)/3)
	for i := 4; i+2 < len(msg.Args); i += 3 {
		techType, err := strconv.Atoi(msg.Arg(i + 1))
		if err != nil {
			return
		}
		items = append(items, persistedContainerItem{
			ItemUID:  msg.Arg(i),
			TechType: techType,
			Slot:     msg.Arg(i + 2),
		})
	}
	chunks.Parts[index] = items
}

// completeContainerSnapshot writes the assembled host baseline and then any
// buffered live mutations in the same order clients observed them.
func (p *worldPersistence) completeContainerSnapshot(
	worldID string, actor identity.ID, senderPlayerID int, generation string,
	buffered []bufferedContainerMutation,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil
	}
	assembly := state.containerSyncs[generation]
	if assembly != nil {
		if err := p.applySnapshotLocked(
			worldID, state, actor, senderPlayerID, generation, assembly,
		); err != nil {
			return err
		}
	}
	for _, mutation := range buffered {
		if mutation.Client == nil {
			continue
		}
		actorID, ok := persistentIdentity(mutation.Client)
		if !ok {
			continue
		}
		if err := p.applyContainerMutationLocked(
			worldID, state, actorID, mutation.Client.PlayerID, mutation.Msg,
		); err != nil {
			log.Printf("[世界] 暂存容器增量写入失败 %s: %v", worldID, err)
			return err
		}
	}
	delete(state.containerSyncs, generation)
	return nil
}

func (p *worldPersistence) discardContainerSnapshot(worldID, generation string) {
	p.mu.Lock()
	defer p.mu.Unlock()
	if state := p.active[worldID]; state != nil {
		delete(state.containerSyncs, generation)
	}
}

func (p *worldPersistence) applyBufferedContainerMutations(
	worldID string, buffered []bufferedContainerMutation,
) {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return
	}
	for _, mutation := range buffered {
		if mutation.Client == nil {
			continue
		}
		actor, ok := persistentIdentity(mutation.Client)
		if !ok {
			continue
		}
		if err := p.applyContainerMutationLocked(
			worldID, state, actor, mutation.Client.PlayerID, mutation.Msg,
		); err != nil {
			log.Printf("[世界] 容器增量写入失败 %s: %v", worldID, err)
		}
	}
}

// During a snapshot the materialized world still shows the source box.
// Only the same connection's most recent authorized TAKE for this UID can
// explain that stale location. A later move invalidates the pairing.
func (b *containerSyncState) pendingTake(c *hub.Client, uid string) string {
	for i := len(b.worldMutations) - 1; i >= 0; i-- {
		op := b.worldMutations[i]
		if op.Msg.Arg(0) != uid {
			continue
		}
		if op.Client == c && (op.Msg.Type == proto.TypeContTake || op.Msg.Type == proto.TypeContUnequip) {
			return op.Msg.Arg(1)
		}
		break
	}
	return ""
}

// The zero value is an ordinary, immediate write. Queue validation also
// sees a preceding take; replay carries only the original target grant.
type containerWrite struct {
	queue bool
	taken string
	grant *worldlease.PendingGrant
}

func (p *worldPersistence) processContainerMutation(
	worldID string, actor identity.ID, playerID int, msg proto.Message,
	write containerWrite,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil
	}

	if err := p.authorizeContainerMutationLocked(worldID, state, actor, playerID, msg, write); err != nil {
		return err
	}
	if write.queue {
		return nil
	}
	return p.applyContainerMutationLocked(worldID, state, actor, playerID, msg)
}

func (p *worldPersistence) authorizeContainerMutationLocked(
	worldID string, state *persistentWorldState, actor identity.ID,
	playerID int, msg proto.Message, write containerWrite,
) error {
	itemUID := msg.Arg(0)
	containerUID := msg.Arg(1)
	if itemUID == "" || containerUID == "" {
		return nil
	}
	leaseTargets := map[string]bool{"container:" + containerUID: true}
	if msg.Type == proto.TypeContMove || msg.Type == proto.TypeContEquip {
		for uid, items := range state.containers {
			if _, contains := items[itemUID]; contains && uid != containerUID {
				leaseTargets["container:"+uid] = true
			}
		}
	}
	if p.leases == nil {
		return nil
	}
	ordered := make([]string, 0, len(leaseTargets))
	for entity := range leaseTargets {
		ordered = append(ordered, entity)
	}
	sort.Strings(ordered)
	for _, entity := range ordered {
		key := scopedLeaseEntity(worldID, entity)
		var err error
		switch entity {
		case "container:" + containerUID:
			err = p.leases.AuthorizePending(key, actor, playerID, write.grant)
		case "container:" + write.taken:
			err = p.leases.CheckSource(key, actor, playerID)
		default:
			err = p.leases.Authorize(key, actor, playerID)
		}
		if err != nil {
			return fmt.Errorf("lease %s: %w", entity, err)
		}
	}
	if msg.Type == proto.TypeContMove || msg.Type == proto.TypeContEquip {
		return p.checkBatterySources(worldID, state, actor, playerID, itemUID, false)
	}
	return nil
}

func (p *worldPersistence) applySnapshotLocked(
	worldID string, state *persistentWorldState, actor identity.ID, senderPlayerID int,
	generation string, assembly *containerSnapshotAssembly,
) error {
	changes := make([]worlddelta.Change, 0, len(assembly.Containers))
	next := make(map[string]map[string]persistedContainerItem, len(assembly.Containers))
	seenItems := make(map[string]string)
	for uid, chunks := range assembly.Containers {
		if len(chunks.Parts) != chunks.Count {
			return fmt.Errorf(
				"container snapshot is incomplete uid=%s %d/%d",
				uid, len(chunks.Parts), chunks.Count)
		}
		items := make(map[string]persistedContainerItem)
		for index := 0; index < chunks.Count; index++ {
			for _, item := range chunks.Parts[index] {
				if previous, duplicate := seenItems[item.ItemUID]; duplicate && previous != uid {
					return fmt.Errorf(
						"item %s appears in containers %s and %s",
						item.ItemUID, previous, uid)
				}
				seenItems[item.ItemUID] = uid
				items[item.ItemUID] = item
			}
		}
		cell, known := state.containerCells[uid]
		if !known {
			if senderCell, positioned := state.positions[senderPlayerID]; positioned {
				cell = worldspatial.CellOf(senderCell)
				state.containerCells[uid] = cell
				known = true
			}
		}
		changes = append(changes, containerChange(uid, items, cell, known))
		next[uid] = items
	}
	clearedEnergy := make(map[string]persistedEnergySlot)
	for key, slot := range state.energy {
		if !slot.Exists {
			continue
		}
		if containerUID, claimed := seenItems[slot.BatteryUID]; claimed && containerUID != "" {
			clearedEnergy[key] = persistedEnergySlot{
				OwnerUID: slot.OwnerUID,
				Index:    slot.Index,
			}
		}
	}
	for key, slot := range clearedEnergy {
		payload, _ := json.Marshal(slot)
		changes = append(changes, worlddelta.Change{
			Entity: energyEntity(key), Kind: "energy.slot", Payload: payload,
		})
	}
	if len(changes) == 0 {
		return nil
	}
	for start := 0; start < len(changes); start += 256 {
		end := start + 256
		if end > len(changes) {
			end = len(changes)
		}
		result, err := state.store.Apply(
			state.nextActionID("snapshot:"+generation), actor, state.epoch, changes[start:end],
		)
		if err != nil {
			return err
		}
		state.nextMutation++
		for _, change := range changes[start:end] {
			if strings.HasPrefix(change.Entity, "container:") {
				uid := strings.TrimPrefix(change.Entity, "container:")
				state.containers[uid] = next[uid]
			} else if strings.HasPrefix(change.Entity, "energy:") {
				key := strings.TrimPrefix(change.Entity, "energy:")
				state.commitBatteryRemoval(key, clearedEnergy[key])
			}
		}
		if err := p.recordMutationLocked(worldID, state, result.Revision); err != nil {
			return err
		}
	}
	return nil
}

func (p *worldPersistence) applyContainerMutationLocked(
	worldID string, state *persistentWorldState, actor identity.ID, playerID int,
	msg proto.Message,
) error {
	itemUID := msg.Arg(0)
	containerUID := msg.Arg(1)
	if itemUID == "" || containerUID == "" {
		return nil
	}
	next := cloneContainers(state.containers)
	affected := make(map[string]bool)
	clearedEnergy := make(map[string]persistedEnergySlot)
	removeEverywhere := func(item string) {
		for uid, items := range next {
			if _, exists := items[item]; exists {
				delete(items, item)
				affected[uid] = true
			}
		}
	}
	switch msg.Type {
	case proto.TypeContMove, proto.TypeContEquip:
		techType, err := strconv.Atoi(msg.Arg(2))
		if err != nil {
			return nil
		}
		slot := ""
		if msg.Type == proto.TypeContEquip {
			slot = msg.Arg(3)
		}
		removeEverywhere(itemUID)
		if next[containerUID] == nil {
			next[containerUID] = make(map[string]persistedContainerItem)
		}
		next[containerUID][itemUID] = persistedContainerItem{
			ItemUID: itemUID, TechType: techType, Slot: slot,
		}
		affected[containerUID] = true
		// A physical battery can exist in exactly one container/energy slot.
		// Clear any stale energy owner in the same durable transaction as the
		// container placement.
		for key, energySlot := range state.energy {
			if energySlot.Exists && energySlot.BatteryUID == itemUID {
				clearedEnergy[key] = persistedEnergySlot{
					OwnerUID: energySlot.OwnerUID,
					Index:    energySlot.Index,
				}
			}
		}
	case proto.TypeContTake, proto.TypeContUnequip:
		if items := next[containerUID]; items != nil {
			delete(items, itemUID)
			affected[containerUID] = true
		}
	default:
		return nil
	}
	if len(affected) == 0 {
		return nil
	}
	changes := make([]worlddelta.Change, 0,
		len(affected)+len(clearedEnergy))
	for uid := range affected {
		cell, known := state.containerCells[uid]
		if !known {
			if authorPosition, positioned := state.positions[playerID]; positioned {
				cell = worldspatial.CellOf(authorPosition)
				state.containerCells[uid] = cell
				known = true
			}
		}
		changes = append(changes, containerChange(uid, next[uid], cell, known))
	}
	for key, energySlot := range clearedEnergy {
		payload, _ := json.Marshal(energySlot)
		changes = append(changes, worlddelta.Change{
			Entity: energyEntity(key), Kind: "energy.slot", Payload: payload,
		})
	}
	placement := ""
	if msg.Type == proto.TypeContMove || msg.Type == proto.TypeContEquip {
		placement = itemUID
	}
	result, err := state.commitPlacement(
		state.nextActionID("container"), actor, changes, placement,
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	state.containers = next
	for key, energySlot := range clearedEnergy {
		state.commitBatteryRemoval(key, energySlot)
	}
	return p.recordMutationLocked(worldID, state, result.Revision)
}

// A charge sample queued before removal must not resurrect the battery
// at checkpoint. Invalidate only after the container transaction commits.
func (state *persistentWorldState) commitBatteryRemoval(key string, empty persistedEnergySlot) {
	state.energy[key] = empty
	delete(state.energyDirty, key)
}

func cloneContainers(
	source map[string]map[string]persistedContainerItem,
) map[string]map[string]persistedContainerItem {
	result := make(map[string]map[string]persistedContainerItem, len(source))
	for uid, items := range source {
		copyItems := make(map[string]persistedContainerItem, len(items))
		for itemUID, item := range items {
			copyItems[itemUID] = item
		}
		result[uid] = copyItems
	}
	return result
}

func containerChange(
	uid string, items map[string]persistedContainerItem,
	cell worldspatial.CellKey, hasCell bool,
) worlddelta.Change {
	sorted := make([]persistedContainerItem, 0, len(items))
	for _, item := range items {
		sorted = append(sorted, item)
	}
	sort.Slice(sorted, func(i, j int) bool { return sorted[i].ItemUID < sorted[j].ItemUID })
	container := persistedContainer{Items: sorted}
	if hasCell {
		container.Cell = cell.String()
	}
	payload, _ := json.Marshal(container)
	return worlddelta.Change{
		Entity:  "container:" + uid,
		Kind:    "container.snapshot",
		Payload: payload,
	}
}

func (state *persistentWorldState) nextActionID(kind string) string {
	return fmt.Sprintf("%s:%d:%d", kind, state.epoch, state.nextMutation+1)
}

func (p *worldPersistence) restore(c *hub.Client, worldID string) error {
	p.mu.Lock()
	state := p.active[worldID]
	if state == nil {
		p.mu.Unlock()
		return errors.New("world persistence session is not active")
	}
	// A new reader must see accepted changes within the coalescing window.
	// Flush under the same lock so the snapshot revision covers those writes.
	if err := p.flushPendingLocked(worldID, state); err != nil {
		p.mu.Unlock()
		return err
	}
	snapshot := state.store.Snapshot()
	observer, hasPosition := state.positions[c.PlayerID]
	loaded, loadedKinds := copyLoadedMaps(
		state.loadedEntities[c.PlayerID], state.loadedKinds[c.PlayerID],
	)
	baseMetadata := make(map[string]persistedBaseMetadata, len(state.baseMeta))
	for key, metadata := range state.baseMeta {
		if metadata.Present {
			baseMetadata[key] = metadata
		}
	}
	baseCells := make(map[string]map[string]persistedBaseCell, len(state.baseCells))
	for key, cells := range state.baseCells {
		cellsCopy := make(map[string]persistedBaseCell, len(cells))
		for cellKey, cell := range cells {
			cell.Faces = append([]byte(nil), cell.Faces...)
			cellsCopy[cellKey] = cell
		}
		baseCells[key] = cellsCopy
	}
	p.mu.Unlock()

	entities := make([]string, 0, len(snapshot.Entities))
	deliveredInterest := make(map[string]bool)
	for entity := range snapshot.Entities {
		value := snapshot.Entities[entity]
		if strings.HasPrefix(entity, "playerstate:") &&
			strings.TrimPrefix(entity, "playerstate:") != c.PersistentID {
			continue
		}
		if strings.HasPrefix(entity, "basecell:") {
			// Sent as one base bundle when base.meta is materialized below.
			continue
		}
		// Newly constructed vehicles cannot be advertised as loaded before
		// the client receives their prefab and spawn transform.
		built := false
		if strings.HasPrefix(entity, "entity:vehicle:") {
			v, err := decodePersistedDurableEntity(value.Payload)
			built = err == nil && v.Fields["build"] != ""
		}
		if reported, active := explicitEntityLoaded(entity, loaded, loadedKinds); reported && !built {
			if !active {
				continue
			}
		} else {
			if hasPosition && artifactOutsideInterest(entity, value, observer) {
				continue
			}
			if hasPosition && strings.HasPrefix(entity, "container:") &&
				value.Kind == "container.snapshot" {
				var container persistedContainer
				if json.Unmarshal(value.Payload, &container) == nil {
					if cell, indexed := worldspatial.ParseCellKey(container.Cell); indexed &&
						!worldspatial.Near(observer, cell, worldspatial.DefaultRadius) {
						continue
					}
				}
			}
			if hasPosition && value.Kind == "energy.slot" {
				var slot persistedEnergySlot
				if json.Unmarshal(value.Payload, &slot) == nil && slot.Exists {
					if cell, indexed := worldspatial.ParseCellKey(slot.Cell); indexed &&
						!worldspatial.Near(observer, cell, worldspatial.DefaultRadius) {
						continue
					}
				}
			}
			if hasPosition && strings.HasPrefix(entity, "entity:") {
				key := strings.TrimPrefix(entity, "entity:")
				if cell, indexed := state.durableCells[key]; indexed &&
					!worldspatial.Near(observer, cell, worldspatial.DefaultRadius) {
					continue
				}
			}
		}
		entities = append(entities, entity)
	}
	sort.Strings(entities)
	c.SendMessage(proto.Build(proto.TypeWorldRestoreBegin, worldID,
		strconv.FormatUint(snapshot.Revision, 10), strconv.Itoa(len(entities))))
	for _, entity := range entities {
		value := snapshot.Entities[entity]
		if value.Kind == "base.snapshot" || value.Kind == "ghost.snapshot" {
			deliveredInterest[entity] = true
		}
		switch {
		case strings.HasPrefix(entity, "container:") && value.Kind == "container.snapshot":
			var container persistedContainer
			if json.Unmarshal(value.Payload, &container) != nil {
				continue
			}
			deliveredInterest[entity] = true
			sendRestoreContainer(c, worldID, snapshot.Revision,
				strings.TrimPrefix(entity, "container:"), container.Items)
		case strings.HasPrefix(entity, "runtime:") && strings.HasPrefix(value.Kind, "world."):
			var runtime persistedRuntimeValue
			if json.Unmarshal(value.Payload, &runtime) != nil {
				continue
			}
			trimmed := strings.TrimPrefix(entity, "runtime:")
			split := strings.IndexByte(trimmed, ':')
			if split <= 0 {
				continue
			}
			domain, key := trimmed[:split], trimmed[split+1:]
			exists := "0"
			if runtime.Exists {
				exists = "1"
			}
			c.SendMessage(proto.Build(proto.TypeWorldRestoreSet, worldID,
				strconv.FormatUint(snapshot.Revision, 10), domain, key, exists, runtime.Value))
		case value.Kind == "energy.slot":
			deliveredInterest[entity] = true
			sendRestoreEnergy(c, worldID, snapshot.Revision, value.Payload)
		case value.Kind == "base.snapshot" || value.Kind == "base.removed":
			sendRestoreBase(c, worldID, snapshot.Revision, value.Payload)
		case value.Kind == "base.meta":
			var metadata persistedBaseMetadata
			if json.Unmarshal(value.Payload, &metadata) != nil ||
				metadata.Meta.Key == "" {
				continue
			}
			if metadata.Present {
				deliveredInterest["base:"+metadata.Meta.Key] = true
			}
			sendRestoreBaseDelta(c, worldID, snapshot.Revision,
				baseMetadata[metadata.Meta.Key], baseCells[metadata.Meta.Key])
		case strings.HasPrefix(value.Kind, "entity."):
			durable, err := decodePersistedDurableEntity(value.Payload)
			if err != nil {
				continue
			}
			if durable.Present {
				deliveredInterest[durableEntityKey(durable.Kind, durable.UID)] = true
			}
			sendRestoreDurableEntity(c, worldID, snapshot.Revision, durable)
		case value.Kind == "player.state":
			playerState, err := decodePersistedPlayerState(value.Payload)
			if err != nil {
				continue
			}
			sendRestorePlayerState(c, worldID, snapshot.Revision, playerState)
		case value.Kind == "ghost.snapshot" || value.Kind == "ghost.removed":
			sendRestoreGhost(c, worldID, snapshot.Revision, value.Payload)
		}
	}
	c.SendMessage(proto.Build(proto.TypeWorldRestoreEnd, worldID,
		strconv.FormatUint(snapshot.Revision, 10)))
	p.mu.Lock()
	if current := p.active[worldID]; current != nil {
		current.restored[c.PlayerID] = true
		current.interests[c.PlayerID] = deliveredInterest
	}
	p.mu.Unlock()
	return nil
}

func sendRestoreContainer(
	c *hub.Client, worldID string, revision uint64, uid string,
	items []persistedContainerItem,
) {
	for _, message := range buildRestoreContainerMessages(
		worldID, revision, uid, items,
	) {
		c.SendMessage(message)
	}
}

func buildRestoreContainerMessages(
	worldID string, revision uint64, uid string, items []persistedContainerItem,
) [][]byte {
	count := (len(items) + restoreChunkItems - 1) / restoreChunkItems
	if count == 0 {
		count = 1
	}
	messages := make([][]byte, 0, count)
	for index := 0; index < count; index++ {
		args := []string{
			worldID,
			strconv.FormatUint(revision, 10),
			uid,
			strconv.Itoa(index),
			strconv.Itoa(count),
		}
		from := index * restoreChunkItems
		to := from + restoreChunkItems
		if to > len(items) {
			to = len(items)
		}
		for _, item := range items[from:to] {
			args = append(args, item.ItemUID, strconv.Itoa(item.TechType), item.Slot)
		}
		messages = append(messages, proto.Build(proto.TypeWorldRestoreCont, args...))
	}
	return messages
}
