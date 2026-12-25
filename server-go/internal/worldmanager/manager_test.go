package worldmanager

import (
	"bytes"
	"errors"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

func setup(t *testing.T) (*Manager, identity.ID, identity.ID) {
	t.Helper()
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	creator, _ := identity.SteamID64("76561199684220342")
	member, _ := identity.SteamID64("76561199684220343")
	return New(store), creator, member
}

func TestCreateImportOpenSuspendDeleteLifecycle(t *testing.T) {
	m, creator, member := setup(t)
	record, err := m.Create(creator, "Shared save", 4)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := m.Open(creator, record.ID); !errors.Is(err, ErrNotReady) {
		t.Fatalf("open before base error = %v", err)
	}
	if _, err := m.ImportBase(member, record.ID, bytes.NewReader([]byte("x"))); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("member import error = %v", err)
	}
	record, err = m.ImportBase(creator, record.ID, bytes.NewReader([]byte("base save")))
	if err != nil {
		t.Fatal(err)
	}
	if record.Status != world.StatusReady {
		t.Fatalf("status = %s", record.Status)
	}
	if _, err := m.Join(member, record.ID); err != nil {
		t.Fatal(err)
	}
	opened, err := m.Open(creator, record.ID)
	if err != nil || opened.Status != world.StatusActive {
		t.Fatalf("open = %#v, %v", opened, err)
	}
	if _, err := m.Open(member, record.ID); !errors.Is(err, ErrActive) {
		t.Fatalf("second active open error = %v", err)
	}
	joined, err := m.JoinActive(member, record.ID)
	if err != nil || joined.Coordinator != creator {
		t.Fatalf("member join active = %#v, %v", joined, err)
	}
	if _, err := m.Delete(creator, record.ID); !errors.Is(err, ErrActive) {
		t.Fatalf("delete active error = %v", err)
	}
	if _, err := m.Suspend(record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := m.Delete(member, record.ID); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("member delete error = %v", err)
	}
	deleted, err := m.Delete(creator, record.ID)
	if err != nil || deleted.Status != world.StatusDeleting {
		t.Fatalf("delete = %#v, %v", deleted, err)
	}
	restored, err := m.Restore(creator, record.ID)
	if err != nil || restored.Status != world.StatusOffline {
		t.Fatalf("restore = %#v, %v", restored, err)
	}
}

func TestListOnlyShowsMemberWorlds(t *testing.T) {
	m, creator, member := setup(t)
	_, _ = m.Create(creator, "Private", 4)
	records, err := m.ListFor(member)
	if err != nil {
		t.Fatal(err)
	}
	if len(records) != 0 {
		t.Fatalf("non-member saw records: %#v", records)
	}
	creatorRecords, _ := m.ListFor(creator)
	if len(creatorRecords) != 1 {
		t.Fatalf("creator records = %#v", creatorRecords)
	}
}

func TestWorldLimit(t *testing.T) {
	m, creator, _ := setup(t)
	for i := 0; i < MaxWorldsPerCreator; i++ {
		if _, err := m.Create(creator, "World", 4); err != nil {
			t.Fatalf("create %d: %v", i, err)
		}
	}
	if _, err := m.Create(creator, "Too many", 4); !errors.Is(err, ErrWorldLimit) {
		t.Fatalf("limit error = %v", err)
	}
}

func TestTransferCoordinatorKeepsWorldActive(t *testing.T) {
	m, creator, member := setup(t)
	record, err := m.Create(creator, "Handoff", 4)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := m.ImportBase(creator, record.ID, bytes.NewReader([]byte("base"))); err != nil {
		t.Fatal(err)
	}
	if _, err := m.Join(member, record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := m.Open(creator, record.ID); err != nil {
		t.Fatal(err)
	}
	transferred, err := m.TransferCoordinator(creator, member, record.ID)
	if err != nil || transferred.Status != world.StatusActive ||
		transferred.Coordinator != member {
		t.Fatalf("transfer = %#v, %v", transferred, err)
	}
	if _, err := m.Close(creator, record.ID); !errors.Is(err, ErrNotCoordinator) {
		t.Fatalf("old coordinator close error = %v", err)
	}
	closed, err := m.Close(member, record.ID)
	if err != nil || closed.Status != world.StatusOffline {
		t.Fatalf("new coordinator close = %#v, %v", closed, err)
	}
}

func TestAnonymousIdentityOwnsAndSharesPersistentWorld(t *testing.T) {
	root := t.TempDir()
	store, err := worldstore.Open(root)
	if err != nil {
		t.Fatal(err)
	}
	creator, err := identity.Anonymous("74f9c1a83bd47e2e9613a6f4d2e8c105")
	if err != nil {
		t.Fatal(err)
	}
	member, err := identity.Anonymous("00000000000000000000000000000002")
	if err != nil {
		t.Fatal(err)
	}
	manager := New(store)
	record, err := manager.Create(creator, "Anonymous shared world", 4)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := manager.ImportBase(creator, record.ID, bytes.NewReader([]byte("base"))); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.Join(member, record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.Open(creator, record.ID); err != nil {
		t.Fatal(err)
	}
	transferred, err := manager.TransferCoordinator(creator, member, record.ID)
	if err != nil || transferred.Coordinator != member {
		t.Fatalf("anonymous coordinator transfer = %#v, %v", transferred, err)
	}
	if _, err := manager.Close(member, record.ID); err != nil {
		t.Fatal(err)
	}

	reopenedStore, err := worldstore.Open(root)
	if err != nil {
		t.Fatal(err)
	}
	reopenedManager := New(reopenedStore)
	persisted, err := reopenedManager.GetForMember(creator, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if persisted.Creator != creator || !persisted.IsMember(creator) ||
		!persisted.IsMember(member) {
		t.Fatalf("anonymous membership did not persist: %#v", persisted)
	}
	if _, err := reopenedManager.Delete(member, record.ID); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("anonymous non-creator delete error = %v", err)
	}
	if deleted, err := reopenedManager.Delete(creator, record.ID); err != nil ||
		deleted.Status != world.StatusDeleting {
		t.Fatalf("anonymous creator delete = %#v, %v", deleted, err)
	}
}
