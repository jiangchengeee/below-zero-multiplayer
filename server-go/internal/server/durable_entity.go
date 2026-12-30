package server

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"errors"
	"io"
	"log"
	"math"
	"sort"
	"strconv"
	"strings"

	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/hub"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/identity"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/proto"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/room"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/seatrucktopology"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worlddelta"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
)

const maxDurableBaselineEntities = 512
const durableEntitySchemaVersion = 1

type persistedDurableEntity struct {
	SchemaVersion int               `json:"schema_version,omitempty"`
	Kind          string            `json:"kind"`
	UID           string            `json:"uid"`
	Present       bool              `json:"present"`
	Fields        map[string]string `json:"fields,omitempty"`
}

var durableFields = map[string]map[string]string{
	"baseruntime": {
		"power": "float", "maxpower": "nonnegative",
		"health": "fraction", "hull": "signed", "leaking": "bool",
	},
	"basemodule": {
		"open": "bool", "sealed": "bool",
	},
	"basemachine": {
		"kind": "machinekind", "water_time": "nonnegative",
		"salt_time": "nonnegative", "consume": "nonnegative",
		"recipe": "recipe", "num_crafted": "uint32",
		"progress": "fraction", "in_progress": "bool",
		"craft_duration": "nonnegative",
	},
	"fire": {
		"health": "fraction", "active": "bool",
	},
	"creature": {
		"health": "fraction", "maxhealth": "positive", "dead": "bool",
		"x": "coord", "y": "coord", "z": "coord",
		"qx": "unit", "qy": "unit", "qz": "unit", "qw": "unit",
		"vx": "signed", "vy": "signed", "vz": "signed",
		"target_kind": "simtargetkind", "target_uid": "simtargetuid",
		"target_locked": "bool", "aggression": "nonnegative",
		"action": "creatureaction",
		"home_x": "coord", "home_y": "coord", "home_z": "coord",
	},
	"vehicle": {
		"class": "vehiclekind", "build": "vehiclebuild",
		"health": "fraction", "power": "fraction", "maxpower": "nonnegative",
		"docked": "bool", "x": "coord", "y": "coord", "z": "coord",
		"qx": "unit", "qy": "unit", "qz": "unit", "qw": "unit",
		"pose_rev": "uint32", "dock_bay": "dockbay", "dock_type": "docktype",
	},
	"worlditem": {
		"tech": "tech", "kind": "itemkind",
		"x": "coord", "y": "coord", "z": "coord",
		"qx": "unit", "qy": "unit", "qz": "unit", "qw": "unit",
	},
	"seatrucktopology": {
		"generation": "uint64", "snapshot": "topology", "delta": "topology",
	},
}

var vehiclePoseFields = map[string]bool{
	"x": true, "y": true, "z": true,
	"qx": true, "qy": true, "qz": true, "qw": true,
}

func validDurableKind(kind string) bool {
	_, ok := durableFields[kind]
	return ok
}

func validDurableUID(uid string) bool {
	return uid != "" && len(uid) <= 256 && !strings.ContainsAny(uid, "\r\n\x00")
}

