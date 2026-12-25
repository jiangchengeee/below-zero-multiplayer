package worlddelta

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"syscall"
	"testing"
)

type faultFileSystem struct {
	base fileSystem

	mu     sync.Mutex
	faults map[string]error
}

func newFaultFileSystem() *faultFileSystem {
	return &faultFileSystem{
		base:   osFileSystem{},
		faults: make(map[string]error),
	}
}

func (f *faultFileSystem) fail(operation string, err error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.faults[operation] = err
}

func (f *faultFileSystem) clear(operation string) {
	f.mu.Lock()
	defer f.mu.Unlock()
	delete(f.faults, operation)
}

func (f *faultFileSystem) fault(operation string) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.faults[operation]
}

func (f *faultFileSystem) MkdirAll(path string, perm os.FileMode) error {
	if err := f.fault("mkdir"); err != nil {
		return err
	}
	return f.base.MkdirAll(path, perm)
}

func (f *faultFileSystem) OpenFile(
	path string, flag int, perm os.FileMode,
) (deltaFile, error) {
	if err := f.fault("open_file"); err != nil {
		return nil, err
	}
	file, err := f.base.OpenFile(path, flag, perm)
	if err != nil {
		return nil, err
	}
	tag := "other"
	if strings.Contains(filepath.ToSlash(path), "/journal/") {
		tag = "journal"
	}
	return &faultFile{file: file, faults: f, tag: tag}, nil
}

func (f *faultFileSystem) ReadFile(path string) ([]byte, error) {
	if err := f.fault("read_file"); err != nil {
		return nil, err
	}
	return f.base.ReadFile(path)
}

func (f *faultFileSystem) ReadDir(path string) ([]os.DirEntry, error) {
	if err := f.fault("read_dir"); err != nil {
		return nil, err
	}
	return f.base.ReadDir(path)
}

func (f *faultFileSystem) Remove(path string) error {
	if err := f.fault("remove"); err != nil {
		return err
	}
	return f.base.Remove(path)
}

func (f *faultFileSystem) CreateTemp(
	dir, pattern string,
) (deltaFile, string, error) {
	if err := f.fault("create_temp"); err != nil {
		return nil, "", err
	}
	file, path, err := f.base.CreateTemp(dir, pattern)
	if err != nil {
		return nil, "", err
	}
	return &faultFile{
		file: file, faults: f, tag: "checkpoint_temp",
	}, path, nil
}

func (f *faultFileSystem) Rename(oldPath, newPath string) error {
	if err := f.fault("rename"); err != nil {
		return err
	}
	return f.base.Rename(oldPath, newPath)
}

func (f *faultFileSystem) Open(path string) (deltaFile, error) {
	if err := f.fault("open"); err != nil {
		return nil, err
	}
	file, err := f.base.Open(path)
	if err != nil {
		return nil, err
	}
	return &faultFile{file: file, faults: f, tag: "other"}, nil
}

type faultFile struct {
	file   deltaFile
	faults *faultFileSystem
	tag    string
}

func (f *faultFile) Read(buffer []byte) (int, error) {
	if err := f.faults.fault("read:" + f.tag); err != nil {
		return 0, err
	}
	return f.file.Read(buffer)
}

func (f *faultFile) Write(buffer []byte) (int, error) {
	if err := f.faults.fault("write:" + f.tag); err != nil {
		return 0, err
	}
	return f.file.Write(buffer)
}

func (f *faultFile) Close() error {
	if err := f.faults.fault("close:" + f.tag); err != nil {
		return err
	}
	return f.file.Close()
}

func (f *faultFile) Stat() (os.FileInfo, error) {
	return f.file.Stat()
}

func (f *faultFile) Sync() error {
	if err := f.faults.fault("sync:" + f.tag); err != nil {
		return err
	}
	return f.file.Sync()
}

func (f *faultFile) Truncate(size int64) error {
	if err := f.faults.fault("truncate:" + f.tag); err != nil {
		return err
	}
	return f.file.Truncate(size)
}

func (f *faultFile) Seek(offset int64, whence int) (int64, error) {
	return f.file.Seek(offset, whence)
}

func (f *faultFile) Chmod(mode os.FileMode) error {
	if err := f.faults.fault("chmod:" + f.tag); err != nil {
		return err
	}
	return f.file.Chmod(mode)
}

