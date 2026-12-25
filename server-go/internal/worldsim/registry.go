// Package worldsim arbitrates which connected player currently runs a
// creature's native Unity AI. It is intentionally separate from worldlease:
// a resource lease authorizes an edit, while a simulation lease authorizes
// the repeated AI result stream for one entity.
package worldsim

import (
	"errors"
	"sort"
	"sync"
	"time"
)

type Kind string

const (
	Transient Kind = "transient"
	Exclusive Kind = "exclusive"
)

const (
	MinTTL = time.Second
	MaxTTL = 30 * time.Second
)

var (
	ErrBusy    = errors.New("entity is simulated by another player")
	ErrNoOwner = errors.New("player does not own this simulation")
	ErrInvalid = errors.New("invalid simulation request")
)

type Lease struct {
	Entity    string
	Holder    string
	PlayerID  int
	Kind      Kind
	Epoch     uint64
	ExpiresAt time.Time
}

type Registry struct {
	mu     sync.Mutex
	now    func() time.Time
	leases map[string]Lease
}

func New() *Registry {
	return &Registry{
		now:    time.Now,
		leases: make(map[string]Lease),
	}
}

func (r *Registry) Acquire(
	entity, holder string, playerID int, kind Kind, ttl time.Duration,
) (Lease, error) {
	if entity == "" || holder == "" || playerID <= 0 ||
		(kind != Transient && kind != Exclusive) || ttl < MinTTL || ttl > MaxTTL {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	current, exists := r.leases[entity]
	if exists && !current.ExpiresAt.After(now) {
		delete(r.leases, entity)
		exists = false
	}
	if exists && current.Holder != holder {
		return Lease{}, ErrBusy
	}
	epoch := uint64(1)
	if exists {
		epoch = current.Epoch + 1
	}
	lease := Lease{
		Entity: entity, Holder: holder, PlayerID: playerID,
		Kind: kind, Epoch: epoch, ExpiresAt: now.Add(ttl),
	}
	r.leases[entity] = lease
	return lease, nil
}

// AcquireExclusive is reserved for interactive machine ownership changes.
// A player starting a craft may take the machine away from an idle simulator
// so two clients never advance and complete the same recipe.
func (r *Registry) AcquireExclusive(
	entity, holder string, playerID int, ttl time.Duration,
) (Lease, error) {
	if entity == "" || holder == "" || playerID <= 0 ||
		ttl < MinTTL || ttl > MaxTTL {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	current, exists := r.leases[entity]
	if exists && !current.ExpiresAt.After(now) {
		exists = false
	}
	epoch := uint64(1)
	if exists {
		epoch = current.Epoch + 1
	}
	lease := Lease{
		Entity: entity, Holder: holder, PlayerID: playerID,
		Kind: Exclusive, Epoch: epoch, ExpiresAt: now.Add(ttl),
	}
	r.leases[entity] = lease
	return lease, nil
}

func (r *Registry) Renew(
	entity, holder string, ttl time.Duration,
) (Lease, error) {
	if entity == "" || holder == "" || ttl < MinTTL || ttl > MaxTTL {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	current, exists := r.leases[entity]
	if !exists || !current.ExpiresAt.After(now) || current.Holder != holder {
		if exists && !current.ExpiresAt.After(now) {
			delete(r.leases, entity)
		}
		return Lease{}, ErrNoOwner
	}
	current.Epoch++
	current.ExpiresAt = now.Add(ttl)
	r.leases[entity] = current
	return current, nil
}

func (r *Registry) Authorize(entity, holder string) error {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	current, exists := r.leases[entity]
	if !exists || current.Holder != holder {
		return ErrNoOwner
	}
	return nil
}

func (r *Registry) Get(entity string) (Lease, bool) {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	lease, ok := r.leases[entity]
	return lease, ok
}

func (r *Registry) Release(entity, holder string) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	current, ok := r.leases[entity]
	if !ok || current.Holder != holder {
		return false
	}
	delete(r.leases, entity)
	return true
}

func (r *Registry) ReleaseHolder(worldPrefix, holder string) []string {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	released := make([]string, 0)
	for entity, current := range r.leases {
		if !stringsHasPrefix(entity, worldPrefix) || current.Holder != holder {
			continue
		}
		delete(r.leases, entity)
		released = append(released, entity)
	}
	sort.Strings(released)
	return released
}

func (r *Registry) ReleaseScope(prefix string) int {
	r.mu.Lock()
	defer r.mu.Unlock()
	removed := 0
	for entity := range r.leases {
		if stringsHasPrefix(entity, prefix) {
			delete(r.leases, entity)
			removed++
		}
	}
	return removed
}

func (r *Registry) Prune() int {
	r.mu.Lock()
	defer r.mu.Unlock()
	removed := 0
	now := r.now()
	for entity, lease := range r.leases {
		if !lease.ExpiresAt.After(now) {
			delete(r.leases, entity)
			removed++
		}
	}
	return removed
}

func (r *Registry) List() []Lease {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	result := make([]Lease, 0, len(r.leases))
	for _, lease := range r.leases {
		result = append(result, lease)
	}
	sort.Slice(result, func(i, j int) bool { return result[i].Entity < result[j].Entity })
	return result
}

func (r *Registry) pruneLocked(now time.Time) {
	for entity, lease := range r.leases {
		if !lease.ExpiresAt.After(now) {
			delete(r.leases, entity)
		}
	}
}

// Kept local to avoid bringing strings into the dependency surface of the
// registry's timestamp logic.
func stringsHasPrefix(value, prefix string) bool {
	return len(prefix) <= len(value) && value[:len(prefix)] == prefix
}
