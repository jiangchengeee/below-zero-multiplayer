package identity

import (
	"errors"
	"strings"
	"testing"
)

func TestSteamIdentity(t *testing.T) {
	id, err := SteamID64(" 76561199684220342 ")
	if err != nil {
		t.Fatal(err)
	}
	if got, want := string(id), "steam:76561199684220342"; got != want {
		t.Fatalf("identity = %q, want %q", got, want)
	}
	if !id.Valid() {
		t.Fatal("valid Steam identity rejected")
	}
	for _, raw := range []string{"", "0", "-1", "abc"} {
		if _, err := SteamID64(raw); err == nil {
			t.Fatalf("SteamID64(%q) should fail", raw)
		}
	}
	for _, raw := range []string{"steam:0", "steam:076561199684220342"} {
		if ID(raw).Valid() {
			t.Fatalf("non-canonical Steam identity %q should fail", raw)
		}
	}
}

func TestDevelopmentIdentityDoesNotExposeToken(t *testing.T) {
	id, err := Development("alice")
	if err != nil {
		t.Fatal(err)
	}
	if !strings.HasPrefix(string(id), "dev:") || len(id) != len("dev:")+24 {
		t.Fatalf("unexpected dev identity %q", id)
	}
	if string(id) == "dev:alice" || string(id) == "" {
		t.Fatal("raw token leaked into identity")
	}
	if !id.Valid() {
		t.Fatal("development identity should validate")
	}
	if _, err := Development(""); err == nil {
		t.Fatal("empty development identity should fail")
	}
	if ID("dev:ABCDEFABCDEFABCDEFABCDEF").Valid() {
		t.Fatal("uppercase development identity is a non-canonical alias")
	}
}

func TestAnonymousIdentity(t *testing.T) {
	const rawHex = "74f9c1a83bd47e2e9613a6f4d2e8c105"
	id, err := Anonymous(" " + strings.ToUpper(rawHex) + " ")
	if err != nil {
		t.Fatal(err)
	}
	if got, want := string(id), "anon:"+rawHex; got != want {
		t.Fatalf("identity = %q, want %q", got, want)
	}
	if !id.Valid() {
		t.Fatal("canonical anonymous identity rejected")
	}
	if parsed, err := Parse(string(id)); err != nil || parsed != id {
		t.Fatalf("Parse(%q) = %q, %v", id, parsed, err)
	}

	invalid := []string{
		"anon:",
		"anon:" + rawHex[:31],
		"anon:" + rawHex + "0",
		"anon:" + strings.ToUpper(rawHex),
		"anon:74f9c1a83bd47e2e9613a6f4d2e8c10g",
		"dev:74f9c1a83bd47e2e9613a6f4d2e8c105",
	}
	for _, raw := range invalid {
		if ID(raw).Valid() {
			t.Fatalf("identity %q should be invalid", raw)
		}
	}
	for _, raw := range []string{"", rawHex[:31], rawHex + "0", rawHex[:31] + "g"} {
		if _, err := Anonymous(raw); !errors.Is(err, ErrInvalidAnonID) {
			t.Fatalf("Anonymous(%q) error = %v, want ErrInvalidAnonID", raw, err)
		}
	}
}
