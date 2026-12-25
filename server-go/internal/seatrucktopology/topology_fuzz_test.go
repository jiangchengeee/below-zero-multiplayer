package seatrucktopology

import "testing"

func FuzzTopologySnapshotCanonicalRoundTrip(f *testing.F) {
	seeds := []string{
		"2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\tA\t-\tmain:A\n",
		"2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\t-\t-\tmain:A\n", // one-sided
		"2\nS\tA\tmain\tB\tB\tmain:A\nS\tB\tstorage\tA\tA\tmain:A\n", // cycle
		"2\nS\tA\tmain\t-\t-\tmain:A\nS\tA\tstorage\t-\t-\tmod:A\n",  // duplicate
		"2\nS\tA\tmain\t-\t-\tmod:A\n",                               // wrong group
		"2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\tA\t-\tmod:B\n",  // cross group
		"2\nS\tA\tmodule\t-\t-\tmod:A\n",                             // no main is valid
	}
	for _, seed := range seeds {
		f.Add(seed)
	}
	f.Fuzz(func(t *testing.T, raw string) {
		if len(raw) > MaxEncodedSize {
			t.Skip()
		}
		encoded, err := encode([]byte(raw))
		if err != nil {
			return
		}
		state, err := ParseSnapshot(encoded)
		if err != nil {
			return
		}
		canonical, err := EncodeSnapshot(state)
		if err != nil {
			t.Fatalf("accepted state cannot be encoded: %v", err)
		}
		reparsed, err := ParseSnapshot(canonical)
		if err != nil {
			t.Fatalf("canonical output is not accepted: %v\n%s", err, canonical)
		}
		canonicalAgain, err := EncodeSnapshot(reparsed)
		if err != nil || canonicalAgain != canonical {
			t.Fatalf("canonical round trip changed: %q -> %q (%v)",
				canonical, canonicalAgain, err)
		}
		for uid, node := range state.Nodes {
			if node.Group == "" || node.UID != uid {
				t.Fatalf("invalid node after canonicalization: %#v", node)
			}
			if node.Front != "-" {
				parent := state.Nodes[node.Front]
				if parent.Rear != uid {
					t.Fatalf("non-reciprocal front edge: %#v -> %#v", node, parent)
				}
			}
			if node.Rear != "-" {
				child := state.Nodes[node.Rear]
				if child.Front != uid {
					t.Fatalf("non-reciprocal rear edge: %#v -> %#v", node, child)
				}
			}
		}
	})
}

func FuzzTopologyDeltaApplyNeverCorruptsState(f *testing.F) {
	seeds := []string{
		"2\nS\tA\tmain\t-\t-\tmain:A\nS\tB\tstorage\t-\t-\tmod:B\n",
		"2\nD\tmain:A\n",
		"2\nS\tA\tmain\t-\tB\tmain:A\nS\tB\tstorage\t-\t-\tmain:A\n",
		"2\nD\tmod:A\nD\tmod:A\n",
		"2\nS\tA\tmain\tA\t-\tmain:A\n",
	}
	for _, seed := range seeds {
		f.Add(seed)
	}
	base, err := ParseSnapshot(chainVector)
	if err != nil {
		f.Fatal(err)
	}
	f.Fuzz(func(t *testing.T, raw string) {
		if len(raw) > MaxEncodedSize {
			t.Skip()
		}
		encoded, err := encode([]byte(raw))
		if err != nil {
			return
		}
		delta, err := ParseDelta(encoded)
		if err != nil {
			return
		}
		next, err := Apply(base, delta)
		if err != nil {
			return
		}
		canonical, err := EncodeSnapshot(next)
		if err != nil {
			t.Fatalf("applied state cannot be encoded: %v", err)
		}
		reparsed, err := ParseSnapshot(canonical)
		if err != nil {
			t.Fatalf("applied canonical state rejected: %v", err)
		}
		canonicalAgain, err := EncodeSnapshot(reparsed)
		if err != nil || canonicalAgain != canonical {
			t.Fatalf("applied state not canonical: %v", err)
		}
	})
}
