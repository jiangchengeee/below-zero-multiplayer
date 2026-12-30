package server

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"log"
	"math"
	"strconv"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
)

const playerStateSchemaVersion = 1

type persistedPlayerState struct {
	items         map[string]bool
	SchemaVersion int    `json:"schema_version,omitempty"`
	Present       bool   `json:"present"`
	Payload       string `json:"payload,omitempty"`
	Fingerprint   string `json:"fingerprint,omitempty"`
}

func playerStateEntity(actor identity.ID) string {
	return "playerstate:" + string(actor)
}

func validatePlayerState(raw []byte) error {
	if len(raw) == 0 || len(raw) > 256*1024 {
		return errors.New("invalid player state size")
	}
	lines := strings.Split(string(raw), "\n")
	if len(lines) < 2 || len(lines) > 1026 || lines[0] != "1" {
		return errors.New("invalid player state header")
	}
	seenItems := make(map[string]bool)
	var cabin, outside, bed, seenRespawn bool
	for _, line := range lines[1:] {
		if line == "" {
			continue
		}
		parts := strings.Split(line, "\t")
		switch parts[0] {
		case "INV":
			if len(parts) != 3 || !validPlayerItem(parts[1], parts[2]) ||
				seenItems[parts[1]] {
				return errors.New("invalid inventory item")
			}
			seenItems[parts[1]] = true
		case "EQUIP":
			if len(parts) != 4 || !validPlayerItem(parts[1], parts[2]) ||
				parts[3] == "" || len(parts[3]) > 32 || seenItems[parts[1]] {
				return errors.New("invalid equipment item")
			}
			seenItems[parts[1]] = true
		case "QUICK":
			if len(parts) != 3 || parts[2] == "" || len(parts[2]) > 128 {
				return errors.New("invalid quick slot")
			}
			index, err := strconv.Atoi(parts[1])
			if err != nil || index < 0 || index > 31 {
				return errors.New("invalid quick slot index")
			}
		case "VITALS":
			if len(parts) != 6 {
				return errors.New("invalid vitals")
			}
			for _, value := range parts[1:] {
				number, err := strconv.ParseFloat(value, 64)
				if err != nil || math.IsNaN(number) || math.IsInf(number, 0) ||
					number < -1000 || number > 1_000_000 {
					return errors.New("invalid vitals value")
				}
			}
		case "OXYGEN":
			if len(parts) != 3 {
				return errors.New("invalid oxygen state")
			}
			available, errAvailable := strconv.ParseFloat(parts[1], 64)
			capacity, errCapacity := strconv.ParseFloat(parts[2], 64)
			if errAvailable != nil || errCapacity != nil ||
				!validPlayerFloat(available) || !validPlayerFloat(capacity) ||
				available < 0 || capacity < 0 || available > capacity+0.05 {
				return errors.New("invalid oxygen values")
			}
		case "CABIN_EXIT":
			if len(parts) != 1 || outside {
				return errors.New("invalid cabin exit")
			}
			outside = true
		case "CABIN":
			if cabin || len(parts) != 2 || !validDurableUID(parts[1]) {
				return errors.New("invalid cabin")
			}
			cabin = true
		case "RESPAWN":
			if seenRespawn || len(parts) != 6 {
				return errors.New("invalid respawn state")
			}
			for index := 1; index <= 3; index++ {
				value, err := strconv.ParseFloat(parts[index], 64)
				if err != nil || !validPlayerFloat(value) ||
					math.Abs(value) > 10_000_000 {
					return errors.New("invalid respawn coordinate")
				}
			}
			if parts[4] != "0" && parts[4] != "1" ||
				len(parts[5]) > 128 ||
				strings.ContainsAny(parts[5], "\r\n\x00") {
				return errors.New("invalid respawn interior")
			}
			seenRespawn = true
			bed = parts[4] == "1" && validDurableUID(parts[5])
		default:
			return errors.New("unknown player state record")
		}
	}
	if outside && (cabin || !bed) {
		return errors.New("cabin exit requires one respawn interior")
	}
	return nil
}

func validPlayerFloat(value float64) bool {
	return !math.IsNaN(value) && !math.IsInf(value, 0) &&
		math.Abs(value) <= 10_000_000
}

func validPlayerItem(uid, techRaw string) bool {
	if uid == "" || len(uid) > 128 {
		return false
	}
	tech, err := strconv.Atoi(techRaw)
	return err == nil && tech >= 0
}

