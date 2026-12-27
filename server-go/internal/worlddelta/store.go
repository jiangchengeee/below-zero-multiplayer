package worlddelta

import (
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
)

type Options struct {
	MaxRecordBytes         int
	MaxSnapshotBytes       int
	CheckpointInterval     int
	CheckpointRetention    int
	AppliedActionRetention int
}

// fileSystem is the small persistence boundary used by Store. Keeping file
// operations behind one adapter makes disk failures deterministic in tests
// without sprinkling fault switches through journal and checkpoint logic.
type fileSystem interface {
	MkdirAll(path string, perm os.FileMode) error
	OpenFile(path string, flag int, perm os.FileMode) (deltaFile, error)
	ReadFile(path string) ([]byte, error)
	ReadDir(path string) ([]os.DirEntry, error)
	Remove(path string) error
	CreateTemp(dir, pattern string) (deltaFile, string, error)
	Rename(oldPath, newPath string) error
	Open(path string) (deltaFile, error)
}

type deltaFile interface {
	Read([]byte) (int, error)
	Write([]byte) (int, error)
	Close() error
	Stat() (os.FileInfo, error)
	Sync() error
	Truncate(size int64) error
	Seek(offset int64, whence int) (int64, error)
	Chmod(mode os.FileMode) error
}

type osFileSystem struct{}

func (osFileSystem) MkdirAll(path string, perm os.FileMode) error {
	return os.MkdirAll(path, perm)
}

func (osFileSystem) OpenFile(path string, flag int, perm os.FileMode) (deltaFile, error) {
	file, err := os.OpenFile(path, flag, perm)
	return file, err
}

func (osFileSystem) ReadFile(path string) ([]byte, error) {
	return os.ReadFile(path)
}

func (osFileSystem) ReadDir(path string) ([]os.DirEntry, error) {
	return os.ReadDir(path)
}

func (osFileSystem) Remove(path string) error {
	return os.Remove(path)
}

func (osFileSystem) CreateTemp(dir, pattern string) (deltaFile, string, error) {
	file, err := os.CreateTemp(dir, pattern)
	if err != nil {
		return nil, "", err
	}
	return file, file.Name(), nil
}

func (osFileSystem) Rename(oldPath, newPath string) error {
	return os.Rename(oldPath, newPath)
}

func (osFileSystem) Open(path string) (deltaFile, error) {
	file, err := os.Open(path)
	return file, err
}

func optionsWithDefaults(options Options) Options {
	if options.MaxRecordBytes <= 0 {
		options.MaxRecordBytes = DefaultMaxRecord
	}
	if options.MaxSnapshotBytes <= 0 {
		options.MaxSnapshotBytes = DefaultMaxSnapshot
	}
	if options.CheckpointInterval <= 0 {
		options.CheckpointInterval = 128
	}
	if options.CheckpointRetention <= 0 {
		options.CheckpointRetention = 2
	}
	if options.AppliedActionRetention <= 0 {
		options.AppliedActionRetention = 256
	}
	return options
}

// Store is the single-process owner of one world's materialized delta state.
type Store struct {
	mu             sync.Mutex
	worldDir       string
	journalDir     string
	checkpointsDir string
	options        Options
	files          fileSystem

	revision               uint64
	lastEpoch              uint64
	entities               map[string]EntityState
	applied                map[string]uint64
	journal                deltaFile
	journalPath            string
	appendsSinceCheckpoint int
	now                    func() time.Time
	lastCheckpointErr      error
}

// ApplyResult describes the result of an idempotent action.
type ApplyResult struct {
	Revision uint64
	Replayed bool
}

func Open(worldDir string, options Options) (*Store, error) {
	return openWithFileSystem(worldDir, options, osFileSystem{})
}

func openWithFileSystem(
	worldDir string, options Options, files fileSystem,
) (*Store, error) {
	if strings.TrimSpace(worldDir) == "" {
		return nil, errors.New("world delta directory is empty")
	}
	if files == nil {
		files = osFileSystem{}
	}
	abs, err := filepath.Abs(worldDir)
	if err != nil {
		return nil, err
	}
	s := &Store{
		worldDir:       abs,
		journalDir:     filepath.Join(abs, "journal"),
		checkpointsDir: filepath.Join(abs, "checkpoints"),
		options:        optionsWithDefaults(options),
		files:          files,
		entities:       make(map[string]EntityState),
		applied:        make(map[string]uint64),
		now:            time.Now,
	}
	for _, dir := range []string{s.journalDir, s.checkpointsDir} {
		if err := s.files.MkdirAll(dir, 0o750); err != nil {
			return nil, err
		}
	}
	if err := s.loadLatestCheckpoint(); err != nil {
		return nil, err
	}
	appendPath, err := s.loadJournals()
	if err != nil {
		return nil, err
	}
	if appendPath == "" {
		appendPath, err = s.newJournalPath(s.revision + 1)
		if err != nil {
			return nil, err
		}
	}
	s.journalPath = appendPath
	s.journal, err = s.files.OpenFile(
		appendPath, os.O_CREATE|os.O_RDWR|os.O_APPEND, 0o640,
	)
	if err != nil {
		return nil, err
	}
	return s, nil
}

