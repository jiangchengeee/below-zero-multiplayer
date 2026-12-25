package server

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"strings"
	"testing"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
)

func TestDurableEntitySchemaAcceptsLegacyV1AndRejectsUnknownOrFuture(t *testing.T) {
	legacy, err := decodePersistedDurableEntity([]byte(
		`{"kind":"fire","uid":"fire-1","present":true,"fields":{"active":"1"}}`))
	if err != nil {
		t.Fatal(err)
	}
	if legacy.SchemaVersion != durableEntitySchemaVersion {
		t.Fatalf("legacy version = %d", legacy.SchemaVersion)
	}
	for _, payload := range []string{
		`{"schema_version":2,"kind":"fire","uid":"fire-1","present":true,"fields":{}}`,
		`{"kind":"fire","uid":"fire-1","present":true,"fields":{"unknown":"1"}}`,
		`{"kind":"fire","uid":"fire-1","present":true,"fields":{},"extra":1}`,
		`{"kind":"fire","uid":"fire-1","present":true,"fields":{}} trailing`,
	} {
		if _, err := decodePersistedDurableEntity([]byte(payload)); err == nil {
			t.Errorf("invalid durable wrapper accepted: %s", payload)
		}
	}
	next, _, err := mergeDurableEntity(
		persistedDurableEntity{}, "fire", "new-fire",
		map[string]string{"active": "1"}, false)
	if err != nil || next.SchemaVersion != durableEntitySchemaVersion {
		t.Fatalf("new durable record = %#v, %v", next, err)
	}
}

func TestPlayerStateSchemaWrapperAcceptsLegacyV1AndRejectsUnknownOrFuture(t *testing.T) {
	raw := []byte("1\nVITALS\t0.8\t50\t45\t37\t40\n")
	payload := base64.RawURLEncoding.EncodeToString(raw)
	digest := sha256.Sum256(raw)
	legacyJSON := `{"present":true,"payload":"` + payload +
		`","fingerprint":"` + hex.EncodeToString(digest[:]) + `"}`
	legacy, err := decodePersistedPlayerState([]byte(legacyJSON))
	if err != nil {
		t.Fatal(err)
	}
	if legacy.SchemaVersion != playerStateSchemaVersion {
		t.Fatalf("legacy player wrapper version = %d", legacy.SchemaVersion)
	}
	for _, invalid := range []string{
		strings.Replace(legacyJSON, "{", `{"schema_version":2,`, 1),
		strings.Replace(legacyJSON, "{", `{"unknown":1,`, 1),
		legacyJSON + " trailing",
	} {
		if _, err := decodePersistedPlayerState([]byte(invalid)); err == nil {
			t.Errorf("invalid player wrapper accepted: %s", invalid)
		}
	}
	badPayload := base64.RawURLEncoding.EncodeToString(
		[]byte("1\nNOT_A_RECORD\tvalue\n"))
	bad := `{"schema_version":1,"present":true,"payload":"` + badPayload +
		`","fingerprint":"non-empty"}`
	if _, err := decodePersistedPlayerState([]byte(bad)); err == nil {
		t.Fatal("unknown player payload record accepted")
	}
	badFingerprint := strings.Replace(
		legacyJSON, hex.EncodeToString(digest[:]), strings.Repeat("0", 64), 1)
	if _, err := decodePersistedPlayerState([]byte(badFingerprint)); err == nil {
		t.Fatal("mismatched player state fingerprint accepted")
	}
}

func TestRestartLoadsExtendedDurableKindsIntoAuthorityMap(t *testing.T) {
	f := newWorldSessionFixture(t)
	f.openAndRead(t, f.host, false)
	acquireSimulation(t, f, f.host, "sim-schema-machine",
		"basemachine:basemachine:filtration:base:path")
	f.acquireLease(t, f.host, "lease-schema-machine",
		"basemachine:basemachine:filtration:base:path")
	f.server.handleEntityFields(f.host, proto.Message{
		Type: proto.TypeEntityFields,
		Args: []string{
			"basemachine", "basemachine:filtration:base:path",
			"kind", "filtration", "water_time", "500", "salt_time", "100",
		},
	})
	assertSessionMessage(t, f.host, "")
	f.server.worldPersistence.finish(f.record.ID)
	record, err := f.manager.Get(f.record.ID)
	if err != nil {
		t.Fatal(err)
	}
	if err := f.server.worldPersistence.prepare(f.record.ID, record.LatestRevision); err != nil {
		t.Fatal(err)
	}
	f.server.worldPersistence.mu.Lock()
	state := f.server.worldPersistence.active[f.record.ID]
	saved, ok := state.durableEntities[durableEntityKey("basemachine", "basemachine:filtration:base:path")]
	f.server.worldPersistence.mu.Unlock()
	if !ok || saved.SchemaVersion != durableEntitySchemaVersion ||
		saved.Fields["water_time"] != "500" {
		t.Fatalf("extended durable kind not loaded into authority map: %#v", saved)
	}
}
