package server

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/cookiejar"
	"net/http/httptest"
	"os"
	"strconv"
	"strings"
	"sync"
	"testing"
	"testing/fstest"
	"time"

	"github.com/mtsonline/feedy/internal/data"
	"github.com/mtsonline/feedy/internal/redisx"
)

type env struct {
	t      *testing.T
	srv    *Server
	ts     *httptest.Server
	c      *http.Client
	file   *data.File
	bearer string
	csrf   bool
}

func redisAddr(t *testing.T) (string, int) {
	addr := os.Getenv("FEEDY_TEST_REDIS")
	if addr == "" {
		t.Skip("FEEDY_TEST_REDIS is not set")
	}
	host, port, _ := net.SplitHostPort(addr)
	p, _ := strconv.Atoi(port)
	if _, err := redisx.New(host, p, "").Do("FLUSHALL"); err != nil {
		t.Fatal(err)
	}
	return host, p
}

func start(t *testing.T) *env {
	t.Helper()
	file, err := data.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	static := fstest.MapFS{"index.html": {Data: []byte("<!doctype html><title>Feedy</title>")}}
	srv := New(Options{Version: "test", Data: file, Static: static, SetupCode: "code-123", AllowPrivate: true})
	ts := httptest.NewServer(srv)
	t.Cleanup(ts.Close)
	jar, _ := cookiejar.New(nil)
	return &env{t: t, srv: srv, ts: ts, c: &http.Client{Jar: jar}, file: file, csrf: true}
}

// call sends a request and decodes the JSON answer; it returns the status.
func (e *env) call(method, path string, body any, out any) int {
	e.t.Helper()
	var rd io.Reader
	if s, ok := body.(string); ok {
		rd = strings.NewReader(s)
	} else if body != nil {
		b, _ := json.Marshal(body)
		rd = bytes.NewReader(b)
	}
	req, _ := http.NewRequest(method, e.ts.URL+path, rd)
	if e.csrf {
		req.Header.Set("X-Requested-With", "feedy")
	}
	if e.bearer != "" {
		req.Header.Set("Authorization", "Bearer "+e.bearer)
	}
	res, err := e.c.Do(req)
	if err != nil {
		e.t.Fatal(err)
	}
	defer res.Body.Close()
	b, _ := io.ReadAll(res.Body)
	if out != nil {
		if p, ok := out.(*string); ok {
			*p = string(b)
		} else if err := json.Unmarshal(b, out); err != nil && res.StatusCode < 300 {
			e.t.Fatalf("%s %s: %v in %s", method, path, err, b)
		}
	}
	return res.StatusCode
}

func (e *env) must(method, path string, body any, out any) {
	e.t.Helper()
	if st := e.call(method, path, body, out); st != 200 {
		e.t.Fatalf("%s %s: status %d", method, path, st)
	}
}

type m = map[string]any

func (e *env) login() {
	e.t.Helper()
	e.must("POST", "/api/v1/setup", m{"code": "code-123", "password": "ein-langes-passwort"}, nil)
	host, port := redisAddr(e.t)
	var st m
	e.must("PUT", "/api/v1/settings/redis", m{"host": host, "port": port, "password": ""}, &st)
	if st["ok"] != true {
		e.t.Fatalf("redis state %v", st)
	}
}

func rss(items ...string) string {
	return `<?xml version="1.0"?><rss version="2.0"><channel><title>T</title>` + strings.Join(items, "") + "</channel></rss>"
}

func item(link, title string) string {
	return "<item><title>" + title + "</title><link>" + link + "</link><description>Kurz " + title + " &lt;script&gt;alert(1)&lt;/script&gt;</description></item>"
}