func (s *Store) Close() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.journal == nil {
		return nil
	}
	err := s.journal.Close()
	s.journal = nil
	return err
}

func (s *Store) LatestRevision() uint64 {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.revision
}

// Apply appends one atomic action and materializes it in memory. Reusing an
// ActionID returns the original revision instead of applying it twice.
func (s *Store) Apply(actionID string, actor identity.ID, epoch uint64, changes []Change) (ApplyResult, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if revision, ok := s.applied[actionID]; ok {
		return ApplyResult{Revision: revision, Replayed: true}, nil
	}
	if s.journal == nil {
		return ApplyResult{}, errors.New("delta journal is closed")
	}
	if epoch < s.lastEpoch {
		return ApplyResult{}, fmt.Errorf("%w: epoch moved backwards", ErrInvalidRecord)
	}
	record := Record{
		Version:   SchemaVersion,
		Revision:  s.revision + 1,
		ActionID:  actionID,
		Actor:     actor,
		Epoch:     epoch,
		CreatedAt: s.now().UTC(),
		Changes:   cloneChanges(changes),
	}
	if err := validateRecord(record, s.options.MaxRecordBytes); err != nil {
		return ApplyResult{}, err
	}
	frame, err := encodeRecord(record)
	if err != nil {
		return ApplyResult{}, err
	}
	if len(frame)-10-sha256.Size > s.options.MaxRecordBytes {
		return ApplyResult{}, fmt.Errorf("%w: serialized record too large", ErrInvalidRecord)
	}
	info, err := s.journal.Stat()
	if err != nil {
		return ApplyResult{}, err
	}
	before := info.Size()
	if written, err := s.journal.Write(frame); err != nil ||
		written != len(frame) {
		if err == nil {
			err = io.ErrShortWrite
		}
		_ = s.journal.Truncate(before)
		_, _ = s.journal.Seek(0, io.SeekEnd)
		return ApplyResult{}, err
	}
	if err := s.journal.Sync(); err != nil {
		_ = s.journal.Truncate(before)
		_, _ = s.journal.Seek(0, io.SeekEnd)
		return ApplyResult{}, err
	}
	s.materialize(record)
	s.appendsSinceCheckpoint++
	result := ApplyResult{Revision: s.revision}
	if s.appendsSinceCheckpoint >= s.options.CheckpointInterval {
		if checkpointErr := s.checkpointLocked(); checkpointErr != nil {
			// The journal record is already durable. Returning an Apply error
			// would make callers retry or allocate another actionId even
			// though this mutation committed. Surface compaction separately.
			s.lastCheckpointErr = checkpointErr
		} else {
			s.lastCheckpointErr = nil
		}
	}
	return result, nil
}

func (s *Store) LastCheckpointError() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.lastCheckpointErr
}

func (s *Store) Snapshot() Snapshot {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.snapshotLocked()
}

func (s *Store) snapshotLocked() Snapshot {
	snapshot := Snapshot{
		Revision:      s.revision,
		LastEpoch:     s.lastEpoch,
		Entities:      make(map[string]EntityState, len(s.entities)),
		AppliedAction: make(map[string]uint64, len(s.applied)),
	}
	for key, state := range s.entities {
		state.Payload = append(json.RawMessage(nil), state.Payload...)
		snapshot.Entities[key] = state
	}
	for action, revision := range s.applied {
		snapshot.AppliedAction[action] = revision
	}
	return snapshot
}

// Checkpoint writes an atomic materialized snapshot and starts a fresh journal
// segment. Old journal files can then be removed without losing state.
func (s *Store) Checkpoint() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.checkpointLocked()
}

