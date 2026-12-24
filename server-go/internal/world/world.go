// Package world defines persistent co-op world metadata and state transitions.
// It is game-runtime independent: simulation only happens while a Session is
// active on connected clients.
package world

import (
	"errors"
	"fmt"
	"path/filepath"
	"regexp"
	"strings"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
)

const (
	SchemaVersion = 1
	MinPlayers    = 2
	MaxPlayers    = 4
)

type Status string

const (
	StatusCreating Status = "CREATING"
	StatusReady    Status = "READY"
	StatusActive   Status = "ACTIVE"
	StatusOffline  Status = "OFFLINE"
	StatusDeleting Status = "DELETING"
	StatusDeleted  Status = "DELETED"
)

var (
	ErrInvalidRecord     = errors.New("invalid world record")
	ErrInvalidTransition = errors.New("invalid world state transition")
	ErrDuplicateMember   = errors.New("player is already a world member")
	ErrNotMember         = errors.New("player is not a world member")
)

var idPattern = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9_-]{7,63}$`)

// Record is persisted in a world's manifest.json.
type Record struct {
	Version            int           `json:"version"`
	ID                 string        `json:"id"`
	Name               string        `json:"name"`
	Creator            identity.ID   `json:"creator"`
	Members            []identity.ID `json:"members"`
	MaxPlayers         int           `json:"max_players"`
	Status             Status        `json:"status"`
	BaseSaveID         string        `json:"base_save_id,omitempty"`
	BaseFiles          []BaseFile    `json:"base_files,omitempty"`
	CheckpointRevision uint64        `json:"checkpoint_revision"`
	LatestRevision     uint64        `json:"latest_revision"`
	CreatedAt          time.Time     `json:"created_at"`
	UpdatedAt          time.Time     `json:"updated_at"`
	LastPlayedAt       time.Time     `json:"last_played_at,omitempty"`
	Coordinator        identity.ID   `json:"coordinator,omitempty"`
	DeletingAt         time.Time     `json:"deleting_at,omitempty"`
	DeletedAt          time.Time     `json:"deleted_at,omitempty"`
}

type BaseFile struct {
	Path string `json:"path"`
	Size int    `json:"size"`
}

func New(id, name string, creator identity.ID, maxPlayers int, now time.Time) (Record, error) {
	if !ValidID(id) {
		return Record{}, fmt.Errorf("%w: invalid id", ErrInvalidRecord)
	}
	if name == "" || len([]rune(name)) > 80 {
		return Record{}, fmt.Errorf("%w: name must be 1-80 characters", ErrInvalidRecord)
	}
	if !creator.Valid() {
		return Record{}, fmt.Errorf("%w: invalid creator", ErrInvalidRecord)
	}
	if maxPlayers < MinPlayers || maxPlayers > MaxPlayers {
		return Record{}, fmt.Errorf("%w: max players must be %d-%d", ErrInvalidRecord, MinPlayers, MaxPlayers)
	}
	now = now.UTC()
	r := Record{
		Version:    SchemaVersion,
		ID:         id,
		Name:       name,
		Creator:    creator,
		Members:    []identity.ID{creator},
		MaxPlayers: maxPlayers,
		Status:     StatusCreating,
		CreatedAt:  now,
		UpdatedAt:  now,
	}
	return r, nil
}

func ValidID(id string) bool { return idPattern.MatchString(id) }

func (r Record) Validate() error {
	if r.Version != SchemaVersion || !ValidID(r.ID) {
		return fmt.Errorf("%w: version or id", ErrInvalidRecord)
	}
	if r.Name == "" || len([]rune(r.Name)) > 80 {
		return fmt.Errorf("%w: name", ErrInvalidRecord)
	}
	if !r.Creator.Valid() {
		return fmt.Errorf("%w: creator", ErrInvalidRecord)
	}
	if r.MaxPlayers < MinPlayers || r.MaxPlayers > MaxPlayers {
		return fmt.Errorf("%w: max players", ErrInvalidRecord)
	}
	if len(r.Members) == 0 || len(r.Members) > r.MaxPlayers {
		return fmt.Errorf("%w: members", ErrInvalidRecord)
	}
	if r.CheckpointRevision > r.LatestRevision {
		return fmt.Errorf("%w: checkpoint newer than latest revision", ErrInvalidRecord)
	}
	seen := make(map[identity.ID]bool, len(r.Members))
	hasCreator := false
	for _, member := range r.Members {
		if !member.Valid() || seen[member] {
			return fmt.Errorf("%w: duplicate or invalid member", ErrInvalidRecord)
		}
		seen[member] = true
		if member == r.Creator {
			hasCreator = true
		}
	}
	if !hasCreator {
		return fmt.Errorf("%w: creator is not a member", ErrInvalidRecord)
	}
	filePaths := make(map[string]bool, len(r.BaseFiles))
	for _, file := range r.BaseFiles {
		if file.Size < 0 || !ValidBaseFilePath(file.Path) || filePaths[file.Path] {
			return fmt.Errorf("%w: invalid base file path", ErrInvalidRecord)
		}
		filePaths[file.Path] = true
	}
	if r.CreatedAt.IsZero() || r.UpdatedAt.IsZero() {
		return fmt.Errorf("%w: timestamps", ErrInvalidRecord)
	}
	switch r.Status {
	case StatusCreating:
		if r.BaseSaveID != "" {
			return fmt.Errorf("%w: creating world already has base save", ErrInvalidRecord)
		}
	case StatusReady, StatusActive, StatusOffline:
		if r.BaseSaveID == "" {
			return fmt.Errorf("%w: world has no base save", ErrInvalidRecord)
		}
	}
	if r.Status == StatusActive {
		if !r.Coordinator.Valid() || !r.IsMember(r.Coordinator) {
			return fmt.Errorf("%w: active world coordinator", ErrInvalidRecord)
		}
	} else if r.Coordinator != "" {
		return fmt.Errorf("%w: coordinator on non-active world", ErrInvalidRecord)
	}
	return nil
}

func ValidBaseFilePath(path string) bool {
	return path != "" && !filepath.IsAbs(path) && filepath.Clean(path) == path &&
		!strings.HasPrefix(path, "../") && !strings.Contains(path, `\`)
}

func (r *Record) MarkReady(baseSaveID string, now time.Time) error {
	if r.Status != StatusCreating {
		return fmt.Errorf("%w: %s -> READY", ErrInvalidTransition, r.Status)
	}
	if baseSaveID == "" {
		return fmt.Errorf("%w: base save id is empty", ErrInvalidRecord)
	}
	r.BaseSaveID = baseSaveID
	r.Status = StatusReady
	touch(r, now)
	return r.Validate()
}

func (r *Record) Activate(coordinator identity.ID, now time.Time) error {
	if r.Status != StatusReady && r.Status != StatusOffline {
		return fmt.Errorf("%w: %s -> ACTIVE", ErrInvalidTransition, r.Status)
	}
	if !r.IsMember(coordinator) {
		return ErrNotMember
	}
	r.Status = StatusActive
	r.Coordinator = coordinator
	now = now.UTC()
	r.LastPlayedAt = now
	touch(r, now)
	return r.Validate()
}

func (r *Record) Suspend(now time.Time) error {
	if r.Status != StatusActive {
		return fmt.Errorf("%w: %s -> OFFLINE", ErrInvalidTransition, r.Status)
	}
	r.Status = StatusOffline
	r.Coordinator = ""
	touch(r, now)
	return r.Validate()
}

func (r *Record) SoftDelete(now time.Time) error {
	if r.Status == StatusActive || r.Status == StatusDeleting || r.Status == StatusDeleted {
		return fmt.Errorf("%w: %s -> DELETING", ErrInvalidTransition, r.Status)
	}
	r.Status = StatusDeleting
	now = now.UTC()
	r.DeletingAt = now
	touch(r, now)
	return r.Validate()
}

func (r *Record) Restore(now time.Time) error {
	if r.Status != StatusDeleting {
		return fmt.Errorf("%w: %s -> restore", ErrInvalidTransition, r.Status)
	}
	if r.BaseSaveID == "" {
		r.Status = StatusCreating
	} else {
		r.Status = StatusOffline
	}
	r.DeletingAt = time.Time{}
	touch(r, now)
	return r.Validate()
}

func (r *Record) MarkDeleted(now time.Time) error {
	if r.Status != StatusDeleting {
		return fmt.Errorf("%w: %s -> DELETED", ErrInvalidTransition, r.Status)
	}
	r.Status = StatusDeleted
	now = now.UTC()
	r.DeletedAt = now
	touch(r, now)
	return r.Validate()
}

func (r *Record) SetRevision(checkpoint, latest uint64, now time.Time) error {
	if checkpoint > latest || checkpoint < r.CheckpointRevision || latest < r.LatestRevision {
		return fmt.Errorf("%w: revision cannot move backwards", ErrInvalidRecord)
	}
	r.CheckpointRevision = checkpoint
	r.LatestRevision = latest
	touch(r, now)
	return r.Validate()
}

func (r *Record) AddMember(id identity.ID) error {
	if !id.Valid() {
		return fmt.Errorf("%w: invalid member", ErrInvalidRecord)
	}
	for _, member := range r.Members {
		if member == id {
			return ErrDuplicateMember
		}
	}
	if len(r.Members) >= r.MaxPlayers {
		return fmt.Errorf("%w: world is full", ErrInvalidRecord)
	}
	r.Members = append(r.Members, id)
	return r.Validate()
}

func (r Record) IsMember(id identity.ID) bool {
	for _, member := range r.Members {
		if member == id {
			return true
		}
	}
	return false
}

func touch(r *Record, now time.Time) {
	r.UpdatedAt = now.UTC()
}
