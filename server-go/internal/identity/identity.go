// Package identity defines stable player identities used by persistent worlds.
//
// Network playerId values are temporary connection IDs and must never be stored
// as world owners or members. A persistent world stores identity.ID instead.
package identity

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"strconv"
	"strings"
)

type ID string

var (
	ErrInvalidSteamID = errors.New("invalid SteamID64")
	ErrInvalidDevID   = errors.New("invalid development identity")
	ErrInvalidAnonID  = errors.New("invalid anonymous identity")
)

func Parse(raw string) (ID, error) {
	id := ID(strings.TrimSpace(raw))
	if !id.Valid() {
		return "", errors.New("invalid persistent identity")
	}
	return id, nil
}

// SteamID64 returns the canonical identity used by real clients.
func SteamID64(raw string) (ID, error) {
	raw = strings.TrimSpace(raw)
	n, err := strconv.ParseUint(raw, 10, 64)
	if err != nil || n == 0 {
		return "", ErrInvalidSteamID
	}
	return ID("steam:" + strconv.FormatUint(n, 10)), nil
}

// Development creates a deterministic non-production identity for local bots
// and tests. The raw token is hashed so it does not appear in manifests/logs.
func Development(raw string) (ID, error) {
	raw = strings.TrimSpace(raw)
	if raw == "" {
		return "", ErrInvalidDevID
	}
	sum := sha256.Sum256([]byte("bzm-dev-identity:" + raw))
	// 96 bits is enough to separate local test identities while keeping files short.
	return ID("dev:" + hex.EncodeToString(sum[:12])), nil
}

// Anonymous validates a canonical 128-bit anonymous identity. Generation is a
// client responsibility: the server deliberately trusts the identity reported
// by the client and only rejects values that cannot be represented safely.
func Anonymous(rawHex string) (ID, error) {
	rawHex = strings.ToLower(strings.TrimSpace(rawHex))
	id := ID("anon:" + rawHex)
	if !id.Valid() {
		return "", ErrInvalidAnonID
	}
	return id, nil
}

func (id ID) Valid() bool {
	s := string(id)
	if strings.HasPrefix(s, "steam:") {
		raw := strings.TrimPrefix(s, "steam:")
		if raw == "" || raw[0] == '0' {
			return false
		}
		_, err := strconv.ParseUint(raw, 10, 64)
		return err == nil
	}
	if strings.HasPrefix(s, "dev:") {
		raw := strings.TrimPrefix(s, "dev:")
		if len(raw) != 24 {
			return false
		}
		for _, ch := range raw {
			if (ch < '0' || ch > '9') && (ch < 'a' || ch > 'f') {
				return false
			}
		}
		return true
	}
	if strings.HasPrefix(s, "anon:") {
		raw := strings.TrimPrefix(s, "anon:")
		if len(raw) != 32 {
			return false
		}
		for _, ch := range raw {
			if (ch < '0' || ch > '9') && (ch < 'a' || ch > 'f') {
				return false
			}
		}
		return true
	}
	return false
}
