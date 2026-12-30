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
	ErrNotMember        = errors.New("player is not a member of this world")
	ErrNotCreator       = errors.New("only the world creator can do this")
	ErrNotReady         = errors.New("world has no base save yet")
	ErrActive           = errors.New("world already has an active session")
	ErrNotActive        = errors.New("world has no active session")
	ErrNotCoordinator   = errors.New("only the active coordinator can close this session")
	ErrWorldLimit       = errors.New("creator reached the world limit")
	ErrInvalidInput     = errors.New("invalid world request")
	ErrTransferRequired = errors.New("transfer room ownership before leaving")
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
	return m.CreateWithPolicy(
		creator, name, maxPlayers, world.JoinOpen, false)
}

func (m *Manager) CreateWithPolicy(
	creator identity.ID, name string, maxPlayers int,
	joinMode world.JoinMode, public bool,
) (world.Record, error) {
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
		record, recordErr := world.NewWithPolicy(
			id, name, creator, maxPlayers, joinMode, public, m.now())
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

func (m *Manager) CheckMember(actor identity.ID, worldID string) error {
	ok, err := m.store.IsMember(worldID, actor)
	if err != nil {
		return err
	}
	if !ok {
		return ErrNotMember
	}
	return nil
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

func (m *Manager) Get(worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.store.Get(worldID)
}

func (m *Manager) KickMember(
	actor, target identity.ID, worldID string,
) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var updated world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Creator != actor {
			return ErrNotCreator
		}
		if target == record.Creator || target == actor || !record.IsMember(target) {
			return world.ErrForbidden
		}
		if err := record.KickMember(target, m.now()); err != nil {
			return err
		}
		updated = *record
		return nil
	})
	return updated, err
}

func (m *Manager) LeaveWorld(
	actor identity.ID, worldID string,
) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var updated world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if !record.IsMember(actor) {
			return world.ErrNotMember
		}
		if record.Creator == actor {
			return ErrTransferRequired
		}
		if err := record.RemoveMember(actor, m.now()); err != nil {
			return err
		}
		updated = *record
		return nil
	})
	return updated, err
}

func (m *Manager) TransferCreator(
	actor, target identity.ID, worldID string,
) (world.Record, error) {
	if !target.Valid() {
		return world.Record{}, ErrInvalidInput
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	var updated world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Creator != actor {
			return ErrNotCreator
		}
		if target == actor || !record.IsMember(target) {
			return world.ErrForbidden
		}
		if err := record.TransferCreator(target, m.now()); err != nil {
			return err
		}
		updated = *record
		return nil
	})
	return updated, err
}

// Join adds a player to the persistent membership list. Invite/permission
// policy is intentionally minimal for the first cooperative-world version.
func (m *Manager) Join(actor identity.ID, worldID string) (world.Record, error) {
	if !actor.Valid() {
		return world.Record{}, ErrInvalidInput
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	var joined world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Status == world.StatusDeleting || record.Status == world.StatusDeleted {
			return world.ErrInvalidTransition
		}
		if !record.IsMember(actor) {
			if err := record.AddMember(actor); err != nil {
				return err
			}
		}
		joined = *record
		return nil
	})
	return joined, err
}

// RequestJoin applies the world's access policy. Direct worlds add the
// identity immediately; application worlds persist a pending request for the
// creator to approve.
func (m *Manager) RequestJoin(
	actor identity.ID, worldID string,
) (world.Record, bool, error) {
	if !actor.Valid() {
		return world.Record{}, false, ErrInvalidInput
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	var joined world.Record
	pending := false
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Status == world.StatusDeleting || record.Status == world.StatusDeleted {
			return world.ErrInvalidTransition
		}
		if record.IsMember(actor) {
			joined = *record
			return nil
		}
		if len(record.Members) >= record.MaxPlayers {
			return world.ErrFull
		}
		if record.EffectiveJoinMode() == world.JoinApply {
			if err := record.AddApplication(actor); err != nil {
				return err
			}
			pending = true
			joined = *record
			return nil
		}
		if err := record.AddMember(actor); err != nil {
			return err
		}
		joined = *record
		return nil
	})
	return joined, pending, err
}

func (m *Manager) ApproveApplication(
	actor, target identity.ID, worldID string,
) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var updated world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Creator != actor {
			return ErrNotCreator
		}
		if err := record.ApproveApplication(target, m.now()); err != nil {
			return err
		}
		updated = *record
		return nil
	})
	return updated, err
}

func (m *Manager) RejectApplication(
	actor, target identity.ID, worldID string,
) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var updated world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Creator != actor {
			return ErrNotCreator
		}
		if err := record.RejectApplication(target, m.now()); err != nil {
			return err
		}
		updated = *record
		return nil
	})
	return updated, err
}

