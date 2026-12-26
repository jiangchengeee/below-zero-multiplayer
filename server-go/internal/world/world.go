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
	ErrFull              = errors.New("world is full")
	ErrDuplicateMember   = errors.New("player is already a world member")
	ErrNotMember         = errors.New("player is not a world member")
	ErrForbidden         = errors.New("world role does not allow this action")
	ErrActiveCoordinator = errors.New("active coordinator must be handed off first")
)

type Role string

const (
	RoleCreator Role = "creator"
	RoleMember  Role = "member"
)

type JoinMode string

const (
	JoinOpen  JoinMode = "open"
	JoinApply JoinMode = "apply"
)

var idPattern = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9_-]{7,63}$`)

// Record is persisted in a world's manifest.json.
type Record struct {
	Version int           `json:"version"`
	ID      string        `json:"id"`
	Name    string        `json:"name"`
	Creator identity.ID   `json:"creator"`
	Members []identity.ID `json:"members"`
	// Admins, ReadOnly and Blocked are accepted only so manifests written by
	// pre-policy builds remain readable. New code treats every member equally
	// and never adds these legacy lists.
	Admins             []identity.ID `json:"admins,omitempty"`
	ReadOnly           []identity.ID `json:"readonly,omitempty"`
	Blocked            []identity.ID `json:"blocked,omitempty"`
	Applications       []identity.ID `json:"applications,omitempty"`
	JoinMode           JoinMode      `json:"join_mode,omitempty"`
	Public             bool          `json:"public,omitempty"`
	SaveSummary        string        `json:"save_summary,omitempty"`
	SaveIcons          []string      `json:"save_icons,omitempty"`
	HostName           string        `json:"host_name,omitempty"`
	HasScreenshot      bool          `json:"has_screenshot,omitempty"`
	SaveMetaChecked    bool          `json:"save_meta_checked,omitempty"`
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
	return NewWithPolicy(id, name, creator, maxPlayers, JoinOpen, false, now)
}

func NewWithPolicy(
	id, name string, creator identity.ID, maxPlayers int,
	joinMode JoinMode, public bool, now time.Time,
) (Record, error) {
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
	if joinMode == "" {
		joinMode = JoinOpen
	}
	if joinMode != JoinOpen && joinMode != JoinApply {
		return Record{}, fmt.Errorf("%w: join mode", ErrInvalidRecord)
	}
	now = now.UTC()
	r := Record{
		Version:    SchemaVersion,
		ID:         id,
		Name:       name,
		Creator:    creator,
		Members:    []identity.ID{creator},
		JoinMode:   joinMode,
		Public:     public,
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
	if r.JoinMode != "" && r.JoinMode != JoinOpen && r.JoinMode != JoinApply {
		return fmt.Errorf("%w: join mode", ErrInvalidRecord)
	}
	if len([]rune(r.SaveSummary)) > 512 || strings.ContainsAny(r.SaveSummary, "\r\n") {
		return fmt.Errorf("%w: save summary", ErrInvalidRecord)
	}
	if len([]rune(r.HostName)) > 64 || strings.ContainsAny(r.HostName, "\r\n") {
		return fmt.Errorf("%w: host name", ErrInvalidRecord)
	}
	if len(r.SaveIcons) > 5 {
		return fmt.Errorf("%w: save icons", ErrInvalidRecord)
	}
	seenIcons := make(map[string]bool, len(r.SaveIcons))
	for _, icon := range r.SaveIcons {
		if !validSaveIcon(icon) || seenIcons[icon] {
			return fmt.Errorf("%w: save icon", ErrInvalidRecord)
		}
		seenIcons[icon] = true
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
	if err := validateRoleList("admins", r.Admins, r.Members, r.Creator); err != nil {
		return err
	}
	if err := validateRoleList("readonly", r.ReadOnly, r.Members, r.Creator); err != nil {
		return err
	}
	for _, roleID := range r.Admins {
		if containsIdentity(r.ReadOnly, roleID) {
			return fmt.Errorf("%w: admin is also readonly", ErrInvalidRecord)
		}
	}
	blocked := make(map[identity.ID]bool, len(r.Blocked))
	for _, blockedID := range r.Blocked {
		if !blockedID.Valid() || blocked[blockedID] || r.IsMember(blockedID) {
			return fmt.Errorf("%w: blocked identities", ErrInvalidRecord)
		}
		blocked[blockedID] = true
	}
	applications := make(map[identity.ID]bool, len(r.Applications))
	for _, applicant := range r.Applications {
		if !applicant.Valid() || applicant == r.Creator ||
			applications[applicant] || r.IsMember(applicant) ||
			blocked[applicant] {
			return fmt.Errorf("%w: applications", ErrInvalidRecord)
		}
		applications[applicant] = true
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

func validSaveIcon(value string) bool {
	switch value {
	case "SavedAlanInHead", "SavedSeatruck", "SavedSnowfox",
		"SavedExo", "SavedAlanInBody":
		return true
	default:
		return false
	}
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
		return ErrFull
	}
	// Membership now replaces every pre-policy access state.
	r.Admins = removeIdentity(r.Admins, id)
	r.ReadOnly = removeIdentity(r.ReadOnly, id)
	r.Blocked = removeIdentity(r.Blocked, id)
	r.Members = append(r.Members, id)
	return r.Validate()
}

func (r Record) IsMember(id identity.ID) bool {
	return containsIdentity(r.Members, id)
}

func (r Record) EffectiveJoinMode() JoinMode {
	if r.JoinMode == "" {
		return JoinOpen
	}
	return r.JoinMode
}

func (r Record) HasApplication(id identity.ID) bool {
	return containsIdentity(r.Applications, id)
}

func (r *Record) AddApplication(applicant identity.ID) error {
	if !applicant.Valid() {
		return fmt.Errorf("%w: invalid applicant", ErrInvalidRecord)
	}
	if r.IsMember(applicant) {
		return ErrDuplicateMember
	}
	r.Blocked = removeIdentity(r.Blocked, applicant)
	if !containsIdentity(r.Applications, applicant) {
		r.Applications = append(r.Applications, applicant)
	}
	return r.Validate()
}

func (r *Record) ApproveApplication(target identity.ID, now time.Time) error {
	if !containsIdentity(r.Applications, target) {
		return ErrForbidden
	}
	saved := append([]identity.ID(nil), r.Applications...)
	r.Applications = removeIdentity(r.Applications, target)
	if err := r.AddMember(target); err != nil {
		r.Applications = saved
		return err
	}
	touch(r, now)
	return r.Validate()
}

func (r *Record) RejectApplication(target identity.ID, now time.Time) error {
	if !containsIdentity(r.Applications, target) {
		return ErrForbidden
	}
	r.Applications = removeIdentity(r.Applications, target)
	touch(r, now)
	return r.Validate()
}

func (r Record) RoleOf(id identity.ID) Role {
	if id == r.Creator {
		return RoleCreator
	}
	if r.IsMember(id) {
		return RoleMember
	}
	return ""
}

func (r *Record) KickMember(target identity.ID, now time.Time) error {
	if target == r.Creator || !r.IsMember(target) {
		return ErrForbidden
	}
	if r.Status == StatusActive && r.Coordinator == target {
		return ErrActiveCoordinator
	}
	r.Members = removeIdentity(r.Members, target)
	r.Admins = removeIdentity(r.Admins, target)
	r.ReadOnly = removeIdentity(r.ReadOnly, target)
	r.Applications = removeIdentity(r.Applications, target)
	r.Blocked = removeIdentity(r.Blocked, target)
	touch(r, now)
	return r.Validate()
}

func (r *Record) RemoveMember(target identity.ID, now time.Time) error {
	if target == r.Creator || !r.IsMember(target) {
		return ErrForbidden
	}
	if r.Status == StatusActive && r.Coordinator == target {
		return ErrActiveCoordinator
	}
	r.Members = removeIdentity(r.Members, target)
	r.Admins = removeIdentity(r.Admins, target)
	r.ReadOnly = removeIdentity(r.ReadOnly, target)
	r.Applications = removeIdentity(r.Applications, target)
	touch(r, now)
	return r.Validate()
}

func (r *Record) TransferCreator(target identity.ID, now time.Time) error {
	if target == r.Creator || !r.IsMember(target) {
		return ErrForbidden
	}
	r.Creator = target
	r.Admins = removeIdentity(r.Admins, target)
	r.ReadOnly = removeIdentity(r.ReadOnly, target)
	r.Blocked = removeIdentity(r.Blocked, target)
	touch(r, now)
	return r.Validate()
}

func validateRoleList(
	name string, values, members []identity.ID, creator identity.ID,
) error {
	seen := make(map[identity.ID]bool, len(values))
	for _, id := range values {
		if !id.Valid() || id == creator || !containsIdentity(members, id) || seen[id] {
			return fmt.Errorf("%w: %s identity", ErrInvalidRecord, name)
		}
		seen[id] = true
	}
	return nil
}

func containsIdentity(values []identity.ID, target identity.ID) bool {
	for _, id := range values {
		if id == target {
			return true
		}
	}
	return false
}

func removeIdentity(values []identity.ID, target identity.ID) []identity.ID {
	result := values[:0]
	for _, id := range values {
		if id != target {
			result = append(result, id)
		}
	}
	return result
}

func touch(r *Record, now time.Time) {
	r.UpdatedAt = now.UTC()
}
