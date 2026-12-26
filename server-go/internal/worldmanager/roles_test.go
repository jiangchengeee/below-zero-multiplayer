package worldmanager

import (
	"bytes"
	"errors"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

func policyFixture(
	t *testing.T, joinMode world.JoinMode, public bool,
) (*Manager, *worldstore.Store, world.Record, identity.ID, identity.ID, identity.ID) {
	t.Helper()
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := New(store)
	creator, _ := identity.Development("policy-creator")
	first, _ := identity.Development("policy-first")
	second, _ := identity.Development("policy-second")
	record, err := manager.CreateWithPolicy(creator, "Policy", 3, joinMode, public)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := manager.ImportBase(creator, record.ID, bytes.NewReader([]byte("base")),
		world.BaseFile{Path: "gameinfo.json", Size: 4}); err != nil {
		t.Fatal(err)
	}
	return manager, store, record, creator, first, second
}

func TestDirectJoinAddsMemberImmediately(t *testing.T) {
	manager, _, record, creator, member, _ := policyFixture(t, world.JoinOpen, false)
	joined, pending, err := manager.RequestJoin(member, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if pending || !joined.IsMember(member) || joined.RoleOf(member) != world.RoleMember {
		t.Fatalf("direct join = pending:%v record:%#v", pending, joined)
	}
	if joined.RoleOf(creator) != world.RoleCreator {
		t.Fatalf("creator role = %q", joined.RoleOf(creator))
	}
}

func TestApplicationIsCreatorOnlyAndPersistsUntilDecision(t *testing.T) {
	manager, store, record, creator, applicant, other := policyFixture(
		t, world.JoinApply, true,
	)
	requested, pending, err := manager.RequestJoin(applicant, record.ID)
	if err != nil || !pending {
		t.Fatalf("request = pending:%v err:%v", pending, err)
	}
	if requested.IsMember(applicant) || !requested.HasApplication(applicant) {
		t.Fatalf("pending request changed membership: %#v", requested)
	}
	if _, err := manager.ApproveApplication(other, applicant, record.ID); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("non-creator approve error = %v", err)
	}
	if _, err := manager.RejectApplication(other, applicant, record.ID); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("non-creator reject error = %v", err)
	}

	reopened := New(store)
	persisted, err := reopened.Get(record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if persisted.EffectiveJoinMode() != world.JoinApply ||
		!persisted.Public || !persisted.HasApplication(applicant) {
		t.Fatalf("policy/application did not persist: %#v", persisted)
	}
	if _, err := reopened.RejectApplication(creator, applicant, record.ID); err != nil {
		t.Fatal(err)
	}
	rejected, _ := reopened.Get(record.ID)
	if rejected.HasApplication(applicant) || rejected.IsMember(applicant) {
		t.Fatalf("rejected application survived: %#v", rejected)
	}

	if _, pending, err := reopened.RequestJoin(applicant, record.ID); err != nil || !pending {
		t.Fatalf("reapply = pending:%v err:%v", pending, err)
	}
	approved, err := reopened.ApproveApplication(creator, applicant, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if !approved.IsMember(applicant) || approved.HasApplication(applicant) {
		t.Fatalf("approved application = %#v", approved)
	}
}

func TestLobbyVisibilityAndExactUidSearch(t *testing.T) {
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := New(store)
	creator, _ := identity.Development("lobby-creator")
	viewer, _ := identity.Development("lobby-viewer")
	publicWorld, err := manager.CreateWithPolicy(
		creator, "Public", 4, world.JoinOpen, true)
	if err != nil {
		t.Fatal(err)
	}
	privateWorld, err := manager.Create(creator, "Private", 4)
	if err != nil {
		t.Fatal(err)
	}

	lobby, err := manager.ListLobby(viewer, "")
	if err != nil {
		t.Fatal(err)
	}
	if len(lobby) != 1 || lobby[0].ID != publicWorld.ID {
		t.Fatalf("viewer lobby = %#v", lobby)
	}
	own, err := manager.ListLobby(creator, "")
	if err != nil || len(own) != 2 {
		t.Fatalf("creator lobby = %#v, %v", own, err)
	}
	exact, err := manager.ListLobby(viewer, privateWorld.ID)
	if err != nil || len(exact) != 1 || exact[0].ID != privateWorld.ID {
		t.Fatalf("exact search = %#v, %v", exact, err)
	}
	missing, err := manager.ListLobby(viewer, "world_missing1234")
	if err != nil || len(missing) != 0 {
		t.Fatalf("missing search = %#v, %v", missing, err)
	}
}

func TestFullWorldRejectsDirectAndApplicationJoin(t *testing.T) {
	manager, _, _, creator, first, second := policyFixture(t, world.JoinOpen, true)
	direct, err := manager.CreateWithPolicy(
		creator, "Direct Full", 2, world.JoinOpen, true)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := manager.ImportBase(creator, direct.ID, bytes.NewReader([]byte("base")),
		world.BaseFile{Path: "gameinfo.json", Size: 4}); err != nil {
		t.Fatal(err)
	}
	if _, _, err := manager.RequestJoin(first, direct.ID); err != nil {
		t.Fatal(err)
	}
	if _, _, err := manager.RequestJoin(second, direct.ID); !errors.Is(err, world.ErrFull) {
		t.Fatalf("full direct join error = %v", err)
	}

	apply, err := manager.CreateWithPolicy(
		creator, "Apply Full", 2, world.JoinApply, true)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := manager.ImportBase(creator, apply.ID, bytes.NewReader([]byte("base")),
		world.BaseFile{Path: "gameinfo.json", Size: 4}); err != nil {
		t.Fatal(err)
	}
	if _, pending, err := manager.RequestJoin(first, apply.ID); err != nil || !pending {
		t.Fatalf("first apply = pending:%v err:%v", pending, err)
	}
	approved, err := manager.ApproveApplication(creator, first, apply.ID)
	if err != nil || !approved.IsMember(first) {
		t.Fatalf("approve first = %#v, %v", approved, err)
	}
	if _, pending, err := manager.RequestJoin(second, apply.ID); !errors.Is(err, world.ErrFull) || pending {
		t.Fatalf("full apply = pending:%v err:%v", pending, err)
	}
	updated, _ := manager.Get(apply.ID)
	if updated.HasApplication(second) {
		t.Fatal("full World retained an application")
	}
}

func TestCreatorKickRemovesMembershipAndAllowsCleanRejoin(t *testing.T) {
	manager, _, record, creator, member, _ := policyFixture(t, world.JoinOpen, false)
	if _, _, err := manager.RequestJoin(member, record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.KickMember(member, creator, record.ID); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("member kick creator error = %v", err)
	}
	kicked, err := manager.KickMember(creator, member, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if kicked.IsMember(member) || kicked.RoleOf(member) != "" || len(kicked.Blocked) != 0 {
		t.Fatalf("kicked record = %#v", kicked)
	}
	rejoined, pending, err := manager.RequestJoin(member, record.ID)
	if err != nil || pending || !rejoined.IsMember(member) {
		t.Fatalf("rejoin = pending:%v record:%#v err:%v", pending, rejoined, err)
	}
}

func TestLegacyRoleAndBlockedFieldsDoNotGrantOrDenyNewPolicy(t *testing.T) {
	manager, store, record, _, admin, blocked := policyFixture(t, world.JoinOpen, false)
	if _, _, err := manager.RequestJoin(admin, record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := store.Update(record.ID, func(current *world.Record) error {
		current.Admins = []identity.ID{admin}
		current.Blocked = []identity.ID{blocked}
		return current.Validate()
	}); err != nil {
		t.Fatal(err)
	}
	legacy, err := manager.Get(record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if legacy.RoleOf(admin) != world.RoleMember || legacy.RoleOf(blocked) != "" {
		t.Fatalf("legacy roles leaked: admin=%q blocked=%q",
			legacy.RoleOf(admin), legacy.RoleOf(blocked))
	}
	joined, pending, err := manager.RequestJoin(blocked, record.ID)
	if err != nil || pending || !joined.IsMember(blocked) {
		t.Fatalf("legacy block denied join: pending:%v record:%#v err:%v",
			pending, joined, err)
	}
}

func TestActiveCoordinatorMustHandoffBeforeKick(t *testing.T) {
	manager, _, record, creator, member, _ := policyFixture(t, world.JoinOpen, false)
	if _, _, err := manager.RequestJoin(member, record.ID); err != nil {
		t.Fatal(err)
	}
	active, err := manager.Open(member, record.ID)
	if err != nil || active.Coordinator != member {
		t.Fatalf("open = %#v, %v", active, err)
	}
	if _, err := manager.KickMember(creator, member, record.ID); !errors.Is(err, world.ErrActiveCoordinator) {
		t.Fatalf("active coordinator kick error = %v", err)
	}
	if _, err := manager.TransferCoordinator(member, creator, record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.KickMember(creator, member, record.ID); err != nil {
		t.Fatal(err)
	}
}

func TestTransferCreatorThenOriginalOwnerCanLeave(t *testing.T) {
	manager, _, record, creator, member, _ := policyFixture(t, world.JoinOpen, false)
	if _, _, err := manager.RequestJoin(member, record.ID); err != nil {
		t.Fatal(err)
	}
	if _, err := manager.TransferCreator(member, creator, record.ID); !errors.Is(err, ErrNotCreator) {
		t.Fatalf("member transfer error = %v", err)
	}
	if _, err := manager.LeaveWorld(creator, record.ID); !errors.Is(err, ErrTransferRequired) {
		t.Fatalf("creator leave error = %v", err)
	}
	transferred, err := manager.TransferCreator(creator, member, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if transferred.Creator != member || !transferred.IsMember(creator) ||
		transferred.RoleOf(member) != world.RoleCreator ||
		transferred.RoleOf(creator) != world.RoleMember {
		t.Fatalf("transferred record = %#v", transferred)
	}
	left, err := manager.LeaveWorld(creator, record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if left.IsMember(creator) || left.Creator != member {
		t.Fatalf("after creator leave = %#v", left)
	}
	if _, err := manager.LeaveWorld(member, record.ID); !errors.Is(err, ErrTransferRequired) {
		t.Fatalf("new creator leave error = %v", err)
	}
}
