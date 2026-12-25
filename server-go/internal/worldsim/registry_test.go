package worldsim

import (
	"errors"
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
	renewed, err := registry.Renew("world\x00creature-1", "player-a", 3*time.Second)
	if err != nil || renewed.Epoch != 2 {
		t.Fatalf("renew = %#v, %v", renewed, err)
	}
	if err := registry.Authorize("world\x00creature-1", "player-a"); err != nil {
		t.Fatal(err)
	}
	if err := registry.Authorize("world\x00creature-1", "player-b"); !errors.Is(err, ErrNoOwner) {
		t.Fatalf("authorize error = %v", err)
	}
	if !registry.Release("world\x00creature-1", "player-a") {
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
	released := registry.ReleaseHolder("world-a\x00", "player-a")
	if len(released) != 1 || released[0] != keyA {
		t.Fatalf("released = %v", released)
	}
	if _, ok := registry.Get(keyB); !ok {
		t.Fatal("scope release touched another world")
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
}
