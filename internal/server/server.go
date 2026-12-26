// Package server is the HTTP side of Feedy: the API /api/v1 (used by the web
// app and by other programs with an API key), the embedded web app and the
// background synchronisation with notifications.
package server

import (
	"context"
	"crypto/subtle"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"log/slog"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/mtsonline/feedy/internal/data"
	"github.com/mtsonline/feedy/internal/feeds"
	"github.com/mtsonline/feedy/internal/htmlx"
	"github.com/mtsonline/feedy/internal/push"
	"github.com/mtsonline/feedy/internal/redisx"
	"github.com/mtsonline/feedy/internal/store"
)

// Options configure the server (from the environment, see cmd/feedy).
type Options struct {
	Version      string
	Data         *data.File
	Static       fs.FS
	SetupCode    string // needed once to set the app password
	AllowPrivate bool   // feeds and pages in private networks are allowed
	TrustProxy   bool   // X-Forwarded-For and X-Forwarded-Proto come from our own reverse proxy
	BaseURL      string
}

const (
	cookieName  = "feedy_session"
	sessionDays = 90
	minPassword = 10
	keyPrefix   = "fdy_"
)

// Server holds everything that runs.
type Server struct {
	opt    Options
	mux    *http.ServeMux
	client *http.Client
	loader *htmlx.Loader
	push   *push.Service

	mu     sync.Mutex
	rc     *redisx.Client
	store  *store.Store
	engine *feeds.Engine
	wake   chan struct{}

	failMu sync.Mutex
	fails  map[string][]time.Time
}

// New builds the server and connects to Redis when it is configured.
func New(opt Options) *Server {
	s := &Server{opt: opt, mux: http.NewServeMux(), wake: make(chan struct{}, 1), fails: map[string][]time.Time{}}
	s.client = feeds.NewClient(15*time.Second, opt.AllowPrivate)
	s.loader = &htmlx.Loader{Client: s.client, Images: func() bool { return opt.Data.Read().Images }}
	subject := "https://github.com/mtsonline/feedy"
	if strings.HasPrefix(opt.BaseURL, "https://") {
		subject = opt.BaseURL
	}
	s.push = &push.Service{Data: opt.Data, Client: &http.Client{Timeout: 20 * time.Second}, Subject: subject}
	s.connect()
	s.routes()
	return s
}

// Push gives tests access to the push service.
func (s *Server) Push() *push.Service { return s.push }

// connect (re)creates the Redis client, the store and the sync engine from the settings.
func (s *Server) connect() {
	r := s.opt.Data.Read().Redis
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.rc != nil {
		s.rc.Close()
	}
	s.rc, s.store, s.engine = nil, nil, nil
	if r.Host == "" || r.Port <= 0 {
		return
	}
	s.rc = redisx.New(r.Host, r.Port, r.Password)
	s.store = store.New(s.rc)
	s.engine = &feeds.Engine{Client: s.client, Store: s.store}
}

func (s *Server) parts() (*redisx.Client, *store.Store, *feeds.Engine) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.rc, s.store, s.engine
}

// ------------------------------------------------------------ plumbing

type apiError struct {
	Status  int
	Code    string
	Message string // translation key for the web app
}

func (e *apiError) Error() string { return e.Code }

func bad(code, msg string) *apiError { return &apiError{http.StatusBadRequest, code, msg} }

var (
	errAuth     = &apiError{http.StatusUnauthorized, "unauthorized", "err.login"}
	errNotFound = &apiError{http.StatusNotFound, "not_found", "err.notfound"}
	errRedis    = &apiError{http.StatusServiceUnavailable, "redis_down", "err.redis"}
	errNoRedis  = &apiError{http.StatusConflict, "redis_missing", "err.redisMissing"}
)

func writeJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func writeErr(w http.ResponseWriter, err error) {
	var ae *apiError
	if errors.Is(err, store.ErrRedis) {
		ae = errRedis
	} else if !errors.As(err, &ae) {
		slog.Error("internal error", "err", err)
		ae = &apiError{http.StatusInternalServerError, "internal", "err.internal"}
	}
	writeJSON(w, ae.Status, map[string]any{"error": map[string]string{"code": ae.Code, "message": ae.Message}})
}

func readJSON(r *http.Request, v any, limit int64) error {
	d := json.NewDecoder(io.LimitReader(r.Body, limit))
	d.DisallowUnknownFields()
	if err := d.Decode(v); err != nil {
		return bad("bad_json", "err.input")
	}
	return nil
}

type handler func(w http.ResponseWriter, r *http.Request) error

func (s *Server) clientIP(r *http.Request) string {
	if s.opt.TrustProxy {
		if xf := r.Header.Get("X-Forwarded-For"); xf != "" {
			parts := strings.Split(xf, ",")
			return strings.TrimSpace(parts[len(parts)-1])
		}
	}
	host, _, err := net.SplitHostPort(r.RemoteAddr)
	if err != nil {
		return r.RemoteAddr
	}
	return host
}

