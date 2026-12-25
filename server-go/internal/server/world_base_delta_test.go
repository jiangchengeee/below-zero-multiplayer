package server

import (
	"strconv"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func testBaseDeltaArgs(key string, cellX int, removed bool) []string {
	meta := baseGeometryMeta{
		Key: key,
		PX:  10, PY: 0, PZ: 0,
		QX: 0, QY: 0, QZ: 0, QW: 1,
		ShapeX: 4, ShapeY: 2, ShapeZ: 4,
		OffsetX: 0, OffsetY: 0, OffsetZ: 0,
		AnchorX: 0, AnchorY: 0, AnchorZ: 0,
	}
	cell := persistedBaseCell{
		Present: !removed,
		BaseKey: key,
		X:       int32(cellX), Y: 0, Z: 0,
		CellType: 1,
		Faces:    []byte{1, 1, 1, 1, 1, 1},
	}
	if removed {
		cell.CellType = 0
		cell.Faces = []byte{0, 0, 0, 0, 0, 0}
	}
	return baseMetaArgs(meta, []persistedBaseCell{cell})
}

func TestBaseDeltaMergesDifferentCellsAndSurvivesRestart(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	f.server.handleEntityLoaded(f.host, proto.Message{
		Args: []string{"base", "base-a"},
	})
	f.server.handleEntityLoaded(f.member, proto.Message{
		Args: []string{"base", "base-a"},
	})

	argsHost := testBaseDeltaArgs("base-a", 0, false)
	f.acquireLease(t, f.host, "base-host", "base:base-a")
	f.server.handleBaseDelta(f.host, proto.Message{Args: argsHost})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"base:base-a"}})
	toMember := assertSessionMessage(t, f.member, "")
	if toMember.Type != proto.TypeBaseDelta || toMember.Arg(1) != "base-a" {
		t.Fatalf("member base delta = %#v", toMember)
	}
	drainSessionMessages(f.host)

	argsMember := testBaseDeltaArgs("base-a", 1, false)
	f.acquireLease(t, f.member, "base-member", "base:base-a")
	f.server.handleBaseDelta(f.member, proto.Message{Args: argsMember})
	f.server.handleLeaseRelease(f.member, proto.Message{Args: []string{"base:base-a"}})
	toHost := assertSessionMessage(t, f.host, "")
	if toHost.Type != proto.TypeBaseDelta || toHost.Arg(1) != "base-a" {
		t.Fatalf("host base delta = %#v", toHost)
	}

	f.server.worldPersistence.mu.Lock()
	state := f.server.worldPersistence.active[f.record.ID]
	cells := state.baseCells["base-a"]
	if !cells["0,0,0"].Present || !cells["1,0,0"].Present || len(cells) != 2 {
		f.server.worldPersistence.mu.Unlock()
		t.Fatalf("merged base cells = %#v", cells)
	}
	f.server.worldPersistence.mu.Unlock()

	// Removing cell 0 must not remove cell 1 written by the other player.
	argsRemove := testBaseDeltaArgs("base-a", 0, true)
	drainSessionMessages(f.member)
	drainSessionMessages(f.host)
	f.acquireLease(t, f.member, "base-remove", "base:base-a")
	f.server.handleBaseDelta(f.member, proto.Message{Args: argsRemove})
	f.server.handleLeaseRelease(f.member, proto.Message{Args: []string{"base:base-a"}})
	assertSessionMessage(t, f.host, "")

	f.server.worldPersistence.mu.Lock()
	cells = f.server.worldPersistence.active[f.record.ID].baseCells["base-a"]
	if cells["0,0,0"].Present || !cells["1,0,0"].Present {
		f.server.worldPersistence.mu.Unlock()
		t.Fatalf("tombstone merge = %#v", cells)
	}
	f.server.worldPersistence.mu.Unlock()

	record, err := f.manager.Get(f.record.ID)
	if err != nil {
		t.Fatal(err)
	}
	f.server.worldPersistence.finish(f.record.ID)
	if err := f.server.worldPersistence.prepare(f.record.ID, record.LatestRevision); err != nil {
		t.Fatal(err)
	}
	f.server.worldPersistence.mu.Lock()
	reloaded := f.server.worldPersistence.active[f.record.ID].baseCells["base-a"]
	f.server.worldPersistence.mu.Unlock()
	if reloaded["0,0,0"].Present || !reloaded["1,0,0"].Present {
		t.Fatalf("base cells after reopen = %#v", reloaded)
	}
}

func TestBaseDeltaRejectsPlacementMutationAndInvalidCells(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.acquireLease(t, f.host, "base-init", "base:base-a")
	first := testBaseDeltaArgs("base-a", 0, false)
	f.server.handleBaseDelta(f.host, proto.Message{Args: first})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"base:base-a"}})
	drainSessionMessages(f.host)

	second := append([]string(nil), first...)
	second[1] = "99" // immutable placement X
	f.acquireLease(t, f.host, "base-move", "base:base-a")
	f.server.handleBaseDelta(f.host, proto.Message{Args: second})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"base:base-a"}})
	assertSessionMessage(t, f.host, "WORLD_ERROR base state_write_failed")

	bad := append([]string(nil), first...)
	bad[17] = "not-base64"
	f.acquireLease(t, f.host, "base-bad", "base:base-a")
	f.server.handleBaseDelta(f.host, proto.Message{Args: bad})
	f.server.handleLeaseRelease(f.host, proto.Message{Args: []string{"base:base-a"}})
	assertSessionMessage(t, f.host, "WORLD_ERROR base invalid_base_delta")

	meta, cells, err := parseBaseMeta(first)
	if err != nil || meta.Key != "base-a" || len(cells) != 1 ||
		strconv.Itoa(len(cells)) != "1" {
		t.Fatalf("parsed base delta = %#v %#v %v", meta, cells, err)
	}
}
