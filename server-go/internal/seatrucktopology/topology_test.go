package seatrucktopology

import "testing"

const (
	chainVector = "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdlCUEJLQltYWluOkEK"
	splitVector = "MgpTCUEJbWFpbgktCS0JbWFpbjpBClMJQglzdG9yYWdlCS0JLQltb2Q6Qgo"
)

func TestCanonicalChainMatchesSharedCrossLanguageVector(t *testing.T) {
	state, err := ParseSnapshot(chainVector)
	if err != nil {
		t.Fatal(err)
	}
	if len(state.Nodes) != 2 || state.Nodes["A"].Group != "main:A" ||
		state.Nodes["B"].Rear != "-" || state.Nodes["B"].Front != "A" {
		t.Fatalf("parsed chain = %#v", state)
	}
	encoded, err := EncodeSnapshot(state)
	if err != nil {
		t.Fatal(err)
	}
	if encoded != chainVector {
		t.Fatalf("canonical encoding changed: %s", encoded)
	}
}

func TestDeltaSplitsChainWithoutResurrectingModuleIdentity(t *testing.T) {
	state, err := ParseSnapshot(chainVector)
	if err != nil {
		t.Fatal(err)
	}
	delta, err := ParseDelta(splitVector)
	if err != nil {
		t.Fatal(err)
	}
	next, err := Apply(state, delta)
	if err != nil {
		t.Fatal(err)
	}
	if len(next.Nodes) != 2 ||
		next.Nodes["A"].Group != "main:A" ||
		next.Nodes["B"].Group != "mod:B" ||
		next.Nodes["A"].Rear != "-" ||
		next.Nodes["B"].Front != "-" {
		t.Fatalf("split topology = %#v", next)
	}
}

func TestRejectsOneSidedCycleDuplicateAndCrossGroupLinks(t *testing.T) {
	inputs := []string{
		"2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\t-\t-\tmain:A\n",
		"2\nS\tA\tmain\tB\tB\tmain:A\nS\tB\tstorage\tA\tA\tmain:A\n",
		"2\nS\tA\tmain\t-\t-\tmain:A\nS\tA\tstorage\t-\t-\tmod:A\n",
		"2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\tA\t-\tmod:B\n",
	}
	for index, input := range inputs {
		encoded, err := encode([]byte(input))
		if err != nil {
			t.Fatal(err)
		}
		if _, err := ParseSnapshot(encoded); err == nil {
			t.Fatalf("invalid vector %d was accepted", index)
		}
	}
}

func TestUpsertRejectsCrossGroupUIDCollision(t *testing.T) {
	state, err := ParseSnapshot(chainVector)
	if err != nil {
		t.Fatal(err)
	}
	delta, err := ParseDelta(splitVector)
	if err != nil {
		t.Fatal(err)
	}
	// Keep the existing module in main:A while claiming the same UID as the
	// head of a second standalone group. No delete is present, so the merge
	// must reject the identity collision instead of duplicating it.
	collision := Delta{Upserts: []Node{{
		UID: "B", Class: "storage", Front: "-", Rear: "-", Group: "mod:B",
	}}}
	if _, err := Apply(state, collision); err == nil {
		t.Fatal("cross-group UID collision was accepted")
	}
	_ = delta
}
