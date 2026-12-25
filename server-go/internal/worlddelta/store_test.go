package worlddelta

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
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

func TestAppliedActionHistoryIsBoundedAcrossCheckpointReopen(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "bounded-idempotency")
	store, err := Open(dir, Options{
		CheckpointInterval:     1000,
		AppliedActionRetention: 8,
	})
	if err != nil {
		t.Fatal(err)
	}
	for index := 1; index <= 40; index++ {
		action := fmt.Sprintf("action-%02d", index)
		if _, err := store.Apply(action, actor, 1, []Change{
			change("entity", "set", fmt.Sprintf(`{"value":%d}`, index)),
		}); err != nil {
			t.Fatal(err)
		}
	}
	snapshot := store.Snapshot()
	if len(snapshot.AppliedAction) != 8 {
		t.Fatalf("applied actions = %d, want 8", len(snapshot.AppliedAction))
	}
	if _, ok := snapshot.AppliedAction["action-33"]; !ok {
		t.Fatal("oldest retained action is missing")
	}
	if _, ok := snapshot.AppliedAction["action-32"]; ok {
		t.Fatal("expired action survived retention window")
	}
	if err := store.Checkpoint(); err != nil {
		t.Fatal(err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(dir, Options{
		CheckpointInterval:     1000,
		AppliedActionRetention: 8,
	})
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close()
	if len(reopened.Snapshot().AppliedAction) != 8 {
		t.Fatal("checkpoint reopen changed retention size")
	}
	duplicate, err := reopened.Apply("action-40", actor, 1, []Change{
		change("entity", "set", `{"value":999}`),
	})
	if err != nil || !duplicate.Replayed || duplicate.Revision != 40 {
		t.Fatalf("retained duplicate = %#v, %v", duplicate, err)
	}
	expired, err := reopened.Apply("action-01", actor, 1, []Change{
		change("entity", "set", `{"value":41}`),
	})
	if err != nil || expired.Replayed || expired.Revision != 41 {
		t.Fatalf("expired action was silently ignored: %#v, %v", expired, err)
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
	damaged := append([]byte(nil), data...)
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
	kept, err := os.ReadFile(latest)
	if err != nil {
		t.Fatalf("damaged checkpoint evidence was removed: %v", err)
	}
	if !bytes.Equal(kept, damaged) {
		t.Fatal("damaged checkpoint evidence was modified during recovery")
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

func TestJournalAndCheckpointRejectFutureVersionsAndUnknownFields(t *testing.T) {
	dir := t.TempDir()
	actor := testActor(t, "schema-version")
	store, err := Open(dir, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := store.Apply("action-schema", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	}); err != nil {
		t.Fatal(err)
	}
	if err := store.Close(); err != nil {
		t.Fatal(err)
	}
	logPath := onlyJournal(t, dir)
	original, err := os.ReadFile(logPath)
	if err != nil {
		t.Fatal(err)
	}
	payloadLength := int(binary.BigEndian.Uint32(original[6:10]))
	var payload map[string]any
	if err := json.Unmarshal(original[10:10+payloadLength], &payload); err != nil {
		t.Fatal(err)
	}
	payload["future_field"] = true
	rewriteJournalFrame(t, logPath, payload, SchemaVersion)
	if _, err := Open(dir, Options{CheckpointInterval: 100}); !errors.Is(err, ErrCorruptJournal) {
		t.Fatalf("unknown journal field error = %v", err)
	}
	rewriteJournalFrame(t, logPath, payloadWithoutFuture(payload), SchemaVersion+1)
	if _, err := Open(dir, Options{CheckpointInterval: 100}); !errors.Is(err, ErrCorruptJournal) {
		t.Fatalf("future journal version error = %v", err)
	}

	dir2 := t.TempDir()
	store2, err := Open(dir2, Options{CheckpointInterval: 100})
	if err != nil {
		t.Fatal(err)
	}
	if _, err := store2.Apply("checkpoint-schema", actor, 1, []Change{
		change("entity", "set", `{"value":1}`),
	}); err != nil {
		t.Fatal(err)
	}
	if err := store2.Checkpoint(); err != nil {
		t.Fatal(err)
	}
	_ = store2.Close()
	entries, err := os.ReadDir(filepath.Join(dir2, "checkpoints"))
	if err != nil || len(entries) != 1 {
		t.Fatalf("checkpoint files = %v, %v", entries, err)
	}
	checkpointPath := filepath.Join(dir2, "checkpoints", entries[0].Name())
	data, err := os.ReadFile(checkpointPath)
	if err != nil {
		t.Fatal(err)
	}
	var envelope map[string]any
	if err := json.Unmarshal(data, &envelope); err != nil {
		t.Fatal(err)
	}
	envelope["future_field"] = true
	data, _ = json.Marshal(envelope)
	if err := os.WriteFile(checkpointPath, data, 0o640); err != nil {
		t.Fatal(err)
	}
	if _, err := Open(dir2, Options{CheckpointInterval: 100}); !errors.Is(err, ErrCorruptSnapshot) {
		t.Fatalf("unknown checkpoint field error = %v", err)
	}
	delete(envelope, "future_field")
	envelope["version"] = SchemaVersion + 1
	data, _ = json.Marshal(envelope)
	if err := os.WriteFile(checkpointPath, data, 0o640); err != nil {
		t.Fatal(err)
	}
	if _, err := Open(dir2, Options{CheckpointInterval: 100}); !errors.Is(err, ErrCorruptSnapshot) {
		t.Fatalf("future checkpoint version error = %v", err)
	}
	envelope["version"] = SchemaVersion
	data, _ = json.Marshal(envelope)
	if err := os.WriteFile(checkpointPath, append(data, []byte(" {}")...), 0o640); err != nil {
		t.Fatal(err)
	}
	if _, err := Open(dir2, Options{CheckpointInterval: 100}); !errors.Is(err, ErrCorruptSnapshot) {
		t.Fatalf("trailing checkpoint envelope error = %v", err)
	}
}

func payloadWithoutFuture(payload map[string]any) map[string]any {
	copy := make(map[string]any, len(payload))
	for key, value := range payload {
		if key != "future_field" {
			copy[key] = value
		}
	}
	return copy
}

func rewriteJournalFrame(
	t *testing.T, path string, payload map[string]any, version int,
) {
	t.Helper()
	body, err := json.Marshal(payload)
	if err != nil {
		t.Fatal(err)
	}
	var frame bytes.Buffer
	frame.Write(recordMagic[:])
	_ = binary.Write(&frame, binary.BigEndian, uint16(version))
	_ = binary.Write(&frame, binary.BigEndian, uint32(len(body)))
	frame.Write(body)
	digest := sha256.Sum256(frame.Bytes())
	frame.Write(digest[:])
	if err := os.WriteFile(path, frame.Bytes(), 0o640); err != nil {
		t.Fatal(err)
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