func (s *Store) checkpointLocked() error {
	snapshot := s.snapshotLocked()
	body, err := json.Marshal(snapshot)
	if err != nil {
		return err
	}
	if len(body) > s.options.MaxSnapshotBytes {
		return fmt.Errorf("%w: checkpoint too large", ErrInvalidRecord)
	}
	digest := sha256.Sum256(body)
	envelope, err := json.Marshal(struct {
		Version  int             `json:"version"`
		SHA256   string          `json:"sha256"`
		Snapshot json.RawMessage `json:"snapshot"`
	}{
		Version:  SchemaVersion,
		SHA256:   hex.EncodeToString(digest[:]),
		Snapshot: body,
	})
	if err != nil {
		return err
	}
	path := filepath.Join(s.checkpointsDir,
		fmt.Sprintf("checkpoint-%020d.json", snapshot.Revision))
	if err := writeAtomic(s.files, path, envelope); err != nil {
		return err
	}

	nextPath, err := s.newJournalPath(s.revision + 1)
	if err != nil {
		return err
	}
	next, err := s.files.OpenFile(
		nextPath, os.O_CREATE|os.O_RDWR|os.O_APPEND, 0o640,
	)
	if err != nil {
		return err
	}
	old := s.journal
	s.journal = next
	s.journalPath = nextPath
	s.appendsSinceCheckpoint = 0
	if old != nil {
		_ = old.Close()
	}
	_ = syncDirectory(s.files, s.journalDir)
	s.pruneCheckpointsLocked()
	s.pruneJournalsLocked()
	return nil
}

func (s *Store) loadLatestCheckpoint() error {
	entries, err := s.files.ReadDir(s.checkpointsDir)
	if err != nil {
		return err
	}
	names := make([]string, 0, len(entries))
	for _, entry := range entries {
		if entry.IsDir() || !strings.HasPrefix(entry.Name(), "checkpoint-") ||
			!strings.HasSuffix(entry.Name(), ".json") {
			continue
		}
		names = append(names, entry.Name())
	}
	sort.Sort(sort.Reverse(sort.StringSlice(names)))
	var problems []error
	for _, name := range names {
		snapshot, loadErr := loadCheckpoint(
			s.files, filepath.Join(s.checkpointsDir, name),
			s.options.MaxSnapshotBytes,
		)
		if loadErr != nil {
			problems = append(problems, fmt.Errorf("%s: %w", name, loadErr))
			continue
		}
		s.revision = snapshot.Revision
		s.lastEpoch = snapshot.LastEpoch
		s.entities = snapshot.Entities
		s.applied = snapshot.AppliedAction
		if s.entities == nil {
			s.entities = make(map[string]EntityState)
		}
		if s.applied == nil {
			s.applied = make(map[string]uint64)
		}
		s.pruneAppliedLocked()
		return nil
	}
	if len(problems) > 0 {
		return errors.Join(problems...)
	}
	return nil
}

func loadCheckpoint(
	files fileSystem, path string, maxBytes int,
) (Snapshot, error) {
	data, err := files.ReadFile(path)
	if err != nil {
		return Snapshot{}, err
	}
	if len(data) > maxBytes+1024 {
		return Snapshot{}, fmt.Errorf("%w: checkpoint too large", ErrCorruptSnapshot)
	}
	var envelope struct {
		Version  int             `json:"version"`
		SHA256   string          `json:"sha256"`
		Snapshot json.RawMessage `json:"snapshot"`
	}
	decoder := json.NewDecoder(strings.NewReader(string(data)))
	decoder.DisallowUnknownFields()
	if err := decoder.Decode(&envelope); err != nil {
		return Snapshot{}, fmt.Errorf("%w: %v", ErrCorruptSnapshot, err)
	}
	var extra any
	if err := decoder.Decode(&extra); !errors.Is(err, io.EOF) {
		return Snapshot{}, fmt.Errorf("%w: trailing envelope json", ErrCorruptSnapshot)
	}
	if envelope.Version != SchemaVersion || len(envelope.Snapshot) == 0 {
		return Snapshot{}, fmt.Errorf("%w: version", ErrCorruptSnapshot)
	}
	digest := sha256.Sum256(envelope.Snapshot)
	if !strings.EqualFold(envelope.SHA256, hex.EncodeToString(digest[:])) {
		return Snapshot{}, fmt.Errorf("%w: checksum mismatch", ErrCorruptSnapshot)
	}
	var snapshot Snapshot
	decoder = json.NewDecoder(strings.NewReader(string(envelope.Snapshot)))
	decoder.DisallowUnknownFields()
	if err := decoder.Decode(&snapshot); err != nil {
		return Snapshot{}, fmt.Errorf("%w: %v", ErrCorruptSnapshot, err)
	}
	if err := decoder.Decode(&extra); !errors.Is(err, io.EOF) {
		return Snapshot{}, fmt.Errorf("%w: trailing json", ErrCorruptSnapshot)
	}
	if err := validateSnapshot(snapshot); err != nil {
		return Snapshot{}, err
	}
	return snapshot, nil
}