func validDurableField(kind, field, value string) bool {
	schema, ok := durableFields[kind]
	if !ok {
		return false
	}
	fieldType, ok := schema[field]
	maxLength := 64
	if fieldType == "vehiclebuild" {
		maxLength = 192
	}
	if fieldType == "topology" {
		maxLength = 32 * 1024
	}
	if !ok || len(value) > maxLength {
		return false
	}
	switch fieldType {
	case "bool":
		return value == "0" || value == "1"
	case "itemkind":
		return value == "drop" || value == "resource"
	case "vehiclebuild":
		_, _, ok := vehicleBuild(value)
		return ok
	case "vehiclekind":
		return value == "seatruck" || value == "exosuit" || value == "hoverbike"
	case "machinekind":
		return value == "filtration" || value == "fabricator" ||
			value == "bioreactor" || value == "nuclearreactor"
	case "tech":
		number, err := strconv.Atoi(value)
		return err == nil && number >= 0
	case "float":
		number, err := strconv.ParseFloat(value, 64)
		return err == nil && finiteDurable(number)
	case "fraction":
		number, err := strconv.ParseFloat(value, 64)
		return err == nil && finiteDurable(number) && number >= 0 && number <= 1
	case "nonnegative":
		number, err := strconv.ParseFloat(value, 64)
		return err == nil && finiteDurable(number) && number >= 0 && number <= 1_000_000
	case "positive":
		number, err := strconv.ParseFloat(value, 64)
		return err == nil && finiteDurable(number) && number > 0 && number <= 1_000_000
	case "signed":
		number, err := strconv.ParseFloat(value, 64)
		return err == nil && finiteDurable(number) && math.Abs(number) <= 100_000
	case "coord":
		number, err := strconv.ParseFloat(value, 64)
		return err == nil && finiteDurable(number) && math.Abs(number) <= 10_000_000
	case "unit":
		number, err := strconv.ParseFloat(value, 64)
		return err == nil && finiteDurable(number) && math.Abs(number) <= 1.001
	case "simtargetkind":
		return value == "none" || value == "player" ||
			value == "creature" || value == "vehicle"
	case "simtargetuid":
		return len(value) <= 256 && !strings.ContainsAny(value, "\r\n\x00")
	case "dockbay":
		return len(value) <= 256 && !strings.ContainsAny(value, "\r\n\x00")
	case "docktype":
		number, err := strconv.Atoi(value)
		return err == nil && number >= 0 && number <= 3
	case "creatureaction":
		return value == "none" || value == "attack" ||
			value == "hunt" || value == "flee" ||
			value == "follow" || value == "patrol" ||
			value == "leash" || value == "idle"
	case "uint64":
		_, err := strconv.ParseUint(value, 10, 64)
		return err == nil
	case "uint32":
		number, err := strconv.ParseUint(value, 10, 32)
		return err == nil && number <= 1_000_000
	case "recipe":
		number, err := strconv.ParseInt(value, 10, 32)
		return err == nil && number >= -1 && number <= 1_000_000
	case "topology":
		for index := 0; index < len(value); index++ {
			character := value[index]
			if (character >= 'a' && character <= 'z') ||
				(character >= 'A' && character <= 'Z') ||
				(character >= '0' && character <= '9') ||
				character == '-' || character == '_' {
				continue
			}
			return false
		}
		return value != ""
	default:
		return false
	}
}

func finiteDurable(value float64) bool {
	return !math.IsNaN(value) && !math.IsInf(value, 0)
}

func hasVehiclePose(fields map[string]string) bool {
	for field := range vehiclePoseFields {
		if _, ok := fields[field]; ok {
			return true
		}
	}
	return false
}

func stripVehiclePose(fields map[string]string) map[string]string {
	if len(fields) == 0 {
		return fields
	}
	clean := make(map[string]string, len(fields))
	for field, value := range fields {
		if !vehiclePoseFields[field] {
			clean[field] = value
		}
	}
	return clean
}

func durableEntityKey(kind, uid string) string {
	return "entity:" + kind + ":" + uid
}

func durablePresenceKey(kind, uid string) string {
	return kind + ":" + uid
}

