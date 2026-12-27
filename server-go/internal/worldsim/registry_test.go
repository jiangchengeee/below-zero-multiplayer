package worldsim

import (
	"errors"
	"fmt"
	"math/rand"
	"sort"
	"sync"
	"testing"
	"time"
)

func TestAcquireRenewReleaseAndEpoch(t *testing.T) {
	registry := New()
	now := time.Unix(100, 0)
	registry.now = func() time.Time { return now }
	lease, err := registry.Acquire("world\x00creature-1", "player-a", 1, Transient, 3*time.Second)
	if err != nil || lease.Epoch != 1 {
		t.Fatalf("acquire = %#v, %v", lease, err)
	}
	if _, err := registry.Acquire("world\x00creature-1", "player-b", 2, Transient, 3*time.Second); !errors.Is(err, ErrBusy) {
		t.Fatalf("busy error = %v", err)
	}
	renewed, err := registry.Renew(
		"world\x00creature-1", "player-a", 1, 3*time.Second)
	if err != nil || renewed.Epoch != 2 {
		t.Fatalf("renew = %#v, %v", renewed, err)
	}
	if err := registry.Authorize("world\x00creature-1", "player-a", 1); err != nil {
		t.Fatal(err)
	}
	if err := registry.Authorize(
		"world\x00creature-1", "player-b", 2); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("authorize error = %v", err)
	}
	if !registry.Release("world\x00creature-1", "player-a", 1) {
		t.Fatal("release did not remove owner")
	}
	if _, ok := registry.Get("world\x00creature-1"); ok {
		t.Fatal("released entity still owned")
	}
}

func TestExpiryReleasesForNewSimulator(t *testing.T) {
	registry := New()
	now := time.Unix(100, 0)
	registry.now = func() time.Time { return now }
	if _, err := registry.Acquire("world\x00creature-1", "a", 1, Transient, time.Second); err != nil {
		t.Fatal(err)
	}
	now = now.Add(2 * time.Second)
	if _, err := registry.Acquire("world\x00creature-1", "b", 2, Transient, time.Second); err != nil {
		t.Fatalf("expired lease blocked new owner: %v", err)
	}
}

func TestStickyVehicleOwnershipSurvivesPauseUntilRelease(t *testing.T) {
	registry := New()
	now := time.Unix(100, 0)
	registry.now = func() time.Time { return now }
	key := "world\x00vehicle:truck-1"
	first, err := registry.AcquireSticky(key, "driver-a", 1)
	if err != nil || !first.Sticky || first.Kind != Exclusive {
		t.Fatalf("sticky acquire = %#v, %v", first, err)
	}

	// A backgrounded Unity client stops renewing. Its exclusive driver lock
	// must still reject every other client until explicit cleanup.
	now = now.Add(24 * time.Hour)
	if _, err := registry.AcquireSticky(key, "driver-b", 2); !errors.Is(err, ErrBusy) {
		t.Fatalf("sticky owner was stolen after pause: %v", err)
	}
	if _, err := registry.Acquire(
		key, "driver-b", 2, Transient, 12*time.Second,
	); !errors.Is(err, ErrBusy) {
		t.Fatalf("sticky owner accepted transient observer: %v", err)
	}
	if err := registry.Authorize(key, "driver-a", 1); err != nil {
		t.Fatalf("sticky owner did not authorize after pause: %v", err)
	}
	if !registry.Release(key, "driver-a", 1) {
		t.Fatal("explicit release did not remove sticky owner")
	}
	if _, err := registry.AcquireSticky(key, "driver-b", 2); err != nil {
		t.Fatalf("next driver could not acquire after release: %v", err)
	}
}

func TestPruneDoesNotDeleteStickyVehicleOwnership(t *testing.T) {
	registry := New()
	now := time.Unix(100, 0)
	registry.now = func() time.Time { return now }
	key := "world\x00vehicle:sticky-prune"
	if _, err := registry.AcquireSticky(key, "driver-a", 1); err != nil {
		t.Fatal(err)
	}
	now = now.Add(24 * time.Hour)
	if removed := registry.Prune(); removed != 0 {
		t.Fatalf("prune removed %d sticky leases", removed)
	}
	if _, ok := registry.Get(key); !ok {
		t.Fatal("sticky vehicle ownership disappeared during prune")
	}
}

