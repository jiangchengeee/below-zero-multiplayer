package identity

import (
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
}