func mergeDurableEntity(
	current persistedDurableEntity, kind, uid string,
	incoming map[string]string, remove bool,
) (next persistedDurableEntity, changed map[string]string, err error) {
	next = persistedDurableEntity{Kind: kind, UID: uid, Present: !remove,
		SchemaVersion: durableEntitySchemaVersion, Fields: make(map[string]string)}
	if current.Present {
		for field, value := range current.Fields {
			next.Fields[field] = value
		}
	}
	changed = make(map[string]string)
	if remove {
		if current.Present {
			changed["present"] = "0"
			return next, changed, nil
		}
		if current.Kind == "" {
			// A base-save resource has no materialized entity yet. Its first
			// removal must still create a durable tombstone.
			changed["present"] = "0"
			return next, changed, nil
		}
		return current, changed, nil
	}
	if kind == "worlditem" && current.Kind != "" && !current.Present {
		// Picked/destroyed world items are gone permanently; a delayed drop
		// or nearby-loot scan must not resurrect the old UID.
		return current, changed, nil
	}
	if current.Present && kind == "worlditem" {
		if oldTech, ok := current.Fields["tech"]; ok &&
			incoming["tech"] != "" && incoming["tech"] != oldTech {
			return persistedDurableEntity{}, nil, errors.New("world item tech is immutable")
		}
		if oldKind, ok := current.Fields["kind"]; ok &&
			incoming["kind"] != "" && incoming["kind"] != oldKind {
			return persistedDurableEntity{}, nil, errors.New("world item kind is immutable")
		}
	}
	if kind == "vehicle" && incoming["docked"] == "1" &&
		hasVehiclePose(incoming) {
		return persistedDurableEntity{}, nil,
			errors.New("docked vehicle cannot publish a free pose")
	}
	if kind == "vehicle" && hasVehiclePose(incoming) &&
		incoming["pose_rev"] != "2" {
		return persistedDurableEntity{}, nil,
			errors.New("legacy vehicle pose is not authoritative")
	}
	if current.Present && kind == "vehicle" {
		if oldClass, ok := current.Fields["class"]; ok &&
			incoming["class"] != "" && incoming["class"] != oldClass {
			return persistedDurableEntity{}, nil, errors.New("vehicle class is immutable")
		}
		docked := current.Fields["docked"] == "1"
		if raw, ok := incoming["docked"]; ok {
			docked = raw == "1"
		}
		if docked && hasVehiclePose(incoming) {
			return persistedDurableEntity{}, nil,
				errors.New("docked vehicle cannot publish a free pose")
		}
	}
	if current.Present && kind == "basemachine" {
		if oldKind, ok := current.Fields["kind"]; ok &&
			incoming["kind"] != "" && incoming["kind"] != oldKind {
			return persistedDurableEntity{}, nil, errors.New("base machine kind is immutable")
		}
	}

	for field, value := range incoming {
		if !validDurableField(kind, field, value) {
			return persistedDurableEntity{}, nil, errors.New("invalid durable field")
		}
		if kind == "fire" && current.Present &&
			current.Fields["active"] == "0" {
			continue // extinguished fires cannot reignite from a stale packet
		}
		if kind == "creature" && current.Present &&
			current.Fields["dead"] == "1" {
			continue // dead creatures cannot be resurrected
		}
		if previous, exists := next.Fields[field]; !exists || previous != value {
			next.Fields[field] = value
			changed[field] = value
		}
	}
	if kind == "fire" && next.Fields["active"] == "0" {
		if next.Fields["health"] != "0" {
			next.Fields["health"] = "0"
			changed["health"] = "0"
		}
	}
	if kind == "creature" && next.Fields["dead"] == "1" {
		if next.Fields["health"] != "0" {
			next.Fields["health"] = "0"
			changed["health"] = "0"
		}
	}
	if kind == "creature" && validateCreatureSemantics(next.Fields) != nil {
		return persistedDurableEntity{}, nil, errors.New("invalid creature semantics")
	}
	if kind == "vehicle" && next.Fields["docked"] == "1" {
		next.Fields = stripVehiclePose(next.Fields)
	}
	if !current.Present && len(changed) > 0 {
		changed["present"] = "1"
	}
	return next, changed, nil
}

func validateCreatureSemantics(fields map[string]string) error {
	targetKind, hasTarget := fields["target_kind"]
	if !hasTarget {
		return nil
	}
	targetUID := fields["target_uid"]
	if targetKind == "none" {
		if targetUID != "" || fields["target_locked"] == "1" {
			return errors.New("empty target must not carry an identity or lock")
		}
		return nil
	}
	if targetUID == "" {
		return errors.New("target identity is required")
	}
	if targetKind == "player" {
		playerID, err := strconv.ParseUint(targetUID, 10, 31)
		if err != nil || playerID == 0 {
			return errors.New("invalid player target")
		}
	}
	return nil
}