func TestReleaseHolderOnlyTouchesOneWorld(t *testing.T) {
	registry := New()
	keyA := "world-a\x00creature-1"
	keyB := "world-b\x00creature-1"
	if _, err := registry.Acquire(keyA, "player-a", 1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.Acquire(keyB, "player-a", 1, Transient, 30*time.Second); err != nil {
		t.Fatal(err)
	}
	released := registry.ReleaseHolder("world-a\x00", "player-a", 1)
	if len(released) != 1 || released[0] != keyA {
		t.Fatalf("released = %v", released)
	}
	if _, ok := registry.Get(keyB); !ok {
		t.Fatal("scope release touched another world")
	}
}

func TestReleaseIdentityScopeRemovesEveryConnectionInOneWorld(t *testing.T) {
	registry := New()
	for _, test := range []struct {
		entity   string
		playerID int
	}{
		{"world-a\x00creature-1", 1},
		{"world-a\x00creature-2", 2},
		{"world-b\x00creature-1", 1},
	} {
		if _, err := registry.Acquire(
			test.entity, "player-a", test.playerID,
			Transient, 30*time.Second,
		); err != nil {
			t.Fatal(err)
		}
	}
	released := registry.ReleaseIdentityScope("world-a\x00", "player-a")
	if len(released) != 2 ||
		released[0] != "world-a\x00creature-1" ||
		released[1] != "world-a\x00creature-2" {
		t.Fatalf("released = %v", released)
	}
	if _, ok := registry.Get("world-b\x00creature-1"); !ok {
		t.Fatal("identity scope release touched another world")
	}
}

func TestExclusiveClaimPreemptsIdleMachineOwnerAndAdvancesEpoch(t *testing.T) {
	registry := New()
	now := time.Unix(100, 0)
	registry.now = func() time.Time { return now }
	first, err := registry.Acquire(
		"world\x00basemachine:fabricator:base:path",
		"player-a", 1, Transient, 12*time.Second)
	if err != nil {
		t.Fatal(err)
	}
	second, err := registry.AcquireExclusive(
		"world\x00basemachine:fabricator:base:path",
		"player-b", 2, 12*time.Second)
	if err != nil {
		t.Fatal(err)
	}
	if second.Epoch != first.Epoch+1 || second.Kind != Exclusive ||
		second.PlayerID != 2 {
		t.Fatalf("exclusive claim = %#v, first = %#v", second, first)
	}
	current, ok := registry.Get(second.Entity)
	if !ok || current.Holder != "player-b" {
		t.Fatalf("current owner = %#v, %v", current, ok)
	}
	if _, err := registry.Acquire(
		second.Entity, "player-b", 2, Transient, 12*time.Second,
	); !errors.Is(err, ErrKindChange) {
		t.Fatalf("exclusive downgrade error = %v", err)
	}
	renewed, err := registry.Renew(second.Entity, "player-b", 2, 8*time.Second)
	if err != nil || renewed.Kind != Exclusive || renewed.Epoch != second.Epoch+1 {
		t.Fatalf("exclusive renewal = %#v, %v", renewed, err)
	}
}

func TestExpiryBoundaryAndHighWaterEpoch(t *testing.T) {
	registry := New()
	now := time.Unix(200, 0)
	registry.now = func() time.Time { return now }
	entity := "world\x00creature-boundary"
	first, err := registry.Acquire(entity, "a", 1, Transient, time.Second)
	if err != nil || first.Epoch != 1 {
		t.Fatalf("first = %#v, %v", first, err)
	}
	now = now.Add(time.Second)
	if _, ok := registry.Get(entity); ok {
		t.Fatal("lease is still active at exact expiry")
	}
	if _, err := registry.Renew(entity, "a", 1, time.Second); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("renew at expiry = %v", err)
	}
	second, err := registry.Acquire(entity, "b", 2, Transient, time.Second)
	if err != nil || second.Epoch != first.Epoch+1 {
		t.Fatalf("reacquire after expiry = %#v, %v", second, err)
	}
	if !registry.Release(entity, "b", 2) {
		t.Fatal("release failed")
	}
	third, err := registry.Acquire(entity, "a", 1, Transient, time.Second)
	if err != nil || third.Epoch != second.Epoch+1 {
		t.Fatalf("epoch did not retain high-water mark: %#v, %v", third, err)
	}
}

