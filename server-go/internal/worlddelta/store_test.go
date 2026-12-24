package worlddelta

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
)

func testActor(t *testing.T, seed string) identity.ID {
	t.Helper()
	actor, err := identity.Development(seed)
	if err != nil {
		t.Fatal(err)
	}
	return actor
}

func change(entity, kind, payload string) Change {
	return Change{
		Entity:  entity,
		Kind:    kind,
		Payload: json.RawMessage(payload),
	}
}

func TestApplyIsDurableAndActionIDIsIdempotent(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "append")
	store, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	first, err := store.Apply("action-1", actor, 1, []Change{
		change("container:box", "container.set", `{"item":"battery"}`),
	})
	if err != nil || first.Revision != 1 || first.Replayed {
		t.Fatalf("first apply = %#v, %v", first, err)
	}
	replayed, err := store.Apply("action-1", actor, 1, []Change{
		change("container:box", "container.set", `{"item":"other"}`),
	})
	if err != nil || replayed.Revision != 1 || !replayed.Replayed {
		t.Fatalf("replayed apply = %#v, %v", replayed, err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	snapshot := reopened.Snapshot()
	if snapshot.Revision != 1 || snapshot.LastEpoch != 1 {
		t.Fatalf("snapshot header = %#v", snapshot)
	}
	state := snapshot.Entities["container:box"]
	if state.Revision != 1 || string(state.Payload) != `{"item":"battery"}` {
		t.Fatalf("entity state = %#v", state)
	}
}

func TestOpenTruncatesOnlyPartialTailRecord(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "partial")
	store, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := store.Apply("action-1", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	}); err != nil {
		t.Fatal(err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	logPath := onlyJournal(t, dir)
	info, err := os.Stat(logPath)
	if err != nil {
		t.Fatal(err)
	}
	future, err := encodeRecord(Record{
		Version:   SchemaVersion,
		Revision:  2,
		ActionID:  "action-2",
		Actor:     actor,
		Epoch:     1,
		CreatedAt: store.now().UTC(),
		Changes:   []Change{change("entity", "set", `{"value":2}`)},
	})
	if err != nil {
		t.Fatal(err)
	}
	file, err := os.OpenFile(logPath, os.O_WRONLY|os.O_APPEND, 0)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := file.Write(future[:len(future)-7]); err != nil {
		t.Fatal(err)
	}
	if err := file.Close(); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	after, err := os.Stat(logPath)
	if err != nil {
		t.Fatal(err)
	}
	if after.Size() != info.Size() {
		t.Fatalf("partial tail was not truncated: size=%d want=%d", after.Size(), info.Size())
	}
	if reopened.LatestRevision() != 1 {
		t.Fatalf("revision = %d", reopened.LatestRevision())
	}
}

func TestChecksumRejectsCorruptJournal(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "corrupt")
	store, _ := Open(dir, Options{CheckpointInterval: 100})
	if _, err := store.Apply("action-1", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	}); err != nil {
		t.Fatal(err)
	}
	_ = store.Close()
	logPath := onlyJournal(t, dir)
	data, _ := os.ReadFile(logPath)
	data[len(data)-1] ^= 0xff
	if err := os.WriteFile(logPath, data, 0o640); err != nil {
		t.Fatal(err)
	}
	if _, err := Open(dir, Options{CheckpointInterval: 100}); !errors.Is(err, ErrCorruptJournal) {
		t.Fatalf("open corrupt journal error = %v", err)
	}
}