func (p *worldPersistence) applyDurableEntity(
	worldID string, actor identity.ID, kind, uid string,
	incoming map[string]string, remove bool,
) (map[string]string, string, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return nil, "", errors.New("world persistence session is not active")
	}
	entity := durableEntityKey(kind, uid)
	current := state.durableEntities[entity]
	if kind == "worlditem" && incoming["transfer"] == "inventory" {
		drop, err := state.inventoryDrop(actor, uid, current, incoming)
		if err != nil {
			return nil, "", err
		}
		if !current.Present {
			current = persistedDurableEntity{}
		}
		incoming = drop
	}
	if raw, building := incoming["build"]; building {
		if kind != "vehicle" || len(incoming) != 1 {
			return nil, "", errors.New("invalid vehicle build")
		}
		initial, err := state.newVehicle(uid, raw, current)
		if err != nil {
			return nil, "", err
		}
		if initial == nil {
			return map[string]string{"build": raw}, "unchanged", nil
		}
		incoming = initial
	}
	if kind == "vehicle" && hasVehiclePose(incoming) &&
		vehicleAttachedToMainCab(state, uid) {
		return nil, "", errors.New("attached SeaTruck module pose is derived from the main cab")
	}
	next, changed, err := mergeDurableEntity(current, kind, uid, incoming, remove)
	if err != nil {
		return nil, "", err
	}
	if len(changed) == 0 {
		return changed, "unchanged", nil
	}
	coalesce := current.Present && durableFieldCoalesces(kind, next, changed)
	// First live observations arrive in large bursts during streaming.
	// A death, tombstone or resurrection boundary is never deferred.
	if kind == "creature" && current.Kind == "" && next.Present && next.Fields["dead"] == "0" {
		coalesce = true
	}
	if coalesce {
		updateDurableMemory(state, next)
		state.durableDirty[entity] = dirtyDurableEntity{
			Entity: entity, State: next, Actor: actor,
		}
		p.scheduleFlushLocked(worldID, state)
		return changed, "buffered", nil
	}
	// next already includes this entity's pending changes. Commit the
	// transition atomically, without flushing unrelated moving entities.
	if err := p.persistDurableStatesLocked(
		worldID, state, actor, []persistedDurableEntity{next},
	); err != nil {
		return nil, "", err
	}
	delete(state.durableDirty, entity)
	updateDurableMemory(state, next)
	return changed, "persisted", nil
}

func durableFieldCoalesces(
	kind string, next persistedDurableEntity, changed map[string]string,
) bool {
	switch kind {
	case "vehicle":
		for key := range changed {
			if key != "pose_rev" && !vehiclePoseFields[key] {
				return false
			}
		}
		return next.Fields["docked"] == "0"
	case "fire":
		_, activeChanged := changed["active"]
		return !activeChanged && next.Fields["active"] == "1"
	case "creature":
		_, deadChanged := changed["dead"]
		return !deadChanged && next.Fields["dead"] != "1"
	case "baseruntime":
		_, leakChanged := changed["leaking"]
		return !leakChanged
	case "basemachine":
		_, recipeChanged := changed["recipe"]
		_, stateChanged := changed["in_progress"]
		// Recipe start and craft completion are immediate. Water/salt timers,
		// reactor fuel accumulators and in-flight progress use the 2-second
		// dirty window so three continuously running machines do not fsync
		// every visual polling tick.
		return !recipeChanged && !stateChanged
	default:
		return false
	}
}

func updateDurableMemory(
	state *persistentWorldState, next persistedDurableEntity,
) {
	entity := durableEntityKey(next.Kind, next.UID)
	state.durableEntities[entity] = next
	key := durablePresenceKey(next.Kind, next.UID)
	if next.Present {
		if coordinates, ok := durableEntityPosition(next); ok {
			state.durableCells[key] = worldspatial.CellOf(coordinates)
		}
	} else {
		delete(state.durableCells, key)
	}
}