func TestSameIdentityReconnectInvalidatesOldConnection(t *testing.T) {
	registry := New()
	now := time.Unix(300, 0)
	registry.now = func() time.Time { return now }
	entity := "world\x00creature-reconnect"
	first, err := registry.Acquire(entity, "same-identity", 10, Transient, 10*time.Second)
	if err != nil {
		t.Fatal(err)
	}
	second, err := registry.Acquire(entity, "same-identity", 11, Transient, 10*time.Second)
	if err != nil || second.Epoch != first.Epoch+1 || second.PlayerID != 11 {
		t.Fatalf("reconnect acquire = %#v, %v", second, err)
	}
	if _, err := registry.Renew(entity, "same-identity", 10, 10*time.Second); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("old connection renewed: %v", err)
	}
	if err := registry.Authorize(entity, "same-identity", 10); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("old connection authorized: %v", err)
	}
	if err := registry.Authorize(entity, "same-identity", 11); err != nil {
		t.Fatalf("new connection denied: %v", err)
	}
	// A stale connection must not mint a new lease after the same identity
	// reconnected with a newer player ID.
	if _, err := registry.Acquire(
		entity, "same-identity", 10, Transient, 10*time.Second,
	); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("old connection reacquired transient lease: %v", err)
	}
	if _, err := registry.AcquireExclusive(
		entity, "same-identity", 10, 10*time.Second,
	); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("old connection reacquired exclusive lease: %v", err)
	}
	stickyEntity := "world\x00vehicle:same-identity"
	if _, err := registry.AcquireSticky(
		stickyEntity, "same-identity", 11,
	); err != nil {
		t.Fatal(err)
	}
	if _, err := registry.AcquireSticky(
		stickyEntity, "same-identity", 10,
	); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("old connection reacquired sticky vehicle lease: %v", err)
	}
	if registry.Release(entity, "same-identity", 10) {
		t.Fatal("holder-only release must not bypass player id")
	}
	if !registry.Release(entity, "same-identity", 11) {
		t.Fatal("current connection release failed")
	}
}

func TestInvalidRequestsAndScopeRelease(t *testing.T) {
	registry := New()
	now := time.Unix(400, 0)
	registry.now = func() time.Time { return now }
	for _, test := range []struct {
		entity, holder string
		playerID       int
		kind           Kind
		ttl            time.Duration
	}{
		{"", "a", 1, Transient, time.Second},
		{"e", "", 1, Transient, time.Second},
		{"e", "a", 0, Transient, time.Second},
		{"e", "a", 1, "bad", time.Second},
		{"e", "a", 1, Transient, MinTTL - time.Millisecond},
		{"e", "a", 1, Transient, MaxTTL + time.Millisecond},
	} {
		if _, err := registry.Acquire(
			test.entity, test.holder, test.playerID, test.kind, test.ttl,
		); !errors.Is(err, ErrInvalid) {
			t.Errorf("invalid acquire %#v error = %v", test, err)
		}
	}
	if _, err := registry.Renew("e", "a", 1, 0); !errors.Is(err, ErrInvalid) {
		t.Fatalf("invalid renew = %v", err)
	}
	for _, entity := range []string{
		"world-a\x00creature-2",
		"world-a\x00creature-1",
		"world-b\x00creature-1",
	} {
		if _, err := registry.Acquire(
			entity, "a", 1, Transient, 10*time.Second); err != nil {
			t.Fatal(err)
		}
	}
	released := registry.ReleaseHolder("world-a\x00", "a", 1)
	want := []string{"world-a\x00creature-1", "world-a\x00creature-2"}
	if len(released) != 2 || released[0] != want[0] || released[1] != want[1] {
		t.Fatalf("released = %v, want %v", released, want)
	}
	if registry.ReleaseHolder("world-a\x00", "a", 1) != nil {
		t.Fatal("duplicate holder release returned entries")
	}
	if _, ok := registry.Get("world-b\x00creature-1"); !ok {
		t.Fatal("scope release touched another world")
	}
	if removed := registry.ReleaseScope("world-a\x00"); removed != 0 {
		t.Fatalf("release scope count = %d", removed)
	}
	if removed := registry.ReleaseScope("world-b\x00"); removed != 1 {
		t.Fatalf("release scope count = %d", removed)
	}
	if registry.ReleaseScope("world-b\x00") != 0 {
		t.Fatal("duplicate scope release was not idempotent")
	}
}