func (s *Server) https(r *http.Request) bool {
	return r.TLS != nil || (s.opt.TrustProxy && strings.EqualFold(r.Header.Get("X-Forwarded-Proto"), "https"))
}

// tooMany limits tries (login, setup) per address: 5 in 5 minutes.
func (s *Server) tooMany(ip string, record bool) bool {
	s.failMu.Lock()
	defer s.failMu.Unlock()
	cut := time.Now().Add(-5 * time.Minute)
	l := s.fails[ip][:0:0]
	for _, t := range s.fails[ip] {
		if t.After(cut) {
			l = append(l, t)
		}
	}
	if record {
		l = append(l, time.Now())
	}
	if len(l) == 0 {
		delete(s.fails, ip)
	} else {
		s.fails[ip] = l
	}
	if len(s.fails) > 10000 { // never grow without bound
		s.fails = map[string][]time.Time{}
	}
	return len(l) > 5 || (!record && len(l) >= 5)
}

// who identifies the caller: "session" (logged in with the password), "limited"
// (a session opened with an API key), "key" (API key in the request) or "".
// Only "session" may manage keys, the Redis connection and the password: a
// stolen key must not be able to create further keys or to lock the owner out.
func (s *Server) who(r *http.Request) string {
	st := s.opt.Data.Read()
	if h := r.Header.Get("Authorization"); strings.HasPrefix(h, "Bearer "+keyPrefix) {
		hash := data.HashToken(strings.TrimPrefix(h, "Bearer "))
		for _, k := range st.Keys {
			if subtle.ConstantTimeCompare([]byte(k.Hash), []byte(hash)) == 1 {
				if time.Now().Unix()-k.LastUsed > 3600 {
					_ = s.opt.Data.Update(func(x *data.State) {
						for i := range x.Keys {
							if x.Keys[i].ID == k.ID {
								x.Keys[i].LastUsed = time.Now().Unix()
							}
						}
					})
				}
				return "key"
			}
		}
		return ""
	}
	c, err := r.Cookie(cookieName)
	if err != nil || c.Value == "" {
		return ""
	}
	hash := data.HashToken(c.Value)
	now := time.Now().Unix()
	for _, se := range st.Sessions {
		if se.Expires > now && subtle.ConstantTimeCompare([]byte(se.Hash), []byte(hash)) == 1 {
			if se.Key != "" {
				return "limited"
			}
			return "session"
		}
	}
	return ""
}

// sameSite refuses writes that another website could have triggered (CSRF):
// the web app sends a header that a foreign page cannot set, and the origin must be ours.
func sameSite(r *http.Request) bool {
	if r.Header.Get("X-Requested-With") != "feedy" {
		return false
	}
	if o := r.Header.Get("Origin"); o != "" {
		u, err := url.Parse(o)
		if err != nil || u.Host != r.Host {
			return false
		}
	}
	return true
}

// Who may call a route.
const (
	anyone = iota // also without login
	member        // logged in, or with an API key
	owner         // logged in with the password
)

func (s *Server) api(pattern string, level int, h handler) {
	s.mux.HandleFunc(pattern, func(w http.ResponseWriter, r *http.Request) {
		who := s.who(r)
		if level != anyone && who == "" {
			writeErr(w, errAuth)
			return
		}
		if level == owner && who != "session" {
			writeErr(w, &apiError{http.StatusForbidden, "password_required", "err.passwordRequired"})
			return
		}
		if r.Method != http.MethodGet && who != "key" && !sameSite(r) { // "key" carries no cookie, so no CSRF
			writeErr(w, &apiError{http.StatusForbidden, "csrf", "err.internal"})
			return
		}
		if err := h(w, r); err != nil {
			writeErr(w, err)
		}
	})
}

// needStore returns the store, loaded.
func (s *Server) needStore() (*store.Store, error) {
	_, st, _ := s.parts()
	if st == nil {
		return nil, errNoRedis
	}
	if !st.Loaded() {
		if err := st.Reload(); err != nil {
			return nil, errRedis
		}
	}
	return st, nil
}

