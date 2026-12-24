package server

import (
	"encoding/json"
	"fmt"
	"strconv"
	"strings"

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
	return p.applyBuildArtifact(worldID, actor, "base:", "base.snapshot",
		"base.removed", present, args)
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

func (p *worldPersistence) applyGhost(
	worldID string, actor identity.ID, present bool, args []string,
) error {
	return p.applyBuildArtifact(worldID, actor, "ghost:", "ghost.snapshot",
		"ghost.removed", present, args)
}

func (p *worldPersistence) applyBuildArtifact(
	worldID string, actor identity.ID, prefix, presentKind, removedKind string,
	present bool, args []string,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil || len(args) == 0 || len(args[0]) == 0 || len(args[0]) > 128 {
		return nil
	}
	entity := prefix + args[0]
	current := state.artifacts[entity]
	if prefix == "ghost:" && present && current.Present &&
		ghostProgress(args) <= ghostProgress(current.Args) {
		// Both builders send monotonic progress snapshots. Persist only a new
		// maximum so a slightly older packet cannot roll the world back.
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
		return fmt.Errorf("build artifact exceeds %d bytes", maxBaseStateBytes)
	}
	kind := removedKind
	if present {
		kind = presentKind
	}
	result, err := state.store.Apply(
		state.nextActionID(strings.TrimSuffix(prefix, ":")), actor, state.epoch,
		[]worlddelta.Change{{
			Entity: entity, Kind: kind, Payload: encoded,
		}},
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	state.artifacts[entity] = payload
	if present {
		if cell, ok := buildArtifactCell(entity, payload.Args); ok {
			state.artifactCells[entity] = cell
		} else {
			delete(state.artifactCells, entity)
		}
	} else {
		delete(state.artifactCells, entity)
	}
	_, err = p.manager.SyncRevisions(worldID, result.Revision, 0)
	return err
}

func ghostProgress(args []string) float64 {
	if len(args) < 3 {
		return 0
	}
	progress, err := strconv.ParseFloat(args[2], 64)
	if err != nil {
		return 0
	}
	return progress
}

func sendRestoreGhost(
	c *hub.Client, worldID string, revision uint64, payload json.RawMessage,
) {
	var ghost persistedBase
	if json.Unmarshal(payload, &ghost) != nil || len(ghost.Args) == 0 || ghost.Args[0] == "" {
		return
	}
	present := "0"
	args := []string{worldID, strconv.FormatUint(revision, 10), present, ghost.Args[0]}
	if ghost.Present {
		args[2] = "1"
		args = append(args, ghost.Args[1:]...)
	}
	c.SendMessage(proto.Build(proto.TypeWorldRestoreGhost, args...))
}
