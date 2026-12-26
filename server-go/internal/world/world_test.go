package world

import (
	"errors"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
)

func TestWorldLifecycle(t *testing.T) {
	creator, _ := identity.SteamID64("76561199684220342")
	now := time.Date(2026, 12, 24, 12, 0, 0, 0, time.UTC)
	r, err := New("world_12345678", "Co-op save", creator, 4, now)
	if err != nil {
		t.Fatal(err)
	}
	if r.Status != StatusCreating {
		t.Fatalf("status = %s", r.Status)
	}
	if err := r.MarkReady("sha256:base", now.Add(time.Minute)); err != nil {
		t.Fatal(err)
	}
	if err := r.Activate(creator, now.Add(2*time.Minute)); err != nil {
		t.Fatal(err)
	}
	if err := r.SetRevision(10, 12, now.Add(3*time.Minute)); err != nil {
		t.Fatal(err)
	}
	if err := r.Suspend(now.Add(4 * time.Minute)); err != nil {
		t.Fatal(err)
	}
	if err := r.SoftDelete(now.Add(5 * time.Minute)); err != nil {
		t.Fatal(err)
	}
	if err := r.Restore(now.Add(6 * time.Minute)); err != nil {
		t.Fatal(err)
	}
	if r.Status != StatusOffline {
		t.Fatalf("restored status = %s, want OFFLINE", r.Status)
	}
}

func TestCannotDeleteActiveOrMoveRevisionBackwards(t *testing.T) {
	creator, _ := identity.SteamID64("76561199684220342")
	now := time.Now().UTC()
	r, _ := New("world_12345678", "Co-op save", creator, 4, now)
	_ = r.MarkReady("sha256:base", now)
	_ = r.Activate(creator, now)
	if err := r.SoftDelete(now); !errors.Is(err, ErrInvalidTransition) {
		t.Fatalf("soft delete active error = %v", err)
	}
	if err := r.SetRevision(5, 4, now); !errors.Is(err, ErrInvalidRecord) {
		t.Fatalf("backward revision error = %v", err)
	}
}

func TestMembership(t *testing.T) {
	creator, _ := identity.SteamID64("76561199684220342")
	friend, _ := identity.SteamID64("76561199684220343")
	r, _ := New("world_12345678", "Co-op save", creator, 2, time.Now())
	if err := r.AddMember(creator); !errors.Is(err, ErrDuplicateMember) {
		t.Fatalf("duplicate member error = %v", err)
	}
	if err := r.AddMember(friend); err != nil {
		t.Fatal(err)
	}
	if !r.IsMember(friend) {
		t.Fatal("friend not recorded")
	}
	third, _ := identity.SteamID64("76561199684220344")
	if err := r.AddMember(third); !errors.Is(err, ErrFull) {
		t.Fatalf("world member limit error = %v", err)
	}
}

func TestBaseFilesRejectTraversalAndDuplicates(t *testing.T) {
	creator, _ := identity.SteamID64("76561199684220342")
	r, _ := New("world_12345678", "Co-op save", creator, 4, time.Now())
	r.BaseFiles = []BaseFile{{Path: "../escape", Size: 1}}
	if err := r.Validate(); !errors.Is(err, ErrInvalidRecord) {
		t.Fatalf("traversal error = %v", err)
	}
	r.BaseFiles = []BaseFile{{Path: "a.bin", Size: 1}, {Path: "a.bin", Size: 1}}
	if err := r.Validate(); !errors.Is(err, ErrInvalidRecord) {
		t.Fatalf("duplicate error = %v", err)
	}
}

func TestMemberRolesKickAndUnblock(t *testing.T) {
	creator, _ := identity.SteamID64("76561199684220342")
	admin, _ := identity.SteamID64("76561199684220343")
	reader, _ := identity.SteamID64("76561199684220344")
	now := time.Now().UTC()
	r, _ := New("world_12345678", "Co-op save", creator, 4, now)
	if err := r.AddMember(admin); err != nil {
		t.Fatal(err)
	}
	if err := r.AddMember(reader); err != nil {
		t.Fatal(err)
	}
	if err := r.SetRole(admin, RoleAdmin, now); err != nil {
		t.Fatal(err)
	}
	if err := r.SetRole(reader, RoleReadOnly, now); err != nil {
		t.Fatal(err)
	}
	if r.RoleOf(creator) != RoleCreator || r.RoleOf(admin) != RoleAdmin ||
		r.RoleOf(reader) != RoleReadOnly || !r.IsReadOnly(reader) {
		t.Fatalf("roles = creator:%s admin:%s reader:%s",
			r.RoleOf(creator), r.RoleOf(admin), r.RoleOf(reader))
	}
	if err := r.KickMember(reader, now); err != nil {
		t.Fatal(err)
	}
	if r.IsMember(reader) || r.RoleOf(reader) != RoleBlocked {
		t.Fatalf("kicked role = %s member=%v", r.RoleOf(reader), r.IsMember(reader))
	}
	if err := r.AddMember(reader); !errors.Is(err, ErrBlocked) {
		t.Fatalf("blocked rejoin error = %v", err)
	}
	if err := r.Unblock(reader, now); err != nil {
		t.Fatal(err)
	}
	if r.RoleOf(reader) != "" {
		t.Fatalf("unblocked role = %q", r.RoleOf(reader))
	}
	if err := r.AddMember(reader); err != nil {
		t.Fatal(err)
	}
	if err := r.KickMember(creator, now); !errors.Is(err, ErrForbidden) {
		t.Fatalf("kick creator error = %v", err)
	}
}

func TestRolesRequireDisjointValidMemberSets(t *testing.T) {
	creator, _ := identity.SteamID64("76561199684220342")
	member, _ := identity.SteamID64("76561199684220343")
	r, _ := New("world_12345678", "Co-op save", creator, 4, time.Now())
	r.Admins = []identity.ID{member}
	if err := r.Validate(); !errors.Is(err, ErrInvalidRecord) {
		t.Fatalf("admin outside membership error = %v", err)
	}
	r.Admins = nil
	_ = r.AddMember(member)
	r.Admins = []identity.ID{member}
	r.ReadOnly = []identity.ID{member}
	if err := r.Validate(); !errors.Is(err, ErrInvalidRecord) {
		t.Fatalf("overlapping roles error = %v", err)
	}
}
