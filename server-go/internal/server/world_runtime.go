package server

import (
	"errors"
	"sync"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

// worldRuntime binds a durable world to the existing room transport layer.
// The room is only a fan-out address for live gameplay: durable membership,
// state and checkpoints remain in worldstore/worldmanager.
type worldRuntime struct {
	registry *room.Registry

	mu    sync.Mutex
	rooms map[string]*room.Room
}

func newWorldRuntime(registry *room.Registry) *worldRuntime {
	return &worldRuntime{
		registry: registry,
		rooms:    make(map[string]*room.Room),
	}
}

// attach joins c to the single live room for record. The first caller becomes
// the runtime coordinator; later members reuse that room and host.
func (r *worldRuntime) attach(c *hub.Client, record world.Record) (*room.Room, error) {
	r.mu.Lock()
	defer r.mu.Unlock()

	if c.Room != nil {
		if c.Room.ID == record.ID {
			return c.Room, nil
		}
		return nil, room.ErrNotMember
	}

	live := r.rooms[record.ID]
	if live == nil {
		created, err := r.registry.Create(record.ID, record.Name, c.Name, record.BaseSaveID,
			c.PlayerID, record.MaxPlayers, room.JoinOpen, false, c)
		if err != nil {
			return nil, err
		}
		r.rooms[record.ID] = created
		c.Room = created
		return created, nil
	}

	if err := live.AddMember(c.PlayerID, c.Name, c, false); err != nil {
		return nil, err
	}
	c.Room = live
	return live, nil
}

func (r *worldRuntime) get(worldID string) (*room.Room, bool) {
	r.mu.Lock()
	defer r.mu.Unlock()
	live, ok := r.rooms[worldID]
	return live, ok
}

func (r *worldRuntime) forget(worldID string) {
	r.mu.Lock()
	delete(r.rooms, worldID)
	r.mu.Unlock()
}

func (r *worldRuntime) isManaged(roomID string) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	_, ok := r.rooms[roomID]
	return ok
}

func worldSessionErrorCode(err error) string {
	switch {
	case errors.Is(err, room.ErrRoomFull):
		return "session_full"
	case errors.Is(err, room.ErrNoRoomID), errors.Is(err, room.ErrRoomExists):
		return "session_conflict"
	default:
		return "session_unavailable"
	}
}
