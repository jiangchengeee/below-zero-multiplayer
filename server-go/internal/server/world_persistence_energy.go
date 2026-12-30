package server

import (
	"encoding/json"
	"fmt"
	"log"
	"sort"
	"strconv"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldlease"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
)

type persistedEnergySlot struct {
	OwnerUID   string  `json:"owner_uid"`
	Index      int     `json:"index"`
	Exists     bool    `json:"exists"`
	BatteryUID string  `json:"battery_uid,omitempty"`
	TechType   int     `json:"tech_type,omitempty"`
	Charge     float64 `json:"charge,omitempty"`
	Cell       string  `json:"cell,omitempty"`
}

type dirtyEnergySlot struct {
	Slot  persistedEnergySlot
	Actor identity.ID
}

type energySnapshotAssembly struct {
	Slots map[string]persistedEnergySlot
}

func energyKey(owner string, index int) string {
	return owner + "|" + strconv.Itoa(index)
}

func energyEntity(key string) string {
	return "energy:" + key
}

func loadPersistedEnergy(snapshot worlddelta.Snapshot, state *persistentWorldState) error {
	for _, value := range snapshot.Entities {
		if value.Kind != "energy.slot" {
			continue
		}
		var slot persistedEnergySlot
		if err := json.Unmarshal(value.Payload, &slot); err != nil {
			return fmt.Errorf("decode energy slot: %w", err)
		}
		if slot.OwnerUID == "" || slot.Index < 0 {
			return fmt.Errorf("decode energy slot: invalid identity")
		}
		state.energy[energyKey(slot.OwnerUID, slot.Index)] = slot
		if cell, ok := worldspatial.ParseCellKey(slot.Cell); ok {
			state.energyCells[energyKey(slot.OwnerUID, slot.Index)] = cell
		}
	}
	return nil
}

func (p *worldPersistence) observeEnergySnapshot(
	worldID string, senderPlayerID int, msg proto.Message,
) {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return
	}
	slot, ok := parseEnergySnapshot(msg)
	if !ok {
		return
	}
	key := energyKey(slot.OwnerUID, slot.Index)
	if cell, known := state.energyCells[key]; known {
		slot.Cell = cell.String()
	} else if position, positioned := state.positions[senderPlayerID]; positioned {
		cell := worldspatial.CellOf(position)
		state.energyCells[key] = cell
		slot.Cell = cell.String()
	}
	generation := msg.Arg(0)
	assembly := state.energySyncs[generation]
	if assembly == nil {
		assembly = &energySnapshotAssembly{Slots: make(map[string]persistedEnergySlot)}
		state.energySyncs[generation] = assembly
	}
	assembly.Slots[key] = slot
}

func (p *worldPersistence) completeEnergySnapshot(
	worldID string, actor identity.ID, generation string,
	buffered []bufferedContainerMutation,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil
	}
	assembly := state.energySyncs[generation]
	if assembly != nil && len(assembly.Slots) > 0 {
		if err := p.persistEnergySnapshotLocked(
			worldID, state, actor, assembly.Slots,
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
		if err := p.applyEnergyLocked(
			worldID, state, actorID, mutation.Client.PlayerID, mutation.Msg,
		); err != nil {
			return err
		}
	}
	delete(state.energySyncs, generation)
	return nil
}

func (p *worldPersistence) discardEnergySnapshot(worldID, generation string) {
	p.mu.Lock()
	defer p.mu.Unlock()
	if state := p.active[worldID]; state != nil {
		delete(state.energySyncs, generation)
	}
}

func (p *worldPersistence) applyBufferedEnergyMutations(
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
		if err := p.applyEnergyLocked(
			worldID, state, actor, mutation.Client.PlayerID, mutation.Msg,
		); err != nil {
			log.Printf("[世界] 暂存电池增量写入失败 %s: %v", worldID, err)
			// Keep draining so one bad slot cannot block unrelated battery state.
			continue
		}
	}
}

func (p *worldPersistence) applyEnergy(
	worldID string, actor identity.ID, playerID int, msg proto.Message,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil
	}
	return p.applyEnergyLocked(worldID, state, actor, playerID, msg)
}

