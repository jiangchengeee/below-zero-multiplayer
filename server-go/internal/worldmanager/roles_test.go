package worldmanager

import (
	"bytes"
	"errors"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

func roleFixture(t *testing.T) (*Manager, world.Record, identity.ID, identity.ID, identity.ID) {
	t.Helper()
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := New(store)
	creator, _ := identity.Development("role-creator")
	admin, _ := identity.Development("role-admin")
	member, _ := identity.Development("role-member")
	record, err := manager.Create(creator, "Roles", 4)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := manager.ImportBase(creator, record.ID, bytes.NewReader([]byte("base")),
		world.BaseFile{Path: "gameinfo.json", Size: 4}); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.Join(admin, record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.Join(member, record.ID); err != nil {
		t.Fatal(err)
	}
	return manager, record, creator, admin, member
}

func TestAdminCanOnlyManageOrdinaryMembers(t *testing.T) {
	manager, record, creator, admin, member := roleFixture(t)
	if _, err := manager.SetMemberRole(
		creator, admin, record.ID, world.RoleAdmin,
	); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.SetMemberRole(
		admin, member, record.ID, world.RoleReadOnly,
	); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.SetMemberRole(
		admin, member, record.ID, world.RoleAdmin,
	); !errors.Is(err, world.ErrForbidden) {
		t.Fatalf("admin promotion by admin error = %v", err)
	}
	if _, err := manager.SetMemberRole(
		admin, creator, record.ID, world.RoleMember,
	); !errors.Is(err, world.ErrForbidden) {
		t.Fatalf("creator demotion by admin error = %v", err)
	}
	if _, err := manager.KickMember(admin, creator, record.ID); !errors.Is(err, world.ErrForbidden) {
		t.Fatalf("creator kick by admin error = %v", err)
	}
	kicked, err := manager.KickMember(admin, member, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if kicked.RoleOf(member) != world.RoleBlocked {
		t.Fatalf("kicked role = %s", kicked.RoleOf(member))
	}
	if _, err := manager.Join(member, record.ID); !errors.Is(err, world.ErrBlocked) {
		t.Fatalf("blocked join error = %v", err)
	}
	if _, err := manager.UnblockMember(admin, member, record.ID); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("admin unblock error = %v", err)
	}
	if _, err := manager.UnblockMember(creator, member, record.ID); err != nil {
		t.Fatal(err)
	}
}

func TestActiveCoordinatorCannotBecomeReadOnlyOrBeKicked(t *testing.T) {
	manager, record, _, admin, _ := roleFixture(t)
	record, err := manager.Open(admin, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if record.Coordinator != admin {
		t.Fatalf("coordinator = %s", record.Coordinator)
	}
	if _, err := manager.SetMemberRole(
		record.Creator, admin, record.ID, world.RoleReadOnly,
	); !errors.Is(err, world.ErrActiveCoordinator) {
		t.Fatalf("readonly coordinator error = %v", err)
	}
	if _, err := manager.KickMember(record.Creator, admin, record.ID); !errors.Is(err, world.ErrActiveCoordinator) {
		t.Fatalf("kick coordinator error = %v", err)
	}
}