func (p *worldPersistence) persistDurableStatesLocked(
	worldID string, state *persistentWorldState, actor identity.ID,
	entities []persistedDurableEntity,
) error {
	if len(entities) == 0 {
		return nil
	}
	changes := make([]worlddelta.Change, 0, len(entities))
	for _, entity := range entities {
		payload, err := json.Marshal(entity)
		if err != nil {
			return err
		}
		changes = append(changes, worlddelta.Change{
			Entity: durableEntityKey(entity.Kind, entity.UID),
			Kind:   "entity." + entity.Kind, Payload: payload,
		})
	}
	placement := ""
	if len(entities) == 1 && entities[0].Kind == "worlditem" && entities[0].Present {
		placement = entities[0].UID
	}
	result, err := state.commitPlacement(
		state.nextActionID("entity-batch"), actor, changes, placement,
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	return p.recordMutationLocked(worldID, state, result.Revision)
}

func (p *worldPersistence) flushDirtyDurableLocked(
	worldID string, state *persistentWorldState,
) error {
	if len(state.durableDirty) == 0 {
		return nil
	}
	keys := make([]string, 0, len(state.durableDirty))
	for entity := range state.durableDirty {
		keys = append(keys, entity)
	}
	sort.Strings(keys)
	entities := make([]persistedDurableEntity, 0, len(keys))
	actor := identity.ID("")
	for _, entity := range keys {
		dirty := state.durableDirty[entity]
		entities = append(entities, dirty.State)
		if !actor.Valid() && dirty.Actor.Valid() {
			actor = dirty.Actor
		}
	}
	if !actor.Valid() {
		return errors.New("durable dirty state has no valid actor")
	}
	if err := p.persistDurableStatesLocked(worldID, state, actor, entities); err != nil {
		return err
	}
	for _, entity := range keys {
		delete(state.durableDirty, entity)
	}
	return nil
}

func (p *worldPersistence) applyDurableBaseline(
	worldID string, actor identity.ID, incoming []persistedDurableEntity,
) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return errors.New("world persistence session is not active")
	}
	changes := make([]worlddelta.Change, 0, len(incoming))
	updated := make(map[string]persistedDurableEntity, len(incoming))
	attached := attachedMainCabModules(state, incoming)
	for _, sample := range incoming {
		if _, ok := sample.Fields["build"]; ok {
			return errors.New("build cannot be a baseline")
		}
		if sample.Kind == "vehicle" &&
			(sample.Fields["docked"] == "1" || attached[sample.UID]) {
			sample.Fields = stripVehiclePose(sample.Fields)
		}
		entity := durableEntityKey(sample.Kind, sample.UID)
		current, exists := state.durableEntities[entity]
		if exists && !current.Present {
			continue // tombstones are authoritative
		}
		next := persistedDurableEntity{
			SchemaVersion: durableEntitySchemaVersion,
			Kind:          sample.Kind, UID: sample.UID, Present: true,
			Fields: make(map[string]string),
		}
		if exists {
			for field, value := range current.Fields {
				next.Fields[field] = value
			}
		}
		changed := false
		for field, value := range sample.Fields {
			if !validDurableField(sample.Kind, field, value) {
				return errors.New("invalid durable baseline field")
			}
			if _, present := next.Fields[field]; present {
				continue
			}
			next.Fields[field] = value
			changed = true
		}
		if !changed {
			continue
		}
		updated[entity] = next
		payload, err := json.Marshal(next)
		if err != nil {
			return err
		}
		changes = append(changes, worlddelta.Change{
			Entity: entity, Kind: "entity." + sample.Kind, Payload: payload,
		})
	}
	if len(changes) == 0 {
		return nil
	}
	result, err := state.store.Apply(
		state.nextActionID("entity-baseline"), actor, state.epoch, changes,
	)
	if err != nil {
		return err
	}
	state.nextMutation++
	for _, next := range updated {
		updateDurableMemory(state, next)
	}
	if err := p.recordMutationLocked(worldID, state, result.Revision); err != nil {
		return err
	}
	return nil
}

func decodePersistedDurableEntity(
	payload []byte,
) (persistedDurableEntity, error) {
	decoder := json.NewDecoder(bytes.NewReader(payload))
	decoder.DisallowUnknownFields()
	var entity persistedDurableEntity
	if err := decoder.Decode(&entity); err != nil {
		return persistedDurableEntity{}, err
	}
	var extra any
	if err := decoder.Decode(&extra); !errors.Is(err, io.EOF) {
		return persistedDurableEntity{}, errors.New("trailing durable entity JSON")
	}
	if entity.SchemaVersion == 0 {
		// Records written before the wrapper carried a version are legacy v1.
		entity.SchemaVersion = durableEntitySchemaVersion
	}
	if entity.SchemaVersion != durableEntitySchemaVersion {
		return persistedDurableEntity{}, errors.New("unsupported durable entity schema")
	}
	if !validDurableKind(entity.Kind) || !validDurableUID(entity.UID) {
		return persistedDurableEntity{}, errors.New("invalid durable entity identity")
	}
	for field, value := range entity.Fields {
		if !validDurableField(entity.Kind, field, value) {
			return persistedDurableEntity{}, errors.New("invalid durable entity field")
		}
	}
	if entity.Kind == "vehicle" && entity.Fields["docked"] == "1" {
		entity.Fields = stripVehiclePose(entity.Fields)
	}
	return entity, nil
}