func (s *Server) routes() {
	s.api("GET /api/v1/state", anyone, s.hState)
	s.api("POST /api/v1/setup", anyone, s.hSetup)
	s.api("POST /api/v1/login", anyone, s.hLogin)
	s.api("POST /api/v1/logout", anyone, s.hLogout)
	s.api("POST /api/v1/password", owner, s.hPassword)
	s.api("GET /api/v1/settings", member, s.hSettings)
	s.api("PUT /api/v1/settings/redis", owner, s.hSetRedis)
	s.api("PUT /api/v1/settings/app", member, s.hSetApp)
	s.api("POST /api/v1/keys", owner, s.hKeyCreate)
	s.api("DELETE /api/v1/keys/{id}", owner, s.hKeyDelete)
	s.api("GET /api/v1/feeds", member, s.hFeeds)
	s.api("POST /api/v1/feeds", member, s.hFeedSave)
	s.api("PUT /api/v1/feeds/{id}", member, s.hFeedSave)
	s.api("DELETE /api/v1/feeds/{id}", member, s.hFeedDelete)
	s.api("GET /api/v1/articles", member, s.hArticles)
	s.api("GET /api/v1/articles/{id}", member, s.hArticle)
	s.api("POST /api/v1/articles/flag", member, s.hFlag)
	s.api("POST /api/v1/articles/delete", member, s.hDelete)
	s.api("POST /api/v1/articles/undo", member, s.hUndo)
	s.api("GET /api/v1/sync", member, s.hSyncStatus)
	s.api("POST /api/v1/sync", member, s.hSync)
	s.api("GET /api/v1/opml", member, s.hOPMLExport)
	s.api("POST /api/v1/opml", member, s.hOPMLImport)
	s.api("GET /api/v1/config", member, s.hConfigExport)
	s.api("POST /api/v1/config", member, s.hConfigImport)
	s.api("GET /api/v1/push/key", member, s.hPushKey)
	s.api("POST /api/v1/push/subscribe", member, s.hPushSubscribe)
	s.api("POST /api/v1/push/unsubscribe", member, s.hPushUnsubscribe)
	s.api("POST /api/v1/push/status", member, s.hPushStatus)
	s.api("POST /api/v1/push/test", member, s.hPushTest)
	s.mux.HandleFunc("/api/", func(w http.ResponseWriter, r *http.Request) { writeErr(w, errNotFound) })
	s.mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, r *http.Request) { _, _ = io.WriteString(w, "ok\n") })
	files := http.FileServerFS(s.opt.Static)
	s.mux.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet && r.Method != http.MethodHead {
			http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
			return
		}
		w.Header().Set("Cache-Control", "no-cache")
		files.ServeHTTP(w, r)
	})
}

// ServeHTTP adds the security headers to every response.
func (s *Server) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	img := "img-src 'self' data:"
	if s.opt.Data.Read().Images {
		img += " https:"
	}
	h := w.Header()
	// Even if cleaned article HTML ever contained markup it should not: inline scripts and event
	// attributes never run, and HTML can only enter the page through one named Trusted Types policy.
	h.Set("Content-Security-Policy", "default-src 'self'; script-src 'self'; style-src 'self'; "+img+
		"; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'; "+
		"require-trusted-types-for 'script'; trusted-types feedy-article")
	h.Set("X-Content-Type-Options", "nosniff")
	h.Set("X-Frame-Options", "DENY")
	h.Set("Referrer-Policy", "no-referrer")
	h.Set("Cross-Origin-Opener-Policy", "same-origin")
	h.Set("Permissions-Policy", "camera=(), microphone=(), geolocation=(), payment=(), usb=()")
	if s.https(r) {
		h.Set("Strict-Transport-Security", "max-age=31536000")
	}
	r.Body = http.MaxBytesReader(w, r.Body, 4<<20)
	s.mux.ServeHTTP(w, r)
}

// ------------------------------------------------------------ state, login

func (s *Server) redisState() map[string]any {
	rc, st, _ := s.parts()
	out := map[string]any{"configured": rc != nil, "ok": false, "error": ""}
	if rc == nil {
		return out
	}
	out["ok"] = st.Loaded() && rc.LastError() == ""
	out["error"] = rc.LastError()
	return out
}

func (s *Server) hState(w http.ResponseWriter, r *http.Request) error {
	who := s.who(r)
	// limited: opened with an API key; keys, Redis connection and password need the password
	out := map[string]any{"version": s.opt.Version, "setup": s.opt.Data.Read().PasswordHash == "", "auth": who != "", "limited": who == "limited" || who == "key"}
	if who != "" {
		if _, st, _ := s.parts(); st != nil && !st.Loaded() {
			_ = st.Reload()
		}
		out["redis"] = s.redisState()
	}
	writeJSON(w, http.StatusOK, out)
	return nil
}

func (s *Server) startSession(w http.ResponseWriter, r *http.Request, keyID string) error {
	tok := data.Token(32)
	now := time.Now().Unix()
	err := s.opt.Data.Update(func(x *data.State) {
		out := x.Sessions[:0:0]
		for _, se := range x.Sessions {
			if se.Expires > now {
				out = append(out, se)
			}
		}
		if len(out) >= 50 {
			out = out[len(out)-49:]
		}
		x.Sessions = append(out, data.Session{Hash: data.HashToken(tok), Expires: now + sessionDays*86400, Key: keyID})
	})
	if err != nil {
		return err
	}
	http.SetCookie(w, &http.Cookie{Name: cookieName, Value: tok, Path: "/", MaxAge: sessionDays * 86400, HttpOnly: true,
		Secure: s.https(r), SameSite: http.SameSiteStrictMode})
	return nil
}