func TestCorruptLatestCheckpointFallsBackToPreviousCheckpointAndJournal(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "checkpoint")
	store, err := Open(dir, Options{CheckpointInterval: 100, CheckpointRetention: 2})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := store.Apply("action-1", actor, 1, []Change{
		change("one", "set", `{"value":1}`),
	}); err != nil {
		t.Fatal(err)
	}
	if err := store.Checkpoint(); err != nil {
		t.Fatal(err)
	}
	if _, err := store.Apply("action-2", actor, 2, []Change{
		change("two", "set", `{"value":2}`),
	}); err != nil {
		t.Fatal(err)
	}
	if err := store.Checkpoint(); err != nil {
		t.Fatal(err)
	}
	_ = store.Close()
	if _, err := os.Stat(filepath.Join(dir, "checkpoints", "checkpoint-00000000000000000001.json")); err != nil {
		t.Fatal(err)
	}
	logs, _ := os.ReadDir(filepath.Join(dir, "journal"))
	if len(logs) != 2 || !strings.HasPrefix(logs[0].Name(), "00000000000000000002-") ||
		!strings.HasPrefix(logs[1].Name(), "00000000000000000003-") {
		t.Fatalf("journal segments after safe compaction = %v", logs)
	}

	latest := filepath.Join(dir, "checkpoints", "checkpoint-00000000000000000002.json")
	data, err := os.ReadFile(latest)
	if err != nil {
		t.Fatal(err)
	}
	data[len(data)/2] ^= 0xff
	if err := os.WriteFile(latest, data, 0o640); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(dir, Options{CheckpointInterval: 100, CheckpointRetention: 2})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	snapshot := reopened.Snapshot()
	if snapshot.Revision != 2 || snapshot.Entities["one"].Revision != 1 ||
		snapshot.Entities["two"].Revision != 2 {
		t.Fatalf("fallback snapshot = %#v", snapshot)
	}
}

func TestConcurrentActionsHaveContiguousUniqueRevisions(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "concurrent")
	store, err := Open(dir, Options{CheckpointInterval: 1000})
	if err != nil {
		t.Fatal(err)
	}
	defer store.Close()

	const actions = 64
	revisions := make(chan uint64, actions)
	var wait sync.WaitGroup
	for i := 0; i < actions; i++ {
		wait.Add(1)
		go func(index int) {
			defer wait.Done()
			result, applyErr := store.Apply(
				fmt.Sprintf("action-%02d", index), actor, 1,
				[]Change{change(fmt.Sprintf("entity-%02d", index), "set", `{"ok":true}`)},
			)
			if applyErr != nil {
				t.Errorf("apply %d: %v", index, applyErr)
				return
			}
			revisions <- result.Revision
		}(i)
	}
	wait.Wait()
	close(revisions)
	seen := make(map[uint64]bool)
	for revision := range revisions {
		if revision == 0 || seen[revision] {
			t.Fatalf("duplicate or invalid revision %d", revision)
		}
		seen[revision] = true
	}
	if len(seen) != actions || store.LatestRevision() != actions {
		t.Fatalf("revision count = %d latest=%d", len(seen), store.LatestRevision())
	}
}

func TestApplyDoesNotReportFailureAfterJournalWasDurable(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "checkpoint-failure")
	store, err := Open(dir, Options{CheckpointInterval: 1})
	if err != nil {
		t.Fatal(err)
	}
	// Force only the post-journal checkpoint step to fail.
	store.checkpointsDir = filepath.Join(dir, "missing", "checkpoints")
	result, err := store.Apply("action-1", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	})
	if err != nil || result.Revision != 1 {
		t.Fatalf("durable apply = %#v, %v", result, err)
	}
	if store.LastCheckpointError() == nil {
		t.Fatal("checkpoint failure was not surfaced separately")
	}
	if store.LatestRevision() != 1 {
		t.Fatalf("latest revision = %d", store.LatestRevision())
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	if reopened.LatestRevision() != 1 {
		t.Fatalf("journal did not survive checkpoint failure: %d", reopened.LatestRevision())
	}
}

func onlyJournal(t *testing.T, dir string) string {
	t.Helper()
	entries, err := os.ReadDir(filepath.Join(dir, "journal"))
	if err != nil {
		t.Fatal(err)
	}
	var result string
	for _, entry := range entries {
		if filepath.Ext(entry.Name()) != ".log" {
			continue
		}
		if result != "" {
			t.Fatal("expected one journal file")
		}
		result = filepath.Join(dir, "journal", entry.Name())
	}
	if result == "" {
		t.Fatal("journal file not found")
	}
	return result
}
