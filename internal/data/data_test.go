package data

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestPasswordAndFile(t *testing.T) {
	h := HashPassword("ein-langes-passwort")
	if !CheckPassword(h, "ein-langes-passwort") || CheckPassword(h, "ein-langes-passwort ") || CheckPassword("", "") || CheckPassword("pbkdf2-sha256$1$00$00", "x") {
		t.Fatal("password check")
	}
	if h == HashPassword("ein-langes-passwort") {
		t.Fatal("every hash needs its own salt")
	}
	dir := t.TempDir()
	f, err := Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	tok := Token(32)
	if err := f.Update(func(s *State) { s.PasswordHash = h; s.Sessions = []Session{{Hash: HashToken(tok), Expires: 1}} }); err != nil {
		t.Fatal(err)
	}
	raw, _ := os.ReadFile(filepath.Join(dir, "feedy.json"))
	if strings.Contains(string(raw), tok) || strings.Contains(string(raw), "ein-langes-passwort") {
		t.Fatal("secrets must be stored hashed")
	}
	if st, _ := os.Stat(filepath.Join(dir, "feedy.json")); st.Mode().Perm() != 0o600 {
		t.Fatalf("file mode %v", st.Mode().Perm())
	}
	g, err := Open(dir)
	if err != nil || g.Read().PasswordHash != h || g.Read().SyncMinutes != 10 {
		t.Fatalf("reopen: %v", err)
	}
	_ = os.WriteFile(filepath.Join(dir, "feedy.json"), []byte("{kaputt"), 0o600)
	if _, err := Open(dir); err == nil {
		t.Fatal("a damaged file must stop the start instead of being overwritten")
	}
}
