package server

import (
	"errors"
	"strconv"
	"strings"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldsim"
)

func simulationEntity(value string) bool {
	return strings.HasPrefix(value, "creature:") ||
		strings.HasPrefix(value, "vehicle:") ||
		strings.HasPrefix(value, "basemachine:")
}

func (s *Server) handleSimAcquire(c *hub.Client, msg proto.Message) {
	requestID, entity := msg.Arg(0), msg.Arg(1)
	actor, denyCode := s.sessionActor(c)
	if denyCode != "" {
		s.simDeny(c, requestID, entity, denyCode)
		return
	}
	if len(msg.Args) != 4 || requestID == "" || len(requestID) > 64 ||
		!simulationEntity(entity) || len(entity) > 512 {
		s.simDeny(c, requestID, entity, "invalid_request")
		return
	}
	ttlMillis, ttlErr := strconv.ParseInt(msg.Arg(3), 10, 64)
	if ttlErr != nil || ttlMillis < 1000 || ttlMillis > 30000 {
		s.simDeny(c, requestID, entity, "invalid_ttl")
		return
	}
	key := scopedLeaseEntity(c.Room.ID, entity)
	ttl := time.Duration(ttlMillis) * time.Millisecond
	vehicle := strings.HasPrefix(entity, "vehicle:")
	if vehicle && msg.Arg(2) != string(worldsim.Exclusive) {
		// Idle vehicles are restored on every client. Only a client that
		// currently has a driver may claim exclusive vehicle authority.
		s.simDeny(c, requestID, entity, "invalid_request")
		return
	}
	if vehicle && s.worldPersistence != nil &&
		s.worldPersistence.isAttachedSeaTruckModule(
			c.Room.ID, strings.TrimPrefix(entity, "vehicle:")) {
		// Connected modules inherit the main cab's driver authority. A module
		// that has been split into its own group starts owning itself only
		// after the topology commit removes it from main:* groups.
		s.simDeny(c, requestID, entity, "invalid_request")
		return
	}
	var lease worldsim.Lease
	var err error
	if msg.Arg(2) == string(worldsim.Exclusive) &&
		strings.HasPrefix(entity, "basemachine:") {
		lease, err = s.worldSimulations.AcquireExclusive(
			key, string(actor), c.PlayerID, ttl)
	} else if vehicle {
		// A real driver holds the vehicle until explicit exit, disconnect or
		// cleanup. A background pause must not release it to an observer.
		lease, err = s.worldSimulations.AcquireSticky(
			key, string(actor), c.PlayerID)
	} else {
		lease, err = s.worldSimulations.Acquire(
			key, string(actor), c.PlayerID, worldsim.Kind(msg.Arg(2)), ttl)
	}
	if err != nil {
		code := "invalid_request"
		switch {
		case errors.Is(err, worldsim.ErrBusy):
			code = "busy"
		case errors.Is(err, worldsim.ErrKindChange):
			code = "kind_change"
		}
		s.simDeny(c, requestID, entity, code)
		return
	}
	c.SendMessage(proto.Build(proto.TypeSimGranted, requestID, entity,
		strconv.FormatInt(lease.ExpiresAt.UnixMilli(), 10),
		strconv.FormatUint(lease.Epoch, 10)))
	s.broadcastSimChanged(c.Room.ID, entity, c.PlayerID, string(actor),
		string(lease.Kind), lease.Epoch)
}

func (s *Server) handleSimRenew(c *hub.Client, msg proto.Message) {
	requestID, entity := msg.Arg(0), msg.Arg(1)
	actor, denyCode := s.sessionActor(c)
	if denyCode != "" {
		s.simDeny(c, requestID, entity, denyCode)
		return
	}
	if len(msg.Args) != 3 || !simulationEntity(entity) {
		s.simDeny(c, requestID, entity, "invalid_request")
		return
	}
	ttlMillis, err := strconv.ParseInt(msg.Arg(2), 10, 64)
	if err != nil || ttlMillis < 1000 || ttlMillis > 30000 {
		s.simDeny(c, requestID, entity, "invalid_ttl")
		return
	}
	lease, err := s.worldSimulations.Renew(
		scopedLeaseEntity(c.Room.ID, entity), string(actor), c.PlayerID,
		time.Duration(ttlMillis)*time.Millisecond)
	if err != nil {
		s.simDeny(c, requestID, entity, "not_owner")
		return
	}
	c.SendMessage(proto.Build(proto.TypeSimGranted, requestID, entity,
		strconv.FormatInt(lease.ExpiresAt.UnixMilli(), 10),
		strconv.FormatUint(lease.Epoch, 10)))
	s.broadcastSimChanged(c.Room.ID, entity, c.PlayerID, string(actor),
		string(lease.Kind), lease.Epoch)
}