func TestSetupLoginAndProtection(t *testing.T) {
	e := start(t)
	var st m
	e.must("GET", "/api/v1/state", nil, &st)
	if st["setup"] != true || st["auth"] != false {
		t.Fatalf("state %v", st)
	}
	for path, method := range map[string]string{"/api/v1/feeds": "GET", "/api/v1/settings": "GET", "/api/v1/articles": "GET", "/api/v1/sync": "POST", "/api/v1/opml": "GET", "/api/v1/keys": "POST", "/api/v1/push/test": "POST"} {
		if code := e.call(method, path, m{}, nil); code != 401 {
			t.Errorf("%s %s without login: %d", method, path, code)
		}
	}
	if code := e.call("POST", "/api/v1/setup", m{"code": "falsch", "password": "ein-langes-passwort"}, nil); code != 400 {
		t.Fatalf("wrong setup code: %d", code)
	}
	if code := e.call("POST", "/api/v1/setup", m{"code": "code-123", "password": "kurz"}, nil); code != 400 {
		t.Fatalf("short password: %d", code)
	}
	e.must("POST", "/api/v1/setup", m{"code": "code-123", "password": "ein-langes-passwort"}, nil)
	if code := e.call("POST", "/api/v1/setup", m{"code": "code-123", "password": "noch-ein-passwort"}, nil); code != 409 {
		t.Fatalf("second setup must be refused: %d", code)
	}
	if s := e.file.Read(); strings.Contains(s.PasswordHash, "ein-langes-passwort") || !strings.HasPrefix(s.PasswordHash, "pbkdf2-sha256$600000$") || strings.Contains(fmt.Sprint(s.Sessions), "feedy_session") {
		t.Fatalf("password must be stored hashed: %s", s.PasswordHash)
	}
	e.must("GET", "/api/v1/settings", nil, nil)
	// a request another website could trigger (no custom header, or a foreign origin) is refused
	e.csrf = false
	if code := e.call("POST", "/api/v1/logout", m{}, nil); code != 403 {
		t.Fatalf("missing CSRF header: %d", code)
	}
	e.csrf = true
	req, _ := http.NewRequest("POST", e.ts.URL+"/api/v1/logout", strings.NewReader("{}"))
	req.Header.Set("X-Requested-With", "feedy")
	req.Header.Set("Origin", "https://evil.example")
	if res, _ := e.c.Do(req); res.StatusCode != 403 {
		t.Fatalf("foreign origin: %d", res.StatusCode)
	}
	e.must("POST", "/api/v1/logout", m{}, nil)
	if code := e.call("GET", "/api/v1/settings", nil, nil); code != 401 {
		t.Fatalf("after logout: %d", code)
	}
	if n := len(e.file.Read().Sessions); n != 0 {
		t.Fatalf("session not removed: %d", n)
	}
	// wrong passwords are limited per address
	e.srv.fails = map[string][]time.Time{}
	for i := 0; i < 5; i++ {
		if code := e.call("POST", "/api/v1/login", m{"password": "falsch"}, nil); code != 401 {
			t.Fatalf("wrong password %d: %d", i, code)
		}
	}
	if code := e.call("POST", "/api/v1/login", m{"password": "ein-langes-passwort"}, nil); code != 429 {
		t.Fatalf("after five failures even the right password must wait: %d", code)
	}
	e.srv.fails = map[string][]time.Time{}
	e.must("POST", "/api/v1/login", m{"password": "ein-langes-passwort"}, nil)
	e.must("POST", "/api/v1/password", m{"old": "ein-langes-passwort", "new": "ein-neues-passwort"}, nil)
	e.must("GET", "/api/v1/settings", nil, nil)

	res, _ := e.c.Get(e.ts.URL + "/")
	for h, want := range map[string]string{"Content-Security-Policy": "script-src 'self'", "X-Content-Type-Options": "nosniff", "X-Frame-Options": "DENY", "Referrer-Policy": "no-referrer"} {
		if !strings.Contains(res.Header.Get(h), want) {
			t.Errorf("header %s = %q", h, res.Header.Get(h))
		}
	}
	if csp := res.Header.Get("Content-Security-Policy"); strings.Contains(csp, "unsafe") || !strings.Contains(csp, "require-trusted-types-for 'script'") || strings.Contains(csp, "https:") {
		t.Errorf("CSP %q", csp)
	}
	for _, c := range res.Cookies() {
		t.Errorf("unexpected cookie on a page: %v", c)
	}
}