func newPlayerState(raw []byte) persistedPlayerState {
	digest := sha256.Sum256(raw)
	return persistedPlayerState{SchemaVersion: playerStateSchemaVersion, Present: true, Payload: base64.RawURLEncoding.EncodeToString(raw), Fingerprint: hex.EncodeToString(digest[:]), items: inventoryItems(raw)}
}

func (p *worldPersistence) applyPlayerState(
	worldID string, actor identity.ID, raw []byte,
) error {
	if err := validatePlayerState(raw); err != nil {
		return err
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return errors.New("world persistence session is not active")
	}
	entity := playerStateEntity(actor)
	next := newPlayerState(raw)
	var correction error
	if conflicts := state.inventoryConflicts(entity, next.items); len(conflicts) > 0 {
		next = newPlayerState(removeInventoryItems(raw, conflicts))
		correction = errItemClaimed
	}
	if current := state.playerStates[entity]; current.Present && current.Fingerprint == next.Fingerprint {
		return correction
	}
	payload, err := json.Marshal(next)
	if err != nil {
		return err
	}
	result, err := state.store.Apply(
		state.nextActionID("player-state"), actor, state.epoch,
		[]worlddelta.Change{{
			Entity: entity, Kind: "player.state", Payload: payload,
		}},
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	state.playerStates[entity] = next
	if err := p.recordMutationLocked(worldID, state, result.Revision); err != nil {
		return err
	}
	return correction
}

func decodePersistedPlayerState(
	payload []byte,
) (persistedPlayerState, error) {
	decoder := json.NewDecoder(bytes.NewReader(payload))
	decoder.DisallowUnknownFields()
	var state persistedPlayerState
	if err := decoder.Decode(&state); err != nil {
		return persistedPlayerState{}, err
	}
	var extra any
	if err := decoder.Decode(&extra); !errors.Is(err, io.EOF) {
		return persistedPlayerState{}, errors.New("trailing player state JSON")
	}
	if state.SchemaVersion == 0 {
		state.SchemaVersion = playerStateSchemaVersion
	}
	if state.SchemaVersion != playerStateSchemaVersion {
		return persistedPlayerState{}, errors.New("unsupported player state wrapper schema")
	}
	if state.Present {
		raw, err := base64.RawURLEncoding.DecodeString(state.Payload)
		digest := sha256.Sum256(raw)
		if err != nil || validatePlayerState(raw) != nil ||
			state.Fingerprint != hex.EncodeToString(digest[:]) {
			return persistedPlayerState{}, errors.New("invalid persisted player state")
		}
		state.items = inventoryItems(raw)
	}
	return state, nil
}

func (s *Server) handlePlayerState(c *hub.Client, msg proto.Message) {
	if len(msg.Args) != 1 {
		return
	}
	actor, denyCode := s.sessionActor(c)
	if denyCode != "" {
		s.worldError(c, "player", denyCode)
		return
	}
	raw, err := base64.RawURLEncoding.DecodeString(msg.Arg(0))
	if err != nil {
		s.worldError(c, "player", "invalid_player_state")
		return
	}
	if err := s.worldPersistence.applyPlayerState(
		c.Room.ID, actor, raw,
	); err != nil {
		if errors.Is(err, errItemClaimed) {
			p := s.worldPersistence
			p.mu.Lock()
			state := p.active[c.Room.ID]
			if state != nil {
				saved := state.playerStates[playerStateEntity(actor)]
				if saved.Present {
					sendRestorePlayerState(c, c.Room.ID, state.store.LatestRevision(), saved)
				}
			}
			p.mu.Unlock()
			s.worldError(c, "player", "item_claimed")
			return
		}
		log.Printf("[玩家] 私人状态写入失败: %v", err)
		s.worldError(c, "player", "state_write_failed")
	}
}

func sendRestorePlayerState(
	c *hub.Client, worldID string, revision uint64, state persistedPlayerState,
) {
	present := "0"
	if state.Present {
		present = "1"
	}
	args := []string{worldID, strconv.FormatUint(revision, 10), present}
	if state.Present {
		args = append(args, state.Payload)
	}
	c.SendMessage(proto.Build(proto.TypeWorldRestorePlayerState, args...))
}

func (s persistedPlayerState) holdsItem(uid, tech string) bool {
	if !s.Present || !s.items[uid] {
		return false
	}
	raw, err := base64.RawURLEncoding.DecodeString(s.Payload)
	if err != nil {
		return false
	}
	for _, line := range strings.Split(string(raw), "\n") {
		cols := strings.Split(line, "\t")
		if len(cols) >= 3 && (cols[0] == "INV" || cols[0] == "EQUIP") && cols[1] == uid && cols[2] == tech {
			return true
		}
	}
	return false
}
