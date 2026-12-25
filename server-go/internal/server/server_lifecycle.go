package server

import "log"

// Shutdown freezes and checkpoints every active persistent world while
// excluding concurrent message dispatch. main calls it for SIGTERM/SIGINT.
func (s *Server) Shutdown() {
	s.dispatchMu.Lock()
	defer s.dispatchMu.Unlock()
	if s.stopping {
		return
	}
	s.stopping = true
	if s.worldPersistence == nil {
		return
	}
	for _, worldID := range s.worldPersistence.activeIDs() {
		if s.worlds != nil {
			if _, err := s.worlds.SuspendIfActive(worldID); err != nil {
				log.Printf("[世界] 优雅停机冻结 %s 失败: %v", worldID, err)
			}
		}
		s.revokeWorldScopeAuthority(worldID)
		s.worldPersistence.finish(worldID)
		log.Printf("[世界] 优雅停机已 checkpoint %s", worldID)
	}
}
