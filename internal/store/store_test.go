package store

import (
	"fmt"
	"net"
	"os"
	"strconv"
	"strings"
	"testing"

	"github.com/mtsonline/feedy/internal/redisx"
)

// The tests need a Redis they may empty: FEEDY_TEST_REDIS=127.0.0.1:16399 (never a real one).
func testRedis(t *testing.T) *redisx.Client {
	t.Helper()
	addr := os.Getenv("FEEDY_TEST_REDIS")
	if addr == "" {
		t.Skip("FEEDY_TEST_REDIS is not set")
	}
	host, port, _ := net.SplitHostPort(addr)
	p, _ := strconv.Atoi(port)
	rc := redisx.New(host, p, "")
	if _, err := rc.Do("FLUSHALL"); err != nil {
		t.Fatalf("test redis: %v (%s)", err, rc.LastError())
	}
	return rc
}

func arts(base string, n, off int) []*Article {
	var l []*Article
	for i := off; i < off+n; i++ {
		l = append(l, &Article{ID: fmt.Sprintf("%s:%032x", base, i), FeedID: base, Title: fmt.Sprintf("Titel %d", i), Link: fmt.Sprintf("https://example.com/%d", i),
			Description: fmt.Sprintf("Beschreibung k%d", i), Content: "<p>Inhalt äöü ß €</p>", Date: int64(1700000000 + i)})
	}
	return l
}

func open(t *testing.T, rc *redisx.Client, feeds ...string) *Store {
	t.Helper()
	s := New(rc)
	if err := s.Reload(); err != nil {
		t.Fatal(err)
	}
	for _, f := range feeds {
		if _, ok := s.Feed(f); !ok {
			if err := s.SaveFeed(Feed{ID: f, Name: "Feed " + f, URL: "https://example.com/" + f + ".xml"}); err != nil {
				t.Fatal(err)
			}
		}
	}
	return s
}

func ids(l []*Article) []string {
	out := make([]string, len(l))
	for i, a := range l {
		out[i] = a.ID
	}
	return out
}

func TestAddReloadFlagsViews(t *testing.T) {
	rc := testRedis(t)
	s := open(t, rc, "a", "b")
	la, lb := arts("a", 4, 0), arts("b", 2, 50)
	if added, err := s.Add(append(la, lb...)); err != nil || len(added) != 6 {
		t.Fatalf("add: %d %v", len(added), err)
	}
	if added, _ := s.Add(arts("a", 4, 0)); len(added) != 0 {
		t.Fatal("added twice")
	}
	yes := true
	if n, _ := s.SetFlag([]string{la[0].ID}, "archived", &yes); n != 1 {
		t.Fatal("archive")
	}
	if n, _ := s.SetFlag([]string{la[1].ID}, "marked", nil); n != 1 {
		t.Fatal("toggle marked")
	}
	if n, _ := s.SetFlag([]string{la[2].ID, lb[0].ID}, "read", &yes); n != 2 {
		t.Fatal("read")
	}
	if n, _ := s.SetFlag([]string{la[2].ID}, "read", &yes); n != 0 {
		t.Fatal("no change must be 0")
	}
	s2 := open(t, rc)
	check := func(feed, view, filter, q string, want int) {
		t.Helper()
		if got := len(s2.View(feed, view, filter, q)); got != want {
			t.Errorf("View(%s,%s,%s,%q) = %d, want %d", feed, view, filter, q, got, want)
		}
	}
	check("ALL", ViewDefault, FilterAll, "", 4)
	check("ALL", ViewArchived, FilterAll, "", 1)
	check("ALL", ViewMarked, FilterAll, "", 1)
	check("ALL", ViewDefault, FilterUnread, "", 2)
	check("ALL", ViewDefault, FilterRead, "", 2)
	check("a", ViewDefault, FilterAll, "", 2)
	check("ALL", ViewDefault, FilterAll, "titel 51", 1)
	check("ALL", ViewDefault, FilterAll, "Beschreibung k3", 1)
	v := s2.View("ALL", ViewDefault, FilterAll, "")
	for i := 1; i < len(v); i++ {
		if v[i-1].Date < v[i].Date {
			t.Fatal("not newest first")
		}
	}
	c := s2.Counts(ViewDefault)
	if c["ALL"].Total != 4 || c["ALL"].Unread != 2 || c["b"].Unread != 1 {
		t.Errorf("counts %+v %+v", c["ALL"], c["b"])
	}
	a := s2.Find(la[0].ID)
	raw, _ := rc.Do("HGET", a.Chunk, a.ID)
	if !strings.Contains(raw.(string), `"archived":"true"`) || a.Content != "<p>Inhalt äöü ß €</p>" {
		t.Errorf("flags must stay texts as in the Windows version: %v", raw)
	}
}

