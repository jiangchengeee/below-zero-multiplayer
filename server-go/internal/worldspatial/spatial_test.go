package worldspatial

import (
	"math"
	"testing"
)

func TestCellBoundariesHandleNegativeCoordinates(t *testing.T) {
	tests := []struct {
		value float64
		want  int32
	}{
		{-64.01, -2},
		{-64, -1},
		{-0.01, -1},
		{0, 0},
		{63.99, 0},
		{64, 1},
	}
	for _, test := range tests {
		if got := cellCoordinate(test.value); got != test.want {
			t.Fatalf("cellCoordinate(%v) = %d, want %d", test.value, got, test.want)
		}
	}
}

func TestNearUsesCoarseThreeByThreeByThreeNeighborhood(t *testing.T) {
	observer := Position{X: 10, Y: -10, Z: 10}
	if !Near(observer, CellKey{X: 1, Y: -2, Z: 1}, DefaultRadius) {
		t.Fatal("neighbor cell should be in interest")
	}
	if Near(observer, CellKey{X: 2, Y: 0, Z: 0}, DefaultRadius) {
		t.Fatal("distant cell entered interest")
	}
}

func TestPositionRejectsNonFiniteAndHugeCoordinates(t *testing.T) {
	if (Position{X: math.NaN()}).Valid() {
		t.Fatal("NaN position is valid")
	}
	if (Position{Z: math.Inf(1)}).Valid() {
		t.Fatal("infinite position is valid")
	}
	if (Position{X: maxCoordinate + 1}).Valid() {
		t.Fatal("huge position is valid")
	}
	if !(Position{X: 100, Y: -200, Z: 300}).Valid() {
		t.Fatal("normal position rejected")
	}
}

func TestCellKeyIsStableText(t *testing.T) {
	key := CellKey{X: -2, Y: 0, Z: 14}
	if got := key.String(); got != "-2:0:14" {
		t.Fatalf("key string = %q", got)
	}
	parsed, ok := ParseCellKey("-2:0:14")
	if !ok || parsed != key {
		t.Fatalf("parsed key = %#v, %v", parsed, ok)
	}
	if _, ok := ParseCellKey("bad"); ok {
		t.Fatal("invalid cell key accepted")
	}
}
