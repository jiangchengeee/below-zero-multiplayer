package server

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"log"
	"net/url"
	"strconv"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
)

const maxWorldBatchChanges = 1024

type runtimeBatchChange struct {
	Set    bool
	Domain string
	Key    string
	Value  string
}

func (p *worldPersistence) applyRuntimeBatch(
	worldID string, actor identity.ID, batch []runtimeBatchChange,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil
	}
	seen := make(map[string]bool, len(batch))
	changes := make([]worlddelta.Change, 0, len(batch))
	for _, item := range batch {
		entity := "runtime:" + item.Domain + ":" + item.Key
		if seen[entity] {
			return errors.New("duplicate runtime entity in batch")
		}
		seen[entity] = true
		value := persistedRuntimeValue{Exists: item.Set, Value: item.Value}
		payload, _ := json.Marshal(value)
		kind := "world.remove"
		if item.Set {
			kind = "world.set"
		}
		changes = append(changes, worlddelta.Change{
			Entity: entity, Kind: kind, Payload: payload,
		})
	}
	if len(changes) == 0 {
		return nil
	}
	result, err := state.store.Apply(
		state.nextActionID("runtime-batch"), actor, state.epoch, changes,
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	return p.recordMutationLocked(worldID, state, result.Revision)
}

func (s *Server) handleWorldBatch(c *hub.Client, msg proto.Message) {
	if c.PlayerID == 0 || c.Room == nil || !c.Room.IsHost(c.PlayerID) ||
		len(msg.Args) != 1 {
		return
	}
	raw, err := base64.RawURLEncoding.DecodeString(msg.Arg(0))
	if err != nil || len(raw) == 0 || len(raw) > 512*1024 {
		return
	}
	lines := strings.Split(string(raw), "\n")
	if len(lines) < 2 || lines[0] != "1" ||
		len(lines)-1 > maxWorldBatchChanges {
		return
	}
	batch := make([]runtimeBatchChange, 0, len(lines)-1)
	seen := make(map[string]bool, len(lines)-1)
	for _, line := range lines[1:] {
		if line == "" {
			continue
		}
		parts := strings.Split(line, "\t")
		if len(parts) < 3 || parts[1] == "" || parts[2] == "" ||
			len(parts[1]) > 64 || len(parts[2]) > 256 {
			s.worldError(c, "sync", "invalid_world_batch")
			return
		}
		item := runtimeBatchChange{Domain: parts[1], Key: parts[2]}
		entity := "runtime:" + item.Domain + ":" + item.Key
		if seen[entity] {
			s.worldError(c, "sync", "invalid_world_batch")
			return
		}
		seen[entity] = true
		switch parts[0] {
		case "REMOVE":
			if len(parts) != 3 {
				s.worldError(c, "sync", "invalid_world_batch")
				return
			}
		case "SET":
			if len(parts) != 4 || len(parts[3]) > 4096 {
				s.worldError(c, "sync", "invalid_world_batch")
				return
			}
			item.Set = true
			value, err := url.PathUnescape(parts[3])
			if err != nil {
				s.worldError(c, "sync", "invalid_world_batch")
				return
			}
			item.Value = value
		default:
			s.worldError(c, "sync", "invalid_world_batch")
			return
		}
		batch = append(batch, item)
	}
	if s.worldPersistence != nil && s.worldPersistence.isActive(c.Room.ID) {
		actor, ok := persistentIdentity(c)
		if !ok {
			s.worldError(c, "sync", "identity_required")
			return
		}
		if err := s.worldPersistence.applyRuntimeBatch(c.Room.ID, actor, batch); err != nil {
			log.Printf("[世界] 运行状态批量写入失败 room=%s: %v", c.Room.ID, err)
			s.worldError(c, "sync", "state_write_failed")
			return
		}
	}
	pid := strconv.Itoa(c.PlayerID)
	for _, item := range batch {
		var out []byte
		if item.Set {
			out = proto.Build(proto.TypeWorldSet,
				pid, item.Domain, item.Key, item.Value)
		} else {
			out = proto.Build(proto.TypeWorldRemove,
				pid, item.Domain, item.Key)
		}
		c.Room.Broadcast(out, c.PlayerID)
	}
}
