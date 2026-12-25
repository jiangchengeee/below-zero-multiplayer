// Package seatrucktopology validates and merges the Below Zero SeaTruck chain
// topology. The wire value is a canonical URL-safe base64 snapshot so the
// server can reject cycles, one-sided links, duplicate UIDs and cross-group
// references before anything reaches the durable journal.
package seatrucktopology

import (
	"encoding/base64"
	"errors"
	"fmt"
	"sort"
	"strings"
)

const (
	Version        = "2"
	MaxEncodedSize = 32 * 1024
	MaxSegments    = 128
)

var validClasses = map[string]bool{
	"main": true, "aquarium": true, "fabricator": true,
	"sleeper": true, "storage": true, "dockingbay": true,
	"teleport": true, "planter": true, "module": true,
}

type Node struct {
	UID   string
	Class string
	Front string
	Rear  string
	Group string
}

type State struct {
	Nodes map[string]Node
}

type Delta struct {
	DeleteGroups []string
	Upserts      []Node
}

func Empty() State {
	return State{Nodes: make(map[string]Node)}
}

func ParseSnapshot(encoded string) (State, error) {
	raw, err := decode(encoded)
	if err != nil {
		return State{}, err
	}
	return parseState(string(raw))
}

func ParseDelta(encoded string) (Delta, error) {
	raw, err := decode(encoded)
	if err != nil {
		return Delta{}, err
	}
	lines := strings.Split(string(raw), "\n")
	if len(lines) == 0 || lines[0] != Version {
		return Delta{}, errors.New("unsupported topology version")
	}
	delta := Delta{}
	seenDeletes := make(map[string]bool)
	for index := 1; index < len(lines); index++ {
		line := lines[index]
		if line == "" {
			continue
		}
		parts := strings.Split(line, "\t")
		switch parts[0] {
		case "D":
			if len(parts) != 2 || !validGroupKey(parts[1]) ||
				seenDeletes[parts[1]] {
				return Delta{}, fmt.Errorf("invalid topology delete at line %d", index+1)
			}
			seenDeletes[parts[1]] = true
			delta.DeleteGroups = append(delta.DeleteGroups, parts[1])
		case "S":
			node, nodeErr := parseNode(parts)
			if nodeErr != nil {
				return Delta{}, fmt.Errorf("line %d: %w", index+1, nodeErr)
			}
			delta.Upserts = append(delta.Upserts, node)
		default:
			return Delta{}, fmt.Errorf("unknown topology delta record %q", parts[0])
		}
	}
	if len(delta.Upserts) > 0 {
		if _, err := canonicalize(delta.Upserts, true); err != nil {
			return Delta{}, err
		}
	}
	sort.Strings(delta.DeleteGroups)
	return delta, nil
}

func Apply(current State, delta Delta) (State, error) {
	next := make(map[string]Node, len(current.Nodes))
	for uid, node := range current.Nodes {
		next[uid] = node
	}
	deleteGroups := make(map[string]bool, len(delta.DeleteGroups))
	for _, group := range delta.DeleteGroups {
		deleteGroups[group] = true
	}
	for uid, node := range next {
		if deleteGroups[node.Group] {
			delete(next, uid)
		}
	}
	upsertGroups := make(map[string]bool)
	for _, node := range delta.Upserts {
		upsertGroups[node.Group] = true
	}
	for uid, node := range next {
		if upsertGroups[node.Group] {
			delete(next, uid)
		}
	}
	for _, node := range delta.Upserts {
		if _, duplicate := next[node.UID]; duplicate {
			return State{}, fmt.Errorf("UID %q belongs to another group", node.UID)
		}
		next[node.UID] = node
	}
	nodes := make([]Node, 0, len(next))
	for _, node := range next {
		nodes = append(nodes, node)
	}
	return canonicalize(nodes, false)
}

func EncodeSnapshot(state State) (string, error) {
	nodes := make([]Node, 0, len(state.Nodes))
	for _, node := range state.Nodes {
		nodes = append(nodes, node)
	}
	canonical, err := canonicalize(nodes, false)
	if err != nil {
		return "", err
	}
	ordered := make([]Node, 0, len(canonical.Nodes))
	for _, node := range canonical.Nodes {
		ordered = append(ordered, node)
	}
	sort.Slice(ordered, func(i, j int) bool {
		if ordered[i].Group != ordered[j].Group {
			return ordered[i].Group < ordered[j].Group
		}
		return ordered[i].UID < ordered[j].UID
	})
	var text strings.Builder
	text.WriteString(Version)
	text.WriteByte('\n')
	for _, node := range ordered {
		text.WriteString("S\t")
		text.WriteString(node.UID)
		text.WriteByte('\t')
		text.WriteString(node.Class)
		text.WriteByte('\t')
		text.WriteString(normalizeLink(node.Front))
		text.WriteByte('\t')
		text.WriteString(normalizeLink(node.Rear))
		text.WriteByte('\t')
		text.WriteString(node.Group)
		text.WriteByte('\n')
	}
	return encode([]byte(text.String()))
}

func parseState(raw string) (State, error) {
	lines := strings.Split(raw, "\n")
	if len(lines) == 0 || lines[0] != Version {
		return State{}, errors.New("unsupported topology version")
	}
	nodes := make([]Node, 0)
	for index := 1; index < len(lines); index++ {
		if lines[index] == "" {
			continue
		}
		node, err := parseNode(strings.Split(lines[index], "\t"))
		if err != nil {
			return State{}, fmt.Errorf("line %d: %w", index+1, err)
		}
		nodes = append(nodes, node)
	}
	return canonicalize(nodes, true)
}

