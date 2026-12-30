package server

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
)

var errItemClaimed = errors.New("item is already stored in a different location")

// Index only inventory/equipment rows. Quick slots are references, not owners.
func inventoryItems(raw []byte) map[string]bool {
	items := make(map[string]bool)
	for _, row := range strings.Split(string(raw), "\n") {
		kind, tail, _ := strings.Cut(row, "\t")
		if kind == "INV" || kind == "EQUIP" {
			uid, _, _ := strings.Cut(tail, "\t")
			items[uid] = true
		}
	}
	return items
}

func (s *persistentWorldState) inventoryConflicts(entity string, items map[string]bool) map[string]bool {
	var conflicts map[string]bool
	for uid := range items {
		if s.claimedElsewhere(entity, uid) {
			if conflicts == nil {
				conflicts = make(map[string]bool)
			}
			conflicts[uid] = true
		}
	}
	return conflicts
}

func (s *persistentWorldState) claimedElsewhere(entity, uid string) bool {
	if s.durableEntities[durableEntityKey("worlditem", uid)].Present {
		return true
	}
	for other, player := range s.playerStates {
		if other != entity && player.items[uid] {
			return true
		}
	}
	for _, box := range s.containers {
		if _, ok := box[uid]; ok {
			return true
		}
	}
	for _, slot := range s.energy {
		if slot.Exists && slot.BatteryUID == uid {
			return true
		}
	}
	return false
}

func removeInventoryItems(raw []byte, remove map[string]bool) []byte {
	rows := strings.Split(string(raw), "\n")
	kept := rows[:0]
	for _, row := range rows {
		cols := strings.Split(row, "\t")
		if len(cols) >= 3 {
			if (cols[0] == "INV" || cols[0] == "EQUIP") && remove[cols[1]] {
				continue
			}
			if cols[0] == "QUICK" && remove[cols[2]] {
				continue
			}
		}
		kept = append(kept, row)
	}
	if len(kept) == 1 {
		return []byte("1\n")
	}
	return []byte(strings.Join(kept, "\n"))
}

// The item leaves the sender's persisted inventory in the same journal entry
// that makes it shared, even if the next player heartbeat never arrives.
func (s *persistentWorldState) commitPlacement(action string, actor identity.ID, changes []worlddelta.Change, uid string) (worlddelta.ApplyResult, error) {
	entity := playerStateEntity(actor)
	if uid == "" {
		return s.store.Apply(action, actor, s.epoch, changes)
	}
	for other, player := range s.playerStates {
		if other != entity && player.items[uid] {
			return worlddelta.ApplyResult{}, errItemClaimed
		}
	}
	current := s.playerStates[entity]
	if !current.items[uid] {
		return s.store.Apply(action, actor, s.epoch, changes)
	}
	raw, err := base64.RawURLEncoding.DecodeString(current.Payload)
	if err != nil {
		return worlddelta.ApplyResult{}, err
	}
	next := newPlayerState(removeInventoryItems(raw, map[string]bool{uid: true}))
	payload, err := json.Marshal(next)
	if err != nil {
		return worlddelta.ApplyResult{}, err
	}
	changes = append(changes, worlddelta.Change{Entity: entity, Kind: "player.state", Payload: payload})
	result, err := s.store.Apply(action, actor, s.epoch, changes)
	if err == nil {
		s.playerStates[entity] = next
	}
	return result, err
}

// Only the actual inventory holder may put a picked UID back on the ground.
// The command marker is never stored. Ordinary deltas and baselines still
// cannot resurrect a tombstone. commitPlacement consumes the item atomically.
func (s *persistentWorldState) inventoryDrop(actor identity.ID, uid string, current persistedDurableEntity, fields map[string]string) (map[string]string, error) {
	if fields["kind"] != "drop" || len(fields) != 10 {
		return nil, errors.New("invalid inventory transfer")
	}
	drop := make(map[string]string, 9)
	for _, key := range []string{"tech", "kind", "x", "y", "z", "qx", "qy", "qz", "qw"} {
		if !validDurableField("worlditem", key, fields[key]) {
			return nil, errors.New("incomplete inventory transfer")
		}
		drop[key] = fields[key]
	}
	holder := playerStateEntity(actor)
	if !current.Present && (s.claimedElsewhere(holder, uid) || (current.Kind != "" && !s.playerStates[holder].holdsItem(uid, drop["tech"]))) {
		return nil, errItemClaimed
	}
	return drop, nil
}