func TestChunksNeverCollide(t *testing.T) {
	rc := testRedis(t)
	s := open(t, rc, "a")
	s.MaxChunk = 3
	first := arts("a", 9, 0)
	_, _ = s.Add(first)
	if n, _ := s.Delete(ids(first[:3])); n != 3 {
		t.Fatal("delete")
	}
	list, _ := rc.Do("LRANGE", "feed:a:chunks", "0", "-1")
	if len(redisx.Strings(list)) != 2 {
		t.Fatalf("the empty chunk must leave the list: %v", list)
	}
	_, _ = s.Add(arts("a", 4, 100)) // the old code named the new chunk by count+1 = an existing name
	list, _ = rc.Do("LRANGE", "feed:a:chunks", "0", "-1")
	seen := map[string]bool{}
	for _, c := range redisx.Strings(list) {
		if seen[c] {
			t.Fatalf("duplicate chunk name %s in %v", c, list)
		}
		seen[c] = true
	}
	s2 := open(t, rc)
	if s2.Len() != 10 || len(s2.View("ALL", ViewDefault, FilterAll, "")) != 10 {
		t.Fatalf("every article exactly once, got %d", s2.Len())
	}
	// a duplicate left by the old bug is repaired on load
	_, _ = rc.Do("LPUSH", "feed:a:chunks", redisx.Strings(list)[0])
	s3 := open(t, rc)
	list, _ = rc.Do("LRANGE", "feed:a:chunks", "0", "-1")
	if s3.Len() != 10 || len(redisx.Strings(list)) != len(seen) {
		t.Fatalf("not repaired: %d articles, list %v", s3.Len(), list)
	}
}

func TestDeleteUndoAndForeignFields(t *testing.T) {
	rc := testRedis(t)
	s := open(t, rc, "a")
	// as written by the PowerShell version, plus a field of another program
	id := "a:0123456789abcdef0123456789abcdef"
	legacy := `{"content":"\u003cp\u003eHallo\u003c/p\u003e","date":1700000000,"link":"https://example.com/x","title":"Alt \u0026 gut","description":"","feedId":"a","id":"` + id + `","marked":"false","archived":"true","fremd":{"x":1}}`
	_, _ = rc.Do("LPUSH", "feed:a:chunks", "chunk:a:1")
	_, _ = rc.Do("HSET", "chunk:a:1", id, legacy)
	if !s.CheckStale() {
		t.Fatal("a change by another program must be noticed")
	}
	_ = s.Reload()
	a := s.Find(id)
	if a == nil || a.Title != "Alt & gut" || a.Content != "<p>Hallo</p>" || !a.Archived || a.Read {
		t.Fatalf("legacy article: %+v", a)
	}
	yes := true
	_, _ = s.SetFlag([]string{id}, "read", &yes)
	raw, _ := rc.Do("HGET", "chunk:a:1", id)
	for _, want := range []string{`"fremd":{"x":1}`, `"read":"true"`, `"date":1700000000`} {
		if !strings.Contains(raw.(string), want) {
			t.Errorf("missing %s in %s", want, raw)
		}
	}
	l := arts("a", 3, 0)
	_, _ = s.Add(l)
	if n, _ := s.Delete([]string{l[0].ID, l[1].ID, l[0].ID}); n != 2 || !s.IsDeleted(l[0].Hash()) {
		t.Fatal("delete")
	}
	if z, _ := rc.Do("ZSCORE", DeletedKey, l[0].Hash()); z == nil {
		t.Fatal("not on the deleted list")
	}
	if restored, _ := s.UndoDelete(); len(restored) != 2 {
		t.Fatal("undo")
	}
	if again, _ := s.UndoDelete(); again != nil {
		t.Fatal("nothing left to undo")
	}
	if z, _ := rc.Do("ZSCORE", DeletedKey, l[0].Hash()); z != nil || s.IsDeleted(l[0].Hash()) {
		t.Fatal("still on the deleted list")
	}
	if open(t, rc).Len() != 4 {
		t.Fatal("not all back")
	}
}