func durableEntityPosition(entity persistedDurableEntity) (worldspatial.Position, bool) {
	if entity.Kind == "worlditem" || entity.Kind == "vehicle" {
		if entity.Kind == "vehicle" && entity.Fields["docked"] == "1" {
			return worldspatial.Position{}, false
		}
		x, errX := parseDurableCoordinate(entity.Fields["x"])
		y, errY := parseDurableCoordinate(entity.Fields["y"])
		z, errZ := parseDurableCoordinate(entity.Fields["z"])
		if errX == nil && errY == nil && errZ == nil {
			position := worldspatial.Position{X: x, Y: y, Z: z}
			return position, position.Valid()
		}
	}
	return worldspatial.Position{}, false
}

func attachedMainCabModules(
	state *persistentWorldState,
	incoming []persistedDurableEntity,
) map[string]bool {
	snapshot := ""
	if state != nil {
		if entity, ok := state.durableEntities[durableEntityKey("seatrucktopology", "world")]; ok &&
			entity.Present {
			snapshot = entity.Fields["snapshot"]
		}
	}
	for _, sample := range incoming {
		if sample.Kind == "seatrucktopology" &&
			sample.UID == "world" && sample.Fields["snapshot"] != "" {
			snapshot = sample.Fields["snapshot"]
		}
	}
	result := make(map[string]bool)
	if snapshot == "" {
		return result
	}
	topology, err := seatrucktopology.ParseSnapshot(snapshot)
	if err != nil {
		return result
	}
	for uid, node := range topology.Nodes {
		if node.Class != "main" &&
			strings.HasPrefix(node.Group, "main:") {
			result[uid] = true
		}
	}
	return result
}

func vehicleAttachedToMainCab(
	state *persistentWorldState, uid string,
) bool {
	return attachedMainCabModules(state, nil)[uid]
}