func (s *Server) hSetup(w http.ResponseWriter, r *http.Request) error {
	var in struct{ Code, Password string }
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	ip := s.clientIP(r)
	if s.tooMany(ip, false) {
		return &apiError{http.StatusTooManyRequests, "too_many", "err.tooMany"}
	}
	if s.opt.Data.Read().PasswordHash != "" {
		return &apiError{http.StatusConflict, "already_set_up", "err.alreadySetup"}
	}
	if subtle.ConstantTimeCompare([]byte(strings.TrimSpace(in.Code)), []byte(s.opt.SetupCode)) != 1 {
		s.tooMany(ip, true)
		return bad("bad_code", "err.code")
	}
	if len([]rune(in.Password)) < minPassword || len(in.Password) > 200 {
		return bad("weak_password", "err.password")
	}
	hash := data.HashPassword(in.Password)
	set := false
	if err := s.opt.Data.Update(func(x *data.State) {
		if x.PasswordHash == "" {
			x.PasswordHash, set = hash, true
		}
	}); err != nil {
		return err
	}
	if !set {
		return &apiError{http.StatusConflict, "already_set_up", "err.alreadySetup"}
	}
	if err := s.startSession(w, r, ""); err != nil {
		return err
	}
	writeJSON(w, http.StatusOK, map[string]bool{"ok": true})
	return nil
}

func (s *Server) hLogin(w http.ResponseWriter, r *http.Request) error {
	var in struct{ Password string }
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	ip := s.clientIP(r)
	if s.tooMany(ip, false) {
		return &apiError{http.StatusTooManyRequests, "too_many", "err.tooMany"}
	}
	st := s.opt.Data.Read()
	ok, keyID := false, ""
	if strings.HasPrefix(in.Password, keyPrefix) { // an API key also opens the web app, with the rights of a key
		hash := data.HashToken(in.Password)
		for _, k := range st.Keys {
			if subtle.ConstantTimeCompare([]byte(k.Hash), []byte(hash)) == 1 {
				ok, keyID = true, k.ID
			}
		}
	} else {
		ok = st.PasswordHash != "" && len(in.Password) <= 200 && data.CheckPassword(st.PasswordHash, in.Password)
	}
	if !ok {
		s.tooMany(ip, true)
		slog.Warn("login failed", "ip", ip)
		return &apiError{http.StatusUnauthorized, "bad_password", "err.badPassword"}
	}
	if err := s.startSession(w, r, keyID); err != nil {
		return err
	}
	writeJSON(w, http.StatusOK, map[string]bool{"ok": true})
	return nil
}

func (s *Server) hLogout(w http.ResponseWriter, r *http.Request) error {
	if c, err := r.Cookie(cookieName); err == nil {
		hash := data.HashToken(c.Value)
		_ = s.opt.Data.Update(func(x *data.State) {
			out := x.Sessions[:0:0]
			for _, se := range x.Sessions {
				if se.Hash != hash {
					out = append(out, se)
				}
			}
			x.Sessions = out
		})
	}
	http.SetCookie(w, &http.Cookie{Name: cookieName, Value: "", Path: "/", MaxAge: -1, HttpOnly: true, Secure: s.https(r), SameSite: http.SameSiteStrictMode})
	writeJSON(w, http.StatusOK, map[string]bool{"ok": true})
	return nil
}

func (s *Server) hPassword(w http.ResponseWriter, r *http.Request) error {
	var in struct{ Old, New string }
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	ip := s.clientIP(r)
	if s.tooMany(ip, false) {
		return &apiError{http.StatusTooManyRequests, "too_many", "err.tooMany"}
	}
	if !data.CheckPassword(s.opt.Data.Read().PasswordHash, in.Old) {
		s.tooMany(ip, true)
		return bad("bad_password", "err.badPassword")
	}
	if len([]rune(in.New)) < minPassword || len(in.New) > 200 {
		return bad("weak_password", "err.password")
	}
	hash := data.HashPassword(in.New)
	if err := s.opt.Data.Update(func(x *data.State) { x.PasswordHash, x.Sessions = hash, nil }); err != nil {
		return err
	}
	if err := s.startSession(w, r, ""); err != nil { // all other devices are logged out
		return err
	}
	writeJSON(w, http.StatusOK, map[string]bool{"ok": true})
	return nil
}

// ------------------------------------------------------------ settings

func (s *Server) hSettings(w http.ResponseWriter, r *http.Request) error {
	st := s.opt.Data.Read()
	keys := make([]data.APIKey, len(st.Keys))
	for i, k := range st.Keys {
		k.Hash = ""
		keys[i] = k
	}
	writeJSON(w, http.StatusOK, map[string]any{
		"redis":       map[string]any{"host": st.Redis.Host, "port": st.Redis.Port, "hasPassword": st.Redis.Password != "", "state": s.redisState()},
		"images":      st.Images,
		"syncMinutes": st.SyncMinutes,
		"keys":        keys,
		"devices":     len(st.Subs),
		"version":     s.opt.Version,
	})
	return nil
}

