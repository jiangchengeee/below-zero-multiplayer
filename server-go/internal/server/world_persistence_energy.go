package server

import (
	"encoding/json"
	"fmt"
	"log"
	"sort"
	"strconv"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
)

const energyWriteInterval = 2 * time.Second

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
	delete(state.energySyncs, generation)
	var firstErr error
	if assembly != nil && len(assembly.Slots) > 0 {
		firstErr = p.persistEnergySlotsLocked(worldID, state, actor, assembly.Slots)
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
			if firstErr == nil {
				firstErr = err
			}
		}
	}
	return firstErr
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
	sameBattery := existed && previous.Exists == slot.Exists &&
		previous.BatteryUID == slot.BatteryUID && previous.TechType == slot.TechType
	if slot.Exists && sameBattery {
		last := state.energyWroteAt[key]
		if !last.IsZero() && time.Since(last) < energyWriteInterval {
			state.energyDirty[key] = dirtyEnergySlot{Slot: slot, Actor: actor}
			return nil
		}
	}
	if err := p.persistEnergySlotsLocked(worldID, state, actor,
		map[string]persistedEnergySlot{key: slot}); err != nil {
		return err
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
			state.energyWroteAt[key] = time.Now()
			delete(state.energyDirty, key)
		}
		if _, err := p.manager.SyncRevisions(worldID, result.Revision, 0); err != nil {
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
