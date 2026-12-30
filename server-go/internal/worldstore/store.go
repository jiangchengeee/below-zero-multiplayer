// Package worldstore persists world manifests and immutable base saves on the
// local filesystem. It intentionally has no database or cloud dependency for
// the first persistent-world milestone.
package worldstore

import (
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
	"strings"
	"sync"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

const (
	manifestName       = "manifest.json"
	iconName           = "icon.jpg"
	baseDirName        = "base"
	baseBlobName       = "save.blob"
	defaultMaxBaseSize = 128 << 20 // 128 MiB, enough while preventing disk abuse.
)

var (
	ErrNotFound        = errors.New("world not found")
	ErrExists          = errors.New("world already exists")
	ErrInvalidID       = errors.New("invalid world id")
	ErrBaseTooLarge    = errors.New("world base save is too large")
	ErrBaseIncomplete  = errors.New("world base save is incomplete")
	ErrInvalidManifest = errors.New("invalid world manifest")
)

type membership struct {
	info    os.FileInfo
	members []identity.ID
}

type Store struct {
	membership  map[string]membership
	root        string
	mu          sync.Mutex
	maxBaseSize int64
	now         func() time.Time
}

func Open(root string) (*Store, error) {
	if strings.TrimSpace(root) == "" {
		return nil, errors.New("world store root is empty")
	}
	abs, err := filepath.Abs(root)
	if err != nil {
		return nil, err
	}
	if err := os.MkdirAll(abs, 0o750); err != nil {
		return nil, err
	}
	return &Store{
		root:        abs,
		maxBaseSize: defaultMaxBaseSize,
		now:         time.Now,
	}, nil
}

func (s *Store) Root() string              { return s.root }
func (s *Store) WorldDir(id string) string { return filepath.Join(s.root, id) }

func (s *Store) Create(record world.Record) error {
	if !world.ValidID(record.ID) {
		return ErrInvalidID
	}
	if err := record.Validate(); err != nil {
		return err
	}
	if record.Status != world.StatusCreating {
		return fmt.Errorf("%w: new world must be CREATING", world.ErrInvalidRecord)
	}

	s.mu.Lock()
	defer s.mu.Unlock()
	dir := s.WorldDir(record.ID)
	if _, err := os.Stat(dir); err == nil {
		return ErrExists
	} else if !errors.Is(err, os.ErrNotExist) {
		return err
	}
	if err := os.MkdirAll(dir, 0o750); err != nil {
		return err
	}
	cleanup := true
	defer func() {
		if cleanup {
			_ = os.RemoveAll(dir)
		}
	}()
	for _, sub := range []string{baseDirName, "journal", "checkpoints", "snapshots"} {
		if err := os.Mkdir(filepath.Join(dir, sub), 0o750); err != nil {
			return err
		}
	}
	if err := s.writeManifest(dir, record); err != nil {
		return err
	}
	cleanup = false
	return nil
}

func (s *Store) Get(id string) (world.Record, error) {
	if !world.ValidID(id) {
		return world.Record{}, ErrInvalidID
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.load(id)
}

// IsMember avoids reading and decoding the manifest on every motion
// sample. A successful atomic manifest replacement invalidates the cache.
// A missing or changed file must be revalidated before authorizing a write.
func (s *Store) IsMember(id string, actor identity.ID) (bool, error) {
	if !world.ValidID(id) {
		return false, ErrInvalidID
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	info, err := os.Stat(filepath.Join(s.WorldDir(id), manifestName))
	if errors.Is(err, os.ErrNotExist) {
		return false, ErrNotFound
	}
	if err != nil {
		return false, err
	}
	entry, ok := s.membership[id]
	if !ok || !os.SameFile(info, entry.info) || info.Size() != entry.info.Size() || !info.ModTime().Equal(entry.info.ModTime()) {
		record, err := s.load(id)
		if err != nil {
			return false, err
		}
		if s.membership == nil {
			s.membership = make(map[string]membership)
		}
		entry = membership{info, record.Members}
		s.membership[id] = entry
	}
	return (world.Record{Members: entry.members}).IsMember(actor), nil
}

// Update loads, mutates and atomically persists one manifest under the store lock.
func (s *Store) Update(id string, mutate func(*world.Record) error) (world.Record, error) {
	if !world.ValidID(id) {
		return world.Record{}, ErrInvalidID
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	record, err := s.load(id)
	if err != nil {
		return world.Record{}, err
	}
	if err := mutate(&record); err != nil {
		return world.Record{}, err
	}
	if err := record.Validate(); err != nil {
		return world.Record{}, err
	}
	if err := s.writeManifest(s.WorldDir(id), record); err != nil {
		return world.Record{}, err
	}
	return record, nil
}

// List returns valid worlds and joins any per-world manifest problems into err.
// One corrupt world must not make every other world unlistable.
func (s *Store) List() ([]world.Record, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	entries, err := os.ReadDir(s.root)
	if err != nil {
		return nil, err
	}
	records := make([]world.Record, 0, len(entries))
	var problems []error
	for _, entry := range entries {
		if !entry.IsDir() || strings.HasPrefix(entry.Name(), ".") {
			continue
		}
		if !world.ValidID(entry.Name()) {
			continue
		}
		record, loadErr := s.load(entry.Name())
		if loadErr != nil {
			problems = append(problems, fmt.Errorf("%s: %w", entry.Name(), loadErr))
			continue
		}
		records = append(records, record)
	}
	sort.Slice(records, func(i, j int) bool {
		if records[i].LastPlayedAt.Equal(records[j].LastPlayedAt) {
			return records[i].ID < records[j].ID
		}
		return records[i].LastPlayedAt.After(records[j].LastPlayedAt)
	})
	return records, errors.Join(problems...)
}

// ImportBase streams an immutable base save into CREATING -> READY.
//
// If a previous attempt renamed save.blob but crashed before updating the
// manifest, the existing blob is verified and adopted instead of overwritten.
func (s *Store) ImportBase(id string, source io.Reader, files ...world.BaseFile) (string, error) {
	if !world.ValidID(id) {
		return "", ErrInvalidID
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	record, err := s.load(id)
	if err != nil {
		return "", err
	}
	if record.Status != world.StatusCreating || record.BaseSaveID != "" {
		return "", fmt.Errorf("%w: world is not awaiting a base save", world.ErrInvalidTransition)
	}

	baseDir := filepath.Join(s.WorldDir(id), baseDirName)
	finalPath := filepath.Join(baseDir, baseBlobName)
	if digest, statErr := verifyFile(finalPath); statErr == nil {
		baseID := "sha256:" + digest
		record.BaseFiles = append([]world.BaseFile(nil), files...)
		record.MarkReady(baseID, s.now())
		if err := s.writeManifest(s.WorldDir(id), record); err != nil {
			return "", err
		}
		return baseID, nil
	} else if !errors.Is(statErr, os.ErrNotExist) {
		return "", statErr
	}

	tmp, err := os.CreateTemp(baseDir, ".upload-*")
	if err != nil {
		return "", err
	}
	tmpPath := tmp.Name()
	defer os.Remove(tmpPath)
	hash := sha256.New()
	limited := io.LimitReader(source, s.maxBaseSize+1)
	n, copyErr := io.Copy(io.MultiWriter(tmp, hash), limited)
	if copyErr != nil {
		_ = tmp.Close()
		return "", copyErr
	}
	if n == 0 {
		_ = tmp.Close()
		return "", ErrBaseIncomplete
	}
	if n > s.maxBaseSize {
		_ = tmp.Close()
		return "", ErrBaseTooLarge
	}
	if err := tmp.Sync(); err != nil {
		_ = tmp.Close()
		return "", err
	}
	if err := tmp.Close(); err != nil {
		return "", err
	}
	if err := os.Chmod(tmpPath, 0o640); err != nil {
		return "", err
	}
	if err := os.Rename(tmpPath, finalPath); err != nil {
		return "", err
	}
	_ = syncDir(baseDir)

	digest := hex.EncodeToString(hash.Sum(nil))
	baseID := "sha256:" + digest
	record.BaseFiles = append([]world.BaseFile(nil), files...)
	if err := record.MarkReady(baseID, s.now()); err != nil {
		return "", err
	}
	if err := s.writeManifest(s.WorldDir(id), record); err != nil {
		return "", err
	}
	return baseID, nil
}

// SetImportMeta stores optional presentation metadata shown by the normal
// room-details UI. It does not affect authoritative world state.
func (s *Store) SetImportMeta(
	id, summary, hostName string, icons []string, screenshot []byte,
) error {
	if !world.ValidID(id) {
		return ErrInvalidID
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	record, err := s.load(id)
	if err != nil {
		return err
	}
	if record.Status != world.StatusCreating {
		return fmt.Errorf("%w: world is not accepting import metadata",
			world.ErrInvalidTransition)
	}
	record.SaveSummary = strings.TrimSpace(summary)
	record.HostName = strings.TrimSpace(hostName)
	record.SaveIcons = append([]string(nil), icons...)
	record.SaveMetaChecked = true
	if len(screenshot) > 0 {
		if len(screenshot) > 200<<10 {
			return ErrBaseTooLarge
		}
		dir := s.WorldDir(id)
		if err := writeAtomicBytes(dir, iconName, screenshot); err != nil {
			return err
		}
		record.HasScreenshot = true
	}
	if err := record.Validate(); err != nil {
		return err
	}
	return s.writeManifest(s.WorldDir(id), record)
}

// BackfillImportMeta fills presentation metadata for worlds created by older
// clients. Existing non-empty metadata is never overwritten.
func (s *Store) BackfillImportMeta(
	id, summary, hostName string, icons []string, screenshot []byte,
) (world.Record, error) {
	if !world.ValidID(id) {
		return world.Record{}, ErrInvalidID
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	record, err := s.load(id)
	if err != nil {
		return world.Record{}, err
	}
	if record.Status == world.StatusDeleting || record.Status == world.StatusDeleted {
		return world.Record{}, ErrNotFound
	}
	changed := !record.SaveMetaChecked
	record.SaveMetaChecked = true
	if record.SaveSummary == "" && strings.TrimSpace(summary) != "" {
		record.SaveSummary = strings.TrimSpace(summary)
		changed = true
	}
	if record.HostName == "" && strings.TrimSpace(hostName) != "" {
		record.HostName = strings.TrimSpace(hostName)
		changed = true
	}
	if len(record.SaveIcons) == 0 && len(icons) > 0 {
		record.SaveIcons = append([]string(nil), icons...)
		changed = true
	}
	if !record.HasScreenshot && len(screenshot) > 0 && len(screenshot) <= 200<<10 {
		if err := writeAtomicBytes(s.WorldDir(id), iconName, screenshot); err != nil {
			return world.Record{}, err
		}
		record.HasScreenshot = true
		changed = true
	}
	if !changed {
		return record, nil
	}
	if err := record.Validate(); err != nil {
		return world.Record{}, err
	}
	if err := s.writeManifest(s.WorldDir(id), record); err != nil {
		return world.Record{}, err
	}
	return record, nil
}

func (s *Store) ReadIcon(id string) ([]byte, error) {
	if !world.ValidID(id) {
		return nil, ErrInvalidID
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	record, err := s.load(id)
	if err != nil {
		return nil, err
	}
	if !record.HasScreenshot {
		return nil, os.ErrNotExist
	}
	return os.ReadFile(filepath.Join(s.WorldDir(id), iconName))
}

func (s *Store) OpenBase(id string) (*os.File, string, error) {
	if !world.ValidID(id) {
		return nil, "", ErrInvalidID
	}
	record, err := s.Get(id)
	if err != nil {
		return nil, "", err
	}
	if record.BaseSaveID == "" {
		return nil, "", ErrBaseIncomplete
	}
	file, err := os.Open(filepath.Join(s.WorldDir(id), baseDirName, baseBlobName))
	if errors.Is(err, os.ErrNotExist) {
		return nil, "", ErrBaseIncomplete
	}
	return file, record.BaseSaveID, err
}

func (s *Store) VerifyBase(id string) error {
	record, err := s.Get(id)
	if err != nil {
		return err
	}
	if record.BaseSaveID == "" {
		return ErrBaseIncomplete
	}
	digest, err := verifyFile(filepath.Join(s.WorldDir(id), baseDirName, baseBlobName))
	if err != nil {
		return err
	}
	if got := "sha256:" + digest; got != record.BaseSaveID {
		return fmt.Errorf("%w: checksum mismatch", ErrInvalidManifest)
	}
	return nil
}

func (s *Store) load(id string) (world.Record, error) {
	path := filepath.Join(s.WorldDir(id), manifestName)
	data, err := os.ReadFile(path)
	if errors.Is(err, os.ErrNotExist) {
		return world.Record{}, ErrNotFound
	}
	if err != nil {
		return world.Record{}, err
	}
	if len(data) > 1<<20 {
		return world.Record{}, fmt.Errorf("%w: manifest too large", ErrInvalidManifest)
	}
	decoder := json.NewDecoder(strings.NewReader(string(data)))
	decoder.DisallowUnknownFields()
	var record world.Record
	if err := decoder.Decode(&record); err != nil {
		return world.Record{}, fmt.Errorf("%w: %v", ErrInvalidManifest, err)
	}
	var extra any
	if err := decoder.Decode(&extra); !errors.Is(err, io.EOF) {
		return world.Record{}, fmt.Errorf("%w: trailing json", ErrInvalidManifest)
	}
	if err := record.Validate(); err != nil {
		return world.Record{}, err
	}
	return record, nil
}

func (s *Store) writeManifest(dir string, record world.Record) error {
	data, err := json.MarshalIndent(record, "", "  ")
	if err != nil {
		return err
	}
	data = append(data, '\n')
	tmp, err := os.CreateTemp(dir, ".manifest-*")
	if err != nil {
		return err
	}
	tmpPath := tmp.Name()
	defer os.Remove(tmpPath)
	if err := tmp.Chmod(0o640); err != nil {
		_ = tmp.Close()
		return err
	}
	if _, err := tmp.Write(data); err != nil {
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
	if err := os.Rename(tmpPath, filepath.Join(dir, manifestName)); err != nil {
		return err
	}
	delete(s.membership, record.ID)
	_ = syncDir(dir)
	return nil
}

func writeAtomicBytes(dir, name string, data []byte) error {
	tmp, err := os.CreateTemp(dir, "."+name+"-*")
	if err != nil {
		return err
	}
	tmpPath := tmp.Name()
	defer os.Remove(tmpPath)
	if err := tmp.Chmod(0o640); err != nil {
		_ = tmp.Close()
		return err
	}
	if _, err := tmp.Write(data); err != nil {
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
	if err := os.Rename(tmpPath, filepath.Join(dir, name)); err != nil {
		return err
	}
	_ = syncDir(dir)
	return nil
}

func verifyFile(path string) (string, error) {
	file, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer file.Close()
	hash := sha256.New()
	if _, err := io.Copy(hash, file); err != nil {
		return "", err
	}
	return hex.EncodeToString(hash.Sum(nil)), nil
}

func syncDir(path string) error {
	if runtime.GOOS == "windows" {
		return nil
	}
	dir, err := os.Open(path)
	if err != nil {
		return err
	}
	defer dir.Close()
	return dir.Sync()
}
