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
	record, err := s.worlds.Get(msg.Arg(0))
	if err != nil {
		s.worldError(c, "members", worldErrorCode(err))
		return
	}
	if record.Status == world.StatusDeleting || record.Status == world.StatusDeleted {
		s.worldError(c, "members", "not_found")
		return
	}
	ids := make([]identity.ID, 0, len(record.Members))
	ids = append(ids, record.Members...)
	sort.Slice(ids, func(i, j int) bool {
		iCreator := ids[i] == record.Creator
		jCreator := ids[j] == record.Creator
		if iCreator != jCreator {
			return iCreator
		}
		return ids[i] < ids[j]
	})
	for _, id := range ids {
		online := 0
		if s.worldIdentityOnline(record.ID, id) {
			online = 1
		}
		c.SendMessage(proto.Build(proto.TypeWorldMember,
			record.ID, string(id), string(record.RoleOf(id)),
			boolDigit(online == 1), s.worldIdentityDisplayName(record, id)))
	}
	if record.Creator == actor {
		for _, applicant := range record.Applications {
			c.SendMessage(proto.Build(
				proto.TypeWorldApplicant, record.ID, string(applicant)))
		}
	}
	c.SendMessage(proto.Build(proto.TypeWorldMembersEnd, record.ID))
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
	record, err := s.worlds.Get(msg.Arg(0))
	if err != nil {
		s.worldError(c, "kick", worldErrorCode(err))
		return
	}
	if record.Creator != actor {
		s.worldError(c, "kick", "not_creator")
		return
	}
	if target == record.Creator || !record.IsMember(target) {
		s.worldError(c, "kick", "forbidden")
		return
	}
	targetClients := s.worldIdentityClients(record.ID, target)
	// Remove the live connection first. If the target currently coordinates
	// the World, this performs the normal checkpointed handoff before durable
	// membership is changed.
	for _, targetClient := range targetClients {
		s.leaveRoom(targetClient, "kicked")
	}
	record, err = s.worlds.KickMember(actor, target, record.ID)
	if err != nil {
		s.worldError(c, "kick", worldErrorCode(err))
		return
	}
	s.revokeIdentityWorldAuthority(record.ID, target)
	update := s.broadcastWorldMemberUpdate(c, record.ID, target, "kicked")
	for _, targetClient := range targetClients {
		targetClient.SendMessage(update)
	}
}

func (s *Server) handleWorldMemberApprove(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "approve", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "approve", "identity_required")
		return
	}
	target, err := identity.Parse(msg.Arg(1))
	if err != nil {
		s.worldError(c, "approve", "invalid_identity")
		return
	}
	record, err := s.worlds.ApproveApplication(actor, target, msg.Arg(0))
	if err != nil {
		s.worldError(c, "approve", worldErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldApplicantDecided,
		record.ID, string(target), "accepted"))
	s.sendWorldIdentity(target,
		proto.Build(proto.TypeWorldJoinAccepted, record.ID))
	s.broadcastWorldMemberUpdate(c, record.ID, target, string(world.RoleMember))
}

func (s *Server) handleWorldMemberReject(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "reject", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "reject", "identity_required")
		return
	}
	target, err := identity.Parse(msg.Arg(1))
	if err != nil {
		s.worldError(c, "reject", "invalid_identity")
		return
	}
	record, err := s.worlds.RejectApplication(actor, target, msg.Arg(0))
	if err != nil {
		s.worldError(c, "reject", worldErrorCode(err))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldApplicantDecided,
		record.ID, string(target), "rejected"))
	s.sendWorldIdentity(target,
		proto.Build(proto.TypeWorldJoinRejected, record.ID))
}

func (s *Server) handleWorldLeaveRoom(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "leave", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "leave", "identity_required")
		return
	}
	worldID := msg.Arg(0)
	record, err := s.worlds.Get(worldID)
	if err != nil {
		s.worldError(c, "leave", worldErrorCode(err))
		return
	}
	if record.Creator == actor {
		s.worldError(c, "leave", "transfer_required")
		return
	}
	if !record.IsMember(actor) {
		s.worldError(c, "leave", "not_member")
		return
	}
	if c.Room != nil && c.Room.ID == worldID {
		s.leaveRoom(c, "left the room")
	}
	record, err = s.worlds.LeaveWorld(actor, worldID)
	if err != nil {
		s.worldError(c, "leave", worldErrorCode(err))
		return
	}
	s.revokeIdentityWorldAuthority(record.ID, actor)
	c.SendMessage(proto.Build(proto.TypeWorldLeft, record.ID))
}

func (s *Server) handleWorldTransferCreator(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "transfer", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "transfer", "identity_required")
		return
	}
	target, err := identity.Parse(msg.Arg(1))
	if err != nil {
		s.worldError(c, "transfer", "invalid_identity")
		return
	}
	record, err := s.worlds.TransferCreator(actor, target, msg.Arg(0))
	if err != nil {
		s.worldError(c, "transfer", worldErrorCode(err))
		return
	}
	toTarget := proto.Build(proto.TypeWorldMemberUpdated,
		record.ID, string(target), string(world.RoleCreator))
	toActor := proto.Build(proto.TypeWorldMemberUpdated,
		record.ID, string(actor), string(world.RoleMember))
	s.sendWorldIdentity(target, toTarget)
	c.SendMessage(toActor)
	if runtimeRoom, ok := s.worldRuntime.get(record.ID); ok {
		runtimeRoom.Broadcast(toTarget, 0)
	}
}

func (s *Server) broadcastWorldMemberUpdate(
	requester *hub.Client, worldID string, target identity.ID, role string,
) []byte {
	message := proto.Build(proto.TypeWorldMemberUpdated,
		worldID, string(target), role)
	if runtimeRoom, ok := s.worldRuntime.get(worldID); ok {
		runtimeRoom.Broadcast(message, 0)
		return message
	}
	requester.SendMessage(message)
	return message
}

func (s *Server) worldIdentityOnline(worldID string, target identity.ID) bool {
	return s.identityConnected(target)
}

func (s *Server) worldHasOnlineMember(record world.Record) bool {
	for _, member := range record.Members {
		if s.identityConnected(member) {
			return true
		}
	}
	return false
}

func (s *Server) identityConnected(target identity.ID) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, client := range s.clients {
		if client == nil {
			continue
		}
		id, err := identity.Parse(client.PersistentID)
		if err == nil && id == target {
			return true
		}
	}
	return false
}

func (s *Server) worldIdentityDisplayName(
	record world.Record, target identity.ID,
) string {
	if name := s.connectedIdentityName(target); name != "" {
		return name
	}
	if target == record.Creator {
		return record.HostName
	}
	return ""
}

func (s *Server) connectedIdentityName(target identity.ID) string {
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, client := range s.clients {
		if client == nil || client.Name == "" {
			continue
		}
		id, err := identity.Parse(client.PersistentID)
		if err == nil && id == target {
			return client.Name
		}
	}
	return ""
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

func (s *Server) sendWorldIdentity(target identity.ID, message []byte) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for _, client := range s.clients {
		if client == nil {
			continue
		}
		id, err := identity.Parse(client.PersistentID)
		if err == nil && id == target {
			client.SendMessage(message)
		}
	}
}

func boolDigit(value bool) string {
	if value {
		return "1"
	}
	return "0"
}
