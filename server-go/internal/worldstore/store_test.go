package worldstore

import (
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
	"sync"
	"testing"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/world"
)

func testWorld(t *testing.T, store *Store, id string) world.Record {
	t.Helper()
	creator, _ := identity.SteamID64("76561199684220342")
	record, err := world.New(id, "Test world", creator, 4, time.Now())
	if err != nil {
		t.Fatal(err)
	}
	if err := store.Create(record); err != nil {
		t.Fatal(err)
	}
	return record
}

func TestCreateListUpdateAndRestart(t *testing.T) {
	root := t.TempDir()
	store, err := Open(root)
	if err != nil {
		t.Fatal(err)
	}
	testWorld(t, store, "world_12345678")
	if err := store.Create(world.Record{}); !errors.Is(err, ErrInvalidID) {
		t.Fatalf("invalid create error = %v", err)
	}
	_, err = store.Update("world_12345678", func(record *world.Record) error {
		return record.MarkReady("sha256:test", time.Now())
	})
	if err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(root)
	if err != nil {
		t.Fatal(err)
	}
	records, err := reopened.List()
	if err != nil {
		t.Fatal(err)
	}
	if len(records) != 1 || records[0].Status != world.StatusReady {
		t.Fatalf("records = %#v", records)
	}
}

func TestImportBaseVerifiesAndSurvivesReopen(t *testing.T) {
	store, _ := Open(t.TempDir())
	testWorld(t, store, "world_12345678")
	data := bytes.Repeat([]byte("save-data"), 1000)
	baseID, err := store.ImportBase("world_12345678", bytes.NewReader(data))
	if err != nil {
		t.Fatal(err)
	}
	sum := sha256.Sum256(data)
	if want := "sha256:" + hex.EncodeToString(sum[:]); baseID != want {
		t.Fatalf("base id = %q, want %q", baseID, want)
	}
	record, _ := store.Get("world_12345678")
	if record.Status != world.StatusReady || record.BaseSaveID != baseID {
		t.Fatalf("record = %#v", record)
	}
	file, _, err := store.OpenBase("world_12345678")
	if err != nil {
		t.Fatal(err)
	}
	got, _ := io.ReadAll(file)
	_ = file.Close()
	if !bytes.Equal(got, data) {
		t.Fatal("base save bytes changed")
	}
	if err := store.VerifyBase("world_12345678"); err != nil {
		t.Fatal(err)
	}
}

func TestImportMetaAndIconPersistBeforeBaseImport(t *testing.T) {
	root := t.TempDir()
	store, err := Open(root)
	if err != nil {
		t.Fatal(err)
	}
	testWorld(t, store, "world_12345678")
	icon := []byte{0xff, 0xd8, 0xff, 0xd9}
	if err := store.SetImportMeta(
		"world_12345678", "生存  ·  17 小时", "fophbigi",
		[]string{"SavedSeatruck", "SavedSnowfox"}, icon,
	); err != nil {
		t.Fatal(err)
	}

	reopened, err := Open(root)
	if err != nil {
		t.Fatal(err)
	}
	record, err := reopened.Get("world_12345678")
	if err != nil {
		t.Fatal(err)
	}
	if record.SaveSummary != "生存  ·  17 小时" || record.HostName != "fophbigi" ||
		len(record.SaveIcons) != 2 || !record.HasScreenshot {
		t.Fatalf("metadata after reopen = %#v", record)
	}
	got, err := reopened.ReadIcon("world_12345678")
	if err != nil || !bytes.Equal(got, icon) {
		t.Fatalf("icon after reopen = %v, %v", got, err)
	}

	if _, err := reopened.ImportBase(
		"world_12345678", bytes.NewReader([]byte("base"))); err != nil {
		t.Fatal(err)
	}
	if err := reopened.SetImportMeta(
		"world_12345678", "late", "", nil, nil); !errors.Is(err, world.ErrInvalidTransition) {
		t.Fatalf("late metadata error = %v", err)
	}
}

func TestImportRecoversBlobRenamedBeforeManifestCommit(t *testing.T) {
	store, _ := Open(t.TempDir())
	testWorld(t, store, "world_12345678")
	data := []byte("committed-before-crash")
	path := filepath.Join(store.WorldDir("world_12345678"), baseDirName, baseBlobName)
	if err := os.WriteFile(path, data, 0o640); err != nil {
		t.Fatal(err)
	}
	sum := sha256.Sum256(data)
	want := "sha256:" + hex.EncodeToString(sum[:])
	got, err := store.ImportBase("world_12345678", bytes.NewReader([]byte("different retry")))
	if err != nil {
		t.Fatal(err)
	}
	if got != want {
		t.Fatalf("recovered id = %q, want %q", got, want)
	}
	record, _ := store.Get("world_12345678")
	if record.Status != world.StatusReady {
		t.Fatalf("status = %s", record.Status)
	}
}

