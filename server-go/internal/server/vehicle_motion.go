package server

import (
	"math"
	"strconv"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

// The dispatch lock preserves the ownership check through this update.
// ENT may move a known free cab, never create a vehicle or undock it.
func (p *worldPersistence) observeDriverMotion(worldID string, actor identity.ID, msg proto.Message) error {
	uid := msg.Arg(0)
	if len(msg.Args) != 9 || !validDurableUID(uid) {
		return nil
	}
	current, ok := p.currentDurableEntity(worldID, "vehicle", uid)
	if !ok || !current.Present || current.Fields["class"] != "seatruck" || current.Fields["docked"] != "0" {
		return nil
	}
	pose := map[string]string{"pose_rev": "2"}
	norm := 0.0
	for i, key := range []string{"x", "y", "z", "qx", "qy", "qz", "qw"} {
		val := msg.Arg(i + 1)
		if !validDurableField("vehicle", key, val) {
			return nil
		}
		pose[key] = val
		if i >= 3 {
			q, _ := strconv.ParseFloat(val, 64)
			norm += q * q
		}
	}
	if math.Abs(norm-1) > 0.01 || p.isAttachedSeaTruckModule(worldID, uid) {
		return nil
	}
	_, _, err := p.applyDurableEntity(worldID, actor, "vehicle", uid, pose, false)
	return err
}

func (p *worldPersistence) flushParkedVehicle(worldID, uid string) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	if state := p.active[worldID]; state != nil {
		if _, dirty := state.durableDirty[durableEntityKey("vehicle", uid)]; dirty {
			return p.flushDirtyDurableLocked(worldID, state)
		}
	}
	return nil
}