func (p *worldPersistence) authorizeEnergyMutation(
	worldID string, actor identity.ID, playerID int, msg proto.Message, grant *worldlease.PendingGrant,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil || p.leases == nil {
		return nil
	}
	ownerUID := msg.Arg(0)
	if ownerUID == "" {
		return nil
	}
	entity := "energy:" + ownerUID
	if err := p.leases.AuthorizePending(
		scopedLeaseEntity(worldID, entity), actor, playerID, grant,
	); err != nil {
		return fmt.Errorf("lease %s: %w", entity, err)
	}
	if msg.Type == proto.TypeEnergySet {
		return p.checkBatterySources(worldID, state, actor, playerID, msg.Arg(2), true)
	}
	return nil
}

func (p *worldPersistence) checkBatterySources(worldID string, state *persistentWorldState, actor identity.ID, playerID int, uid string, fromBox bool) error {
	if fromBox {
		for box, items := range state.containers {
			if _, ok := items[uid]; ok {
				if err := p.leases.CheckSource(scopedLeaseEntity(worldID, "container:"+box), actor, playerID); err != nil {
					return err
				}
			}
		}
	}
	for _, slot := range state.energy {
		if slot.Exists && slot.BatteryUID == uid {
			if err := p.leases.CheckSource(scopedLeaseEntity(worldID, "energy:"+slot.OwnerUID), actor, playerID); err != nil {
				return err
			}
		}
	}
	return nil
}

func (p *worldPersistence) applyEnergyLocked(
	worldID string, state *persistentWorldState, actor identity.ID,
	playerID int, msg proto.Message,
) error {
	var slot persistedEnergySlot
	switch msg.Type {
	case proto.TypeEnergySet:
		index, err := strconv.Atoi(msg.Arg(1))
		techType, techErr := strconv.Atoi(msg.Arg(3))
		charge, chargeErr := strconv.ParseFloat(msg.Arg(4), 64)
		if err != nil || techErr != nil || chargeErr != nil ||
			msg.Arg(0) == "" || msg.Arg(2) == "" || index < 0 ||
			charge < 0 || charge > 1 {
			return nil
		}
		slot = persistedEnergySlot{
			OwnerUID: msg.Arg(0), Index: index, Exists: true,
			BatteryUID: msg.Arg(2), TechType: techType, Charge: charge,
		}
	case proto.TypeEnergyClear:
		index, err := strconv.Atoi(msg.Arg(1))
		if err != nil || msg.Arg(0) == "" || index < 0 {
			return nil
		}
		slot = persistedEnergySlot{OwnerUID: msg.Arg(0), Index: index}
	default:
		return nil
	}
	key := energyKey(slot.OwnerUID, slot.Index)
	previous, existed := state.energy[key]
	if existed && previous.Cell != "" {
		slot.Cell = previous.Cell
	}
	if slot.Cell == "" {
		if position, positioned := state.positions[playerID]; positioned {
			slot.Cell = worldspatial.CellOf(position).String()
		}
	}
	claimedContainers := cloneContainers(state.containers)
	claimedContainerUIDs := make(map[string]bool)
	clearedSlots := make(map[string]persistedEnergySlot)
	if slot.Exists {
		for uid, items := range claimedContainers {
			if _, exists := items[slot.BatteryUID]; exists {
				delete(items, slot.BatteryUID)
				claimedContainerUIDs[uid] = true
			}
		}
		for otherKey, other := range state.energy {
			if otherKey != key && other.Exists &&
				other.BatteryUID == slot.BatteryUID {
				clearedSlots[otherKey] = persistedEnergySlot{
					OwnerUID: other.OwnerUID,
					Index:    other.Index,
				}
			}
		}
	}
	sameBattery := existed && previous.Exists == slot.Exists &&
		previous.BatteryUID == slot.BatteryUID && previous.TechType == slot.TechType
	if slot.Exists && sameBattery && len(claimedContainerUIDs) == 0 &&
		len(clearedSlots) == 0 {
		state.energyDirty[key] = dirtyEnergySlot{Slot: slot, Actor: actor}
		state.energy[key] = slot
		p.scheduleFlushLocked(worldID, state)
		return nil
	}
	if slot.Exists {
		return p.persistEnergyClaimLocked(
			worldID, state, actor, key, slot, clearedSlots,
			claimedContainers, claimedContainerUIDs, playerID)
	}
	if err := p.persistEnergySlotsLocked(worldID, state, actor,
		map[string]persistedEnergySlot{key: slot}); err != nil {
		return err
	}
	return nil
}