func TestConcurrentUpdatesAreNotLost(t *testing.T) {
	store, _ := Open(t.TempDir())
	testWorld(t, store, "world_12345678")
	var wg sync.WaitGroup
	for worker := 0; worker < 8; worker++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for i := 0; i < 25; i++ {
				_, err := store.Update("world_12345678", func(record *world.Record) error {
					next := record.LatestRevision + 1
					return record.SetRevision(record.CheckpointRevision, next, time.Now())
				})
				if err != nil {
					t.Errorf("update: %v", err)
					return
				}
			}
		}()
	}
	wg.Wait()
	record, err := store.Get("world_12345678")
	if err != nil {
		t.Fatal(err)
	}
	if record.LatestRevision != 200 {
		t.Fatalf("latest revision = %d, want 200", record.LatestRevision)
	}
}

func TestCorruptWorldDoesNotHideHealthyOnes(t *testing.T) {
	store, _ := Open(t.TempDir())
	for _, id := range []string{"world_good1234", "world_bad12345"} {
		testWorld(t, store, id)
	}
	if err := os.WriteFile(
		filepath.Join(store.WorldDir("world_bad12345"), manifestName),
		[]byte("{not-json"), 0o640); err != nil {
		t.Fatal(err)
	}
	records, listErr := store.List()
	if listErr == nil {
		t.Fatal("expected corrupt manifest error")
	}
	if len(records) != 1 || records[0].ID != "world_good1234" {
		t.Fatalf("healthy records = %#v", records)
	}
}

func TestRejectsOversizedOrEmptyBase(t *testing.T) {
	store, _ := Open(t.TempDir())
	store.maxBaseSize = 4
	testWorld(t, store, "world_12345678")
	if _, err := store.ImportBase("world_12345678", bytes.NewReader(nil)); !errors.Is(err, ErrBaseIncomplete) {
		t.Fatalf("empty base error = %v", err)
	}
	if _, err := store.ImportBase("world_12345678", bytes.NewReader([]byte("12345"))); !errors.Is(err, ErrBaseTooLarge) {
		t.Fatalf("large base error = %v", err)
	}
	if _, err := os.Stat(filepath.Join(store.WorldDir("world_12345678"), baseDirName, baseBlobName)); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("failed import left base blob: %v", err)
	}
}

func TestInvalidAndTraversalIDsAreRejected(t *testing.T) {
	store, _ := Open(t.TempDir())
	for _, id := range []string{"../evil", "short", "world/evil", ""} {
		if _, err := store.Get(id); !errors.Is(err, ErrInvalidID) {
			t.Fatalf("Get(%q) error = %v", id, err)
		}
	}
}

func TestManifestSchemaVersionAndUnknownFieldsAreStrict(t *testing.T) {
	store, _ := Open(t.TempDir())
	testWorld(t, store, "world_schema123")
	path := filepath.Join(store.WorldDir("world_schema123"), manifestName)
	original, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	var fields map[string]any
	if err := json.Unmarshal(original, &fields); err != nil {
		t.Fatal(err)
	}
	write := func() {
		data, marshalErr := json.Marshal(fields)
		if marshalErr != nil {
			t.Fatal(marshalErr)
		}
		if err := os.WriteFile(path, data, 0o640); err != nil {
			t.Fatal(err)
		}
	}
	fields["version"] = world.SchemaVersion + 1
	write()
	if _, err := store.Get("world_schema123"); !errors.Is(err, world.ErrInvalidRecord) {
		t.Fatalf("future manifest version error = %v", err)
	}
	fields["version"] = world.SchemaVersion
	fields["future_field"] = true
	write()
	if _, err := store.Get("world_schema123"); !errors.Is(err, ErrInvalidManifest) {
		t.Fatalf("unknown manifest field error = %v", err)
	}
	delete(fields, "future_field")
	delete(fields, "version")
	write()
	if _, err := store.Get("world_schema123"); !errors.Is(err, world.ErrInvalidRecord) {
		t.Fatalf("missing manifest version error = %v", err)
	}
}