func TestPruneAndSortedList(t *testing.T) {
	registry := New()
	now := time.Unix(500, 0)
	registry.now = func() time.Time { return now }
	for _, entity := range []string{"w\x00b", "w\x00a"} {
		if _, err := registry.Acquire(
			entity, "holder", 1, Transient, time.Second); err != nil {
			t.Fatal(err)
		}
	}
	leases := registry.List()
	if len(leases) != 2 || leases[0].Entity != "w\x00a" || leases[1].Entity != "w\x00b" {
		t.Fatalf("sorted leases = %#v", leases)
	}
	now = now.Add(time.Second)
	if removed := registry.Prune(); removed != 2 {
		t.Fatalf("prune removed = %d", removed)
	}
	if removed := registry.Prune(); removed != 0 {
		t.Fatalf("second prune removed = %d", removed)
	}
}

func TestRandomizedOwnershipMatchesReferenceModel(t *testing.T) {
	registry := New()
	now := time.Unix(600, 0)
	registry.now = func() time.Time { return now }
	type reference struct {
		holder string
		pid    int
		kind   Kind
		epoch  uint64
		expiry time.Time
	}
	model := make(map[string]reference)
	epochs := make(map[string]uint64)
	history := make([]string, 0, 32)
	holders := []struct {
		holder string
		pid    int
	}{{"a", 1}, {"b", 2}, {"c", 3}, {"d", 4}}
	entities := make([]string, 12)
	for i := range entities {
		entities[i] = "world\x00creature-" + string(rune('a'+i))
	}
	rng := rand.New(rand.NewSource(7))
	nextEpoch := func(entity string) uint64 {
		epochs[entity]++
		return epochs[entity]
	}
	for step := 0; step < 3000; step++ {
		now = now.Add(time.Duration(rng.Intn(3)) * time.Second)
		entity := entities[rng.Intn(len(entities))]
		player := holders[rng.Intn(len(holders))]
		current, exists := model[entity]
		if exists && !current.expiry.After(now) {
			delete(model, entity)
			exists = false
		}
		op := rng.Intn(6)
		history = append(history, fmt.Sprintf(
			"%d op=%d %s %s/%d now=%d exists=%v model=%+v",
			step, op, entity, player.holder, player.pid, now.Unix(), exists, current))
		if len(history) > 32 {
			history = history[len(history)-32:]
		}
		switch op {
		case 0:
			kind := Transient
			if rng.Intn(5) == 0 {
				kind = Exclusive
			}
			ttl := time.Duration(1+rng.Intn(5)) * time.Second
			got, err := registry.Acquire(entity, player.holder, player.pid, kind, ttl)
			switch {
			case exists && current.holder != player.holder:
				if !errors.Is(err, ErrBusy) {
					t.Fatalf("step %d busy mismatch: %#v %v", step, got, err)
				}
			case exists && current.kind == Exclusive && kind == Transient:
				if !errors.Is(err, ErrKindChange) {
					t.Fatalf("step %d kind mismatch: %#v %v", step, got, err)
				}
			default:
				want := reference{
					holder: player.holder, pid: player.pid, kind: kind,
					epoch: nextEpoch(entity), expiry: now.Add(ttl),
				}
				if err != nil || got.Holder != want.holder || got.PlayerID != want.pid ||
					got.Kind != want.kind || got.Epoch != want.epoch ||
					!got.ExpiresAt.Equal(want.expiry) {
					t.Fatalf("step %d acquire got %#v want %#v err=%v history=%v",
						step, got, want, err, history)
				}
				model[entity] = want
			}
		case 1:
			ttl := time.Duration(1+rng.Intn(5)) * time.Second
			got, err := registry.AcquireExclusive(
				entity, player.holder, player.pid, ttl)
			want := reference{
				holder: player.holder, pid: player.pid, kind: Exclusive,
				epoch: nextEpoch(entity), expiry: now.Add(ttl),
			}
			if err != nil || got.Epoch != want.epoch || got.Kind != Exclusive {
				t.Fatalf("step %d exclusive got %#v want %#v err=%v",
					step, got, want, err)
			}
			model[entity] = want
		case 2:
			ttl := time.Duration(1+rng.Intn(5)) * time.Second
			got, err := registry.Renew(entity, player.holder, player.pid, ttl)
			if exists && current.holder == player.holder && current.pid == player.pid {
				current.epoch = nextEpoch(entity)
				current.expiry = now.Add(ttl)
				model[entity] = current
				if err != nil || got != (Lease{
					Entity: entity, Holder: current.holder, PlayerID: current.pid,
					Kind: current.kind, Epoch: current.epoch, ExpiresAt: current.expiry,
				}) {
					t.Fatalf("step %d renew got %#v want %#v err=%v",
						step, got, current, err)
				}
			} else if !errors.Is(err, ErrNoOwner) {
				t.Fatalf("step %d renew error = %v", step, err)
			}
		case 3:
			removed := registry.Release(entity, player.holder, player.pid)
			wantRemoved := exists && current.holder == player.holder &&
				current.pid == player.pid
			if removed != wantRemoved {
				t.Fatalf("step %d release=%v want %v", step, removed, wantRemoved)
			}
			if wantRemoved {
				delete(model, entity)
			}
		case 4:
			err := registry.Authorize(entity, player.holder, player.pid)
			allowed := exists && current.holder == player.holder &&
				current.pid == player.pid
			if allowed != (err == nil) {
				t.Fatalf("step %d authorize err=%v allowed=%v", step, err, allowed)
			}
		case 5:
			got, ok := registry.Get(entity)
			if !exists {
				if ok {
					t.Fatalf("step %d unexpected lease %#v", step, got)
				}
			} else {
				want := Lease{
					Entity: entity, Holder: current.holder, PlayerID: current.pid,
					Kind: current.kind, Epoch: current.epoch, ExpiresAt: current.expiry,
				}
				if !ok || got != want {
					t.Fatalf("step %d get %#v want %#v", step, got, want)
				}
			}
		}
	}
	actual := registry.List()
	for entity, lease := range model {
		if !lease.expiry.After(now) {
			delete(model, entity)
		}
	}
	entitiesFromModel := make([]string, 0, len(model))
	for entity := range model {
		entitiesFromModel = append(entitiesFromModel, entity)
	}
	sort.Strings(entitiesFromModel)
	if len(actual) != len(entitiesFromModel) {
		t.Fatalf("final list count = %d, model=%d", len(actual), len(entitiesFromModel))
	}
	for index := range actual {
		want := model[actual[index].Entity]
		if actual[index].Entity != entitiesFromModel[index] ||
			actual[index].Holder != want.holder || actual[index].Epoch != want.epoch {
			t.Fatalf("final lease = %#v, want %#v", actual[index], want)
		}
	}
}

