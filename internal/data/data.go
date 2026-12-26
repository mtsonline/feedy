// Package data keeps the server's own small state in one JSON file (mode
// 0600): the app password (hashed), sessions and API keys (hashed), the Redis
// connection, the push key and the devices that get notifications.
package data

import (
	"crypto/pbkdf2"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Sub is one device that receives notifications.
type Sub struct {
	Endpoint string `json:"endpoint"`
	P256dh   string `json:"p256dh"`
	Auth     string `json:"auth"`
	Created  int64  `json:"created"`
}

// APIKey lets another program (e.g. the Windows version) use the API.
type APIKey struct {
	ID       string `json:"id"`
	Name     string `json:"name"`
	Hash     string `json:"hash,omitempty"`
	Created  int64  `json:"created"`
	LastUsed int64  `json:"lastUsed"`
}

// Session is one logged-in browser.
type Session struct {
	Hash    string `json:"hash"`
	Expires int64  `json:"expires"`
	Key     string `json:"key,omitempty"` // id of the API key the session was opened with ("" = password)
}

// Redis is the connection to the article store.
type Redis struct {
	Host     string `json:"host"`
	Port     int    `json:"port"`
	Password string `json:"password"`
}

// State is everything in the file.
type State struct {
	PasswordHash string    `json:"passwordHash"`
	Redis        Redis     `json:"redis"`
	VapidPrivate string    `json:"vapidPrivate"`
	VapidPublic  string    `json:"vapidPublic"`
	Subs         []Sub     `json:"subs"`
	Keys         []APIKey  `json:"keys"`
	Sessions     []Session `json:"sessions"`
	Images       bool      `json:"images"`
	SyncMinutes  int       `json:"syncMinutes"`
}

// File is the state with its place on disk.
type File struct {
	mu    sync.Mutex
	path  string
	s     State
	mtime time.Time
	size  int64
}

// Open reads the file in dir (or starts empty).
func Open(dir string) (*File, error) {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return nil, err
	}
	f := &File{path: filepath.Join(dir, "feedy.json")}
	f.s.SyncMinutes = 10
	if err := f.load(); err != nil {
		return nil, err
	}
	return f, nil
}

// load reads the file from disk (nothing to do when it does not exist yet).
func (f *File) load() error {
	st, err := os.Stat(f.path)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	b, err := os.ReadFile(f.path)
	if err != nil {
		return err
	}
	var s State
	if err := json.Unmarshal(b, &s); err != nil {
		return errors.New("data: " + f.path + " is damaged: " + err.Error())
	}
	if s.SyncMinutes < 1 {
		s.SyncMinutes = 10
	}
	f.s, f.mtime, f.size = s, st.ModTime(), st.Size()
	return nil
}

// refresh takes over changes another process made to the file, e.g. the
// command "feedy key NAME" while the server runs. Caller holds the lock.
func (f *File) refresh() {
	st, err := os.Stat(f.path)
	if err != nil || (st.ModTime().Equal(f.mtime) && st.Size() == f.size) {
		return
	}
	_ = f.load() // a damaged file keeps the state in memory
}

// Read gives a copy of the state.
func (f *File) Read() State {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.refresh()
	s := f.s
	s.Subs = append([]Sub(nil), f.s.Subs...)
	s.Keys = append([]APIKey(nil), f.s.Keys...)
	s.Sessions = append([]Session(nil), f.s.Sessions...)
	return s
}

// Update changes the state and saves it atomically (temporary file, then rename).
func (f *File) Update(fn func(*State)) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.refresh()
	fn(&f.s)
	b, err := json.MarshalIndent(&f.s, "", "  ")
	if err != nil {
		return err
	}
	tmp := f.path + ".tmp"
	if err := os.WriteFile(tmp, b, 0o600); err != nil {
		return err
	}
	if err := os.Rename(tmp, f.path); err != nil {
		return err
	}
	if st, err := os.Stat(f.path); err == nil {
		f.mtime, f.size = st.ModTime(), st.Size()
	}
	return nil
}

// Token creates a random secret of n bytes (URL-safe text).
func Token(n int) string {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return base64.RawURLEncoding.EncodeToString(b)
}

// HashToken is the stored form of a session or API key (they are long random values).
func HashToken(t string) string { s := sha256.Sum256([]byte(t)); return hex.EncodeToString(s[:]) }

const pbkdfIter = 600_000

// HashPassword derives the stored form of the app password (PBKDF2-SHA256).
func HashPassword(pw string) string {
	salt := make([]byte, 16)
	if _, err := rand.Read(salt); err != nil {
		panic(err)
	}
	k, _ := pbkdf2.Key(sha256.New, pw, salt, pbkdfIter, 32)
	return "pbkdf2-sha256$" + strconv.Itoa(pbkdfIter) + "$" + hex.EncodeToString(salt) + "$" + hex.EncodeToString(k)
}

// CheckPassword compares in constant time.
func CheckPassword(stored, pw string) bool {
	p := strings.Split(stored, "$")
	if len(p) != 4 || p[0] != "pbkdf2-sha256" {
		return false
	}
	iter, err := strconv.Atoi(p[1])
	salt, err2 := hex.DecodeString(p[2])
	want, err3 := hex.DecodeString(p[3])
	if err != nil || err2 != nil || err3 != nil || iter < 1000 || iter > 10_000_000 {
		return false
	}
	k, err := pbkdf2.Key(sha256.New, pw, salt, iter, len(want))
	return err == nil && subtle.ConstantTimeCompare(k, want) == 1
}
