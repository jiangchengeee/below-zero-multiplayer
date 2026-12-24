// Package worldlease provides short-lived, in-memory operation leases for
// mutable world entities. Leases arbitrate concurrent editors; durable world
// state still belongs to worlddelta.
package worldlease

import (
	"errors"
	"sort"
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
	Kind      Kind        `json:"kind"`
	ExpiresAt time.Time   `json:"expires_at"`
}

type Registry struct {
	mu     sync.Mutex
	now    func() time.Time
	leases map[string]map[identity.ID]Lease
}

func New() *Registry {
	return &Registry{
		now:    time.Now,
		leases: make(map[string]map[identity.ID]Lease),
	}
}

// Acquire grants or renews the single editor lease for an entity. Transient is
// intended for short container/take actions; Exclusive covers long operations
// such as building or driving.
func (r *Registry) Acquire(
	entity string, holder identity.ID, kind Kind, ttl time.Duration,
) (Lease, error) {
	if entity == "" || len(entity) > 1024 || !holder.Valid() ||
		(kind != Transient && kind != Exclusive) || ttl < MinTTL || ttl > MaxTTL {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	active := r.pruneEntityLocked(entity, now)
	if current, exists := active[holder]; exists {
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
		Entity: entity, Holder: holder, Kind: kind, ExpiresAt: now.Add(ttl),
	}
	active[holder] = lease
	r.leases[entity] = active
	return lease, nil
}

func (r *Registry) Renew(
	entity string, holder identity.ID, ttl time.Duration,
) (Lease, error) {
	if ttl < MinTTL || ttl > MaxTTL {
		return Lease{}, ErrInvalid
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	now := r.now()
	active := r.pruneEntityLocked(entity, now)
	lease, exists := active[holder]
	if !exists {
		return Lease{}, ErrNoLease
	}
	lease.ExpiresAt = now.Add(ttl)
	active[holder] = lease
	return lease, nil
}

// Authorize verifies that holder may mutate entity through a current lease.
func (r *Registry) Authorize(entity string, holder identity.ID) error {
	r.mu.Lock()
	defer r.mu.Unlock()
	active := r.pruneEntityLocked(entity, r.now())
	if _, exists := active[holder]; !exists {
		return ErrNoLease
	}
	return nil
}

func (r *Registry) Release(entity string, holder identity.ID) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	active := r.pruneEntityLocked(entity, r.now())
	if _, exists := active[holder]; !exists {
		return false
	}
	delete(active, holder)
	if len(active) == 0 {
		delete(r.leases, entity)
	}
	return true
}

// ReleaseHolder removes every lease held by one player, for disconnect cleanup.
func (r *Registry) ReleaseHolder(holder identity.ID) int {
	r.mu.Lock()
	defer r.mu.Unlock()
	removed := 0
	for entity, active := range r.leases {
		if _, exists := active[holder]; exists {
			delete(active, holder)
			removed++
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