func parseNode(parts []string) (Node, error) {
	if len(parts) != 6 || parts[0] != "S" {
		return Node{}, errors.New("invalid topology segment record")
	}
	node := Node{
		UID: parts[1], Class: parts[2],
		Front: normalizeLink(parts[3]), Rear: normalizeLink(parts[4]),
		Group: parts[5],
	}
	if !validUID(node.UID) || !validClasses[node.Class] ||
		!validGroupKey(node.Group) {
		return Node{}, errors.New("invalid topology node identity")
	}
	if node.Front == node.UID || node.Rear == node.UID ||
		(node.Front != "-" && node.Rear != "-" && node.Front == node.Rear) {
		return Node{}, errors.New("invalid topology self/repeated link")
	}
	return node, nil
}

func canonicalize(input []Node, requireGroup bool) (State, error) {
	if len(input) == 0 {
		return Empty(), nil
	}
	if len(input) > MaxSegments {
		return State{}, errors.New("too many SeaTruck segments")
	}
	nodes := make(map[string]Node, len(input))
	for _, node := range input {
		node.Front = normalizeLink(node.Front)
		node.Rear = normalizeLink(node.Rear)
		if _, duplicate := nodes[node.UID]; duplicate {
			return State{}, fmt.Errorf("duplicate SeaTruck segment %q", node.UID)
		}
		nodes[node.UID] = node
	}
	adjacency := make(map[string][]string, len(nodes))
	edges := 0
	for uid, node := range nodes {
		if node.Front != "-" {
			parent, ok := nodes[node.Front]
			if !ok || parent.Rear != uid {
				return State{}, fmt.Errorf("front link %q -> %q is not reciprocal", uid, node.Front)
			}
			adjacency[uid] = append(adjacency[uid], node.Front)
			adjacency[node.Front] = append(adjacency[node.Front], uid)
			edges++
		}
		if node.Rear != "-" {
			child, ok := nodes[node.Rear]
			if !ok || child.Front != uid {
				return State{}, fmt.Errorf("rear link %q -> %q is not reciprocal", uid, node.Rear)
			}
		}
	}

	visited := make(map[string]bool, len(nodes))
	expectedGroups := make(map[string]string, len(nodes))
	for uid := range nodes {
		if visited[uid] {
			continue
		}
		component := make([]string, 0)
		queue := []string{uid}
		visited[uid] = true
		for len(queue) > 0 {
			current := queue[0]
			queue = queue[1:]
			component = append(component, current)
			for _, neighbor := range adjacency[current] {
				if visited[neighbor] {
					continue
				}
				visited[neighbor] = true
				queue = append(queue, neighbor)
			}
		}
		componentEdges := 0
		mainUID := ""
		minimumUID := component[0]
		mainCount := 0
		for _, member := range component {
			node := nodes[member]
			if node.Front != "-" {
				componentEdges++
			}
			if node.Class == "main" {
				mainUID = member
				mainCount++
			}
			if member < minimumUID {
				minimumUID = member
			}
		}
		if componentEdges != len(component)-1 {
			return State{}, errors.New("SeaTruck topology contains a cycle")
		}
		if mainCount > 1 {
			return State{}, errors.New("SeaTruck chain contains multiple main cabs")
		}
		if mainUID != "" && nodes[mainUID].Front != "-" {
			return State{}, errors.New("SeaTruck main cab is not the chain head")
		}
		group := "mod:" + minimumUID
		if mainUID != "" {
			group = "main:" + mainUID
		}
		for _, member := range component {
			if requireGroup && nodes[member].Group != group {
				return State{}, fmt.Errorf(
					"segment %q group = %q, want %q",
					member, nodes[member].Group, group)
			}
			expectedGroups[member] = group
		}
	}
	if edges != sumComponentEdges(nodes) {
		return State{}, errors.New("topology edge accounting failed")
	}
	for uid, group := range expectedGroups {
		node := nodes[uid]
		node.Group = group
		nodes[uid] = node
	}
	return State{Nodes: nodes}, nil
}

func sumComponentEdges(nodes map[string]Node) int {
	count := 0
	for _, node := range nodes {
		if node.Front != "-" {
			count++
		}
	}
	return count
}

func normalizeLink(value string) string {
	if value == "" {
		return "-"
	}
	return value
}

func validUID(value string) bool {
	return value != "" && len(value) <= 128 &&
		!strings.ContainsAny(value, "\t\r\n\x00")
}

func validGroupKey(value string) bool {
	if !strings.HasPrefix(value, "main:") &&
		!strings.HasPrefix(value, "mod:") {
		return false
	}
	split := strings.IndexByte(value, ':')
	return validUID(value[split+1:])
}

func decode(encoded string) ([]byte, error) {
	if encoded == "" || len(encoded) > MaxEncodedSize {
		return nil, errors.New("invalid topology payload size")
	}
	raw, err := base64.RawURLEncoding.DecodeString(encoded)
	if err != nil || len(raw) == 0 || len(raw) > MaxEncodedSize {
		return nil, errors.New("invalid topology encoding")
	}
	return raw, nil
}

func encode(raw []byte) (string, error) {
	if len(raw) == 0 || len(raw) > MaxEncodedSize {
		return "", errors.New("invalid topology payload size")
	}
	encoded := base64.RawURLEncoding.EncodeToString(raw)
	if len(encoded) > MaxEncodedSize {
		return "", errors.New("encoded topology payload is too large")
	}
	return encoded, nil
}