func TestStaleDetectionAndSnapshots(t *testing.T) {
	rc := testRedis(t)
	mine := open(t, rc, "a")
	l := arts("a", 50, 0)
	_, _ = mine.Add(l)
	if mine.CheckStale() {
		t.Fatal("fresh data must not be stale")
	}
	other := open(t, rc)
	yes := true
	_, _ = other.SetFlag([]string{l[0].ID}, "archived", &yes)
	if !mine.CheckStale() {
		t.Fatal("change of another Feedy not noticed")
	}
	_ = mine.Reload()
	if !mine.Find(l[0].ID).Archived || mine.CheckStale() {
		t.Fatal("change not taken over")
	}
	n1, _ := mine.fetch()
	if n1.Parsed != 0 || n1.Reused != 50 {
		t.Fatalf("unchanged articles must not be parsed again: %d parsed, %d reused", n1.Parsed, n1.Reused)
	}
	_, _ = mine.SetFlag([]string{l[1].ID}, "read", &yes)
	if mine.apply(n1) {
		t.Fatal("a snapshot older than a local write must be refused")
	}
	if !mine.Find(l[1].ID).Read {
		t.Fatal("local change lost")
	}
}

func TestRedisDownKeepsMemory(t *testing.T) {
	rc := testRedis(t)
	s := open(t, rc, "a")
	l := arts("a", 3, 0)
	_, _ = s.Add(l)
	down := redisx.New("127.0.0.1", 1, "")
	s.rc = down
	yes := true
	if _, err := s.SetFlag([]string{l[0].ID}, "read", &yes); err != ErrRedis || s.Find(l[0].ID).Read {
		t.Fatal("SetFlag must fail and change nothing")
	}
	if _, err := s.Delete([]string{l[0].ID}); err != ErrRedis || s.Len() != 3 {
		t.Fatal("Delete must fail and change nothing")
	}
	if _, err := s.Add(arts("a", 1, 99)); err != ErrRedis {
		t.Fatal("Add must fail")
	}
	if len(s.View("ALL", ViewDefault, FilterAll, "")) != 3 {
		t.Fatal("reading must still work")
	}
	if strings.Contains(down.LastError(), "geheim") || down.LastError() == "" {
		t.Fatal("LastError must describe the problem")
	}
}

func TestFeedsAndPurge(t *testing.T) {
	rc := testRedis(t)
	s := open(t, rc, "heise", "heise.sec", "orf")
	_, _ = s.Add(append(arts("heise", 2, 0), arts("orf", 2, 10)...))
	if err := s.SaveFeed(Feed{ID: "a:b", Name: "x", URL: "https://x"}); err == nil {
		t.Fatal("bad id accepted")
	}
	if err := s.DeleteFeed("heise.sec", true); err != nil || s.Len() != 4 {
		t.Fatal("a sub-feed never purges the articles of its base feed")
	}
	if err := s.DeleteFeed("orf", true); err != nil || s.Len() != 2 {
		t.Fatal("purge")
	}
	s2 := open(t, rc)
	if len(s2.Feeds()) != 1 || s2.Len() != 2 || s2.NextFeedID() != "feed01" {
		t.Fatalf("after reload: %d feeds, %d articles", len(s2.Feeds()), s2.Len())
	}
	for _, ok := range []string{"heise", "feed01", "a-b_c", "heise.security"} {
		if !ValidFeedID(ok) {
			t.Errorf("refused %s", ok)
		}
	}
	for _, bad := range []string{"", "a:b", "a(b)", ".a", "a.", "a.b.c", "a b", "ä", "ALL/x"} {
		if ValidFeedID(bad) {
			t.Errorf("accepted %q", bad)
		}
	}
}