func (s *Server) hSetRedis(w http.ResponseWriter, r *http.Request) error {
	var in struct {
		Host     string  `json:"host"`
		Port     int     `json:"port"`
		Password *string `json:"password"` // missing: keep the stored one
	}
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	in.Host = strings.TrimSpace(in.Host)
	if in.Host == "" || len(in.Host) > 253 || strings.ContainsAny(in.Host, " /\\@?#") || in.Port < 1 || in.Port > 65535 {
		return bad("bad_redis", "err.redisInput")
	}
	if in.Password != nil && len(*in.Password) > 512 {
		return bad("bad_redis", "err.redisInput")
	}
	if err := s.opt.Data.Update(func(x *data.State) {
		x.Redis.Host, x.Redis.Port = in.Host, in.Port
		if in.Password != nil {
			x.Redis.Password = *in.Password
		}
	}); err != nil {
		return err
	}
	s.connect()
	if _, st, _ := s.parts(); st != nil {
		_ = st.Reload()
	}
	s.kick()
	writeJSON(w, http.StatusOK, s.redisState())
	return nil
}

func (s *Server) hSetApp(w http.ResponseWriter, r *http.Request) error {
	var in struct {
		Images      *bool `json:"images"`
		SyncMinutes *int  `json:"syncMinutes"`
	}
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	if in.SyncMinutes != nil && (*in.SyncMinutes < 1 || *in.SyncMinutes > 1440) {
		return bad("bad_minutes", "err.minutes")
	}
	if err := s.opt.Data.Update(func(x *data.State) {
		if in.Images != nil {
			x.Images = *in.Images
		}
		if in.SyncMinutes != nil {
			x.SyncMinutes = *in.SyncMinutes
		}
	}); err != nil {
		return err
	}
	s.kick()
	writeJSON(w, http.StatusOK, map[string]bool{"ok": true})
	return nil
}

func (s *Server) hKeyCreate(w http.ResponseWriter, r *http.Request) error {
	var in struct{ Name string }
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	in.Name = strings.TrimSpace(in.Name)
	if in.Name == "" || len([]rune(in.Name)) > 60 {
		return bad("bad_name", "err.name")
	}
	if len(s.opt.Data.Read().Keys) >= 20 {
		return bad("too_many_keys", "err.tooManyKeys")
	}
	key := keyPrefix + data.Token(32)
	k := data.APIKey{ID: data.Token(6), Name: in.Name, Hash: data.HashToken(key), Created: time.Now().Unix()}
	if err := s.opt.Data.Update(func(x *data.State) { x.Keys = append(x.Keys, k) }); err != nil {
		return err
	}
	writeJSON(w, http.StatusOK, map[string]any{"id": k.ID, "name": k.Name, "key": key}) // shown only this once
	return nil
}

func (s *Server) hKeyDelete(w http.ResponseWriter, r *http.Request) error {
	id := r.PathValue("id")
	return s.okAfter(w, s.opt.Data.Update(func(x *data.State) {
		out := x.Keys[:0:0]
		for _, k := range x.Keys {
			if k.ID != id {
				out = append(out, k)
			}
		}
		x.Keys = out
		// browsers that were logged in with this key are logged out as well
		ses := x.Sessions[:0:0]
		for _, se := range x.Sessions {
			if se.Key != id {
				ses = append(ses, se)
			}
		}
		x.Sessions = ses
	}))
}

func (s *Server) okAfter(w http.ResponseWriter, err error) error {
	if err != nil {
		return err
	}
	writeJSON(w, http.StatusOK, map[string]bool{"ok": true})
	return nil
}

// ------------------------------------------------------------ feeds

func view(r *http.Request) string {
	switch v := r.URL.Query().Get("view"); v {
	case store.ViewMarked, store.ViewArchived:
		return v
	}
	return store.ViewDefault
}

func (s *Server) hFeeds(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	counts := st.Counts(view(r))
	type item struct {
		store.Feed
		Sub    bool `json:"sub"` // an additional address of a base feed (id with a dot)
		Total  int  `json:"total"`
		Unread int  `json:"unread"`
	}
	list := []item{}
	for _, f := range st.Feeds() {
		it := item{Feed: f, Sub: strings.Contains(f.ID, ".")}
		if c := counts[f.ID]; c != nil && !it.Sub {
			it.Total, it.Unread = c.Total, c.Unread
		}
		list = append(list, it)
	}
	writeJSON(w, http.StatusOK, map[string]any{"feeds": list, "all": counts["ALL"], "version": st.Version()})
	return nil
}

