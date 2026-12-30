package server

import (
	"errors"
	"github.com/jiangchengeee/below-zero-multiplayer/server-go/internal/worldspatial"
	"math"
	"strconv"
	"strings"
)

// Called with persistence locked. A retry after a lost acknowledgement
// must not replace the current parking pose with the launch transform.
func (s *persistentWorldState) newVehicle(uid, raw string, current persistedDurableEntity) (map[string]string, error) {
	if current.Kind != "" {
		if current.Present && current.Fields["build"] == raw {
			return nil, nil
		}
		return nil, errors.New("vehicle already registered")
	}
	initial, _, ok := vehicleBuild(raw)
	if !ok {
		return nil, errors.New("invalid vehicle build")
	}
	if vehicleAttachedToMainCab(s, uid) {
		initial = stripVehiclePose(initial)
	}
	return initial, nil
}

func vehicleBuild(raw string) (map[string]string, worldspatial.Position, bool) {
	var p worldspatial.Position
	a := strings.Split(raw, ",")
	if len(a) != 8 {
		return nil, p, false
	}
	kind := "seatruck"
	switch a[0] {
	case "2001":
		kind = "exosuit"
	case "2006":
		kind = "hoverbike"
	case "2007", "2008", "2010", "2011", "2012", "2013", "2014":
	default:
		return nil, p, false
	}
	fields := map[string]string{"build": raw, "class": kind, "pose_rev": "2", "docked": "0"}
	norm := 0.0
	for i, k := range []string{"x", "y", "z", "qx", "qy", "qz", "qw"} {
		v := a[i+1]
		n, err := strconv.ParseFloat(v, 64)
		if err != nil || !validDurableField("vehicle", k, v) {
			return nil, p, false
		}
		fields[k] = v
		switch i {
		case 0:
			p.X = n
		case 1:
			p.Y = n
		case 2:
			p.Z = n
		default:
			norm += n * n
		}
	}
	return fields, p, p.Valid() && math.Abs(norm-1) < 0.002
}

func (p *worldPersistence) nearBuild(world string, id int, v worldspatial.Position) bool {
	p.mu.Lock()
	defer p.mu.Unlock()
	st := p.active[world]
	if st == nil {
		return false
	}
	u, ok := st.positions[id]
	x, y, z := u.X-v.X, u.Y-v.Y, u.Z-v.Z
	return ok && x*x+y*y+z*z <= 64*64
}
