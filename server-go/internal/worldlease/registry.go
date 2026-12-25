// Package worldlease provides short-lived, in-memory operation leases for
// mutable world entities. Leases arbitrate concurrent editors; durable world
// state still belongs to worlddelta.
package worldlease

import (
	"errors"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
)

type Kind string

const (
	Transient Kind = "transient"
	Exclusive Kind = "exclusive"
)

const (
	MinTTL = time.Second
	MaxTTL = 2 * time.Minute
)

var (
	ErrBusy       = errors.New("entity is leased by another player")
	ErrNoLease    = errors.New("player does not own this entity lease")
	ErrInvalid    = errors.New("invalid lease request")
	ErrKindChange = errors.New("release the lease before changing its kind")
)

type Lease struct {
	Entity    string      `json:"entity"`
	Holder    identity.ID `json:"holder"`
	PlayerID  int         `json:"player_id"`
	Kind      Kind        `json:"kind"`
	ExpiresAt time.Time   `json:"expires_at"`
}

type Registry struct {
	mu       sync.Mutex
	now      func() time.Time
	leases   map[string]map[identity.ID]Lease
	highSeen map[string]map[identity.ID]int
}

func New() *Registry {
	return &Registry{
		now:      time.Now,
		leases:   make(map[string]map[identity.ID]Lease),
		highSeen: make(map[string]map[identity.ID]int),
	}
}

// Acquire grants or renews the single editor lease for an entity. Transient is
// intended for short container/take actions; Exclusive covers long operations
// such as building or driving.
func (r *Registry) Acquire(
	entity string, holder identity.ID, playerID int, kind Kind, ttl time.Duration,
) (Lease, error) {
	if entity == "" || len(entity) > 1024 || !holder.Valid() || playerID <= 0 ||
		(kind != Transient && kind != Exclusive) || ttl < MinTTL || ttl > MaxTTL {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	if playerID < r.highSeenLocked(entity, holder) {
		return Lease{}, ErrNoLease
	}
	active := r.pruneEntityLocked(entity, now)
	if current, exists := active[holder]; exists {
		if playerID < current.PlayerID {
			return Lease{}, ErrNoLease
		}
		if kind == Exclusive && current.Kind == Transient {
			for other := range active {
				if other != holder {
					return Lease{}, ErrBusy
				}
			}
		} else if kind != current.Kind {
			return Lease{}, ErrKindChange
		}
	}
	for other := range active {
		if other == holder {
			continue
		}
		return Lease{}, ErrBusy
	}
	lease := Lease{
		Entity: entity, Holder: holder, PlayerID: playerID,
		Kind: kind, ExpiresAt: now.Add(ttl),
	}
	active[holder] = lease
	r.leases[entity] = active
	r.rememberPlayerLocked(entity, holder, playerID)
	return lease, nil
}

func (r *Registry) Renew(
	entity string, holder identity.ID, playerID int, ttl time.Duration,
) (Lease, error) {
	if playerID <= 0 || ttl < MinTTL || ttl > MaxTTL {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	active := r.pruneEntityLocked(entity, now)
	lease, exists := active[holder]
	if !exists || lease.PlayerID != playerID {
		return Lease{}, ErrNoLease
	}
	lease.ExpiresAt = now.Add(ttl)
	active[holder] = lease
	return lease, nil
}

// Authorize verifies that holder may mutate entity through a current lease.
func (r *Registry) Authorize(entity string, holder identity.ID, playerID int) error {
	r.mu.Lock()
	defer r.mu.Unlock()
	active := r.pruneEntityLocked(entity, r.now())
	lease, exists := active[holder]
	if !exists || lease.PlayerID != playerID {
		return ErrNoLease
	}
	return nil
}

func (r *Registry) Release(entity string, holder identity.ID, playerID int) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	active := r.pruneEntityLocked(entity, r.now())
	lease, exists := active[holder]
	if !exists || lease.PlayerID != playerID {
		return false
	}
	delete(active, holder)
	if len(active) == 0 {
		delete(r.leases, entity)
	}
	return true
}

// ReleaseHolderScope removes one connection's leases inside a World scope.
// Stale disconnect cleanup therefore cannot revoke a reconnected player.
func (r *Registry) ReleaseHolderScope(
	prefix string, holder identity.ID, playerID int,
) int {
	if prefix == "" || !holder.Valid() || playerID <= 0 {
		return 0
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.releaseWhereLocked(func(entity string, lease Lease) bool {
		return strings.HasPrefix(entity, prefix) &&
			lease.Holder == holder && lease.PlayerID == playerID
	})
}

// ReleaseIdentityScope is the administrative cleanup used by kick and
// read-only downgrade. It revokes every connection of one identity in a
// single World without touching other Worlds.
func (r *Registry) ReleaseIdentityScope(prefix string, holder identity.ID) int {
	if prefix == "" || !holder.Valid() {
		return 0
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	return r.releaseWhereLocked(func(entity string, lease Lease) bool {
		return strings.HasPrefix(entity, prefix) && lease.Holder == holder
	})
}

func (r *Registry) releaseWhereLocked(match func(string, Lease) bool) int {
	removed := 0
	for entity, active := range r.leases {
		for holder, lease := range active {
			if match(entity, lease) {
				delete(active, holder)
				removed++
			}
		}
		if len(active) == 0 {
			delete(r.leases, entity)
		}
	}
	return removed
}

// ReleaseScope clears every lease under an ownership prefix such as one world
// ID. Runtime shutdown uses it so no stale lease survives into the next epoch.
func (r *Registry) ReleaseScope(prefix string) int {
	if prefix == "" {
		return 0
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	removed := 0
	for entity, active := range r.leases {
		if len(entity) < len(prefix) || entity[:len(prefix)] != prefix {
			continue
		}
		removed += len(active)
		delete(r.leases, entity)
	}
	for entity := range r.highSeen {
		if len(entity) >= len(prefix) && entity[:len(prefix)] == prefix {
			delete(r.highSeen, entity)
		}
	}
	return removed
}

func (r *Registry) Prune() int {
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	removed := 0
	for entity := range r.leases {
		before := len(r.leases[entity])
		active := r.pruneEntityLocked(entity, now)
		removed += before - len(active)
	}
	return removed
}

func (r *Registry) List() []Lease {
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	result := make([]Lease, 0)
	for entity := range r.leases {
		for _, lease := range r.pruneEntityLocked(entity, now) {
			result = append(result, lease)
		}
	}
	sort.Slice(result, func(i, j int) bool {
		if result[i].Entity == result[j].Entity {
			return result[i].Holder < result[j].Holder
		}
		return result[i].Entity < result[j].Entity
	})
	return result
}

func (r *Registry) pruneEntityLocked(entity string, now time.Time) map[identity.ID]Lease {
	active := r.leases[entity]
	for holder, lease := range active {
		if !lease.ExpiresAt.After(now) {
			delete(active, holder)
		}
	}
	if len(active) == 0 {
		delete(r.leases, entity)
		return make(map[identity.ID]Lease)
	}
	return active
}

func (r *Registry) highSeenLocked(entity string, holder identity.ID) int {
	return r.highSeen[entity][holder]
}

func (r *Registry) rememberPlayerLocked(
	entity string, holder identity.ID, playerID int,
) {
	seen := r.highSeen[entity]
	if seen == nil {
		seen = make(map[identity.ID]int)
		r.highSeen[entity] = seen
	}
	if playerID > seen[holder] {
		seen[holder] = playerID
	}
}
