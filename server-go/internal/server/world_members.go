package server

import (
	"sort"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

func (s *Server) handleWorldMembers(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "members", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "members", "identity_required")
		return
	}
	record, err := s.worlds.GetForMember(actor, msg.Arg(0))
	if err != nil {
		s.worldError(c, "members", worldErrorCode(err))
		return
	}
	ids := make([]identity.ID, 0, len(record.Members)+len(record.Blocked))
	ids = append(ids, record.Members...)
	ids = append(ids, record.Blocked...)
	sort.Slice(ids, func(i, j int) bool { return ids[i] < ids[j] })
	for _, id := range ids {
		online := 0
		if s.worldIdentityOnline(record.ID, id) {
			online = 1
		}
		c.SendMessage(proto.Build(proto.TypeWorldMember,
			record.ID, string(id), string(record.RoleOf(id)),
			boolDigit(online == 1)))
	}
	c.SendMessage(proto.Build(proto.TypeWorldMembersEnd, record.ID))
}

func (s *Server) handleWorldMemberRole(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "role", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "role", "identity_required")
		return
	}
	target, err := identity.Parse(msg.Arg(1))
	if err != nil {
		s.worldError(c, "role", "invalid_identity")
		return
	}
	role := world.Role(msg.Arg(2))
	if role != world.RoleAdmin && role != world.RoleMember && role != world.RoleReadOnly {
		s.worldError(c, "role", "invalid_role")
		return
	}
	record, err := s.worlds.SetMemberRole(actor, target, msg.Arg(0), role)
	if err != nil {
		s.worldError(c, "role", worldErrorCode(err))
		return
	}
	if role == world.RoleReadOnly {
		s.revokeIdentityWorldAuthority(record.ID, target)
	}
	s.broadcastWorldMemberUpdate(c, record.ID, target, role)
}

func (s *Server) handleWorldMemberKick(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "kick", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "kick", "identity_required")
		return
	}
	target, err := identity.Parse(msg.Arg(1))
	if err != nil {
		s.worldError(c, "kick", "invalid_identity")
		return
	}
	record, err := s.worlds.KickMember(actor, target, msg.Arg(0))
	if err != nil {
		s.worldError(c, "kick", worldErrorCode(err))
		return
	}
	s.revokeIdentityWorldAuthority(record.ID, target)
	s.broadcastWorldMemberUpdate(c, record.ID, target, world.RoleBlocked)
	for _, targetClient := range s.worldIdentityClients(record.ID, target) {
		s.leaveRoom(targetClient, "kicked")
	}
}

func (s *Server) handleWorldMemberUnblock(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "unblock", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "unblock", "identity_required")
		return
	}
	target, err := identity.Parse(msg.Arg(1))
	if err != nil {
		s.worldError(c, "unblock", "invalid_identity")
		return
	}
	record, err := s.worlds.UnblockMember(actor, target, msg.Arg(0))
	if err != nil {
		s.worldError(c, "unblock", worldErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldMemberUpdated,
		record.ID, string(target), "unblocked"))
}

func (s *Server) broadcastWorldMemberUpdate(
	requester *hub.Client, worldID string, target identity.ID, role world.Role,
) {
	message := proto.Build(proto.TypeWorldMemberUpdated,
		worldID, string(target), string(role))
	if runtimeRoom, ok := s.worldRuntime.get(worldID); ok {
		runtimeRoom.Broadcast(message, 0)
		return
	}
	requester.SendMessage(message)
}

func (s *Server) worldIdentityOnline(worldID string, target identity.ID) bool {
	return len(s.worldIdentityClients(worldID, target)) != 0
}

func (s *Server) worldIdentityClients(
	worldID string, target identity.ID,
) []*hub.Client {
	s.mu.Lock()
	defer s.mu.Unlock()
	result := make([]*hub.Client, 0, 1)
	for _, client := range s.clients {
		if client == nil || client.Room == nil || client.Room.ID != worldID {
			continue
		}
		id, err := identity.Parse(client.PersistentID)
		if err == nil && id == target {
			result = append(result, client)
		}
	}
	return result
}

func boolDigit(value bool) string {
	if value {
		return "1"
	}
	return "0"
}