func (p *worldPersistence) isAttachedSeaTruckModule(
	worldID, uid string,
) bool {
	if p == nil || worldID == "" || uid == "" {
		return false
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	state := p.active[worldID]
	if state == nil {
		return false
	}
	return vehicleAttachedToMainCab(state, uid)
}

func sanitizeLoadedVehicleEntities(state *persistentWorldState) {
	attached := attachedMainCabModules(state, nil)
	for key, entity := range state.durableEntities {
		if entity.Kind != "vehicle" {
			continue
		}
		legacyPose := hasVehiclePose(entity.Fields) &&
			entity.Fields["pose_rev"] != "2"
		if entity.Fields["docked"] != "1" && !attached[entity.UID] &&
			!legacyPose {
			continue
		}
		before := len(entity.Fields)
		entity.Fields = stripVehiclePose(entity.Fields)
		if len(entity.Fields) != before {
			state.durableEntities[key] = entity
		}
	}
}

func parseDurableCoordinate(raw string) (float64, error) {
	value, err := strconv.ParseFloat(raw, 64)
	if err != nil || !finiteDurable(value) {
		return 0, errors.New("invalid coordinate")
	}
	return value, nil
}

// Creature updates follow the active simulator directly. A resource grant can
// outlive an ownership handoff and must neither block nor authorize these writes.
func (s *Server) entityActor(c *hub.Client, kind, uid string, reject func(string)) (identity.ID, bool) {
	if kind != "creature" {
		return s.requireLease(c, kind+":"+uid)
	}
	actor, code := s.sessionActor(c)
	if code != "" {
		reject(code)
		return "", false
	}
	return actor, true
}

func (s *Server) handleEntityFields(c *hub.Client, msg proto.Message) {
	// An owner sample includes coupled target/pose fields. Validate and merge
	// the complete sample once, rather than splitting at the legacy 16 pairs.
	patch := msg.Type == proto.TypeCreaturePatch
	maxArgs := 34
	if patch {
		maxArgs = 48
	}
	if len(msg.Args) < 4 || len(msg.Args) > maxArgs || len(msg.Args)%2 != 0 {
		return
	}
	kind, uid := msg.Arg(0), msg.Arg(1)
	reply := func(code string) { s.worldError(c, "entity", code) }
	if patch {
		kind = "creature"
		if msg.Arg(0) == "" || len(msg.Arg(0)) > 64 || !validDurableUID(uid) {
			s.worldError(c, "entity", "invalid_entity_fields")
			return
		}
		reply = func(code string) { c.SendMessage(proto.Build(proto.TypeCreatureResult, msg.Arg(0), uid, code)) }
	}
	if !validDurableKind(kind) || !validDurableUID(uid) {
		return
	}
	if c.Room == nil {
		reply("not_in_session")
		return
	}
	actor, ok := s.entityActor(c, kind, uid, reply)
	if !ok {
		return
	}
	fields := make(map[string]string, (len(msg.Args)-2)/2)
	for index := 2; index+1 < len(msg.Args); index += 2 {
		field, value := msg.Arg(index), msg.Arg(index+1)
		transfer := kind == "worlditem" && field == "transfer" && value == "inventory"
		if _, duplicate := fields[field]; duplicate || (!transfer && !validDurableField(kind, field, value)) {
			reply("invalid_entity_fields")
			return
		}
		fields[field] = value
	}
	if raw, ok := fields["build"]; ok {
		_, pos, valid := vehicleBuild(raw)
		if !valid || len(fields) != 1 || !s.inWorld[c] || !s.worldPersistence.nearBuild(c.Room.ID, c.PlayerID, pos) {
			reply("invalid_vehicle_build")
			return
		}
	}
	if requiresSimulationAuthority(kind, fields) &&
		!s.canWriteSimulation(c, actor, kind+":"+uid) {
		reply("simulation_not_owned")
		return
	}
	if kind == "seatrucktopology" {
		s.handleSeaTruckTopologyFields(c, actor, uid, fields)
		return
	}
	changed, outcome, err := s.worldPersistence.applyDurableEntity(
		c.Room.ID, actor, kind, uid, fields, false,
	)
	if err != nil {
		log.Printf("[实体] 写入失败 kind=%s uid=%s: %v", kind, uid, err)
		reply("state_write_failed")
		return
	}
	if patch {
		reply(outcome)
	}
	if len(changed) == 0 {
		return
	}
	args := []string{strconv.Itoa(c.PlayerID), kind, uid}
	for _, field := range sortedDurableFields(changed) {
		if field == "present" {
			continue
		}
		args = append(args, field, changed[field])
	}
	message := proto.Build(proto.TypeEntityFields, args...)
	s.broadcastDurableEntity(c.Room, kind, uid, message, c.PlayerID)
}

func requiresSimulationAuthority(kind string, fields map[string]string) bool {
	if kind == "creature" {
		return true
	}
	if kind != "vehicle" && kind != "basemachine" {
		return false
	}
	if kind == "basemachine" {
		for field := range fields {
			if field != "kind" {
				return true
			}
		}
		return false
	}
	keys := []string{"x", "y", "z", "qx", "qy", "qz", "qw", "vx", "vy", "vz", "health", "power", "pose_rev"}
	for _, key := range keys {
		if _, ok := fields[key]; ok {
			return true
		}
	}
	return false
}

func (s *Server) handleEntityRemove(c *hub.Client, msg proto.Message) {
	if len(msg.Args) != 2 {
		return
	}
	kind, uid := msg.Arg(0), msg.Arg(1)
	if !validDurableKind(kind) || !validDurableUID(uid) {
		return
	}
	if c.Room == nil {
		s.worldError(c, "entity", "not_in_session")
		return
	}
	actor, ok := s.entityActor(c, kind, uid, func(code string) { s.worldError(c, "entity", code) })
	if !ok {
		return
	}
	entity := kind + ":" + uid
	if simulationEntity(entity) && !s.canWriteSimulation(c, actor, entity) {
		s.worldError(c, "entity", "simulation_not_owned")
		return
	}
	changed, _, err := s.worldPersistence.applyDurableEntity(
		c.Room.ID, actor, kind, uid, nil, true,
	)
	if err != nil {
		s.worldError(c, "entity", "state_write_failed")
		return
	}
	if len(changed) == 0 {
		return
	}
	message := proto.Build(proto.TypeEntityRemove,
		strconv.Itoa(c.PlayerID), kind, uid)
	s.broadcastDurableEntity(c.Room, kind, uid, message, c.PlayerID)
}

func (s *Server) handleEntityBaseline(c *hub.Client, msg proto.Message) {
	if len(msg.Args) != 1 {
		return
	}
	if c.Room == nil {
		s.worldError(c, "entity", "not_in_session")
		return
	}
	if !c.Room.IsHost(c.PlayerID) {
		s.worldError(c, "entity", "not_coordinator")
		return
	}
	actor, denyCode := s.sessionActor(c)
	if denyCode != "" {
		s.worldError(c, "entity", denyCode)
		return
	}
	raw, err := base64.RawURLEncoding.DecodeString(msg.Arg(0))
	if err != nil || len(raw) == 0 || len(raw) > 256*1024 {
		s.worldError(c, "entity", "invalid_entity_baseline")
		return
	}
	lines := strings.Split(string(raw), "\n")
	if len(lines) < 2 || strings.TrimSpace(lines[0]) != "1" ||
		len(lines)-1 > maxDurableBaselineEntities {
		s.worldError(c, "entity", "invalid_entity_baseline")
		return
	}
	samples := make([]persistedDurableEntity, 0, len(lines)-1)
	seenEntities := make(map[string]bool, len(lines)-1)
	for _, line := range lines[1:] {
		if line == "" {
			continue
		}
		parts := strings.Split(line, "\t")
		if len(parts) < 4 || (len(parts)-2)%2 != 0 ||
			!validDurableKind(parts[0]) || !validDurableUID(parts[1]) {
			s.worldError(c, "entity", "invalid_entity_baseline")
			return
		}
		entityKey := parts[0] + ":" + parts[1]
		if seenEntities[entityKey] {
			s.worldError(c, "entity", "invalid_entity_baseline")
			return
		}
		seenEntities[entityKey] = true
		if parts[0] == "creature" && !s.canWriteSimulation(c, actor, entityKey) {
			continue
		}
		fields := make(map[string]string, (len(parts)-2)/2)
		for index := 2; index+1 < len(parts); index += 2 {
			field, value := parts[index], parts[index+1]
			if parts[0] != "creature" && requiresSimulationAuthority(parts[0], map[string]string{field: value}) &&
				!s.canWriteSimulation(c, actor, entityKey) {
				continue
			}
			if _, duplicate := fields[field]; duplicate ||
				!validDurableField(parts[0], field, value) {
				s.worldError(c, "entity", "invalid_entity_baseline")
				return
			}
			fields[field] = value
		}
		samples = append(samples, persistedDurableEntity{
			Kind: parts[0], UID: parts[1], Present: true, Fields: fields,
		})
	}
	if err := s.worldPersistence.applyDurableBaseline(
		c.Room.ID, actor, samples,
	); err != nil {
		log.Printf("[实体] baseline 写入失败: %v", err)
		s.worldError(c, "entity", "state_write_failed")
	}
}

func (s *Server) broadcastDurableEntity(
	r *room.Room, kind, uid string, message []byte, senderPlayerID int,
) {
	if s.worldPersistence == nil || !s.worldPersistence.isActive(r.ID) {
		r.Broadcast(message, 0)
		return
	}
	entity := durableEntityKey(kind, uid)
	for _, member := range r.Members() {
		if member.Sender == nil {
			continue
		}
		if member.PlayerID == senderPlayerID {
			member.Sender.SendMessage(message)
			s.worldPersistence.noteEntityDelivery(r.ID, member.PlayerID, entity)
			continue
		}
		if !s.worldPersistence.shouldDeliverEntity(r.ID, member.PlayerID, entity, true) {
			continue
		}
		client, ok := member.Sender.(*hub.Client)
		if ok && !s.inWorld[client] {
			continue
		}
		member.Sender.SendMessage(message)
		s.worldPersistence.noteEntityDelivery(r.ID, member.PlayerID, entity)
	}
}

func sortedDurableFields(fields map[string]string) []string {
	result := make([]string, 0, len(fields))
	for field := range fields {
		result = append(result, field)
	}
	sort.Strings(result)
	return result
}

func sendRestoreDurableEntity(
	c *hub.Client, worldID string, revision uint64, entity persistedDurableEntity,
) {
	message := buildRestoreDurableEntityMessage(worldID, revision, entity)
	if message != nil {
		c.SendMessage(message)
	}
}

func buildRestoreDurableEntityMessage(
	worldID string, revision uint64, entity persistedDurableEntity,
) []byte {
	present := "0"
	if entity.Present {
		present = "1"
	}
	args := []string{
		worldID, strconv.FormatUint(revision, 10),
		entity.Kind, entity.UID, present,
	}
	if entity.Present {
		for _, field := range sortedDurableFields(entity.Fields) {
			args = append(args, field, entity.Fields[field])
		}
	}
	return proto.Build(proto.TypeWorldRestoreEntity, args...)
}
