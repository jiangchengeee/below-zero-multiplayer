package server

import (
	"os"
	"path/filepath"
	"strconv"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

func TestWorldPersistenceRestoresRuntimeAndContainersAfterRestart(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	// Runtime/progress values are already host-authoritative and can be
	// journaled directly as materialized entities.
	f.server.handleWorldState(f.host, proto.Message{
		Type: proto.TypeWorldSet,
		Args: []string{"time", "cycle", "42.5"},
	})
	assertSessionMessage(t, f.member, "WORLD_SET 1 time cycle 42.5")

	// The initial host snapshot is the deterministic baseline for containers.
	f.server.handleContSyncBegin(f.host, proto.Message{
		Args: []string{"session-gen"},
	})
	assertSessionMessage(t, f.host, "CONT_SYNC_BEGIN 1 session-gen")
	assertSessionMessage(t, f.member, "CONT_SYNC_BEGIN 1 session-gen")
	f.server.handleCont(f.host, proto.Message{
		Type: proto.TypeContSync,
		Args: []string{"source", "session-gen", "0", "1", "item-a", "42", ""},
	})
	if len(f.host.Send) != 0 || len(f.member.Send) != 0 {
		t.Fatal("container snapshot chunk was exposed before durable END")
	}

	// A guest mutation arrives during the snapshot barrier. It must be
	// journaled after the snapshot, never before it.
	f.acquireLease(t, f.member, "lease-source", "container:source")
	f.acquireLease(t, f.member, "lease-destination", "container:destination")
	f.server.handleCont(f.member, proto.Message{
		Type: proto.TypeContMove,
		Args: []string{"item-a", "destination", "42"},
	})
	f.server.handleContSyncEnd(f.host, proto.Message{Args: []string{"session-gen"}})
	assertSessionMessage(t, f.host, `CONT_SYNC 1 source session-gen 0 1 item-a 42 `)
	assertSessionMessage(t, f.host, "CONT_SYNC_END 1 session-gen")
	assertSessionMessage(t, f.host, `CONT_MOVE 2 item-a destination 42`)
	drainSessionMessages(f.member)

	f.server.handleEnergySyncBegin(f.host, proto.Message{Args: []string{"energy-gen"}})
	assertSessionMessage(t, f.host, "ENERGY_SYNC_BEGIN 1 energy-gen")
	assertSessionMessage(t, f.member, "ENERGY_SYNC_BEGIN 1 energy-gen")
	f.server.handleEnergy(f.host, proto.Message{
		Type: proto.TypeEnergySnapshot,
		Args: []string{"energy-gen", "owner-1", "0", "battery-a", "42", "0.75"},
	})
	f.acquireLease(t, f.member, "lease-energy", "energy:owner-1")
	f.server.handleEnergy(f.member, proto.Message{
		Type: proto.TypeEnergySet,
		Args: []string{"owner-1", "0", "battery-b", "43", "0.9"},
	})
	f.server.handleEnergySyncEnd(f.host, proto.Message{Args: []string{"energy-gen"}})

	record, err := f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if record.LatestRevision != 5 {
		t.Fatalf("manifest latest revision = %d, want 5", record.LatestRevision)
	}

	// A live member can request the materialized state at any time.
	observer := &hub.Client{
		PlayerID: 3, Name: "observer", PersistentID: string(f.guest),
		Send: make(chan []byte, 32),
	}
	f.server.clients[observer.PlayerID] = observer
	f.openAndRead(t, observer, false)
	f.server.handleWorldRestoreRequest(observer, proto.Message{Args: []string{f.record.ID}})
	restored := readRestore(t, observer)

	// Close checkpoints and freezes the durable world.
	f.server.handleWorldClose(f.host, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, f.host, "")
	record, err = f.manager.GetForMember(f.creator, f.record.ID)
	if err != nil || record.Status != world.StatusOffline ||
		record.CheckpointRevision != 5 || record.LatestRevision != 5 {
		t.Fatalf("closed manifest = %#v, %v", record, err)
	}

	// Simulate a fresh Go process with the same filesystem root.
	restarted := New(false)
	restarted.SetWorldManager(f.manager)
	restarter := &hub.Client{
		PlayerID: 4, Name: "restarter", PersistentID: string(f.guest),
		Send: make(chan []byte, 32),
	}
	restarted.clients[restarter.PlayerID] = restarter
	restarted.handleWorldOpen(restarter, proto.Message{Args: []string{f.record.ID}})
	opened := assertSessionMessage(t, restarter, "")
	if opened.Type != proto.TypeWorldOpened {
		t.Fatalf("restart open = %#v", opened)
	}
	restarted.handleWorldRestoreRequest(restarter, proto.Message{Args: []string{f.record.ID}})
	again := readRestore(t, restarter)
	assertRestoredState(t, restored)
	assertRestoredState(t, again)
}

type restoredState struct {
	revision   uint64
	containers map[string][][]string
	runtime    map[string]string
	energy     map[string][]string
}

func readRestore(t *testing.T, client *hub.Client) restoredState {
	t.Helper()
	result := restoredState{
		containers: make(map[string][][]string),
		runtime:    make(map[string]string),
		energy:     make(map[string][]string),
	}
	for {
		msg := assertSessionMessage(t, client, "")
		switch msg.Type {
		case proto.TypeWorldRestoreBegin:
			result.revision, _ = strconv.ParseUint(msg.Arg(1), 10, 64)
		case proto.TypeWorldRestoreCont:
			uid := msg.Arg(2)
			result.containers[uid] = append(result.containers[uid], msg.Args[5:])
		case proto.TypeWorldRestoreSet:
			result.runtime[msg.Arg(2)+"|"+msg.Arg(3)] = msg.Arg(4) + ":" + msg.Arg(5)
		case proto.TypeWorldRestoreEnergy:
			result.energy[msg.Arg(2)+"|"+msg.Arg(3)] = msg.Args[4:]
		case proto.TypeWorldRestoreEnd:
			if msg.Arg(0) == "" {
				t.Fatal("restore end missing world id")
			}
			return result
		default:
			t.Fatalf("unexpected restore message %#v", msg)
		}
	}
}

func assertRestoredState(t *testing.T, state restoredState) {
	t.Helper()
	if state.revision != 5 {
		t.Fatalf("restore revision = %d", state.revision)
	}
	if got := state.runtime["time|cycle"]; got != "1:42.5" {
		t.Fatalf("runtime restore = %q", got)
	}
	source := state.containers["source"]
	destination := state.containers["destination"]
	if len(source) != 1 || len(destination) != 1 {
		t.Fatalf("container chunks source=%v destination=%v", source, destination)
	}
	if len(source[0]) != 0 {
		t.Fatalf("source should be empty after buffered move: %v", source[0])
	}
	if len(destination[0]) != 3 || destination[0][0] != "item-a" ||
		destination[0][1] != "42" || destination[0][2] != "" {
		t.Fatalf("destination restore = %v", destination[0])
	}
	energy := state.energy["owner-1|0"]
	if len(energy) != 4 || energy[0] != "1" || energy[1] != "battery-b" ||
		energy[2] != "43" || energy[3] != "0.9" {
		t.Fatalf("energy restore = %v", energy)
	}
}

func TestWorldPersistenceSurvivesCoordinatorLoss(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.server.handleWorldState(f.host, proto.Message{
		Type: proto.TypeWorldSet,
		Args: []string{"progress", "signal", "unlocked"},
	})
	// No explicit close/checkpoint: the journal record still has to survive.
	if _, err := f.manager.DisconnectCoordinator(f.creator); err != nil {
		t.Fatal(err)
	}
	f.server.leaveRoom(f.host, "disconnected")

	restarted := New(false)
	restarted.SetWorldManager(f.manager)
	client := &hub.Client{
		PlayerID: 5, Name: "reopen", PersistentID: string(f.creator),
		Send: make(chan []byte, 16),
	}
	restarted.clients[client.PlayerID] = client
	restarted.handleWorldOpen(client, proto.Message{Args: []string{f.record.ID}})
	assertSessionMessage(t, client, "")
	restarted.handleWorldRestoreRequest(client, proto.Message{Args: []string{f.record.ID}})
	// Restore may contain only the runtime entity and endpoints.
	deadline := time.After(time.Second)
	for {
		select {
		case raw := <-client.Send:
			msg, err := proto.Parse(string(raw))
			if err != nil {
				t.Fatal(err)
			}
			if msg.Type == proto.TypeWorldRestoreSet &&
				msg.Arg(2) == "progress" && msg.Arg(3) == "signal" &&
				msg.Arg(5) == "unlocked" {
				return
			}
			if msg.Type == proto.TypeWorldRestoreEnd {
				t.Fatal("runtime value missing from restore")
			}
		case <-deadline:
			t.Fatal("timed out waiting for restored runtime value")
		}
	}
}

func TestLongSessionCheckpointsEveryMutationWindow(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.server.worldPersistence.mu.Lock()
	state := f.server.worldPersistence.active[f.record.ID]
	state.mutationsSinceCheckpoint = checkpointEveryMutations - 1
	f.server.worldPersistence.mu.Unlock()

	f.server.handleWorldState(f.host, proto.Message{
		Type: proto.TypeWorldSet,
		Args: []string{"time", "cycle", "50"},
	})
	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.LatestRevision != 1 || record.CheckpointRevision != 1 {
		t.Fatalf("automatic checkpoint manifest = %#v, %v", record, err)
	}
	entries, err := os.ReadDir(filepath.Join(
		f.manager.Store().WorldDir(f.record.ID), "checkpoints",
	))
	if err != nil || len(entries) == 0 {
		t.Fatalf("checkpoint files = %#v, %v", entries, err)
	}
}

func TestGracefulShutdownFreezesAndCheckpointsActiveWorld(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.server.handleWorldState(f.host, proto.Message{
		Type: proto.TypeWorldSet,
		Args: []string{"time", "cycle", "60"},
	})
	f.server.Shutdown()

	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.Status != world.StatusOffline ||
		record.LatestRevision != 1 || record.CheckpointRevision != 1 {
		t.Fatalf("shutdown record = %#v, %v", record, err)
	}
	if f.server.worldPersistence.isActive(f.record.ID) {
		t.Fatal("persistence session remained active after shutdown")
	}
	// Once stopping, late reliable messages are ignored.
	f.server.dispatch(f.host, "WORLD_SET time cycle 61")
	record, _ = f.manager.Get(f.record.ID)
	if record.LatestRevision != 1 {
		t.Fatalf("message dispatched during shutdown: revision=%d", record.LatestRevision)
	}
}

func TestCloseCheckpointFailurePreservesSessionForRetry(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.server.handleWorldState(f.host, proto.Message{Type: proto.TypeWorldSet, Args: []string{"time", "cycle", "33"}})
	drainSessionMessages(f.host)
	dir := filepath.Join(f.manager.Store().WorldDir(f.record.ID), "checkpoints")
	if err := os.Rename(dir, dir+".saved"); err != nil {
		t.Fatal(err)
	}
	closeMsg := proto.Message{Args: []string{f.record.ID}}
	f.server.handleWorldClose(f.host, closeMsg)
	assertSessionMessage(t, f.host, "WORLD_ERROR close state_write_failed")
	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.Status != world.StatusActive || !f.server.worldPersistence.isActive(f.record.ID) || record.CheckpointRevision != 0 {
		t.Fatalf("failed save discarded live session: %#v %v", record, err)
	}
	if err := os.Rename(dir+".saved", dir); err != nil {
		t.Fatal(err)
	}
	f.server.handleWorldClose(f.host, closeMsg)
	assertSessionMessage(t, f.host, "WORLD_CLOSED "+f.record.ID+" OFFLINE 1")
}

func TestPointRepairReturnsOnlyRequestedContainer(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.markRestored(t, f.host)
	state := f.server.worldPersistence.active[f.record.ID]
	state.containers["box"] = map[string]persistedContainerItem{"a": {ItemUID: "a", TechType: 42}}
	state.containers["other"] = map[string]persistedContainerItem{}
	msg := proto.Message{Type: proto.TypeWorldRepairReq, Args: []string{f.record.ID, "container:box"}}
	if err := proto.ValidateClientMessage(msg); err != nil {
		t.Fatal(err)
	}
	f.server.handleWorldRepair(f.host, msg)
	assertSessionMessage(t, f.host, "WORLD_RESTORE_CONTAINER "+f.record.ID+" 0 box 0 1 a 42 ")
	if len(f.host.Send) != 0 {
		t.Fatal("unrelated messages in point repair")
	}
	msg.Args[1] = "worlditem:missing"
	f.server.handleWorldRepair(f.host, msg)
	assertSessionMessage(t, f.host, "WORLD_ERROR repair state_unavailable")
	msg.Args[0] = "other"
	f.server.handleWorldRepair(f.host, msg)
	assertSessionMessage(t, f.host, "WORLD_ERROR repair not_in_session")
}

func TestLateGrantReleaseDoesNotCancelNewRequest(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	for _, id := range []string{"first", "next"} {
		f.acquireLease(t, f.host, id, "container:box")
	}
	for _, id := range []string{"first", "next"} {
		msg := proto.Message{Type: proto.TypeLeaseRelease, Args: []string{"container:box", id}}
		if err := proto.ValidateClientMessage(msg); err != nil {
			t.Fatal(err)
		}
		f.server.handleLeaseRelease(f.host, msg)
		owner := f.server.worldLeases.OwnerPlayerID(scopedLeaseEntity(f.record.ID, "container:box"))
		if (id == "first" && owner != f.host.PlayerID) || (id == "next" && owner != 0) {
			t.Fatalf("release %s owner=%d", id, owner)
		}
	}
}

func TestCloseFailureDoesNotAcknowledgeUncommittedData(t *testing.T) {
	for _, failure := range []string{"flush", "manifest", "shutdown"} {
		t.Run(failure, func(t *testing.T) {
			f := newWorldSessionFixture(t)
			f.openAndRead(t, f.host, false)
			state := f.server.worldPersistence.active[f.record.ID]
			dir := f.manager.Store().WorldDir(f.record.ID)
			switch failure {
			case "flush":
				entity := durableEntityKey("creature", "pending")
				state.durableDirty[entity] = dirtyDurableEntity{Entity: entity, Actor: f.creator, State: persistedDurableEntity{Kind: "creature", UID: "pending", Present: true, Fields: map[string]string{"health": "0.5"}}}
				if err := state.store.Close(); err != nil {
					t.Fatal(err)
				}
			case "manifest":
				if err := os.Rename(filepath.Join(dir, "manifest.json"), filepath.Join(dir, "saved.json")); err != nil {
					t.Fatal(err)
				}
			case "shutdown":
				if err := os.Rename(filepath.Join(dir, "checkpoints"), filepath.Join(dir, "saved")); err != nil {
					t.Fatal(err)
				}
				if err := f.server.Shutdown(); err == nil {
					t.Fatal("shutdown concealed checkpoint error")
				}
				if err := f.server.Shutdown(); err == nil {
					t.Fatal("repeated shutdown hid the outstanding checkpoint error")
				}
				if err := os.Rename(filepath.Join(dir, "saved"), filepath.Join(dir, "checkpoints")); err != nil {
					t.Fatal(err)
				}
				if err := f.server.Shutdown(); err != nil || f.server.worldPersistence.isActive(f.record.ID) {
					t.Fatalf("shutdown did not complete after recovery: %v", err)
				}
				return
			}
			f.server.handleWorldClose(f.host, proto.Message{Args: []string{f.record.ID}})
			assertSessionMessage(t, f.host, "WORLD_ERROR close state_write_failed")
			if !f.server.worldPersistence.isActive(f.record.ID) || (failure == "flush" && len(state.durableDirty) != 1) {
				t.Fatal("discarded unsaved session")
			}
		})
	}
}

func TestRepairPrivateItemIsScopedToRequester(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	st := f.server.worldPersistence.active[f.record.ID]
	st.durableEntities["entity:worlditem:ore"] = persistedDurableEntity{Kind: "worlditem", UID: "ore", SchemaVersion: 1}
	own := newPlayerState([]byte("1\nINV\tore\t42\n"))
	st.playerStates[playerStateEntity(f.creator)] = own
	req := proto.Message{Type: proto.TypeWorldRepairReq, Args: []string{f.record.ID, "worlditem:ore", "inventory"}}
	if err := proto.ValidateClientMessage(req); err != nil {
		t.Fatal(err)
	}
	f.server.handleWorldRepair(f.host, req)
	msg := assertSessionMessage(t, f.host, "")
	if msg.Type != proto.TypeWorldRestorePlayerState || msg.Arg(3) != own.Payload || msg.Arg(4) != "ore" {
		t.Fatal("invalid scoped reply")
	}
	if msg = assertSessionMessage(t, f.host, ""); msg.Type != proto.TypeWorldRestoreEntity || msg.Arg(3) != "ore" || msg.Arg(4) != "0" {
		t.Fatal("missing tombstone")
	}
	if len(f.member.Send) > 0 {
		t.Fatal("private repair leaked")
	}
	req.Args[1] = "container:box"
	f.server.handleWorldRepair(f.host, req)
	assertSessionMessage(t, f.host, "WORLD_ERROR repair invalid_entity_kind")
}