func TestJournalWriteENOSPCDoesNotAdvanceRevision(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "journal-enospc")
	files := newFaultFileSystem()
	store, err := openWithFileSystem(dir, Options{CheckpointInterval: 100}, files)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := store.Apply("action-1", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	}); err != nil {
		t.Fatal(err)
	}

	files.fail("write:journal", syscall.ENOSPC)
	if _, err := store.Apply("action-2", actor, 1, []Change{
		change("entity", "set", `{"value":2}`),
	}); !errors.Is(err, syscall.ENOSPC) {
		t.Fatalf("apply error = %v, want ENOSPC", err)
	}
	if store.LatestRevision() != 1 {
		t.Fatalf("failed append advanced revision to %d", store.LatestRevision())
	}
	if string(store.Snapshot().Entities["entity"].Payload) != `{"value":1}` {
		t.Fatal("failed append changed materialized state")
	}
	files.clear("write:journal")
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	if reopened.LatestRevision() != 1 {
		t.Fatalf("reopened revision = %d, want 1", reopened.LatestRevision())
	}
}

func TestJournalSyncEIOTruncatesUncommittedFrame(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "journal-sync")
	files := newFaultFileSystem()
	store, err := openWithFileSystem(dir, Options{CheckpointInterval: 100}, files)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := store.Apply("action-1", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	}); err != nil {
		t.Fatal(err)
	}

	files.fail("sync:journal", syscall.EIO)
	if _, err := store.Apply("action-2", actor, 1, []Change{
		change("entity", "set", `{"value":2}`),
	}); !errors.Is(err, syscall.EIO) {
		t.Fatalf("apply error = %v, want EIO", err)
	}
	files.clear("sync:journal")
	if store.LatestRevision() != 1 {
		t.Fatalf("failed fsync advanced revision to %d", store.LatestRevision())
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	if reopened.LatestRevision() != 1 ||
		string(reopened.Snapshot().Entities["entity"].Payload) != `{"value":1}` {
		t.Fatalf("uncommitted frame survived recovery: %#v", reopened.Snapshot())
	}
}

func TestCheckpointENOSPCDoesNotUndoDurableMutation(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "checkpoint-enospc")
	files := newFaultFileSystem()
	store, err := openWithFileSystem(dir, Options{
		CheckpointInterval: 1,
	}, files)
	if err != nil {
		t.Fatal(err)
	}
	files.fail("write:checkpoint_temp", syscall.ENOSPC)

	result, err := store.Apply("action-1", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	})
	if err != nil || result.Revision != 1 {
		t.Fatalf("durable apply = %#v, %v", result, err)
	}
	if !errors.Is(store.LastCheckpointError(), syscall.ENOSPC) {
		t.Fatalf("checkpoint error = %v, want ENOSPC", store.LastCheckpointError())
	}
	if store.LatestRevision() != 1 {
		t.Fatalf("latest revision = %d", store.LatestRevision())
	}
	files.clear("write:checkpoint_temp")
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	if reopened.LatestRevision() != 1 ||
		string(reopened.Snapshot().Entities["entity"].Payload) != `{"value":1}` {
		t.Fatalf("journal did not preserve committed mutation: %#v", reopened.Snapshot())
	}
}

func TestCheckpointRenameFailureLeavesPreviousJournalActive(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "checkpoint-rename")
	files := newFaultFileSystem()
	store, err := openWithFileSystem(dir, Options{
		CheckpointInterval: 1,
	}, files)
	if err != nil {
		t.Fatal(err)
	}
	files.fail("rename", syscall.EACCES)
	result, err := store.Apply("action-1", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	})
	if err != nil || result.Revision != 1 {
		t.Fatalf("durable apply = %#v, %v", result, err)
	}
	if !errors.Is(store.LastCheckpointError(), syscall.EACCES) {
		t.Fatalf("checkpoint error = %v, want EACCES", store.LastCheckpointError())
	}
	files.clear("rename")
	files.clear("write:checkpoint_temp")

	if result, err := store.Apply("action-2", actor, 1, []Change{
		change("entity", "set", `{"value":2}`),
	}); err != nil || result.Revision != 2 {
		t.Fatalf("second apply = %#v, %v", result, err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	if reopened.LatestRevision() != 2 {
		t.Fatalf("reopened revision = %d, want 2", reopened.LatestRevision())
	}
}
