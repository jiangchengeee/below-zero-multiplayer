package server

import "github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"

// revokeClientWorldAuthority removes one connection's writable authority.
// Simulation ownership is revoked before resource leases (including SeaTruck
// topology) because it is an independent authority and must never be inferred
// from a resource lease.
func (s *Server) revokeClientWorldAuthority(
	worldID string, actor identity.ID, playerID int,
) {
	if worldID == "" || !actor.Valid() {
		return
	}
	s.releaseSimulationHolder(worldID, actor, playerID)
	if s.worldLeases != nil {
		s.worldLeases.ReleaseHolderScope(worldID+"\x00", actor, playerID)
	}
}

// revokeIdentityWorldAuthority is used when membership itself revokes write
// access (kick or read-only downgrade). It removes every connection of that
// identity in this World, and no other World.
func (s *Server) revokeIdentityWorldAuthority(worldID string, actor identity.ID) {
	if worldID == "" || !actor.Valid() {
		return
	}
	s.releaseSimulationIdentity(worldID, actor)
	if s.worldLeases != nil {
		s.worldLeases.ReleaseIdentityScope(worldID+"\x00", actor)
	}
}

// revokeWorldScopeAuthority removes all writable owners before a World is
// suspended, closed, or stopped. It deliberately performs simulation cleanup
// first and resource/topology leases second.
func (s *Server) revokeWorldScopeAuthority(worldID string) {
	if worldID == "" {
		return
	}
	s.releaseSimulationScope(worldID)
	if s.worldLeases != nil {
		s.worldLeases.ReleaseScope(worldID + "\x00")
	}
}
