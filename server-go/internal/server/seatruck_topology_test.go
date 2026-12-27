package server

import (
	"encoding/base64"
	"strings"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/seatrucktopology"
)

const serverTopologyChain = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
const serverTopologySplit = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"

func TestSeaTruckTopologyRequiresLeaseMergesAndPersists(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)

	// The topology reducer has its own lease boundary and cannot be changed
	// through the ordinary vehicle field path.
	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"seatrucktopology", "world", "delta", serverTopologyChain},
	})
	assertSessionMessage(t, f.member,
		"LEASE_DENIED mutation seatrucktopology:world not_owned")

	f.acquireLease(t, f.member, "topology-1", "seatrucktopology:world")
	f.server.handleEntityFields(f.member, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"seatrucktopology", "world", "delta", serverTopologyChain},
	})
	received := assertSessionMessage(t, f.host, "")
	memberEcho := assertSessionMessage(t, f.member, "")
	if received.Type != proto.TypeEntityFields ||
		received.Arg(1) != "seatrucktopology" ||
		received.Arg(2) != "world" ||
		received.Arg(3) != "generation" ||
		received.Arg(4) != "1" ||
		received.Arg(5) != "snapshot" ||
		received.Arg(6) != serverTopologyChain {
		t.Fatalf("topology broadcast = %#v", received)
	}
	if memberEcho.Type != proto.TypeEntityFields {
		t.Fatalf("topology owner echo = %#v", memberEcho)
	}
	f.server.handleLeaseRelease(f.member, proto.Message{
		Args: []string{"seatrucktopology:world"},
	})
	f.acquireLease(t, f.host, "topology-2", "seatrucktopology:world")

	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"seatrucktopology", "world", "delta", serverTopologySplit},
	})
	splitMessage := assertSessionMessage(t, f.host, "")
	memberSplit := assertSessionMessage(t, f.member, "")
	if memberSplit.Type != proto.TypeEntityFields ||
		memberSplit.Arg(4) != "2" {
		t.Fatalf("member split broadcast = %#v", memberSplit)
	}
	if splitMessage.Arg(4) != "2" {
		t.Fatalf("split generation = %#v", splitMessage)
	}
	state, err := seatrucktopology.ParseSnapshot(splitMessage.Arg(6))
	if err != nil {
		t.Fatal(err)
	}
	if state.Nodes["A"].Rear != "-" || state.Nodes["B"].Front != "-" ||
		state.Nodes["A"].Group != "main:A" || state.Nodes["B"].Group != "mod:B" {
		t.Fatalf("split topology = %#v", state)
	}
	// Once split into its own module group, the detached segment can own its
	// own driver authority without becoming a second owner of the main cab.
	acquireSimulationKind(
		t, f, f.host, "detached-module-driver", "vehicle:B", "exclusive")

	bad := base64.RawURLEncoding.EncodeToString([]byte(
		"2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\t-\t-\tmain:A\n"))
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"seatrucktopology", "world", "delta", bad},
	})
	assertSessionMessage(t, f.host, "WORLD_ERROR seatruck invalid_topology_delta")

	f.server.worldPersistence.mu.Lock()
	entity := f.server.worldPersistence.active[f.record.ID].durableEntities[durableEntityKey("seatrucktopology", "world")]
	f.server.worldPersistence.mu.Unlock()
	if !entity.Present || entity.Fields["generation"] != "2" {
		t.Fatalf("persisted topology = %#v", entity)
	}
}

func TestInvalidSeaTruckGraphsNeverAdvanceRevision(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.acquireLease(t, f.host, "topology-invalid", "seatrucktopology:world")
	cases := []struct {
		raw    string
		expect string
	}{
		{
			raw:    "2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\t-\t-\tmain:A\n",
			expect: "WORLD_ERROR seatruck invalid_topology_delta",
		},
		{
			raw:    "2\nS\tA\tmain\tB\tB\tmain:A\nS\tB\tstorage\tA\tA\tmain:A\n",
			expect: "WORLD_ERROR seatruck invalid_topology_delta",
		},
		{
			raw:    "2\nS\tA\tmain\t-\t-\tmain:A\nS\tA\tstorage\t-\t-\tmod:A\n",
			expect: "WORLD_ERROR seatruck invalid_topology_delta",
		},
		{
			raw:    "2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\tA\t-\tmod:B\n",
			expect: "WORLD_ERROR seatruck invalid_topology_delta",
		},
		{
			raw:    "2\nS\tA\tmodule\tB\t-\tmod:A\nS\tB\tmain\t-\tA\tmod:A\n",
			expect: "WORLD_ERROR seatruck invalid_topology_delta",
		},
	}
	for _, test := range cases {
		encoded := base64.RawURLEncoding.EncodeToString([]byte(test.raw))
		f.server.handleEntityFields(f.host, proto.Message{
			Type: proto.TypeEntityFields,
			Args: []string{"seatrucktopology", "world", "delta", encoded},
		})
		assertSessionMessage(t, f.host, test.expect)
	}
	oversized := "A" + strings.Repeat("x", 32*1024)
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{"seatrucktopology", "world", "delta", oversized},
	})
	assertSessionMessage(t, f.host, "WORLD_ERROR entity invalid_entity_fields")
	record, err := f.manager.Get(f.record.ID)
	if err != nil || record.LatestRevision != 0 {
		t.Fatalf("invalid topology advanced revision: %#v, %v", record, err)
	}
	if entity, ok := f.server.worldPersistence.currentDurableEntity(
		f.record.ID, "seatrucktopology", "world"); ok || entity.Present {
		t.Fatalf("invalid topology became materialized: %#v", entity)
	}
}