func (s *Server) hFeedSave(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	var in struct {
		ID     string `json:"id"`
		Name   string `json:"name"`
		URL    string `json:"url"`
		Notify bool   `json:"notify"`
	}
	if err := readJSON(r, &in, 8192); err != nil {
		return err
	}
	in.Name, in.URL, in.ID = strings.TrimSpace(in.Name), strings.TrimSpace(in.URL), strings.TrimSpace(in.ID)
	isNew := r.Method == http.MethodPost
	if !isNew {
		in.ID = r.PathValue("id")
		if _, ok := st.Feed(in.ID); !ok {
			return errNotFound
		}
	} else {
		if in.ID == "" {
			in.ID = st.NextFeedID()
		}
		if !store.ValidFeedID(in.ID) {
			return bad("bad_id", "err.feedId")
		}
		if _, taken := st.Feed(in.ID); taken {
			return bad("id_taken", "err.feedIdTaken")
		}
	}
	if in.Name == "" || len([]rune(in.Name)) > 120 {
		return bad("bad_name", "err.name")
	}
	if feeds.HTTPURL(in.URL) == nil || len(in.URL) > 2000 {
		return bad("bad_url", "err.url")
	}
	if err := st.SaveFeed(store.Feed{ID: in.ID, Name: in.Name, URL: in.URL, Notify: in.Notify}); err != nil {
		return err
	}
	if isNew {
		s.kick()
	}
	writeJSON(w, http.StatusOK, map[string]string{"id": in.ID})
	return nil
}

func (s *Server) hFeedDelete(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	id := r.PathValue("id")
	if _, ok := st.Feed(id); !ok {
		return errNotFound
	}
	return s.okAfter(w, st.DeleteFeed(id, r.URL.Query().Get("purge") == "1"))
}

// ------------------------------------------------------------ articles

type articleOut struct {
	ID          string `json:"id"`
	FeedID      string `json:"feedId"`
	Title       string `json:"title"`
	Link        string `json:"link,omitempty"`
	Description string `json:"description,omitempty"`
	Date        int64  `json:"date"`
	Read        bool   `json:"read"`
	Marked      bool   `json:"marked"`
	Archived    bool   `json:"archived"`
	Deleted     bool   `json:"deleted,omitempty"` // the same link was deleted in another feed
}

func oneLine(s string) string { return strings.Join(strings.Fields(s), " ") }

func out(st *store.Store, a *store.Article) articleOut {
	title := oneLine(a.Title)
	if title == "" {
		title = "Kein Titel"
	}
	return articleOut{ID: a.ID, FeedID: a.FeedID, Title: title, Date: a.Date, Read: a.Read, Marked: a.Marked, Archived: a.Archived, Deleted: st.IsDeleted(a.Hash())}
}

func (s *Server) hArticles(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	q := r.URL.Query()
	feed := q.Get("feed")
	if feed == "" {
		feed = "ALL"
	}
	filter := q.Get("filter")
	if filter != store.FilterUnread && filter != store.FilterRead {
		filter = store.FilterAll
	}
	if len(q.Get("q")) > 200 {
		return bad("bad_query", "err.input")
	}
	// full=1 (for programs that keep their own cache): all views at once, with link and a text excerpt
	full := q.Get("full") == "1"
	version := st.Version()
	if full {
		w.Header().Set("ETag", `"`+version+`"`)
		if r.Header.Get("If-None-Match") == `"`+version+`"` {
			w.WriteHeader(http.StatusNotModified)
			return nil
		}
	}
	var list []store.Article
	if full {
		for _, v := range []string{store.ViewDefault, store.ViewMarked, store.ViewArchived} {
			for _, a := range st.View("ALL", v, store.FilterAll, "") {
				if v == store.ViewArchived && a.Marked {
					continue // already in the marked view
				}
				list = append(list, a)
			}
		}
	} else {
		list = st.View(feed, view(r), filter, q.Get("q"))
	}
	total := len(list)
	offset, _ := strconv.Atoi(q.Get("offset"))
	limit, _ := strconv.Atoi(q.Get("limit"))
	if !full {
		if limit <= 0 || limit > 1000 {
			limit = 200
		}
		if offset < 0 || offset > total {
			offset = 0
		}
		list = list[offset:min(total, offset+limit)]
	}
	items := make([]articleOut, len(list))
	for i := range list {
		items[i] = out(st, &list[i])
		if full {
			items[i].Link = list[i].Link
			d := []rune(htmlx.Text(htmlx.Sanitize(list[i].Description, nil, false)))
			if len(d) > 300 {
				d = d[:300]
			}
			items[i].Description = string(d)
		}
	}
	writeJSON(w, http.StatusOK, map[string]any{"total": total, "offset": offset, "items": items, "version": version, "canUndo": st.CanUndo()})
	return nil
}

func (s *Server) hArticle(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	a := st.Find(r.PathValue("id"))
	if a == nil {
		return errNotFound
	}
	ctx, cancel := context.WithTimeout(r.Context(), 25*time.Second)
	defer cancel()
	body := s.loader.Get(ctx, a.ID, a.Link, a.Content, a.Description)
	o := out(st, a)
	if u := feeds.HTTPURL(a.Link); u != nil {
		o.Link = u.String()
	}
	writeJSON(w, http.StatusOK, map[string]any{"article": o, "body": body})
	return nil
}

func ids(in []string) ([]string, error) {
	if len(in) == 0 || len(in) > 5000 {
		return nil, bad("bad_ids", "err.input")
	}
	return in, nil
}