func (m *Manager) ListLobby(
	actor identity.ID, query string,
) ([]world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if query != "" {
		record, err := m.store.Get(query)
		if err != nil {
			return []world.Record{}, nil
		}
		if record.Status == world.StatusDeleted ||
			record.Status == world.StatusDeleting {
			return []world.Record{}, nil
		}
		return []world.Record{record}, nil
	}
	records, storeErr := m.store.List()
	result := make([]world.Record, 0)
	for _, record := range records {
		if record.Status == world.StatusDeleted ||
			record.Status == world.StatusDeleting {
			continue
		}
		if record.Public || record.IsMember(actor) {
			result = append(result, record)
		}
	}
	sortWorlds(result)
	return result, storeErr
}

func sortWorlds(records []world.Record) {
	sort.SliceStable(records, func(i, j int) bool {
		if records[i].LastPlayedAt.Equal(records[j].LastPlayedAt) {
			return records[i].CreatedAt.After(records[j].CreatedAt)
		}
		return records[i].LastPlayedAt.After(records[j].LastPlayedAt)
	})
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
	sortWorlds(result)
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

// JoinActive returns the active session to an existing member without
// changing its coordinator. The server calls it only when it already owns a
// live runtime room, so the ACTIVE marker and the runtime host cannot diverge.
func (m *Manager) JoinActive(actor identity.ID, worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	record, err := m.store.Get(worldID)
	if err != nil {
		return world.Record{}, err
	}
	if !record.IsMember(actor) {
		return world.Record{}, ErrNotMember
	}
	if record.Status != world.StatusActive {
		return world.Record{}, ErrNotActive
	}
	return record, nil
}

// SyncRevisions records the durable delta journal position. The journal is
// written before this manifest update; if the process crashes between them,
// ReclaimActive calls this again after reopening the journal and catches up.
func (m *Manager) SyncRevisions(worldID string, latest, checkpoint uint64) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var synced world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if latest < record.LatestRevision {
			return fmt.Errorf("%w: journal revision %d is behind manifest %d",
				world.ErrInvalidRecord, latest, record.LatestRevision)
		}
		if checkpoint < record.CheckpointRevision {
			checkpoint = record.CheckpointRevision
		}
		if latest == record.LatestRevision && checkpoint == record.CheckpointRevision {
			synced = *record
			return nil
		}
		if err := record.SetRevision(checkpoint, latest, m.now()); err != nil {
			return err
		}
		synced = *record
		return nil
	})
	return synced, err
}

// ReclaimActive adopts an ACTIVE marker left by a previous server process.
// The caller must have verified that this process has no live runtime room
// for the world. It makes the first reconnecting member the new coordinator
// instead of leaving the durable marker owned by an offline server.
func (m *Manager) ReclaimActive(actor identity.ID, worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	var reclaimed world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if !record.IsMember(actor) {
			return ErrNotMember
		}
		if record.Status != world.StatusActive {
			return ErrNotActive
		}
		record.Coordinator = actor
		record.LastPlayedAt = m.now().UTC()
		record.UpdatedAt = m.now().UTC()
		if err := record.Validate(); err != nil {
			return err
		}
		reclaimed = *record
		return nil
	})
	return reclaimed, err
}

// TransferCoordinator hands the live ACTIVE responsibility to another member.
// The server checkpoints and advances the simulation epoch before calling it.
func (m *Manager) TransferCoordinator(
	from, to identity.ID, worldID string,
) (world.Record, error) {
	if !from.Valid() || !to.Valid() || from == to {
		return world.Record{}, ErrInvalidInput
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	var transferred world.Record
	_, err := m.store.Update(worldID, func(record *world.Record) error {
		if record.Status != world.StatusActive {
			return ErrNotActive
		}
		if record.Coordinator != from {
			return ErrNotCoordinator
		}
		if !record.IsMember(to) {
			return ErrNotMember
		}
		now := m.now().UTC()
		record.Coordinator = to
		record.LastPlayedAt = now
		record.UpdatedAt = now
		if err := record.Validate(); err != nil {
			return err
		}
		transferred = *record
		return nil
	})
	return transferred, err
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

// SuspendIfActive is the idempotent cleanup used when a live runtime room
// disappears. A room teardown after an explicit Close or coordinator
// disconnect must not turn successful shutdown into an error.
func (m *Manager) SuspendIfActive(worldID string) (world.Record, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	record, err := m.store.Get(worldID)
	if err != nil {
		return world.Record{}, err
	}
	if record.Status != world.StatusActive {
		return record, nil
	}
	var suspended world.Record
	_, err = m.store.Update(worldID, func(current *world.Record) error {
		if err := current.Suspend(m.now()); err != nil {
			return err
		}
		suspended = *current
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