func (s *Server) handleSimRelease(c *hub.Client, msg proto.Message) {
	if s.worldSimulations == nil || c.Room == nil || len(msg.Args) != 1 {
		return
	}
	actor, ok := s.leaseActor(c)
	if !ok || !simulationEntity(msg.Arg(0)) {
		return
	}
	if s.worldSimulations.Release(
		scopedLeaseEntity(c.Room.ID, msg.Arg(0)), string(actor), c.PlayerID) {
		if p := s.worldPersistence; p != nil && strings.HasPrefix(msg.Arg(0), "vehicle:") {
			if err := p.flushParkedVehicle(c.Room.ID, strings.TrimPrefix(msg.Arg(0), "vehicle:")); err != nil {
				s.worldError(c, "vehicle", "state_write_failed")
			}
		}
		s.broadcastSimChanged(c.Room.ID, msg.Arg(0), 0, "", "", 0)
	}
}

func (s *Server) simDeny(c *hub.Client, requestID, entity, code string) {
	if c == nil || requestID == "" || len(requestID) > 64 || entity == "" {
		return
	}
	c.SendMessage(proto.Build(proto.TypeSimDenied, requestID, entity, code))
}

func (s *Server) broadcastSimChanged(
	worldID, entity string, playerID int, actor, kind string, epoch uint64,
) {
	message := proto.Build(proto.TypeSimChanged, entity,
		strconv.Itoa(playerID), actor, kind, strconv.FormatUint(epoch, 10))
	if runtimeRoom, ok := s.worldRuntime.get(worldID); ok {
		runtimeRoom.Broadcast(message, 0)
	}
}

func (s *Server) canWriteSimulation(
	c *hub.Client, actor identity.ID, entity string,
) bool {
	if c == nil || c.Room == nil || s.worldSimulations == nil {
		return false
	}
	key := scopedLeaseEntity(c.Room.ID, entity)
	return s.worldSimulations.Authorize(
		key, string(actor), c.PlayerID) == nil
}

// canPublishVehicleMotion protects the legacy high-frequency ENT/VEHH lanes.
// Protocol v4 has no rolling-upgrade compatibility mode: in a persistent
// World only the current sticky driver may publish vehicle motion or HUD state.
func (s *Server) canPublishVehicleMotion(c *hub.Client, uid string) bool {
	if c == nil || c.Room == nil || uid == "" {
		return false
	}
	if s.worldPersistence == nil || !s.worldPersistence.isActive(c.Room.ID) {
		return true
	}
	actor, denyCode := s.sessionActor(c)
	if denyCode != "" {
		return false
	}
	return s.canWriteSimulation(c, actor, "vehicle:"+uid)
}

func (s *Server) releaseSimulationHolder(
	worldID string, actor identity.ID, playerID int,
) {
	if s.worldSimulations == nil || worldID == "" || !actor.Valid() {
		return
	}
	s.broadcastReleasedSimulations(
		worldID,
		s.worldSimulations.ReleaseHolder(
			worldID+"\x00", string(actor), playerID),
	)
}

func (s *Server) releaseSimulationIdentity(
	worldID string, actor identity.ID,
) {
	if s.worldSimulations == nil || worldID == "" || !actor.Valid() {
		return
	}
	s.broadcastReleasedSimulations(
		worldID,
		s.worldSimulations.ReleaseIdentityScope(
			worldID+"\x00", string(actor)),
	)
}

func (s *Server) broadcastReleasedSimulations(
	worldID string, keys []string,
) {
	prefix := worldID + "\x00"
	for _, key := range keys {
		s.broadcastSimChanged(worldID, strings.TrimPrefix(key, prefix),
			0, "", "", 0)
	}
}

func (s *Server) releaseSimulationScope(worldID string) {
	if s.worldSimulations == nil || worldID == "" {
		return
	}
	s.worldSimulations.ReleaseScope(worldID + "\x00")
}