func validateSnapshot(snapshot Snapshot) error {
	for entity, state := range snapshot.Entities {
		if entity == "" || state.Kind == "" || len(state.Payload) == 0 ||
			!json.Valid(state.Payload) || state.Revision == 0 ||
			state.Revision > snapshot.Revision || state.Epoch == 0 ||
			state.Epoch > snapshot.LastEpoch {
			return fmt.Errorf("%w: entity %q", ErrCorruptSnapshot, entity)
		}
	}
	for action, revision := range snapshot.AppliedAction {
		if action == "" || revision == 0 || revision > snapshot.Revision {
			return fmt.Errorf("%w: applied action %q", ErrCorruptSnapshot, action)
		}
	}
	return nil
}

type journalFile struct {
	name string
	path string
}

func (s *Store) loadJournals() (string, error) {
	entries, err := s.files.ReadDir(s.journalDir)
	if err != nil {
		return "", err
	}
	files := make([]journalFile, 0, len(entries))
	for _, entry := range entries {
		if entry.IsDir() || !strings.HasSuffix(entry.Name(), ".log") {
			continue
		}
		files = append(files, journalFile{
			name: entry.Name(),
			path: filepath.Join(s.journalDir, entry.Name()),
		})
	}
	sort.Slice(files, func(i, j int) bool { return files[i].name < files[j].name })
	appendPath := ""
	for index, journal := range files {
		last := index == len(files)-1
		final, err := s.replayFile(journal.path, last)
		if err != nil {
			return "", fmt.Errorf("%s: %w", journal.name, err)
		}
		if final {
			appendPath = journal.path
		}
	}
	return appendPath, nil
}

func (s *Store) replayFile(path string, allowPartialTail bool) (bool, error) {
	file, err := s.files.OpenFile(path, os.O_RDWR, 0)
	if err != nil {
		return false, err
	}
	defer file.Close()
	var offset int64
	sawPartial := false
	for {
		record, read, err := readRecord(file, s.options.MaxRecordBytes)
		if errors.Is(err, io.EOF) {
			break
		}
		if errors.Is(err, io.ErrUnexpectedEOF) || errors.Is(err, io.EOF) {
			if !allowPartialTail {
				return false, fmt.Errorf("%w: partial non-tail record", ErrCorruptJournal)
			}
			sawPartial = true
			break
		}
		if err != nil {
			return false, err
		}
		offset += read
		if record.Revision <= s.revision {
			continue
		}
		if record.Revision != s.revision+1 {
			return false, fmt.Errorf("%w: got %d after %d",
				ErrRevisionGap, record.Revision, s.revision)
		}
		if _, duplicate := s.applied[record.ActionID]; duplicate {
			return false, fmt.Errorf("%w: duplicate action %q", ErrCorruptJournal, record.ActionID)
		}
		s.materialize(record)
		s.appendsSinceCheckpoint++
	}
	if sawPartial {
		if err := file.Truncate(offset); err != nil {
			return false, err
		}
		if err := file.Sync(); err != nil {
			return false, err
		}
	}
	return true, nil
}

func (s *Store) materialize(record Record) {
	for _, change := range record.Changes {
		s.entities[change.Entity] = EntityState{
			Kind:      change.Kind,
			Payload:   append(json.RawMessage(nil), change.Payload...),
			Revision:  record.Revision,
			Epoch:     record.Epoch,
			UpdatedAt: record.CreatedAt,
		}
	}
	s.revision = record.Revision
	if record.Epoch > s.lastEpoch {
		s.lastEpoch = record.Epoch
	}
	s.applied[record.ActionID] = record.Revision
	s.pruneAppliedLocked()
}

// AppliedAction retention is a bounded online idempotency window, not an
// append-only audit log (durable journal records remain the audit trail).
func (s *Store) pruneAppliedLocked() {
	limit := s.options.AppliedActionRetention
	if len(s.applied) <= limit {
		return
	}
	type applied struct {
		action   string
		revision uint64
	}
	ordered := make([]applied, 0, len(s.applied))
	for action, revision := range s.applied {
		ordered = append(ordered, applied{action: action, revision: revision})
	}
	sort.Slice(ordered, func(i, j int) bool {
		if ordered[i].revision != ordered[j].revision {
			return ordered[i].revision < ordered[j].revision
		}
		return ordered[i].action < ordered[j].action
	})
	for index := 0; index < len(ordered)-limit; index++ {
		delete(s.applied, ordered[index].action)
	}
}

