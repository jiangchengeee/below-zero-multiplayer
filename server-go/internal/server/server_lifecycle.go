package server

import (
	"errors"
	"fmt"
	"log"
)

// Shutdown freezes and checkpoints every active persistent world while
// excluding concurrent message dispatch. main calls it for SIGTERM/SIGINT.
func (s *Server) Shutdown() error {
	s.dispatchMu.Lock()
	defer s.dispatchMu.Unlock()
	// Keep dispatch frozen on retry. Worlds that completed shutdown were
	// detached already, while a failed checkpoint must be tried again.
	s.stopping = true
	if s.worldPersistence == nil {
		return nil
	}
	var failures []error
	for _, worldID := range s.worldPersistence.activeIDs() {
		err := s.worldPersistence.checkpoint(worldID)
		if err == nil && s.worlds != nil {
			_, err = s.worlds.SuspendIfActive(worldID)
		}
		s.revokeWorldScopeAuthority(worldID)
		if err == nil {
			err = s.worldPersistence.detach(worldID)
		}
		if err != nil {
			failures = append(failures, fmt.Errorf("%s: %w", worldID, err))
			continue
		}
		log.Printf("[世界] 优雅停机已 checkpoint %s", worldID)
	}
	return errors.Join(failures...)
}
