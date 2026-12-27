package server

import (
	"bytes"
	"strings"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldmanager"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldstore"
)

func newPolicyServer(t *testing.T) (*Server, *worldmanager.Manager) {
	t.Helper()
	store, err := worldstore.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	manager := worldmanager.New(store)
	srv := New(false)
	srv.SetWorldManager(manager)
	return srv, manager
}

func TestWorldCreateListApplicationAndApprovalHandlers(t *testing.T) {
	srv, manager := newPolicyServer(t)
	creatorID, _ := identity.SteamID64("76561199684221101")
	applicantID, _ := identity.SteamID64("76561199684221102")
	creator := &hub.Client{
		PlayerID: 1, Name: "creator", PersistentID: string(creatorID),
		Send: make(chan []byte, 16),
	}
	applicant := &hub.Client{
		PlayerID: 2, Name: "applicant", PersistentID: string(applicantID),
		Send: make(chan []byte, 16),
	}
	srv.clients[1] = creator
	srv.clients[2] = applicant

	srv.handleWorldCreate(creator, proto.Message{Args: []string{
		"Policy Room", "4", "apply", "1",
	}})
	created := strings.Split(string(<-creator.Send), " ")
	if len(created) != 7 || created[0] != proto.TypeWorldCreated ||
		created[5] != "apply" || created[6] != "1" {
		t.Fatalf("created response = %v", created)
	}
	worldID := created[1]
	if _, err := manager.ImportBase(creatorID, worldID,
		bytes.NewReader([]byte("base")),
		world.BaseFile{Path: "gameinfo.json", Size: 4}); err != nil {
		t.Fatal(err)
	}
	srv.handleWorldOpen(creator, proto.Message{Args: []string{worldID}})
	opened := strings.Split(string(<-creator.Send), " ")
	if opened[0] != proto.TypeWorldOpened {
		t.Fatalf("creator open = %v", opened)
	}

	// ACTIVE is still not discoverable before the host sends INWORLD.
	srv.handleWorldList(applicant, proto.Message{Args: []string{""}})
	assertNextMessage(t, applicant, proto.TypeWorldListEnd)
	srv.handleWorldJoin(applicant, proto.Message{Args: []string{worldID}})
	assertNextMessage(t, applicant, "WORLD_ERROR join room_not_ready")

	// The host's real gameplay-ready signal opens the room to discovery/join.
	srv.inWorld[creator] = true
	srv.handleWorldList(applicant, proto.Message{Args: []string{""}})
	item := strings.Split(string(<-applicant.Send), " ")
	if len(item) != 21 || item[0] != proto.TypeWorldItem ||
		item[10] != "" || item[11] != "apply" || item[12] != "1" ||
		item[13] != "" || item[14] != "4" || item[15] != "1" ||
		item[16] != string(creatorID) || item[17] != "" ||
		item[18] != "" || item[19] != "0" || item[20] != "creator" {
		t.Fatalf("outsider lobby item = %v", item)
	}
	assertNextMessage(t, applicant, proto.TypeWorldListEnd)

	srv.handleWorldJoin(applicant, proto.Message{Args: []string{worldID}})
	assertNextMessage(t, applicant, proto.TypeWorldJoinPending+" "+worldID)
	applicantNotice := strings.Split(string(<-creator.Send), " ")
	if applicantNotice[0] != proto.TypeWorldApplicant ||
		applicantNotice[2] != string(applicantID) {
		t.Fatalf("creator applicant notice = %v", applicantNotice)
	}

	srv.handleWorldList(applicant, proto.Message{Args: []string{worldID}})
	pendingItem := strings.Split(string(<-applicant.Send), " ")
	if pendingItem[13] != "pending" {
		t.Fatalf("pending list access = %v", pendingItem)
	}
	assertNextMessage(t, applicant, proto.TypeWorldListEnd)

	srv.handleWorldMembers(applicant, proto.Message{Args: []string{worldID}})
	previewMember := strings.Split(string(<-applicant.Send), " ")
	if len(previewMember) != 6 || previewMember[0] != proto.TypeWorldMember ||
		previewMember[2] != string(creatorID) || previewMember[3] != "creator" ||
		previewMember[5] != "creator" {
		t.Fatalf("outsider member preview = %v", previewMember)
	}
	assertNextMessage(t, applicant, "WORLD_MEMBERS_END "+worldID)

	srv.handleWorldMemberApprove(creator, proto.Message{Args: []string{
		worldID, string(applicantID),
	}})
	assertNextMessage(t, creator,
		"WORLD_APPLICANT_DECIDED "+worldID+" "+string(applicantID)+" accepted")
	assertNextMessage(t, applicant,
		"WORLD_JOIN_ACCEPTED "+worldID)
	memberUpdate := strings.Split(string(<-creator.Send), " ")
	if memberUpdate[0] != proto.TypeWorldMemberUpdated ||
		memberUpdate[3] != "member" {
		t.Fatalf("approval member update = %v", memberUpdate)
	}

	srv.handleWorldJoin(applicant, proto.Message{Args: []string{worldID}})
	final := strings.Split(string(<-applicant.Send), " ")
	if final[0] != proto.TypeWorldOpened {
		t.Fatalf("approved join response = %v", final)
	}
}

