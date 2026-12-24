// Package worldmanager coordinates persistent world lifecycle on top of
// worldstore. It contains policy (membership, creator permissions, active
// session exclusivity), while worldstore only handles durable bytes.
package worldmanager

import (
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"sort"
	"sync"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

var (
	ErrNotMember      = errors.New("player is not a member of this world")
	ErrNotCreator     = errors.New("only the world creator can do this")
	ErrNotReady       = errors.New("world has no base save yet")
	ErrActive         = errors.New("world already has an active session")
	ErrNotCoordinator = errors.New("only the active coordinator can close this session")
	ErrWorldLimit     = errors.New("creator reached the world limit")
	ErrInvalidInput   = errors.New("invalid world request")
)

const MaxWorldsPerCreator = 20

type Manager struct {
	store *worldstore.Store
	mu    sync.Mutex
	now   func() time.Time
	newID func() (string, error)
}

func New(store *worldstore.Store) *Manager {
	return &Manager{
		store: store,
		now:   time.Now,
		newID: randomWorldID,
	}
}

func (m *Manager) Create(creator identity.ID, name string, maxPlayers int) (world.Record, error) {
	if !creator.Valid() {
		return world.Record{}, ErrInvalidInput
	}
	m.mu.Lock()
	defer m.mu.Unlock()

	records, err := m.store.List()
	if err != nil && len(records) == 0 {
		return world.Record{}, err
	}
	count := 0
	for _, record := range records {
		if record.Creator == creator && record.Status != world.StatusDeleted {
			count++
		}
	}
	if count >= MaxWorldsPerCreator {
		return world.Record{}, ErrWorldLimit
	}

	var lastErr error
	for attempt := 0; attempt < 5; attempt++ {
		id, idErr := m.newID()
		if idErr != nil {
			return world.Record{}, idErr
		}
		record, recordErr := world.New(id, name, creator, maxPlayers, m.now())
		if recordErr != nil {
			return world.Record{}, recordErr
		}
		if createErr := m.store.Create(record); errors.Is(createErr, worldstore.ErrExists) {
			lastErr = createErr
			continue
		} else if createErr != nil {
			return world.Record{}, createErr
		}
		return record, nil
	}
	return world.Record{}, fmt.Errorf("allocate world id: %w", lastErr)
}

func (m *Manager) ImportBase(actor identity.ID, worldID string, source io.Reader, files ...world.BaseFile) (world.Record, error) {
	if !actor.Valid() {
		return world.Record{}, ErrInvalidInput
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	record, err := m.store.Get(worldID)
	if err != nil {
		return world.Record{}, err
	}
	if record.Creator != actor {
		return world.Record{}, ErrNotCreator
	}
	if record.Status != world.StatusCreating {
		return world.Record{}, fmt.Errorf("%w: status %s", world.ErrInvalidTransition, record.Status)
	}
	if _, err := m.store.ImportBase(worldID, source, files...); err != nil {
		return world.Record{}, err
	}
	return m.store.Get(worldID)
}

func (m *Manager) GetForMember(actor identity.ID, worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	record, err := m.store.Get(worldID)
	if err != nil {
		return world.Record{}, err
	}
	if !record.IsMember(actor) {
		return world.Record{}, ErrNotMember
	}
	return record, nil
}

func (m *Manager) ListFor(actor identity.ID) ([]world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	records, storeErr := m.store.List()
	result := make([]world.Record, 0)
	for _, record := range records {
		if record.IsMember(actor) && record.Status != world.StatusDeleted {
			result = append(result, record)
		}
	}
	sort.SliceStable(result, func(i, j int) bool {
		if result[i].LastPlayedAt.Equal(result[j].LastPlayedAt) {
			return result[i].CreatedAt.After(result[j].CreatedAt)
		}
		return result[i].LastPlayedAt.After(result[j].LastPlayedAt)
	})
	return result, storeErr
}

// Open starts the single active session marker for a member. The network
// Session/coordinator layer is built on top of this atomic transition.
func (m *Manager) Open(actor identity.ID, worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var opened world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if !record.IsMember(actor) {
			return ErrNotMember
		}
		if record.Status == world.StatusActive {
			return ErrActive
		}
		if record.BaseSaveID == "" {
			return ErrNotReady
		}
		if err := record.Activate(actor, m.now()); err != nil {
			return err
		}
		opened = *record
		return nil
	})
	return opened, err
}

// DisconnectCoordinator suspends worlds coordinated by a player whose network
// session ended. A later coordinator failover layer may replace this with a
// handoff, but the first persistent-world version freezes safely.
func (m *Manager) DisconnectCoordinator(actor identity.ID) ([]world.Record, error) {
	if !actor.Valid() {
		return nil, nil
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	records, listErr := m.store.List()
	var suspended []world.Record
	for _, record := range records {
		if record.Status != world.StatusActive || record.Coordinator != actor {
			continue
		}
		next, err := m.store.Update(record.ID, func(current *world.Record) error {
			return current.Suspend(m.now())
		})
		if err != nil {
			return suspended, errors.Join(listErr, err)
		}
		suspended = append(suspended, next)
	}
	return suspended, listErr
}

// Suspend is called after a session has drained/checkpointed and moved to
// OFFLINE. It intentionally has no actor check because the server session
// manager owns this lifecycle step.
func (m *Manager) Suspend(worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var suspended world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if err := record.Suspend(m.now()); err != nil {
			return err
		}
		suspended = *record
		return nil
	})
	return suspended, err
}

func (m *Manager) Close(actor identity.ID, worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var closed world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Status != world.StatusActive {
			return fmt.Errorf("%w: %s -> OFFLINE", world.ErrInvalidTransition, record.Status)
		}
		if record.Coordinator != actor {
			return ErrNotCoordinator
		}
		if err := record.Suspend(m.now()); err != nil {
			return err
		}
		closed = *record
		return nil
	})
	return closed, err
}

func (m *Manager) Delete(actor identity.ID, worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var deleted world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Creator != actor {
			return ErrNotCreator
		}
		if record.Status == world.StatusActive {
			return ErrActive
		}
		if err := record.SoftDelete(m.now()); err != nil {
			return err
		}
		deleted = *record
		return nil
	})
	return deleted, err
}

func (m *Manager) Restore(actor identity.ID, worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var restored world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Creator != actor {
			return ErrNotCreator
		}
		if err := record.Restore(m.now()); err != nil {
			return err
		}
		restored = *record
		return nil
	})
	return restored, err
}

func (m *Manager) Store() *worldstore.Store { return m.store }

func randomWorldID() (string, error) {
	var raw [8]byte
	if _, err := rand.Read(raw[:]); err != nil {
		return "", err
	}
	return "world_" + hex.EncodeToString(raw[:]), nil
}
