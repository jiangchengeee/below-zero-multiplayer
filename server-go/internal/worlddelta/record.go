// Package worlddelta stores the durable mutations layered on top of an
// immutable world base save. It is game-runtime independent: callers provide
// stable entity identifiers, operation names and JSON payloads.
package worlddelta

import (
	"bytes"
	"crypto/sha256"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"time"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
)

const (
	SchemaVersion      = 1
	DefaultMaxRecord   = 16 << 20
	DefaultMaxSnapshot = 64 << 20
)

var (
	ErrInvalidRecord   = errors.New("invalid delta record")
	ErrCorruptJournal  = errors.New("corrupt delta journal")
	ErrCorruptSnapshot = errors.New("corrupt delta checkpoint")
	ErrRevisionGap     = errors.New("delta revision gap")
)

var recordMagic = [4]byte{'B', 'Z', 'M', 'D'}

// Change is one entity mutation inside an ordered, atomic action.
type Change struct {
	Entity  string          `json:"entity"`
	Kind    string          `json:"kind"`
	Payload json.RawMessage `json:"payload"`
}

// Record is one revision in the append-only journal. All Changes in a record
// share the same revision and are applied in slice order.
type Record struct {
	Version   int         `json:"version"`
	Revision  uint64      `json:"revision"`
	ActionID  string      `json:"action_id"`
	Actor     identity.ID `json:"actor"`
	Epoch     uint64      `json:"epoch"`
	CreatedAt time.Time   `json:"created_at"`
	Changes   []Change    `json:"changes"`
}

// EntityState is the latest materialized value for one stable entity key.
type EntityState struct {
	Kind      string          `json:"kind"`
	Payload   json.RawMessage `json:"payload"`
	Revision  uint64          `json:"revision"`
	Epoch     uint64          `json:"epoch"`
	UpdatedAt time.Time       `json:"updated_at"`
}

// Snapshot is the serializable materialized state at one revision. The base
// save is deliberately not copied here; it remains immutable in worldstore.
type Snapshot struct {
	Revision      uint64                 `json:"revision"`
	LastEpoch     uint64                 `json:"last_epoch"`
	Entities      map[string]EntityState `json:"entities"`
	AppliedAction map[string]uint64      `json:"applied_actions"`
}

func validateRecord(record Record, maxRecordBytes int) error {
	if record.Version != SchemaVersion || record.Revision == 0 ||
		record.ActionID == "" || len(record.ActionID) > 128 ||
		!record.Actor.Valid() || record.Epoch == 0 || record.CreatedAt.IsZero() {
		return fmt.Errorf("%w: header", ErrInvalidRecord)
	}
	if len(record.Changes) == 0 || len(record.Changes) > 8192 {
		return fmt.Errorf("%w: change count", ErrInvalidRecord)
	}
	seen := make(map[string]bool, len(record.Changes))
	total := 0
	for _, change := range record.Changes {
		if change.Entity == "" || len(change.Entity) > 512 ||
			change.Kind == "" || len(change.Kind) > 64 ||
			len(change.Payload) == 0 || !json.Valid(change.Payload) ||
			seen[change.Entity] {
			return fmt.Errorf("%w: change %q", ErrInvalidRecord, change.Entity)
		}
		seen[change.Entity] = true
		total += len(change.Payload)
	}
	if total > maxRecordBytes {
		return fmt.Errorf("%w: payload too large", ErrInvalidRecord)
	}
	return nil
}

func encodeRecord(record Record) ([]byte, error) {
	payload, err := json.Marshal(record)
	if err != nil {
		return nil, err
	}
	frame := make([]byte, 10+len(payload)+sha256.Size)
	copy(frame[:4], recordMagic[:])
	binary.BigEndian.PutUint16(frame[4:6], SchemaVersion)
	binary.BigEndian.PutUint32(frame[6:10], uint32(len(payload)))
	copy(frame[10:], payload)
	digest := sha256.Sum256(frame[:10+len(payload)])
	copy(frame[10+len(payload):], digest[:])
	return frame, nil
}

func readRecord(reader io.Reader, maxRecordBytes int) (Record, int64, error) {
	header := make([]byte, 10)
	n, err := io.ReadFull(reader, header)
	if err != nil {
		return Record{}, int64(n), err
	}
	if string(header[:4]) != string(recordMagic[:]) ||
		binary.BigEndian.Uint16(header[4:6]) != SchemaVersion {
		return Record{}, int64(n), fmt.Errorf("%w: frame header", ErrCorruptJournal)
	}
	length := int(binary.BigEndian.Uint32(header[6:10]))
	if length <= 0 || length > maxRecordBytes {
		return Record{}, int64(n), fmt.Errorf("%w: frame length", ErrCorruptJournal)
	}
	payload := make([]byte, length)
	if _, err := io.ReadFull(reader, payload); err != nil {
		readBytes := int64(len(header))
		if errors.Is(err, io.ErrUnexpectedEOF) || errors.Is(err, io.EOF) {
			readBytes += int64(len(payload))
		}
		return Record{}, readBytes, err
	}
	var checksum [sha256.Size]byte
	if _, err := io.ReadFull(reader, checksum[:]); err != nil {
		return Record{}, int64(len(header) + len(payload)), err
	}
	got := sha256.Sum256(append(header, payload...))
	if got != checksum {
		return Record{}, int64(len(header) + len(payload) + len(checksum)),
			fmt.Errorf("%w: checksum mismatch", ErrCorruptJournal)
	}
	decoder := json.NewDecoder(bytes.NewReader(payload))
	decoder.DisallowUnknownFields()
	var record Record
	if err := decoder.Decode(&record); err != nil {
		return Record{}, int64(len(header) + len(payload) + len(checksum)),
			fmt.Errorf("%w: %v", ErrCorruptJournal, err)
	}
	var extra any
	if err := decoder.Decode(&extra); !errors.Is(err, io.EOF) {
		return Record{}, int64(len(header) + len(payload) + len(checksum)),
			fmt.Errorf("%w: trailing json", ErrCorruptJournal)
	}
	if err := validateRecord(record, maxRecordBytes); err != nil {
		return Record{}, int64(len(header) + len(payload) + len(checksum)),
			fmt.Errorf("%w: %v", ErrCorruptJournal, err)
	}
	return record, int64(len(header) + len(payload) + len(checksum)), nil
}
