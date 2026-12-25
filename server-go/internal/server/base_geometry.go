package server

import (
	"encoding/base64"
	"encoding/binary"
	"errors"
	"fmt"
	"math"
	"sort"
	"strconv"
	"strings"
)

const (
	baseGeometryVersion    = 1
	maxBaseGeometryCells   = 8192
	baseGeometryRecordSize = 22
)

type baseGeometryMeta struct {
	Key     string
	PX      float64
	PY      float64
	PZ      float64
	QX      float64
	QY      float64
	QZ      float64
	QW      float64
	ShapeX  int
	ShapeY  int
	ShapeZ  int
	OffsetX int
	OffsetY int
	OffsetZ int
	AnchorX int
	AnchorY int
	AnchorZ int
}

type persistedBaseMetadata struct {
	Present bool             `json:"present"`
	Meta    baseGeometryMeta `json:"meta"`
}

type persistedBaseCell struct {
	Present   bool   `json:"present"`
	BaseKey   string `json:"base_key"`
	X         int32  `json:"x"`
	Y         int32  `json:"y"`
	Z         int32  `json:"z"`
	CellType  byte   `json:"cell_type"`
	Link      byte   `json:"link"`
	Mask      byte   `json:"mask"`
	IsGlass   bool   `json:"is_glass"`
	Unpowered bool   `json:"unpowered"`
	Faces     []byte `json:"faces"`
}

type decodedBaseCell struct {
	X         int32
	Y         int32
	Z         int32
	CellType  byte
	Link      byte
	Mask      byte
	IsGlass   bool
	Unpowered bool
	Removed   bool
	Faces     [6]byte
}

func validBaseKey(key string) bool {
	return key != "" && len(key) <= 128 &&
		!strings.ContainsAny(key, "\r\n\x00")
}

func parseBaseMeta(args []string) (baseGeometryMeta, []decodedBaseCell, error) {
	if len(args) != 18 || !validBaseKey(args[0]) {
		return baseGeometryMeta{}, nil, errors.New("invalid base delta shape")
	}
	values := make([]float64, 7)
	for i := 0; i < 7; i++ {
		value, err := strconv.ParseFloat(args[i+1], 64)
		if err != nil || math.IsNaN(value) || math.IsInf(value, 0) {
			return baseGeometryMeta{}, nil, errors.New("invalid base placement")
		}
		values[i] = value
	}
	ints := make([]int, 9)
	for i := 0; i < len(ints); i++ {
		value, err := strconv.Atoi(args[i+8])
		if err != nil || value < -4096 || value > 4096 {
			return baseGeometryMeta{}, nil, errors.New("invalid base grid metadata")
		}
		ints[i] = value
	}
	meta := baseGeometryMeta{
		Key: args[0],
		PX:  values[0], PY: values[1], PZ: values[2],
		QX: values[3], QY: values[4], QZ: values[5], QW: values[6],
		ShapeX: ints[0], ShapeY: ints[1], ShapeZ: ints[2],
		OffsetX: ints[3], OffsetY: ints[4], OffsetZ: ints[5],
		AnchorX: ints[6], AnchorY: ints[7], AnchorZ: ints[8],
	}
	if meta.ShapeX < 1 || meta.ShapeY < 1 || meta.ShapeZ < 1 ||
		meta.ShapeX > 1024 || meta.ShapeY > 1024 || meta.ShapeZ > 1024 {
		return baseGeometryMeta{}, nil, errors.New("invalid base shape")
	}
	if volume := int64(meta.ShapeX) * int64(meta.ShapeY) * int64(meta.ShapeZ); volume <= 0 ||
		volume > 4_000_000 {
		return baseGeometryMeta{}, nil, errors.New("base shape is too large")
	}
	if qLen := meta.QX*meta.QX + meta.QY*meta.QY +
		meta.QZ*meta.QZ + meta.QW*meta.QW; qLen < 0.1 || qLen > 1.1 {
		return baseGeometryMeta{}, nil, errors.New("invalid base rotation")
	}
	cells, err := decodeBaseCells(args[17])
	if err != nil {
		return baseGeometryMeta{}, nil, err
	}
	return meta, cells, nil
}

func decodeBaseCells(raw string) ([]decodedBaseCell, error) {
	data, err := base64.RawURLEncoding.DecodeString(raw)
	if err != nil || len(data) < 5 || data[0] != baseGeometryVersion {
		return nil, errors.New("invalid base cell payload")
	}
	count := int(binary.LittleEndian.Uint32(data[1:5]))
	if count < 0 || count > maxBaseGeometryCells ||
		len(data) != 5+count*baseGeometryRecordSize {
		return nil, errors.New("invalid base cell count")
	}
	cells := make([]decodedBaseCell, 0, count)
	seen := make(map[string]bool, count)
	offset := 5
	for i := 0; i < count; i++ {
		part := data[offset : offset+baseGeometryRecordSize]
		offset += baseGeometryRecordSize
		cell := decodedBaseCell{
			X:         int32(binary.LittleEndian.Uint32(part[0:4])),
			Y:         int32(binary.LittleEndian.Uint32(part[4:8])),
			Z:         int32(binary.LittleEndian.Uint32(part[8:12])),
			CellType:  part[12],
			Link:      part[13],
			IsGlass:   part[14]&1 != 0,
			Unpowered: part[14]&2 != 0,
			Removed:   part[14]&4 != 0,
			Mask:      part[15],
		}
		copy(cell.Faces[:], part[16:22])
		if cell.CellType >= 32 {
			return nil, errors.New("invalid base cell type")
		}
		key := baseCellKey(cell.X, cell.Y, cell.Z)
		if seen[key] {
			return nil, errors.New("duplicate base cell")
		}
		seen[key] = true
		cells = append(cells, cell)
	}
	return cells, nil
}

