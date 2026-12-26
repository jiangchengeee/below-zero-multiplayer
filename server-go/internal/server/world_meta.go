package server

import (
	"bytes"
	"compress/gzip"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"image/jpeg"
	"io"
	"strings"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

const maxWorldScreenshotBytes = 200 << 10
const maxLegacyBaseBytes = 128 << 20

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
	record = s.ensureLegacySaveMeta(record)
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

func (s *Server) ensureLegacySaveMeta(record world.Record) world.Record {
	if record.SaveMetaChecked || record.SaveSummary != "" ||
		len(record.BaseFiles) == 0 || s.worlds == nil {
		return record
	}
	file, _, err := s.worlds.Store().OpenBase(record.ID)
	if err != nil {
		return record
	}
	compressed, readErr := io.ReadAll(io.LimitReader(file, maxLegacyBaseBytes+1))
	_ = file.Close()
	if readErr != nil || len(compressed) == 0 || len(compressed) > maxLegacyBaseBytes {
		return record
	}
	raw := compressed
	if len(raw) >= 2 && raw[0] == 0x1f && raw[1] == 0x8b {
		reader, err := gzip.NewReader(bytes.NewReader(raw))
		if err != nil {
			return record
		}
		unpacked, readErr := io.ReadAll(io.LimitReader(reader, maxLegacyBaseBytes+1))
		_ = reader.Close()
		if readErr != nil || len(unpacked) == 0 || len(unpacked) > maxLegacyBaseBytes {
			return record
		}
		raw = unpacked
	}

	var gameInfo, screenshot []byte
	offset := 0
	for _, baseFile := range record.BaseFiles {
		end := offset + baseFile.Size
		if baseFile.Size < 0 || end < offset || end > len(raw) {
			return record
		}
		part := raw[offset:end]
		switch baseFile.Path {
		case "gameinfo.json":
			gameInfo = part
		case "screenshot.jpg":
			screenshot = part
		}
		offset = end
	}
	if len(gameInfo) == 0 {
		return record
	}
	gameInfo = bytes.TrimPrefix(gameInfo, []byte{0xef, 0xbb, 0xbf})
	var info struct {
		GameTime         int64 `json:"gameTime"`
		DateTicks        int64 `json:"dateTicks"`
		GameModePresetID int   `json:"gameModePresetId"`
		AlanInHead       bool  `json:"alanInHead"`
		SeatruckPresent  bool  `json:"seatruckPresent"`
		SnowfoxPresent   bool  `json:"snowfoxPresent"`
		ExosuitPresent   bool  `json:"exosuitPresent"`
		AlanInBody       bool  `json:"alanInBody"`
	}
	if err := json.Unmarshal(gameInfo, &info); err != nil {
		return record
	}
	icons := make([]string, 0, 5)
	if info.AlanInHead {
		icons = append(icons, "SavedAlanInHead")
	}
	if info.SeatruckPresent {
		icons = append(icons, "SavedSeatruck")
	}
	if info.SnowfoxPresent {
		icons = append(icons, "SavedSnowfox")
	}
	if info.ExosuitPresent {
		icons = append(icons, "SavedExo")
	}
	if info.AlanInBody {
		icons = append(icons, "SavedAlanInBody")
	}
	if len(screenshot) > maxWorldScreenshotBytes {
		screenshot = nil
	}
	if len(screenshot) > 0 {
		if _, err := jpeg.DecodeConfig(bytes.NewReader(screenshot)); err != nil {
			screenshot = nil
		}
	}
	updated, err := s.worlds.Store().BackfillImportMeta(
		record.ID, legacySaveSummary(info.GameModePresetID, info.GameTime, info.DateTicks),
		s.connectedIdentityName(record.Creator), icons, screenshot,
	)
	if err != nil {
		return record
	}
	return updated
}

func legacySaveSummary(modeID int, gameSeconds, dateTicks int64) string {
	mode := map[int]string{
		0: "生存", 1: "自由", 2: "硬核", 3: "创造", 100: "自定义",
	}[modeID]
	parts := make([]string, 0, 3)
	if mode != "" {
		parts = append(parts, mode)
	}
	if gameSeconds > 0 {
		hours := gameSeconds / 3600
		minutes := (gameSeconds % 3600) / 60
		switch {
		case hours > 0:
			parts = append(parts, fmt.Sprintf("%d 小时 %d 分钟", hours, minutes))
		case minutes > 0:
			parts = append(parts, fmt.Sprintf("%d 分钟", minutes))
		default:
			parts = append(parts, "不到 1 分钟")
		}
	}
	const unixEpochTicks = int64(621355968000000000)
	if dateTicks > unixEpochTicks {
		unixTicks := dateTicks - unixEpochTicks
		when := time.Unix(unixTicks/10_000_000,
			(unixTicks%10_000_000)*100).UTC()
		parts = append(parts, when.Format("2 January 2006 - 3:04 PM"))
	}
	return strings.Join(parts, "  ·  ")
}
