package server

import (
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
	"testing"
)

func TestVehicleConstruction(t *testing.T) {
	const raw = "2007,1,2,3,0,1,0,0"
	for _, bad := range []string{"2007,0", "2000,1,2,3,0,1,0,0", "2007,NaN,2,3,0,1,0,0", "2007,1,2,3,0,0,0,0", "2007,1,2,3,0,1,0,1"} {
		if validDurableField("vehicle", "build", bad) {
			t.Fatal(bad)
		}
	}
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	f.openAndRead(t, f.member, true)
	f.markRestored(t, f.host)
	f.markRestored(t, f.member)
	p := f.server.worldPersistence
	p.updatePosition(f.record.ID, f.host.PlayerID, worldspatial.Position{})
	if p.nearBuild(f.record.ID, f.host.PlayerID, worldspatial.Position{X: 100}) {
		t.Fatal("distant spawn")
	}
	f.server.handleEntityLoaded(f.member, proto.Message{Args: []string{"vehicle", "old"}})
	f.acquireLease(t, f.host, "new", "vehicle:cab")
	f.server.handleEntityFields(f.host, proto.Message{Type: proto.TypeEntityFields, Args: []string{"vehicle", "cab", "build", raw}})
	msg := assertSessionMessage(t, f.member, "")
	if msg.Type != proto.TypeEntityFields || msg.Arg(2) != "cab" || msg.Arg(4) != raw {
		t.Fatal(msg)
	}
	apply := func(fields map[string]string) error {
		_, _, err := p.applyDurableEntity(f.record.ID, "", "vehicle", "cab", fields, false)
		return err
	}
	if err := apply(map[string]string{"x": "20", "pose_rev": "2"}); err != nil {
		t.Fatal(err)
	}
	if err := apply(map[string]string{"build": raw}); err != nil {
		t.Fatal(err)
	}
	if apply(map[string]string{"build": "2008,1,2,3,0,1,0,0"}) == nil {
		t.Fatal("changed prefab")
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	v := p.active[f.record.ID].durableEntities["entity:vehicle:cab"]
	if v.Fields["x"] != "20" || v.Fields["class"] != "seatruck" {
		t.Fatal(v)
	}
}
