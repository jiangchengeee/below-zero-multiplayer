package server

import (
	"encoding/json"
	"fmt"
	"strconv"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
)

const maxBaseStateBytes = 8 << 20

type persistedBase struct {
	Present bool     `json:"present"`
	Args    []string `json:"args,omitempty"`
}

func (p *worldPersistence) applyBase(
	worldID string, actor identity.ID, present bool, args []string,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil || len(args) == 0 || len(args[0]) == 0 || len(args[0]) > 128 {
		return nil
	}
	payload := persistedBase{Present: present}
	if present {
		payload.Args = append([]string(nil), args...)
	} else {
		payload.Args = []string{args[0]}
	}
	encoded, err := json.Marshal(payload)
	if err != nil {
		return err
	}
	if len(encoded) > maxBaseStateBytes {
		return fmt.Errorf("base state exceeds %d bytes", maxBaseStateBytes)
	}
	kind := "base.removed"
	if present {
		kind = "base.snapshot"
	}
	result, err := state.store.Apply(
		state.nextActionID("base"), actor, state.epoch,
		[]worlddelta.Change{{
			Entity: "base:" + args[0], Kind: kind, Payload: encoded,
		}},
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	_, err = p.manager.SyncRevisions(worldID, result.Revision, 0)
	return err
}

func sendRestoreBase(
	c *hub.Client, worldID string, revision uint64, payload json.RawMessage,
) {
	var base persistedBase
	if json.Unmarshal(payload, &base) != nil || len(base.Args) == 0 || base.Args[0] == "" {
		return
	}
	present := "0"
	args := []string{worldID, strconv.FormatUint(revision, 10), present, base.Args[0]}
	if base.Present {
		present = "1"
		args[2] = present
		args = append(args, base.Args[1:]...)
	}
	c.SendMessage(proto.Build(proto.TypeWorldRestoreBase, args...))
}