func (p *worldPersistence) persistEnergyClaimLocked(
	worldID string, state *persistentWorldState, actor identity.ID,
	targetKey string, target persistedEnergySlot,
	cleared map[string]persistedEnergySlot,
	containers map[string]map[string]persistedContainerItem,
	containerUIDs map[string]bool, playerID int,
) error {
	changes := make([]worlddelta.Change, 0, 1+len(cleared)+len(containerUIDs))
	slots := make(map[string]persistedEnergySlot, len(cleared)+1)
	slots[targetKey] = target
	energyKeys := make([]string, 0, len(cleared))
	for key := range cleared {
		energyKeys = append(energyKeys, key)
		slots[key] = cleared[key]
	}
	sort.Strings(energyKeys)
	for _, key := range energyKeys {
		payload, _ := json.Marshal(cleared[key])
		changes = append(changes, worlddelta.Change{
			Entity: energyEntity(key), Kind: "energy.slot", Payload: payload,
		})
	}
	targetPayload, _ := json.Marshal(target)
	changes = append(changes, worlddelta.Change{
		Entity: energyEntity(targetKey), Kind: "energy.slot",
		Payload: targetPayload,
	})

	containerKeys := make([]string, 0, len(containerUIDs))
	for uid := range containerUIDs {
		containerKeys = append(containerKeys, uid)
	}
	sort.Strings(containerKeys)
	for _, uid := range containerKeys {
		cell, known := state.containerCells[uid]
		if !known {
			if position, positioned := state.positions[playerID]; positioned {
				cell = worldspatial.CellOf(position)
				known = true
			}
		}
		changes = append(changes, containerChange(
			uid, containers[uid], cell, known))
	}
	result, err := state.commitPlacement(
		state.nextActionID("energy-claim"), actor, changes, target.BatteryUID,
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	for key, slot := range slots {
		state.energy[key] = slot
		if cell, ok := worldspatial.ParseCellKey(slot.Cell); ok {
			state.energyCells[key] = cell
		}
		delete(state.energyDirty, key)
	}
	for _, uid := range containerKeys {
		state.containers[uid] = containers[uid]
	}
	return p.recordMutationLocked(worldID, state, result.Revision)
}

func (p *worldPersistence) persistEnergySnapshotLocked(
	worldID string, state *persistentWorldState, actor identity.ID,
	input map[string]persistedEnergySlot,
) error {
	batteryOwner := make(map[string]string)
	slots := make(map[string]persistedEnergySlot, len(input))
	for key, slot := range input {
		if slot.Exists {
			if previous, duplicate := batteryOwner[slot.BatteryUID]; duplicate {
				return fmt.Errorf(
					"battery %s appears in snapshot slots %s and %s",
					slot.BatteryUID, previous, key)
			}
			batteryOwner[slot.BatteryUID] = key
		}
		slots[key] = slot
	}

	containers := cloneContainers(state.containers)
	containerUIDs := make(map[string]bool)
	for key, slot := range input {
		if !slot.Exists {
			continue
		}
		for uid, items := range containers {
			if _, exists := items[slot.BatteryUID]; exists {
				delete(items, slot.BatteryUID)
				containerUIDs[uid] = true
			}
		}
		for otherKey, other := range state.energy {
			if otherKey == key || !other.Exists ||
				other.BatteryUID != slot.BatteryUID {
				continue
			}
			if _, explicitlyPublished := input[otherKey]; explicitlyPublished {
				continue
			}
			slots[otherKey] = persistedEnergySlot{
				OwnerUID: other.OwnerUID,
				Index:    other.Index,
				Cell:     other.Cell,
			}
		}
	}

	changes := make([]worlddelta.Change, 0,
		len(slots)+len(containerUIDs))
	energyKeys := make([]string, 0, len(slots))
	for key := range slots {
		energyKeys = append(energyKeys, key)
	}
	sort.Strings(energyKeys)
	for _, key := range energyKeys {
		payload, _ := json.Marshal(slots[key])
		changes = append(changes, worlddelta.Change{
			Entity: energyEntity(key), Kind: "energy.slot", Payload: payload,
		})
	}
	orderedContainers := make([]string, 0, len(containerUIDs))
	for uid := range containerUIDs {
		orderedContainers = append(orderedContainers, uid)
	}
	sort.Strings(orderedContainers)
	for _, uid := range orderedContainers {
		cell, known := state.containerCells[uid]
		changes = append(changes, containerChange(uid, containers[uid], cell, known))
	}

	for start := 0; start < len(changes); start += 256 {
		end := start + 256
		if end > len(changes) {
			end = len(changes)
		}
		result, err := state.store.Apply(
			state.nextActionID("energy-snapshot"), actor, state.epoch,
			changes[start:end],
		)
		if err != nil {
			return err
		}
		state.nextMutation++
		for _, change := range changes[start:end] {
			if strings.HasPrefix(change.Entity, "energy:") {
				key := strings.TrimPrefix(change.Entity, "energy:")
				slot := slots[key]
				state.energy[key] = slot
				if cell, ok := worldspatial.ParseCellKey(slot.Cell); ok {
					state.energyCells[key] = cell
				}
				delete(state.energyDirty, key)
			} else if strings.HasPrefix(change.Entity, "container:") {
				uid := strings.TrimPrefix(change.Entity, "container:")
				state.containers[uid] = containers[uid]
			}
		}
		if err := p.recordMutationLocked(worldID, state, result.Revision); err != nil {
			return err
		}
	}
	return nil
}

func (p *worldPersistence) flushDirtyEnergyLocked(
	worldID string, state *persistentWorldState,
) error {
	if len(state.energyDirty) == 0 {
		return nil
	}
	slots := make(map[string]persistedEnergySlot, len(state.energyDirty))
	actor := identity.ID("")
	for key, dirty := range state.energyDirty {
		slots[key] = dirty.Slot
		if dirty.Actor.Valid() {
			actor = dirty.Actor
		}
	}
	if !actor.Valid() {
		return nil
	}
	return p.persistEnergySlotsLocked(worldID, state, actor, slots)
}

func (p *worldPersistence) persistEnergySlotsLocked(
	worldID string, state *persistentWorldState, actor identity.ID,
	slots map[string]persistedEnergySlot,
) error {
	keys := make([]string, 0, len(slots))
	for key := range slots {
		keys = append(keys, key)
	}
	sort.Strings(keys)
	for start := 0; start < len(keys); start += 256 {
		end := start + 256
		if end > len(keys) {
			end = len(keys)
		}
		changes := make([]worlddelta.Change, 0, end-start)
		for _, key := range keys[start:end] {
			payload, _ := json.Marshal(slots[key])
			changes = append(changes, worlddelta.Change{
				Entity: energyEntity(key), Kind: "energy.slot", Payload: payload,
			})
		}
		result, err := state.store.Apply(
			state.nextActionID("energy"), actor, state.epoch, changes,
		)
		if err != nil {
			return err
		}
		state.nextMutation++
		for _, key := range keys[start:end] {
			state.energy[key] = slots[key]
			if cell, ok := worldspatial.ParseCellKey(slots[key].Cell); ok {
				state.energyCells[key] = cell
			}
			delete(state.energyDirty, key)
		}
		if err := p.recordMutationLocked(worldID, state, result.Revision); err != nil {
			return err
		}
	}
	return nil
}

func parseEnergySnapshot(msg proto.Message) (persistedEnergySlot, bool) {
	index, err := strconv.Atoi(msg.Arg(2))
	techType, techErr := strconv.Atoi(msg.Arg(4))
	charge, chargeErr := strconv.ParseFloat(msg.Arg(5), 64)
	if err != nil || techErr != nil || chargeErr != nil ||
		msg.Arg(1) == "" || index < 0 || charge < 0 || charge > 1 {
		return persistedEnergySlot{}, false
	}
	battery := msg.Arg(3)
	return persistedEnergySlot{
		OwnerUID: msg.Arg(1), Index: index, Exists: battery != "",
		BatteryUID: battery, TechType: techType, Charge: charge,
	}, true
}

func sendRestoreEnergy(c *hub.Client, worldID string, revision uint64, payload json.RawMessage) {
	if message := buildRestoreEnergy(worldID, revision, payload); message != nil {
		c.SendMessage(message)
	}
}

func buildRestoreEnergy(
	worldID string, revision uint64, payload json.RawMessage,
) []byte {
	var slot persistedEnergySlot
	if json.Unmarshal(payload, &slot) != nil || slot.OwnerUID == "" || slot.Index < 0 {
		return nil
	}
	exists := "0"
	if slot.Exists {
		exists = "1"
	}
	return proto.Build(proto.TypeWorldRestoreEnergy,
		worldID, strconv.FormatUint(revision, 10), slot.OwnerUID,
		strconv.Itoa(slot.Index), exists, slot.BatteryUID,
		strconv.Itoa(slot.TechType), strconv.FormatFloat(slot.Charge, 'g', -1, 64))
}
