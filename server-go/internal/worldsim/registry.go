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
	ErrBusy       = errors.New("entity is simulated by another player")
	ErrNoOwner    = errors.New("player does not own this simulation")
	ErrInvalid    = errors.New("invalid simulation request")
	ErrKindChange = errors.New("exclusive simulation cannot be downgraded")
)

type Lease struct {
	Entity    string
	Holder    string
	PlayerID  int
	Kind      Kind
	Epoch     uint64
	ExpiresAt time.Time
	Sticky    bool
}

type Registry struct {
	mu       sync.Mutex
	now      func() time.Time
	leases   map[string]Lease
	epochs   map[string]uint64
	highSeen map[string]map[string]int
}

func New() *Registry {
	return &Registry{
		now:      time.Now,
		leases:   make(map[string]Lease),
		epochs:   make(map[string]uint64),
		highSeen: make(map[string]map[string]int),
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
	if playerID < r.highSeenLocked(entity, holder) {
		return Lease{}, ErrNoOwner
	}
	now := r.now()
	current, exists := r.leases[entity]
	if exists && !leaseActive(current, now) {
		delete(r.leases, entity)
		exists = false
	}
	if exists && current.Holder != holder {
		return Lease{}, ErrBusy
	}
	if exists && current.Kind == Exclusive && kind == Transient {
		return Lease{}, ErrKindChange
	}
	epoch := r.nextEpochLocked(entity)
	lease := Lease{
		Entity: entity, Holder: holder, PlayerID: playerID,
		Kind: kind, Epoch: epoch, ExpiresAt: now.Add(ttl),
	}
	r.leases[entity] = lease
	r.rememberPlayerLocked(entity, holder, playerID)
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
	if playerID < r.highSeenLocked(entity, holder) {
		return Lease{}, ErrNoOwner
	}
	now := r.now()
	current, exists := r.leases[entity]
	if exists && !leaseActive(current, now) {
		exists = false
	}
	epoch := r.nextEpochLocked(entity)
	lease := Lease{
		Entity: entity, Holder: holder, PlayerID: playerID,
		Kind: Exclusive, Epoch: epoch, ExpiresAt: now.Add(ttl),
	}
	r.leases[entity] = lease
	r.rememberPlayerLocked(entity, holder, playerID)
	return lease, nil
}

// AcquireSticky gives an interactive driver ownership until an explicit
// release, disconnect or server cleanup. Unlike transient AI/vehicle
// simulation leases, it must survive a paused or backgrounded client.
func (r *Registry) AcquireSticky(
	entity, holder string, playerID int,
) (Lease, error) {
	if entity == "" || holder == "" || playerID <= 0 {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	if playerID < r.highSeenLocked(entity, holder) {
		return Lease{}, ErrNoOwner
	}
	now := r.now()
	current, exists := r.leases[entity]
	if exists && !leaseActive(current, now) {
		delete(r.leases, entity)
		exists = false
	}
	if exists && current.Holder != holder {
		return Lease{}, ErrBusy
	}
	epoch := r.nextEpochLocked(entity)
	lease := Lease{
		Entity: entity, Holder: holder, PlayerID: playerID,
		Kind: Exclusive, Epoch: epoch, Sticky: true,
	}
	r.leases[entity] = lease
	r.rememberPlayerLocked(entity, holder, playerID)
	return lease, nil
}

func (r *Registry) Renew(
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
	if !exists || !leaseActive(current, now) ||
		current.Holder != holder || current.PlayerID != playerID {
		if exists && !leaseActive(current, now) {
			delete(r.leases, entity)
		}
		return Lease{}, ErrNoOwner
	}
	current.Epoch = r.nextEpochLocked(entity)
	if !current.Sticky {
		current.ExpiresAt = now.Add(ttl)
	}
	r.leases[entity] = current
	return current, nil
}

func (r *Registry) Authorize(entity, holder string, playerID int) error {
	current, exists := r.Get(entity)
	if !exists || current.Holder != holder || current.PlayerID != playerID {
		return ErrNoOwner
	}
	return nil
}

func (r *Registry) Get(entity string) (Lease, bool) {
	r.mu.Lock()
	defer r.mu.Unlock()
	lease, ok := r.leases[entity]
	if ok && !leaseActive(lease, r.now()) {
		delete(r.leases, entity)
		return Lease{}, false
	}
	return lease, ok
}

func (r *Registry) Release(entity, holder string, playerID int) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	current, ok := r.leases[entity]
	if !ok || current.Holder != holder || current.PlayerID != playerID {
		return false
	}
	delete(r.leases, entity)
	return true
}

func (r *Registry) ReleaseHolder(
	worldPrefix, holder string, playerID int,
) []string {
	if worldPrefix == "" || holder == "" || playerID <= 0 {
		return nil
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	return r.releaseWhereLocked(func(entity string, current Lease) bool {
		return stringsHasPrefix(entity, worldPrefix) &&
			current.Holder == holder && current.PlayerID == playerID
	})
}

// ReleaseIdentityScope is the administrative cleanup for kick and read-only
// downgrade. It removes every connection's simulation ownership for one
// identity in a single World.
func (r *Registry) ReleaseIdentityScope(worldPrefix, holder string) []string {
	if worldPrefix == "" || holder == "" {
		return nil
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	r.pruneLocked(r.now())
	return r.releaseWhereLocked(func(entity string, current Lease) bool {
		return stringsHasPrefix(entity, worldPrefix) && current.Holder == holder
	})
}

func (r *Registry) releaseWhereLocked(match func(string, Lease) bool) []string {
	var released []string
	for entity, current := range r.leases {
		if !match(entity, current) {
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
	for entity := range r.highSeen {
		if stringsHasPrefix(entity, prefix) {
			delete(r.highSeen, entity)
		}
	}
	for entity := range r.epochs {
		if stringsHasPrefix(entity, prefix) {
			delete(r.epochs, entity)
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
		if !leaseActive(lease, now) {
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
		if !leaseActive(lease, now) {
			delete(r.leases, entity)
		}
	}
}

func leaseActive(lease Lease, now time.Time) bool {
	return lease.Sticky || lease.ExpiresAt.After(now)
}

func (r *Registry) nextEpochLocked(entity string) uint64 {
	r.epochs[entity]++
	return r.epochs[entity]
}

func (r *Registry) highSeenLocked(entity, holder string) int {
	return r.highSeen[entity][holder]
}

func (r *Registry) rememberPlayerLocked(entity, holder string, playerID int) {
	seen := r.highSeen[entity]
	if seen == nil {
		seen = make(map[string]int)
		r.highSeen[entity] = seen
	}
	if playerID > seen[holder] {
		seen[holder] = playerID
	}
}

// Kept local to avoid bringing strings into the dependency surface of the
// registry's timestamp logic.
func stringsHasPrefix(value, prefix string) bool {
	return len(prefix) <= len(value) && value[:len(prefix)] == prefix
}
