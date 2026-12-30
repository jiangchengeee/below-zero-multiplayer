package worldlease

import (
	"errors"
	"sync"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
)

func leaseActor(t *testing.T, seed string) identity.ID {
	t.Helper()
	id, err := identity.Development(seed)
	if err != nil {
		t.Fatal(err)
	}
	return id
}

func TestSingleEditorLeaseAndKindUpgrade(t *testing.T) {
	registry := New()
	now := time.Unix(1000, 0)
	registry.now = func() time.Time { return now }
	first := leaseActor(t, "first")
	second := leaseActor(t, "second")

	if _, err := registry.Acquire("container:box", first, 1, Transient, 10*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire("container:box", second, 2, Transient, 10*time.Second); !errors.Is(err, ErrBusy) {
		t.Fatalf("second holder error = %v", err)
	}
	if _, err := registry.Acquire("container:box", first, 1, Exclusive, 10*time.Second); err != nil {
		t.Fatalf("upgrade = %v", err)
	}
	if _, err := registry.Acquire("container:box", second, 2, Transient, 10*time.Second); !errors.Is(err, ErrBusy) {
		t.Fatalf("exclusive conflict error = %v", err)
	}
}

func TestAuthorizationAndExpiry(t *testing.T) {
	registry := New()
	now := time.Unix(1000, 0)
	registry.now = func() time.Time { return now }
	holder := leaseActor(t, "expiry")

	if _, err := registry.Acquire("base:one", holder, 1, Exclusive, time.Second); err != nil {
		t.Fatal(err)
	}
	if err := registry.Authorize("base:one", holder, 1); err != nil {
		t.Fatal(err)
	}
	now = now.Add(time.Second)
	if err := registry.Authorize("base:one", holder, 1); !errors.Is(err, ErrNoLease) {
		t.Fatalf("expired authorization error = %v", err)
	}
	if len(registry.List()) != 0 {
		t.Fatal("expired lease remained visible")
	}
}

func TestConcurrentAcquireHasSingleExclusiveWinner(t *testing.T) {
	registry := New()
	const contenders = 32
	var wait sync.WaitGroup
	results := make(chan error, contenders)
	for i := 0; i < contenders; i++ {
		wait.Add(1)
		go func(index int) {
			defer wait.Done()
			holder, _ := identity.Development("contender-" + string(rune('A'+index)))
			_, err := registry.Acquire("ghost:one", holder, index+1, Exclusive, 30*time.Second)
			results <- err
		}(i)
	}
	wait.Wait()
	close(results)
	winners := 0
	for err := range results {
		if err == nil {
			winners++
		} else if !errors.Is(err, ErrBusy) {
			t.Fatalf("unexpected acquire error = %v", err)
		}
	}
	if winners != 1 {
		t.Fatalf("exclusive winners = %d", winners)
	}
}

func TestReleaseIdentityScopeClearsAllEntities(t *testing.T) {
	registry := New()
	holder := leaseActor(t, "release-holder")
	if _, err := registry.Acquire("world\x00one", holder, 1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire("world\x00two", holder, 2, Exclusive, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if removed := registry.ReleaseIdentityScope("world\x00", holder); removed != 2 {
		t.Fatalf("removed = %d", removed)
	}
	if len(registry.List()) != 0 {
		t.Fatal("leases remained after holder release")
	}
}

func TestReleaseScopeDoesNotTouchOtherWorlds(t *testing.T) {
	registry := New()
	holder := leaseActor(t, "scope")
	if _, err := registry.Acquire("world-a\x00container:one", holder,
		1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire("world-b\x00container:one", holder,
		1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if removed := registry.ReleaseScope("world-a\x00"); removed != 1 {
		t.Fatalf("removed = %d", removed)
	}
	leases := registry.List()
	if len(leases) != 1 || leases[0].Entity != "world-b\x00container:one" {
		t.Fatalf("leases after scope release = %#v", leases)
	}
}

func TestStaleConnectionCannotOperateReconnectedLease(t *testing.T) {
	registry := New()
	holder := leaseActor(t, "reconnect")
	if _, err := registry.Acquire("world\x00container:box", holder,
		1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	next, err := registry.Acquire("world\x00container:box", holder,
		2, Transient, 30*time.Second)
	if err != nil || next.PlayerID != 2 {
		t.Fatalf("reconnected acquire = %#v, %v", next, err)
	}
	if err := registry.Authorize("world\x00container:box", holder, 1); !errors.Is(err, ErrNoLease) {
		t.Fatalf("stale authorize = %v", err)
	}
	if _, err := registry.Renew("world\x00container:box", holder, 1, 30*time.Second); !errors.Is(err, ErrNoLease) {
		t.Fatalf("stale renew = %v", err)
	}
	if registry.Release("world\x00container:box", holder, 1) {
		t.Fatal("stale connection released the reconnected lease")
	}
	if err := registry.Authorize("world\x00container:box", holder, 2); err != nil {
		t.Fatalf("current authorize = %v", err)
	}
	if _, err := registry.Acquire("world\x00container:box", holder,
		1, Transient, 30*time.Second); !errors.Is(err, ErrNoLease) {
		t.Fatalf("stale reacquire = %v", err)
	}
	if !registry.Release("world\x00container:box", holder, 2) {
		t.Fatal("current connection could not release")
	}
	if _, err := registry.Acquire("world\x00container:box", holder,
		1, Transient, 30*time.Second); !errors.Is(err, ErrNoLease) {
		t.Fatalf("stale reacquire after release = %v", err)
	}
}

func TestReleaseHolderScopeIsWorldAndConnectionScoped(t *testing.T) {
	registry := New()
	holder := leaseActor(t, "scoped-release")
	if _, err := registry.Acquire("world-a\x00container:one", holder,
		1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire("world-b\x00container:one", holder,
		1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if removed := registry.ReleaseHolderScope("world-a\x00", holder, 99); removed != 0 {
		t.Fatalf("wrong player removed leases = %d", removed)
	}
	if removed := registry.ReleaseHolderScope("world-a\x00", holder, 1); removed != 1 {
		t.Fatalf("world scope removed = %d", removed)
	}
	if err := registry.Authorize("world-b\x00container:one", holder, 1); err != nil {
		t.Fatalf("other world lease was removed: %v", err)
	}
}

func TestBatterySourceChecksSessionAndExpiry(t *testing.T) {
	registry := New()
	now := time.Unix(1000, 0)
	registry.now = func() time.Time { return now }
	holder, other := leaseActor(t, "holder"), leaseActor(t, "other")
	const source = "energy:tool"
	if _, err := registry.Acquire(source, holder, 1, Exclusive, MinTTL); err != nil {
		t.Fatal(err)
	}
	if err := registry.CheckSource(source, holder, 1); err != nil {
		t.Fatal(err)
	}
	if err := registry.CheckSource(source, holder, 2); !errors.Is(err, ErrBusy) {
		t.Fatalf("different session with same identity: %v", err)
	}
	if err := registry.CheckSource(source, other, 1); !errors.Is(err, ErrBusy) {
		t.Fatalf("different identity with same player number: %v", err)
	}
	now = now.Add(MinTTL)
	if err := registry.CheckSource(source, other, 2); err != nil {
		t.Fatalf("expired source still blocked: %v", err)
	}
}

func TestPendingGrantRequiresMatchingCompletion(t *testing.T) {
	r := New()
	now := time.Unix(1000, 0)
	r.now = func() time.Time { return now }
	a, b := leaseActor(t, "first"), leaseActor(t, "second")
	const key = "container:source"
	acquire := func(holder identity.ID, pid int, req string) *PendingGrant {
		t.Helper()
		if _, err := r.AcquireRequest(key, holder, pid, Transient, MinTTL, req); err != nil {
			t.Fatal(err)
		}
		grant := r.TrackPending(key, holder, pid)
		if grant == nil {
			t.Fatal("no grant for accepted operation")
		}
		return grant
	}
	expired := acquire(a, 1, "expired")
	now = now.Add(MinTTL)
	g := acquire(a, 1, "current")
	if r.ReleaseRequest(key, a, 1, "expired") || r.AuthorizePending(key, a, 1, expired) == nil {
		t.Fatal("expired request reused a newer grant")
	}
	if !r.ReleaseRequest(key, a, 1, "current") || r.AuthorizePending(key, a, 1, g) != nil {
		t.Fatal("ordered release lost pending write")
	}
	if r.Authorize(key, a, 1) == nil || r.AuthorizePending("container:other", a, 1, g) == nil || r.AuthorizePending(key, b, 1, g) == nil || r.AuthorizePending(key, a, 2, g) == nil {
		t.Fatal("completion leaked authority")
	}
	acquire(b, 2, "other")
	if !errors.Is(r.AuthorizePending(key, a, 1, g), ErrBusy) {
		t.Fatal("overwrote another editor")
	}
	r.Release(key, b, 2)
	acquire(a, 3, "reconnect")
	r.Release(key, a, 3)
	if r.AuthorizePending(key, a, 1, g) == nil {
		t.Fatal("superseded session replayed")
	}
}