func (s *Server) hFlag(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	var in struct {
		IDs   []string `json:"ids"`
		Flag  string   `json:"flag"`
		Value *bool    `json:"value"` // missing: toggle
	}
	if err := readJSON(r, &in, 1<<20); err != nil {
		return err
	}
	if in.Flag != "read" && in.Flag != "marked" && in.Flag != "archived" {
		return bad("bad_flag", "err.input")
	}
	list, err := ids(in.IDs)
	if err != nil {
		return err
	}
	n, err := st.SetFlag(list, in.Flag, in.Value)
	if err != nil {
		return err
	}
	writeJSON(w, http.StatusOK, map[string]int{"changed": n})
	return nil
}

func (s *Server) hDelete(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	var in struct {
		IDs []string `json:"ids"`
	}
	if err := readJSON(r, &in, 1<<20); err != nil {
		return err
	}
	list, err := ids(in.IDs)
	if err != nil {
		return err
	}
	n, err := st.Delete(list)
	if err != nil {
		return err
	}
	writeJSON(w, http.StatusOK, map[string]int{"deleted": n})
	return nil
}

func (s *Server) hUndo(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	// optional {"ids": […]}: undo exactly the delete of these articles (safe to repeat)
	var in struct {
		IDs []string `json:"ids"`
	}
	if r.ContentLength != 0 {
		if err := readJSON(r, &in, 1<<20); err != nil {
			return err
		}
	}
	restored, err := st.UndoDelete(in.IDs...)
	if err != nil {
		return err
	}
	if restored == nil {
		restored = []string{}
	}
	writeJSON(w, http.StatusOK, map[string]any{"restored": restored})
	return nil
}

// ------------------------------------------------------------ sync, OPML, push

func (s *Server) hSyncStatus(w http.ResponseWriter, r *http.Request) error {
	_, _, e := s.parts()
	if e == nil {
		return errNoRedis
	}
	writeJSON(w, http.StatusOK, map[string]any{"running": e.Running(), "last": e.Last()})
	return nil
}

func (s *Server) hSync(w http.ResponseWriter, r *http.Request) error {
	rc, _, e := s.parts()
	if e == nil {
		return errNoRedis
	}
	rc.ResetBackoff()
	ctx, cancel := context.WithTimeout(context.WithoutCancel(r.Context()), 90*time.Second)
	defer cancel()
	res := e.Run(ctx, true)
	if res.Skipped {
		// a run is in progress (e.g. right after a feed was added): wait for it and report its result
		for e.Running() && ctx.Err() == nil {
			time.Sleep(50 * time.Millisecond)
		}
		res = e.Last()
	} else {
		s.notify(ctx, res)
	}
	writeJSON(w, http.StatusOK, res)
	return nil
}

func (s *Server) hOPMLExport(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	w.Header().Set("Content-Type", "text/x-opml; charset=utf-8")
	w.Header().Set("Content-Disposition", `attachment; filename="feedy-feeds.opml"`)
	_, _ = w.Write(feeds.ExportOPML(st.Feeds()))
	return nil
}

func (s *Server) hOPMLImport(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	body, err := io.ReadAll(io.LimitReader(r.Body, 2<<20))
	if err != nil {
		return bad("bad_opml", "err.opml")
	}
	res, err := feeds.ImportOPML(body, st)
	if errors.Is(err, store.ErrRedis) {
		return err
	}
	if err != nil {
		return bad("bad_opml", "err.opml")
	}
	if res.Added > 0 {
		s.kick()
	}
	writeJSON(w, http.StatusOK, res)
	return nil
}

// The configuration file has the format of the Windows version (config.json, formerly
// config_ps.json), so feeds move between the versions with their ids and the articles stay the same.
type configFile struct {
	Feeds map[string]struct {
		Name   string `json:"name"`
		URL    string `json:"url"`
		Notify bool   `json:"notify"`
	} `json:"Feeds"`
	RedisHost     string  `json:"Redis_Host"`
	RedisPort     int     `json:"Redis_Port"`
	RedisPassword *string `json:"Redis_Password,omitempty"`
	SyncMinutes   int     `json:"SyncMinutes"`
	Images        bool    `json:"Images"`
}

func (s *Server) hConfigExport(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	d := s.opt.Data.Read()
	c := configFile{RedisHost: d.Redis.Host, RedisPort: d.Redis.Port, SyncMinutes: d.SyncMinutes, Images: d.Images}
	c.Feeds = map[string]struct {
		Name   string `json:"name"`
		URL    string `json:"url"`
		Notify bool   `json:"notify"`
	}{}
	for _, f := range st.Feeds() {
		c.Feeds[f.ID] = struct {
			Name   string `json:"name"`
			URL    string `json:"url"`
			Notify bool   `json:"notify"`
		}{f.Name, f.URL, f.Notify}
	}
	// the Redis password is never exported; add it by hand where it is needed
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Content-Disposition", `attachment; filename="config.json"`)
	w.Header().Set("Cache-Control", "no-store")
	e := json.NewEncoder(w)
	e.SetIndent("", "  ")
	return e.Encode(c)
}

