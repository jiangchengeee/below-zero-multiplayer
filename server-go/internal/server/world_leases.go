package server

import (
	"errors"
	"log"
	"strconv"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldlease"
)

func scopedLeaseEntity(worldID, entity string) string {
	return worldID + "\x00" + entity
}

func validLeaseRequest(requestID, entity string) bool {
	return requestID != "" && len(requestID) <= 64 &&
		entity != "" && len(entity) <= 512
}

func (s *Server) leaseActor(c *hub.Client) (identity.ID, bool) {
	if s.worldPersistence == nil || c.Room == nil ||
		!s.worldPersistence.isActive(c.Room.ID) {
		return "", false
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		return "", false
	}
	if err := s.worlds.CheckMember(actor, c.Room.ID); err != nil {
		return "", false
	}
	return actor, true
}

// sessionActor returns a stable denial code instead of collapsing every
// failure into "invalid request". New write paths use this so clients can
// distinguish non-member and not-in-session states.
func (s *Server) sessionActor(c *hub.Client) (identity.ID, string) {
	if c == nil || c.PlayerID == 0 || c.Room == nil ||
		s.worldPersistence == nil || s.worlds == nil ||
		!s.worldPersistence.isActive(c.Room.ID) {
		return "", "not_in_session"
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		return "", "identity_required"
	}
	if err := s.worlds.CheckMember(actor, c.Room.ID); err != nil {
		return "", worldErrorCode(err)
	}
	return actor, ""
}

func (s *Server) handleLeaseAcquire(c *hub.Client, msg proto.Message) {
	actor, ok := s.leaseActor(c)
	requestID, entity := msg.Arg(0), msg.Arg(1)
	if !ok || len(msg.Args) != 4 || !validLeaseRequest(requestID, entity) {
		s.leaseDeny(c, requestID, entity, "invalid_request")
		return
	}
	ttlMillis, err := strconv.ParseInt(msg.Arg(3), 10, 64)
	if err != nil || ttlMillis < 1000 || ttlMillis > 30000 {
		s.leaseDeny(c, requestID, entity, "invalid_ttl")
		return
	}
	lease, err := s.worldLeases.AcquireRequest(
		scopedLeaseEntity(c.Room.ID, entity), actor, c.PlayerID,
		worldlease.Kind(msg.Arg(2)), time.Duration(ttlMillis)*time.Millisecond, requestID,
	)
	if err != nil {
		key := scopedLeaseEntity(c.Room.ID, entity)
		simOwner := 0
		if s.worldSimulations != nil && simulationEntity(entity) {
			sim, _ := s.worldSimulations.Get(key)
			simOwner = sim.PlayerID
		}
		log.Printf("[租约] deny world=%s player=%d req=%q entity=%q code=%s leaseOwner=%d simOwner=%d",
			c.Room.ID, c.PlayerID, requestID, entity, leaseErrorCode(err),
			s.worldLeases.OwnerPlayerID(key), simOwner)
		s.leaseDeny(c, requestID, entity, leaseErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeLeaseGranted, requestID, entity,
		strconv.FormatInt(lease.ExpiresAt.UnixMilli(), 10)))
}

func (s *Server) handleLeaseRenew(c *hub.Client, msg proto.Message) {
	actor, ok := s.leaseActor(c)
	requestID, entity := msg.Arg(0), msg.Arg(1)
	if !ok || len(msg.Args) != 3 || !validLeaseRequest(requestID, entity) {
		s.leaseDeny(c, requestID, entity, "invalid_request")
		return
	}
	ttlMillis, err := strconv.ParseInt(msg.Arg(2), 10, 64)
	if err != nil || ttlMillis < 1000 || ttlMillis > 30000 {
		s.leaseDeny(c, requestID, entity, "invalid_ttl")
		return
	}
	lease, err := s.worldLeases.Renew(
		scopedLeaseEntity(c.Room.ID, entity), actor, c.PlayerID,
		time.Duration(ttlMillis)*time.Millisecond,
	)
	if err != nil {
		s.leaseDeny(c, requestID, entity, leaseErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeLeaseGranted, requestID, entity,
		strconv.FormatInt(lease.ExpiresAt.UnixMilli(), 10)))
}

func (s *Server) handleLeaseRelease(c *hub.Client, msg proto.Message) {
	actor, ok := s.leaseActor(c)
	if !ok || len(msg.Args) < 1 || len(msg.Args) > 2 || msg.Arg(0) == "" || len(msg.Arg(0)) > 512 {
		return
	}
	if len(msg.Args) == 2 && !validLeaseRequest(msg.Arg(1), msg.Arg(0)) {
		return
	}
	s.worldLeases.ReleaseRequest(
		scopedLeaseEntity(c.Room.ID, msg.Arg(0)), actor, c.PlayerID, msg.Arg(1))
}

func (s *Server) leaseDeny(c *hub.Client, requestID, entity, code string) {
	if c == nil || requestID == "" || len(requestID) > 64 {
		return
	}
	c.SendMessage(proto.Build(proto.TypeLeaseDenied, requestID, entity, code))
}

func (s *Server) requireLease(c *hub.Client, entity string) (identity.ID, bool) {
	actor, ok := s.leaseActor(c)
	if !ok {
		s.worldError(c, "sync", "not_in_session")
		return "", false
	}
	err := s.worldLeases.Authorize(
		scopedLeaseEntity(c.Room.ID, entity), actor, c.PlayerID)
	if err == nil {
		return actor, true
	}
	c.SendMessage(proto.Build(proto.TypeLeaseDenied, "mutation", entity, leaseErrorCode(err)))
	return "", false
}

func leaseErrorCode(err error) string {
	switch {
	case errors.Is(err, worldlease.ErrBusy):
		return "busy"
	case errors.Is(err, worldlease.ErrNoLease):
		return "not_owned"
	case errors.Is(err, worldlease.ErrKindChange):
		return "kind_change"
	default:
		return "invalid_request"
	}
}

func (s *Server) trackPending(c *hub.Client, entity string) *worldlease.PendingGrant {
	if s.worldLeases == nil {
		return nil
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		return nil
	}
	return s.worldLeases.TrackPending(scopedLeaseEntity(c.Room.ID, entity), actor, c.PlayerID)
}
