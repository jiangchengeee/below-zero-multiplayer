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

	if _, err := registry.Acquire("container:box", first, Transient, 10*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire("container:box", second, Transient, 10*time.Second); !errors.Is(err, ErrBusy) {
		t.Fatalf("second holder error = %v", err)
	}
	if _, err := registry.Acquire("container:box", first, Exclusive, 10*time.Second); err != nil {
		t.Fatalf("upgrade = %v", err)
	}
	if _, err := registry.Acquire("container:box", second, Transient, 10*time.Second); !errors.Is(err, ErrBusy) {
		t.Fatalf("exclusive conflict error = %v", err)
	}
}

func TestAuthorizationAndExpiry(t *testing.T) {
	registry := New()
	now := time.Unix(1000, 0)
	registry.now = func() time.Time { return now }
	holder := leaseActor(t, "expiry")

	if _, err := registry.Acquire("base:one", holder, Exclusive, time.Second); err != nil {
		t.Fatal(err)
	}
	if err := registry.Authorize("base:one", holder); err != nil {
		t.Fatal(err)
	}
	now = now.Add(time.Second)
	if err := registry.Authorize("base:one", holder); !errors.Is(err, ErrNoLease) {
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
			_, err := registry.Acquire("ghost:one", holder, Exclusive, 30*time.Second)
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

func TestReleaseHolderClearsAllEntities(t *testing.T) {
	registry := New()
	holder := leaseActor(t, "release-holder")
	if _, err := registry.Acquire("one", holder, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire("two", holder, Exclusive, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if removed := registry.ReleaseHolder(holder); removed != 2 {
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
		Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire("world-b\x00container:one", holder,
		Transient, 30*time.Second); err != nil {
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