func TestConcurrentOwnershipOperationsAreRaceFree(t *testing.T) {
	registry := New()
	var wait sync.WaitGroup
	for worker := 0; worker < 12; worker++ {
		wait.Add(1)
		go func(worker int) {
			defer wait.Done()
			holder := "worker-" + string(rune('a'+worker))
			pid := worker + 1
			rng := rand.New(rand.NewSource(int64(100 + worker)))
			for step := 0; step < 500; step++ {
				entity := "w\x00creature-" + string(rune('a'+rng.Intn(8)))
				switch rng.Intn(5) {
				case 0:
					lease, err := registry.Acquire(
						entity, holder, pid, Transient, 2*time.Second)
					if err == nil && (lease.Holder != holder || lease.PlayerID != pid) {
						t.Errorf("wrong acquire owner: %#v", lease)
					}
				case 1:
					lease, err := registry.AcquireExclusive(
						entity, holder, pid, 2*time.Second)
					if err == nil && (lease.Holder != holder ||
						lease.PlayerID != pid || lease.Kind != Exclusive) {
						t.Errorf("wrong exclusive owner: %#v", lease)
					}
				case 2:
					lease, err := registry.Renew(entity, holder, pid, 2*time.Second)
					if err == nil && (lease.Holder != holder || lease.PlayerID != pid) {
						t.Errorf("wrong renew owner: %#v", lease)
					}
				case 3:
					_ = registry.Authorize(entity, holder, pid)
				case 4:
					registry.Release(entity, holder, pid)
				}
			}
		}(worker)
	}
	wait.Wait()
	leases := registry.List()
	for index := 1; index < len(leases); index++ {
		if leases[index-1].Entity >= leases[index].Entity {
			t.Fatalf("list not unique/sorted: %#v", leases)
		}
	}
}