func (s *Store) newJournalPath(startRevision uint64) (string, error) {
	var random [6]byte
	if _, err := rand.Read(random[:]); err != nil {
		return "", err
	}
	return filepath.Join(s.journalDir,
		fmt.Sprintf("%020d-%s.log", startRevision, hex.EncodeToString(random[:]))), nil
}

func (s *Store) pruneCheckpointsLocked() {
	entries, err := s.files.ReadDir(s.checkpointsDir)
	if err != nil {
		return
	}
	names := make([]string, 0, len(entries))
	for _, entry := range entries {
		if !entry.IsDir() && strings.HasPrefix(entry.Name(), "checkpoint-") &&
			strings.HasSuffix(entry.Name(), ".json") {
			names = append(names, entry.Name())
		}
	}
	sort.Sort(sort.Reverse(sort.StringSlice(names)))
	for i := s.options.CheckpointRetention; i < len(names); i++ {
		_ = s.files.Remove(filepath.Join(s.checkpointsDir, names[i]))
	}
}

// Keep every journal segment newer than the second-newest checkpoint. If the
// newest checkpoint is damaged, loadLatestCheckpoint falls back one generation
// and these records replay the missing tail.
func (s *Store) pruneJournalsLocked() {
	entries, err := s.files.ReadDir(s.checkpointsDir)
	if err != nil {
		return
	}
	names := make([]string, 0, len(entries))
	for _, entry := range entries {
		if !entry.IsDir() && strings.HasPrefix(entry.Name(), "checkpoint-") &&
			strings.HasSuffix(entry.Name(), ".json") {
			names = append(names, entry.Name())
		}
	}
	if len(names) < 2 {
		return
	}
	sort.Sort(sort.Reverse(sort.StringSlice(names)))
	fallback, ok := checkpointRevision(names[1])
	if !ok {
		return
	}
	logs, err := s.files.ReadDir(s.journalDir)
	if err != nil {
		return
	}
	for _, entry := range logs {
		if entry.IsDir() || !strings.HasSuffix(entry.Name(), ".log") {
			continue
		}
		start, valid := journalStartRevision(entry.Name())
		if valid && start <= fallback {
			_ = s.files.Remove(filepath.Join(s.journalDir, entry.Name()))
		}
	}
}

func checkpointRevision(name string) (uint64, bool) {
	raw := strings.TrimSuffix(strings.TrimPrefix(name, "checkpoint-"), ".json")
	value, err := strconv.ParseUint(raw, 10, 64)
	return value, err == nil
}

func journalStartRevision(name string) (uint64, bool) {
	dash := strings.IndexByte(name, '-')
	if dash <= 0 {
		return 0, false
	}
	value, err := strconv.ParseUint(name[:dash], 10, 64)
	return value, err == nil
}

func writeAtomic(files fileSystem, path string, data []byte) error {
	dir := filepath.Dir(path)
	tmp, tmpPath, err := files.CreateTemp(dir, ".checkpoint-*")
	if err != nil {
		return err
	}
	defer files.Remove(tmpPath)
	if err := tmp.Chmod(0o640); err != nil {
		_ = tmp.Close()
		return err
	}
	if written, err := tmp.Write(data); err != nil || written != len(data) {
		if err == nil {
			err = io.ErrShortWrite
		}
		_ = tmp.Close()
		return err
	}
	if err := tmp.Sync(); err != nil {
		_ = tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	if err := files.Rename(tmpPath, path); err != nil {
		return err
	}
	return syncDirectory(files, dir)
}

func syncDirectory(files fileSystem, path string) error {
	// Windows does not expose a portable directory fsync through os.File:
	// Sync on a directory handle fails with Access is denied. The checkpoint
	// file itself is flushed and closed before the atomic rename, and the
	// rename remains ordered by the filesystem.
	if runtime.GOOS == "windows" {
		return nil
	}
	dir, err := files.Open(path)
	if err != nil {
		return err
	}
	defer dir.Close()
	return dir.Sync()
}

func cloneChanges(changes []Change) []Change {
	result := make([]Change, len(changes))
	for i, change := range changes {
		result[i] = Change{
			Entity:  change.Entity,
			Kind:    change.Kind,
			Payload: append(json.RawMessage(nil), change.Payload...),
		}
	}
	return result
}