func (s *Server) hConfigImport(w http.ResponseWriter, r *http.Request) error {
	st, err := s.needStore()
	if err != nil {
		return err
	}
	body, err := io.ReadAll(io.LimitReader(r.Body, 2<<20))
	if err != nil {
		return bad("bad_config", "err.config")
	}
	var c configFile
	if json.Unmarshal([]byte(strings.TrimPrefix(string(body), "\ufeff")), &c) != nil {
		return bad("bad_config", "err.config")
	}
	urls := map[string]bool{}
	for _, f := range st.Feeds() {
		urls[strings.ToLower(f.URL)] = true
	}
	res := feeds.ImportResult{}
	for id, f := range c.Feeds {
		name, u := strings.TrimSpace(f.Name), strings.TrimSpace(f.URL)
		if !store.ValidFeedID(id) || feeds.HTTPURL(u) == nil || len(u) > 2000 {
			res.Invalid++
			continue
		}
		if _, taken := st.Feed(id); taken || urls[strings.ToLower(u)] {
			res.Existing++
			continue
		}
		if name == "" {
			name = id
		}
		if err := st.SaveFeed(store.Feed{ID: id, Name: name, URL: u, Notify: f.Notify}); err != nil {
			return err
		}
		urls[strings.ToLower(u)] = true
		res.Added++
	}
	if res.Added > 0 {
		s.kick()
	}
	writeJSON(w, http.StatusOK, res)
	return nil
}

func (s *Server) hPushKey(w http.ResponseWriter, r *http.Request) error {
	k, err := s.push.PublicKey()
	if err != nil {
		return err
	}
	writeJSON(w, http.StatusOK, map[string]string{"key": k})
	return nil
}

func (s *Server) hPushSubscribe(w http.ResponseWriter, r *http.Request) error {
	var raw map[string]json.RawMessage
	if err := json.NewDecoder(io.LimitReader(r.Body, 8192)).Decode(&raw); err != nil {
		return bad("bad_json", "err.input")
	}
	var sub push.Subscription
	_ = json.Unmarshal(raw["endpoint"], &sub.Endpoint)
	_ = json.Unmarshal(raw["keys"], &sub.Keys)
	if err := s.push.Subscribe(sub); err != nil {
		return bad("bad_subscription", "err.push")
	}
	writeJSON(w, http.StatusOK, map[string]bool{"ok": true})
	return nil
}

func (s *Server) hPushUnsubscribe(w http.ResponseWriter, r *http.Request) error {
	var in struct{ Endpoint string }
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	return s.okAfter(w, s.push.Unsubscribe(in.Endpoint))
}

func (s *Server) hPushStatus(w http.ResponseWriter, r *http.Request) error {
	var in struct{ Endpoint string }
	if err := readJSON(r, &in, 4096); err != nil {
		return err
	}
	n, this := s.push.Status(in.Endpoint)
	writeJSON(w, http.StatusOK, map[string]any{"devices": n, "this": this})
	return nil
}

func (s *Server) hPushTest(w http.ResponseWriter, r *http.Request) error {
	n := s.push.Send(r.Context(), push.Message{Title: "Feedy", Body: "Testmitteilung / Test notification", URL: "./", Tag: "feedy-test"})
	writeJSON(w, http.StatusOK, map[string]int{"sent": n})
	return nil
}

// notify sends one notification per feed that has them switched on and got new articles.
func (s *Server) notify(ctx context.Context, res feeds.Result) {
	_, st, _ := s.parts()
	if st == nil || res.New == 0 {
		return
	}
	sent := 0
	for _, f := range st.Feeds() {
		titles := res.Added[f.ID]
		if !f.Notify || len(titles) == 0 || sent >= 5 {
			continue
		}
		m := push.Message{Title: f.Name, Tag: "feedy-" + f.ID}
		if len(titles) == 1 {
			m.Body, m.URL = oneLine(titles[0]), "./#/a/"+url.PathEscape(res.AddedIDs[f.ID])
		} else {
			m.Body = fmt.Sprintf("%d neue Artikel: %s", len(titles), oneLine(titles[0]))
			m.URL = "./#/f/" + url.PathEscape(store.BaseOf(f.ID))
		}
		s.push.Send(ctx, m)
		sent++
	}
}

func (s *Server) kick() {
	select {
	case s.wake <- struct{}{}:
	default:
	}
}

// Run synchronises in the background until ctx ends: at the start, every
// SyncMinutes and whenever feeds or settings change.
func (s *Server) Run(ctx context.Context) {
	for {
		if _, _, e := s.parts(); e != nil {
			c, cancel := context.WithTimeout(ctx, 2*time.Minute)
			res := e.Run(c, false)
			if !res.Skipped {
				s.notify(c, res)
				slog.Info("sync", "new", res.New, "ok", res.OK, "unchanged", res.Unchanged, "failed", res.Failed, "redisDown", res.RedisDown)
			}
			cancel()
		}
		wait := time.Duration(s.opt.Data.Read().SyncMinutes) * time.Minute
		select {
		case <-ctx.Done():
			return
		case <-time.After(wait):
		case <-s.wake:
		}
	}
}
