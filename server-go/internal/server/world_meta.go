package server

import (
	"bytes"
	"encoding/base64"
	"image/jpeg"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

const maxWorldScreenshotBytes = 200 << 10

func (s *Server) handleWorldImportMeta(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "import", "world_store_unavailable")
		return
	}
	actor, ok := persistentIdentity(c)
	if !ok {
		s.worldError(c, "import", "identity_required")
		return
	}
	record, err := s.worlds.Get(msg.Arg(0))
	if err != nil {
		s.worldError(c, "import", worldErrorCode(err))
		return
	}
	if record.Creator != actor {
		s.worldError(c, "import", "not_creator")
		return
	}
	if record.Status != world.StatusCreating {
		s.worldError(c, "import", "invalid_state")
		return
	}

	summary := strings.TrimSpace(msg.Arg(1))
	hostName := strings.TrimSpace(msg.Arg(4))
	if len([]rune(summary)) > 512 || strings.ContainsAny(summary, "\r\n") ||
		len([]rune(hostName)) > 64 || strings.ContainsAny(hostName, "\r\n") {
		s.worldError(c, "import", "invalid_state")
		return
	}
	icons := make([]string, 0, 5)
	if raw := strings.TrimSpace(msg.Arg(2)); raw != "" {
		icons = strings.Split(raw, ",")
	}
	var screenshot []byte
	if encoded := strings.TrimSpace(msg.Arg(3)); encoded != "" {
		decoded, decodeErr := base64.StdEncoding.DecodeString(encoded)
		if decodeErr != nil || len(decoded) == 0 ||
			len(decoded) > maxWorldScreenshotBytes {
			s.worldError(c, "import", "invalid_import")
			return
		}
		cfg, imageErr := jpeg.DecodeConfig(bytes.NewReader(decoded))
		if imageErr != nil || cfg.Width <= 0 || cfg.Height <= 0 ||
			cfg.Width > 4096 || cfg.Height > 4096 {
			s.worldError(c, "import", "invalid_import")
			return
		}
		screenshot = decoded
	}
	if err := s.worlds.Store().SetImportMeta(
		record.ID, summary, hostName, icons, screenshot,
	); err != nil {
		s.worldError(c, "import", worldErrorCode(err))
	}
}

func (s *Server) handleWorldIconRequest(c *hub.Client, msg proto.Message) {
	if s.worlds == nil {
		s.worldError(c, "icon", "world_store_unavailable")
		return
	}
	if _, ok := persistentIdentity(c); !ok {
		s.worldError(c, "icon", "identity_required")
		return
	}
	record, err := s.worlds.Get(msg.Arg(0))
	if err != nil {
		s.worldError(c, "icon", worldErrorCode(err))
		return
	}
	if record.Status == world.StatusDeleting || record.Status == world.StatusDeleted {
		c.SendMessage(proto.Build(proto.TypeWorldIcon, record.ID, "-"))
		return
	}
	if !record.HasScreenshot {
		c.SendMessage(proto.Build(proto.TypeWorldIcon, record.ID, "-"))
		return
	}
	data, err := s.worlds.Store().ReadIcon(record.ID)
	if err != nil || len(data) == 0 {
		c.SendMessage(proto.Build(proto.TypeWorldIcon, record.ID, "-"))
		return
	}
	c.SendMessage(proto.Build(proto.TypeWorldIcon, record.ID,
		base64.StdEncoding.EncodeToString(data)))
}
