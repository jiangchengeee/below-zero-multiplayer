// Package worldspatial provides deterministic coarse cell keys for temporary
// interest tracking. It never persists player positions.
package worldspatial

import (
	"math"
	"strconv"
	"strings"
)

const (
	CellSize      = 64.0
	DefaultRadius = 1
	maxCoordinate = 10_000_000.0
)

type Position struct {
	X float64
	Y float64
	Z float64
}

func (p Position) Valid() bool {
	return finite(p.X) && finite(p.Y) && finite(p.Z) &&
		math.Abs(p.X) <= maxCoordinate &&
		math.Abs(p.Y) <= maxCoordinate &&
		math.Abs(p.Z) <= maxCoordinate
}

func finite(value float64) bool {
	return !math.IsNaN(value) && !math.IsInf(value, 0)
}

type CellKey struct {
	X int32
	Y int32
	Z int32
}

func CellOf(position Position) CellKey {
	return CellKey{
		X: cellCoordinate(position.X),
		Y: cellCoordinate(position.Y),
		Z: cellCoordinate(position.Z),
	}
}

func cellCoordinate(value float64) int32 {
	cell := math.Floor(value / CellSize)
	if cell > math.MaxInt32 {
		return math.MaxInt32
	}
	if cell < math.MinInt32 {
		return math.MinInt32
	}
	return int32(cell)
}

func (key CellKey) String() string {
	return strconv.FormatInt(int64(key.X), 10) + ":" +
		strconv.FormatInt(int64(key.Y), 10) + ":" +
		strconv.FormatInt(int64(key.Z), 10)
}

func ParseCellKey(raw string) (CellKey, bool) {
	parts := strings.Split(raw, ":")
	if len(parts) != 3 {
		return CellKey{}, false
	}
	x, errX := strconv.ParseInt(parts[0], 10, 32)
	y, errY := strconv.ParseInt(parts[1], 10, 32)
	z, errZ := strconv.ParseInt(parts[2], 10, 32)
	if errX != nil || errY != nil || errZ != nil {
		return CellKey{}, false
	}
	return CellKey{X: int32(x), Y: int32(y), Z: int32(z)}, true
}

// Near reports whether an observer's cell can receive entityCell. The first
// version uses a coarse 3x3x3 neighborhood.
func Near(observer Position, entityCell CellKey, radius int) bool {
	if radius < 0 {
		radius = DefaultRadius
	}
	cell := CellOf(observer)
	return absDiff(cell.X, entityCell.X) <= int32(radius) &&
		absDiff(cell.Y, entityCell.Y) <= int32(radius) &&
		absDiff(cell.Z, entityCell.Z) <= int32(radius)
}

func absDiff(a, b int32) int32 {
	if a >= b {
		return a - b
	}
	return b - a
}