func TestFeedsSyncArticles(t *testing.T) {
	e := start(t)
	var mu sync.Mutex
	feedA := rss(item("SITE/a1.html", "A Eins"), item("SITE/a2.html", "A Zwei"))
	hits304 := 0
	var pushes []*http.Request
	site := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		switch r.URL.Path {
		case "/a.xml":
			if r.Header.Get("If-None-Match") == `"v1"` && !strings.Contains(feedA, "a3") {
				hits304++
				w.WriteHeader(304)
				return
			}
			w.Header().Set("ETag", `"v1"`)
			_, _ = io.WriteString(w, strings.ReplaceAll(feedA, "SITE", "http://"+r.Host))
		case "/b.xml":
			_, _ = io.WriteString(w, strings.ReplaceAll(rss(item("SITE/b1.html", "B Eins")), "SITE", "http://"+r.Host))
		case "/a1.html":
			_, _ = io.WriteString(w, `<html><body><nav>Navi</nav><article><h1>Über Größe</h1><p>Voller Text.</p><script>alert(1)</script><img src="/b.png" alt="Bild" onerror="x"><a href="javascript:alert(1)">x</a></article></body></html>`)
		case "/push":
			pushes = append(pushes, r.Clone(context.Background()))
			w.WriteHeader(201)
		default:
			w.WriteHeader(404)
		}
	}))
	defer site.Close()
	e.login()

	var created m
	e.must("POST", "/api/v1/feeds", m{"id": "a", "name": "Feed A", "url": site.URL + "/a.xml", "notify": true}, &created)
	e.must("POST", "/api/v1/feeds", m{"name": "Feed B", "url": site.URL + "/b.xml"}, &created)
	if created["id"] != "feed01" {
		t.Fatalf("automatic id: %v", created)
	}
	for _, bad := range []m{{"id": "a", "name": "x", "url": site.URL}, {"id": "a:b", "name": "x", "url": site.URL}, {"name": "", "url": site.URL}, {"name": "x", "url": "file:///etc/passwd"}, {"name": "x", "url": "javascript:alert(1)"}, {"id": "ALL", "name": "x", "url": site.URL}} {
		if code := e.call("POST", "/api/v1/feeds", bad, nil); code != 400 {
			t.Errorf("bad feed %v: %d", bad, code)
		}
	}
	// a device for notifications (the push service is replaced by the test site)
	e.srv.Push().Allow = func(s string) bool { return strings.HasPrefix(s, site.URL) }
	var key m
	e.must("GET", "/api/v1/push/key", nil, &key)
	sub := m{"endpoint": site.URL + "/push", "expirationTime": nil, "keys": m{"p256dh": "BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM", "auth": "tBHItJI5svbpez7KI4CCXg"}}
	e.must("POST", "/api/v1/push/subscribe", sub, nil)
	if code := e.call("POST", "/api/v1/push/subscribe", m{"endpoint": "https://evil.example/x", "keys": sub["keys"]}, nil); code != 400 {
		t.Fatalf("foreign push endpoint accepted: %d", code)
	}

	var res m
	e.must("POST", "/api/v1/sync", m{}, &res)
	if res["new"] != float64(3) || res["failed"] != float64(0) {
		t.Fatalf("first sync: %v", res)
	}
	mu.Lock()
	if len(pushes) != 1 || pushes[0].Header.Get("Content-Encoding") != "aes128gcm" || !strings.HasPrefix(pushes[0].Header.Get("Authorization"), "vapid t=") {
		t.Fatalf("exactly one encrypted notification for the feed that has them on, got %d", len(pushes))
	}
	mu.Unlock()
	e.must("POST", "/api/v1/sync", m{}, &res)
	if res["new"] != float64(0) || res["unchanged"] != float64(2) || hits304 != 1 {
		t.Fatalf("second sync: %v (304: %d)", res, hits304)
	}

	var feeds struct {
		Feeds []struct {
			ID            string
			Total, Unread int
			Notify        bool
		}
		All struct{ Total, Unread int }
	}
	e.must("GET", "/api/v1/feeds", nil, &feeds)
	if len(feeds.Feeds) != 2 || feeds.All.Total != 3 || feeds.Feeds[0].ID != "a" || feeds.Feeds[0].Unread != 2 || !feeds.Feeds[0].Notify {
		t.Fatalf("feeds %+v", feeds)
	}
	var list struct {
		Total int
		Items []struct {
			ID, Title string
			Read      bool
		}
		CanUndo bool
	}
	e.must("GET", "/api/v1/articles?feed=a", nil, &list)
	if list.Total != 2 {
		t.Fatalf("articles of a: %+v", list)
	}
	var a1 string
	for _, it := range list.Items {
		if it.Title == "A Eins" {
			a1 = it.ID
		}
	}
	var art struct {
		Article struct{ Title, Link string }
		Body    struct {
			HTML     string
			FullText bool
		}
	}
	e.must("GET", "/api/v1/articles/"+a1, nil, &art)
	if !art.Body.FullText || !strings.Contains(art.Body.HTML, "<h2>Über Größe</h2><p>Voller Text.</p>") || !strings.Contains(art.Body.HTML, "[Bild: Bild]") {
		t.Fatalf("full text: %+v", art)
	}
	for _, bad := range []string{"alert", "onerror", "Navi", "javascript", "<img", "<script"} {
		if strings.Contains(art.Body.HTML, bad) {
			t.Errorf("%q in the cleaned article: %s", bad, art.Body.HTML)
		}
	}
	// an article whose page is missing shows the cleaned feed content with a note
	var a2 string
	for _, it := range list.Items {
		if it.Title == "A Zwei" {
			a2 = it.ID
		}
	}
	var art2 struct {
		Body struct{ HTML, Note, Detail string }
	}
	e.must("GET", "/api/v1/articles/"+a2, nil, &art2)
	if art2.Body.Note != "note.failed" || art2.Body.Detail != "HTTP 404" || !strings.Contains(art2.Body.HTML, "Kurz A Zwei") || strings.Contains(art2.Body.HTML, "<script") {
		t.Fatalf("fallback: %+v", art2)
	}
	if code := e.call("GET", "/api/v1/articles/a:gibtsnicht", nil, nil); code != 404 {
		t.Fatalf("unknown article: %d", code)
	}

	var ch m
	e.must("POST", "/api/v1/articles/flag", m{"ids": []string{a1}, "flag": "read", "value": true}, &ch)
	e.must("GET", "/api/v1/articles?feed=ALL&filter=unread", nil, &list)
	if ch["changed"] != float64(1) || list.Total != 2 {
		t.Fatalf("read filter: %v %d", ch, list.Total)
	}
	e.must("GET", "/api/v1/articles?filter=read&q=eins", nil, &list)
	if list.Total != 1 || list.Items[0].ID != a1 {
		t.Fatalf("search: %+v", list)
	}
	e.must("POST", "/api/v1/articles/flag", m{"ids": []string{a1}, "flag": "archived"}, nil)
	e.must("GET", "/api/v1/articles?view=archived", nil, &list)
	if list.Total != 1 {
		t.Fatalf("archive view: %d", list.Total)
	}
	if code := e.call("POST", "/api/v1/articles/flag", m{"ids": []string{a1}, "flag": "title"}, nil); code != 400 {
		t.Fatalf("unknown flag: %d", code)
	}
	e.must("POST", "/api/v1/articles/delete", m{"ids": []string{a2}}, &ch)
	// a deleted article must not come back with the next sync
	mu.Lock()
	feedA = rss(item("SITE/a1.html", "A Eins"), item("SITE/a2.html", "A Zwei"), item("SITE/a3.html", "A Drei"))
	mu.Unlock()
	e.must("POST", "/api/v1/sync", m{}, &res)
	if res["new"] != float64(1) {
		t.Fatalf("only the really new article: %v", res)
	}
	e.must("GET", "/api/v1/articles?feed=a", nil, &list)
	if list.Total != 1 || !list.CanUndo {
		t.Fatalf("after delete: %+v", list)
	}
	var undo struct{ Restored []string }
	e.must("POST", "/api/v1/articles/undo", m{}, &undo)
	if len(undo.Restored) != 1 || undo.Restored[0] != a2 {
		t.Fatalf("undo: %+v", undo)
	}
	// undo by ids is exact and may be repeated (a program retries after a lost answer)
	e.must("POST", "/api/v1/articles/delete", m{"ids": []string{a2}}, nil)
	e.must("POST", "/api/v1/articles/delete", m{"ids": []string{a1}}, nil)
	e.must("POST", "/api/v1/articles/undo", m{"ids": []string{a2}}, &undo)
	if len(undo.Restored) != 1 || undo.Restored[0] != a2 {
		t.Fatalf("undo by ids must restore that delete, not the last one: %+v", undo)
	}
	e.must("POST", "/api/v1/articles/undo", m{"ids": []string{a2}}, &undo)
	if len(undo.Restored) != 0 {
		t.Fatalf("a repeated undo must do nothing: %+v", undo)
	}
	e.must("POST", "/api/v1/articles/undo", m{}, &undo)
	if len(undo.Restored) != 1 || undo.Restored[0] != a1 {
		t.Fatalf("undo without ids restores the last delete: %+v", undo)
	}

	// OPML keeps the ids
	var opml string
	e.must("GET", "/api/v1/opml", nil, &opml)
	if !strings.Contains(opml, `feedyId="a"`) || !strings.Contains(opml, site.URL+"/b.xml") {
		t.Fatalf("opml: %s", opml)
	}
	e.must("DELETE", "/api/v1/feeds/feed01?purge=1", nil, nil)
	var imp m
	e.must("POST", "/api/v1/opml", opml+"", &imp)
	if imp["added"] != float64(1) || imp["existing"] != float64(1) {
		t.Fatalf("import: %v", imp)
	}
	e.must("POST", "/api/v1/opml", `<opml><body><outline text="Böse" xmlUrl="file:///etc/passwd"/><outline text="Ordner"/></body></opml>`, &imp)
	if imp["added"] != float64(0) || imp["invalid"] != float64(1) {
		t.Fatalf("import of bad addresses: %v", imp)
	}

	// API keys: other programs use the same API without cookie and CSRF header
	var k struct{ ID, Key string }
	e.must("POST", "/api/v1/keys", m{"name": "Windows-PC"}, &k)
	if !strings.HasPrefix(k.Key, "fdy_") || strings.Contains(fmt.Sprint(e.file.Read().Keys), k.Key) {
		t.Fatal("the key is shown once and stored only as a hash")
	}
	app := &env{t: t, srv: e.srv, ts: e.ts, c: &http.Client{}, bearer: k.Key}
	var full struct {
		Total int
		Items []struct{ ID, Link, Description string }
	}
	req, _ := http.NewRequest("GET", e.ts.URL+"/api/v1/articles?full=1", nil)
	req.Header.Set("Authorization", "Bearer "+k.Key)
	r1, _ := app.c.Do(req)
	_ = json.NewDecoder(r1.Body).Decode(&full)
	if full.Total != 3 || full.Items[0].Link == "" || strings.Contains(fmt.Sprint(full.Items), "<script") || !strings.Contains(fmt.Sprint(full.Items), "Kurz ") {
		t.Fatalf("full list for programs: %+v", full)
	}
	req.Header.Set("If-None-Match", r1.Header.Get("ETag"))
	if r2, _ := app.c.Do(req); r2.StatusCode != 304 {
		t.Fatalf("unchanged data must answer 304, got %d", r2.StatusCode)
	}
	app.must("POST", "/api/v1/articles/flag", m{"ids": []string{a2}, "flag": "marked", "value": true}, nil)
	if r3, _ := app.c.Do(req); r3.StatusCode != 200 {
		t.Fatalf("after a change the list must be sent again, got %d", r3.StatusCode)
	}
	// a key has the rights of a key only: it cannot create or revoke keys, change the Redis connection
	// or the password - neither in a request nor after opening the web app with it
	web := &env{t: t, srv: e.srv, ts: e.ts, c: &http.Client{}, csrf: true}
	jar, _ := cookiejar.New(nil)
	web.c.Jar = jar
	web.must("POST", "/api/v1/login", m{"password": k.Key}, nil)
	var wst m
	web.must("GET", "/api/v1/state", nil, &wst)
	if wst["auth"] != true || wst["limited"] != true {
		t.Fatalf("a login with a key must be marked as limited: %v", wst)
	}
	web.must("GET", "/api/v1/feeds", nil, nil)
	for _, c := range []*env{app, web} {
		for _, call := range [][2]string{{"POST", "/api/v1/keys"}, {"DELETE", "/api/v1/keys/" + k.ID}, {"PUT", "/api/v1/settings/redis"}, {"POST", "/api/v1/password"}} {
			var er struct{ Error struct{ Code string } }
			if code := c.call(call[0], call[1], m{"name": "noch einer", "host": "127.0.0.1", "port": 1, "old": "x", "new": "ein-anderes-passwort"}, &er); code != 403 || er.Error.Code != "password_required" {
				t.Fatalf("%s %s with a key: %d %s", call[0], call[1], code, er.Error.Code)
			}
		}
	}
	if n := len(e.file.Read().Keys); n != 1 {
		t.Fatalf("a key created a key: %d", n)
	}
	var est m
	e.must("GET", "/api/v1/state", nil, &est)
	if est["limited"] != false {
		t.Fatalf("the password login is not limited: %v", est)
	}
	e.must("DELETE", "/api/v1/keys/"+k.ID, nil, nil)
	if code := web.call("GET", "/api/v1/feeds", nil, nil); code != 401 {
		t.Fatalf("revoking a key must log out the browsers opened with it: %d", code)
	}
	if code := app.call("GET", "/api/v1/feeds", nil, nil); code != 401 {
		t.Fatalf("revoked key: %d", code)
	}
	app.bearer = "fdy_falsch"
	if code := app.call("GET", "/api/v1/feeds", nil, nil); code != 401 {
		t.Fatalf("wrong key: %d", code)
	}

	// settings never return secrets
	var settings string
	e.must("GET", "/api/v1/settings", nil, &settings)
	for _, secret := range []string{"passwordHash", "vapidPrivate", `"hash"`, `"password"`} {
		if strings.Contains(settings, secret) {
			t.Errorf("settings leak %s: %s", secret, settings)
		}
	}
	e.must("PUT", "/api/v1/settings/app", m{"images": true, "syncMinutes": 30}, nil)
	if res, _ := e.c.Get(e.ts.URL + "/"); !strings.Contains(res.Header.Get("Content-Security-Policy"), "img-src 'self' data: https:") {
		t.Error("with images on, the CSP must allow https images")
	}
	if code := e.call("PUT", "/api/v1/settings/redis", m{"host": "127.0.0.1", "port": 1}, &res); code != 200 || res["ok"] != false || res["error"] == "" {
		t.Fatalf("unreachable redis must be reported: %v", res)
	}
	if code := e.call("GET", "/api/v1/feeds", nil, nil); code != 503 {
		t.Fatalf("redis down: %d", code)
	}
}