func baseCellInside(meta baseGeometryMeta, x, y, z int32) bool {
	gx, gy, gz := int(x), int(y), int(z)
	return gx >= meta.OffsetX && gx < meta.OffsetX+meta.ShapeX &&
		gy >= meta.OffsetY && gy < meta.OffsetY+meta.ShapeY &&
		gz >= meta.OffsetZ && gz < meta.OffsetZ+meta.ShapeZ
}

func baseCellKey(x, y, z int32) string {
	return strconv.FormatInt(int64(x), 10) + "," +
		strconv.FormatInt(int64(y), 10) + "," +
		strconv.FormatInt(int64(z), 10)
}

func baseMetaEntity(key string) string {
	return "basemeta:" + key
}

func baseCellEntity(key string, cell persistedBaseCell) string {
	return "basecell:" + key + ":" + baseCellKey(cell.X, cell.Y, cell.Z)
}

func encodeBaseCells(cells []persistedBaseCell) string {
	sort.Slice(cells, func(i, j int) bool {
		if cells[i].X != cells[j].X {
			return cells[i].X < cells[j].X
		}
		if cells[i].Y != cells[j].Y {
			return cells[i].Y < cells[j].Y
		}
		return cells[i].Z < cells[j].Z
	})
	data := make([]byte, 5+len(cells)*baseGeometryRecordSize)
	data[0] = baseGeometryVersion
	binary.LittleEndian.PutUint32(data[1:5], uint32(len(cells)))
	offset := 5
	for _, cell := range cells {
		part := data[offset : offset+baseGeometryRecordSize]
		offset += baseGeometryRecordSize
		binary.LittleEndian.PutUint32(part[0:4], uint32(cell.X))
		binary.LittleEndian.PutUint32(part[4:8], uint32(cell.Y))
		binary.LittleEndian.PutUint32(part[8:12], uint32(cell.Z))
		part[12] = cell.CellType
		part[13] = cell.Link
		if cell.IsGlass {
			part[14] |= 1
		}
		if cell.Unpowered {
			part[14] |= 2
		}
		if !cell.Present {
			part[14] |= 4
		}
		part[15] = cell.Mask
		copy(part[16:22], cell.Faces)
	}
	return base64.RawURLEncoding.EncodeToString(data)
}

func baseMetaArgs(meta baseGeometryMeta, cells []persistedBaseCell) []string {
	return []string{
		meta.Key,
		strconv.FormatFloat(meta.PX, 'g', -1, 64),
		strconv.FormatFloat(meta.PY, 'g', -1, 64),
		strconv.FormatFloat(meta.PZ, 'g', -1, 64),
		strconv.FormatFloat(meta.QX, 'g', -1, 64),
		strconv.FormatFloat(meta.QY, 'g', -1, 64),
		strconv.FormatFloat(meta.QZ, 'g', -1, 64),
		strconv.FormatFloat(meta.QW, 'g', -1, 64),
		strconv.Itoa(meta.ShapeX), strconv.Itoa(meta.ShapeY), strconv.Itoa(meta.ShapeZ),
		strconv.Itoa(meta.OffsetX), strconv.Itoa(meta.OffsetY), strconv.Itoa(meta.OffsetZ),
		strconv.Itoa(meta.AnchorX), strconv.Itoa(meta.AnchorY), strconv.Itoa(meta.AnchorZ),
		encodeBaseCells(cells),
	}
}

func sameBasePlacement(a, b baseGeometryMeta) bool {
	const epsilon = 0.01
	return math.Abs(a.PX-b.PX) <= epsilon &&
		math.Abs(a.PY-b.PY) <= epsilon &&
		math.Abs(a.PZ-b.PZ) <= epsilon &&
		math.Abs(a.QX-b.QX) <= epsilon &&
		math.Abs(a.QY-b.QY) <= epsilon &&
		math.Abs(a.QZ-b.QZ) <= epsilon &&
		math.Abs(a.QW-b.QW) <= epsilon
}

func mergeBaseMeta(current baseGeometryMeta, incoming baseGeometryMeta) (baseGeometryMeta, error) {
	if !sameBasePlacement(current, incoming) {
		return baseGeometryMeta{}, fmt.Errorf("base placement changed")
	}
	next := incoming
	if incoming.ShapeX < current.ShapeX ||
		incoming.ShapeY < current.ShapeY ||
		incoming.ShapeZ < current.ShapeZ {
		next.ShapeX, next.ShapeY, next.ShapeZ =
			current.ShapeX, current.ShapeY, current.ShapeZ
		next.OffsetX, next.OffsetY, next.OffsetZ =
			current.OffsetX, current.OffsetY, current.OffsetZ
		next.AnchorX, next.AnchorY, next.AnchorZ =
			current.AnchorX, current.AnchorY, current.AnchorZ
	}
	return next, nil
}