func TestLobbyAndExactSearchHideWorldUntilHostInWorld(t *testing.T) {
	srv, manager := newPolicyServer(t)
	creatorID, _ := identity.SteamID64("76561199684221131")
	viewerID, _ := identity.SteamID64("76561199684221132")
	viewer := &hub.Client{
		PlayerID: 1, Name: "viewer", PersistentID: string(viewerID),
		Send: make(chan []byte, 8),
	}
	srv.clients[1] = viewer
	record, err := manager.CreateWithPolicy(
		creatorID, "Offline public", 4, world.JoinOpen, true)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := manager.ImportBase(creatorID, record.ID,
		bytes.NewReader([]byte("base")),
		world.BaseFile{Path: "gameinfo.json", Size: 4}); err != nil {
		t.Fatal(err)
	}

	srv.handleWorldList(viewer, proto.Message{Args: []string{""}})
	assertNextMessage(t, viewer, proto.TypeWorldListEnd)

	srv.handleWorldList(viewer, proto.Message{Args: []string{record.ID}})
	assertNextMessage(t, viewer, proto.TypeWorldListEnd)

	creator := &hub.Client{
		PlayerID: 2, Name: "creator", PersistentID: string(creatorID),
		Send: make(chan []byte, 8),
	}
	srv.clients[2] = creator
	srv.handleWorldOpen(creator, proto.Message{Args: []string{record.ID}})
	assertSessionMessage(t, creator, "")

	// Connected/active are not enough: both list and exact UID search remain
	// empty until the host has completed load/spawn and sent INWORLD.
	srv.handleWorldList(viewer, proto.Message{Args: []string{""}})
	assertNextMessage(t, viewer, proto.TypeWorldListEnd)
	srv.handleWorldList(viewer, proto.Message{Args: []string{record.ID}})
	assertNextMessage(t, viewer, proto.TypeWorldListEnd)
	srv.handleWorldJoin(viewer, proto.Message{Args: []string{record.ID}})
	assertNextMessage(t, viewer, "WORLD_ERROR join room_not_ready")

	srv.inWorld[creator] = true
	srv.handleWorldList(viewer, proto.Message{Args: []string{""}})
	item := strings.Split(string(<-viewer.Send), " ")
	if item[0] != proto.TypeWorldItem || item[1] != record.ID ||
		item[2] != "Offline%20public" ||
		item[3] != "ACTIVE" || item[20] != "creator" {
		t.Fatalf("ready world lobby item = %v", item)
	}
	assertNextMessage(t, viewer, proto.TypeWorldListEnd)

	srv.handleWorldList(viewer, proto.Message{Args: []string{record.ID}})
	searched := strings.Split(string(<-viewer.Send), " ")
	if searched[0] != proto.TypeWorldItem || searched[1] != record.ID {
		t.Fatalf("ready world exact search = %v", searched)
	}
	assertNextMessage(t, viewer, proto.TypeWorldListEnd)
}
