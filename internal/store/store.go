// Package store keeps all articles in memory and writes every change through
// to Redis in one round trip. The data format is the one of the Windows
// version (chunks of at most 1000 articles, article id = feed base + ":" +
// MD5 of the link, flags as the texts "true"/"false"), so both share one Redis.
package store

import (
	"bytes"
	"encoding/json"
	"errors"
	"hash/fnv"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/mtsonline/feedy/internal/redisx"
)

// Keys in Redis.
const (
	RevKey     = "feedy:rev"
	DeletedKey = "deleted_articles"
	FeedsKey   = "feedy:feeds"
	cleanup    = "if redis.call('HLEN',KEYS[1])==0 then return redis.call('LREM',KEYS[2],0,KEYS[1]) end return 0"
	maxUndo    = 20
)

// ErrRedis means the change was not saved (memory is unchanged).
var ErrRedis = errors.New("store: redis not reachable")

// Feed is one subscribed feed. An id with a dot ("heise.security") belongs to the base feed "heise".
type Feed struct {
	ID     string `json:"id"`
	Name   string `json:"name"`
	URL    string `json:"url"`
	Notify bool   `json:"notify"`
}

var feedID = regexp.MustCompile(`^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)?$`)

// ValidFeedID tells whether id may be used as a feed id.
func ValidFeedID(id string) bool {
	return len(id) <= 64 && feedID.MatchString(id) && !strings.EqualFold(id, "ALL") // "ALL" means all feeds
}

// BaseOf is the part of a feed id before the dot.
func BaseOf(id string) string {
	if i := strings.IndexByte(id, '.'); i >= 0 {
		return id[:i]
	}
	return id
}

// Article is one stored article. Fields keeps everything from Redis, also
// fields of other programs, so nothing is lost on saving.
type Article struct {
	ID, FeedID, Title, Link, Description, Content string
	Date                                          int64
	Archived, Marked, Read                        bool
	Chunk                                         string
	rawHash                                       uint64
	Fields                                        map[string]any
}

// Hash is the MD5 part of the id.
func (a *Article) Hash() string {
	if i := strings.IndexByte(a.ID, ':'); i >= 0 {
		return a.ID[i+1:]
	}
	return a.ID
}

// Base is the feed base the article is stored under.
func (a *Article) Base() string {
	if i := strings.IndexByte(a.ID, ':'); i > 0 {
		return a.ID[:i]
	}
	return ""
}

// FeedBase is the feed the article is shown under.
func (a *Article) FeedBase() string {
	if a.FeedID != "" {
		return BaseOf(a.FeedID)
	}
	return a.Base()
}

func hashOf(s string) uint64 { h := fnv.New64a(); _, _ = h.Write([]byte(s)); return h.Sum64() }

func str(m map[string]any, k string) string {
	switch v := m[k].(type) {
	case string:
		return v
	case json.Number:
		return v.String()
	case bool:
		return strconv.FormatBool(v)
	}
	return ""
}

func flag(m map[string]any, k string) bool {
	switch v := m[k].(type) {
	case bool:
		return v
	case string:
		return strings.EqualFold(strings.TrimSpace(v), "true") || v == "1"
	case json.Number:
		return v.String() != "0"
	}
	return false
}

func num(m map[string]any, k string) int64 {
	switch v := m[k].(type) {
	case json.Number:
		if n, err := v.Int64(); err == nil {
			return n
		}
		if f, err := v.Float64(); err == nil {
			return int64(f)
		}
	case string:
		n, _ := strconv.ParseInt(strings.TrimSpace(v), 10, 64)
		return n
	}
	return 0
}

func parseArticle(id, chunk, raw string) *Article {
	d := json.NewDecoder(strings.NewReader(raw))
	d.UseNumber()
	var m map[string]any
	if err := d.Decode(&m); err != nil || m == nil {
		return nil
	}
	return &Article{ID: id, Chunk: chunk, Fields: m, rawHash: hashOf(raw),
		FeedID: str(m, "feedId"), Title: str(m, "title"), Link: str(m, "link"),
		Description: str(m, "description"), Content: str(m, "content"), Date: num(m, "date"),
		Archived: flag(m, "archived"), Marked: flag(m, "marked"), Read: flag(m, "read")}
}

func bstr(b bool) string { return strconv.FormatBool(b) }

func (a *Article) encode() string {
	if a.Fields == nil {
		a.Fields = map[string]any{}
	}
	f := a.Fields
	f["id"], f["feedId"], f["title"], f["link"] = a.ID, a.FeedID, a.Title, a.Link
	f["description"], f["content"], f["date"] = a.Description, a.Content, a.Date
	f["archived"], f["marked"], f["read"] = bstr(a.Archived), bstr(a.Marked), bstr(a.Read)
	var buf bytes.Buffer
	e := json.NewEncoder(&buf)
	e.SetEscapeHTML(false)
	_ = e.Encode(f)
	s := strings.TrimSuffix(buf.String(), "\n")
	a.rawHash = hashOf(s)
	return s
}

// View modes and read filters.
const (
	ViewDefault  = "default"
	ViewMarked   = "marked"
	ViewArchived = "archived"
	FilterAll    = "all"
	FilterUnread = "unread"
	FilterRead   = "read"
)

// Count is the number of articles of a feed in a view.
type Count struct {
	Total  int `json:"total"`
	Unread int `json:"unread"`
}

// Store is the cache. The zero value is not usable; see New.
type Store struct {
	mu          sync.Mutex
	rc          *redisx.Client
	articles    map[string]*Article
	chunks      map[string][]string // base -> chunk names, newest first
	chunkCounts map[string]int
	deleted     map[string]bool
	deletedCard int64
	feeds       map[string]Feed
	rev         int64
	stamp       int
	stale       bool
	loaded      bool
	gen         int
	undo        [][]*Article

	MaxChunk      int
	RetentionDays int
}

// New creates an empty store on a Redis connection.
func New(rc *redisx.Client) *Store {
	return &Store{rc: rc, articles: map[string]*Article{}, chunks: map[string][]string{}, chunkCounts: map[string]int{},
		deleted: map[string]bool{}, feeds: map[string]Feed{}, stale: true, MaxChunk: 1000, RetentionDays: 100}
}

func listKey(base string) string { return "feed:" + base + ":chunks" }
func seqKey(base string) string  { return "feed:" + base + ":chunkseq" }
func itoa(n int64) string        { return strconv.FormatInt(n, 10) }

func normDeleted(s string) string {
	return strings.ToLower(strings.TrimSpace(strings.ReplaceAll(s, "article:", "")))
}

// Loaded tells whether the data was read at least once.
func (s *Store) Loaded() bool { s.mu.Lock(); defer s.mu.Unlock(); return s.loaded }

// Generation counts the (re)loads from Redis.
func (s *Store) Generation() int { s.mu.Lock(); defer s.mu.Unlock(); return s.gen }

// Version changes whenever the data changes (reload or local write); it serves as ETag.
func (s *Store) Version() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return strconv.Itoa(s.gen) + "-" + strconv.Itoa(s.stamp) + "-" + itoa(s.rev)
}

// Len is the number of articles.
func (s *Store) Len() int { s.mu.Lock(); defer s.mu.Unlock(); return len(s.articles) }

type snapshot struct {
	articles       map[string]*Article
	chunks         map[string][]string
	chunkCounts    map[string]int
	deleted        map[string]bool
	deletedCard    int64
	feeds          map[string]Feed
	rev            int64
	stamp          int
	Parsed, Reused int
}

func bases(feeds map[string]Feed) []string {
	set := map[string]bool{}
	for id := range feeds {
		set[BaseOf(id)] = true
	}
	out := make([]string, 0, len(set))
	for b := range set {
		out = append(out, b)
	}
	sort.Strings(out)
	return out
}

func parseFeeds(v any) map[string]Feed {
	out := map[string]Feed{}
	arr, _ := v.([]any)
	for i := 0; i+1 < len(arr); i += 2 {
		id, _ := arr[i].(string)
		raw, _ := arr[i+1].(string)
		var f Feed
		if !ValidFeedID(id) || json.Unmarshal([]byte(raw), &f) != nil {
			continue
		}
		f.ID = id
		out[id] = f
	}
	return out
}

// fetch reads everything in three round trips. Unchanged articles are reused
// by their checksum and not parsed again. It holds the lock only briefly.
func (s *Store) fetch() (*snapshot, error) {
	s.mu.Lock()
	prev := make(map[string]*Article, len(s.articles))
	for k, v := range s.articles {
		prev[k] = v
	}
	snap := &snapshot{stamp: s.stamp, articles: map[string]*Article{}, chunks: map[string][]string{},
		chunkCounts: map[string]int{}, deleted: map[string]bool{}}
	retention := s.RetentionDays
	s.mu.Unlock()

	r0, err := s.rc.Pipeline([][]string{{"GET", RevKey}, {"TYPE", DeletedKey}, {"HGETALL", FeedsKey}})
	if err != nil {
		return nil, ErrRedis
	}
	snap.rev = redisx.Int(r0[0], 0)
	delType, _ := r0[1].(string)
	snap.feeds = parseFeeds(r0[2])
	bs := bases(snap.feeds)

	var all, repair []string
	if len(bs) > 0 {
		c1 := make([][]string, len(bs))
		for i, b := range bs {
			c1[i] = []string{"LRANGE", listKey(b), "0", "-1"}
		}
		r1, err := s.rc.Pipeline(c1)
		if err != nil {
			return nil, ErrRedis
		}
		for i, b := range bs {
			seen := map[string]bool{}
			var list []string
			dup := false
			for _, name := range redisx.Strings(r1[i]) {
				if name == "" {
					continue
				}
				if seen[name] {
					dup = true
					continue
				}
				seen[name] = true
				list = append(list, name)
			}
			snap.chunks[b] = list
			all = append(all, list...)
			if dup {
				repair = append(repair, b)
			}
		}
	}

	var c2 [][]string
	for _, ch := range all {
		c2 = append(c2, []string{"HGETALL", ch})
	}
	if delType == "zset" {
		cutoff := time.Now().AddDate(0, 0, -retention).Unix()
		c2 = append(c2, []string{"ZREMRANGEBYSCORE", DeletedKey, "0", itoa(cutoff)}, []string{"ZRANGE", DeletedKey, "0", "-1"})
	}
	var r2 []any
	if len(c2) > 0 {
		if r2, err = s.rc.Pipeline(c2); err != nil {
			return nil, ErrRedis
		}
	}
	for i, chunk := range all {
		pairs, _ := r2[i].([]any)
		n := 0
		for p := 0; p+1 < len(pairs); p += 2 {
			id, _ := pairs[p].(string)
			raw, _ := pairs[p+1].(string)
			if id == "" || raw == "" {
				continue
			}
			n++
			if old := prev[id]; old != nil && old.Chunk == chunk && old.rawHash == hashOf(raw) {
				snap.articles[id] = old
				snap.Reused++
				continue
			}
			if a := parseArticle(id, chunk, raw); a != nil {
				snap.articles[id] = a
				snap.Parsed++
			}
		}
		snap.chunkCounts[chunk] = n
	}
	if delType == "zset" {
		del := redisx.Strings(r2[len(r2)-1])
		snap.deletedCard = int64(len(del))
		for _, d := range del {
			snap.deleted[normDeleted(d)] = true
		}
	}
	// repair duplicate chunk names in a list (left by an old bug) once
	var c3 [][]string
	for _, b := range repair {
		c3 = append(c3, []string{"MULTI"}, []string{"DEL", listKey(b)}, append([]string{"RPUSH", listKey(b)}, snap.chunks[b]...), []string{"EXEC"})
	}
	if len(c3) > 0 {
		_, _ = s.rc.Pipeline(c3)
	}
	return snap, nil
}

func (s *Store) apply(n *snapshot) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	if n.stamp != s.stamp {
		return false // written locally meanwhile: the snapshot is stale
	}
	s.articles, s.chunks, s.chunkCounts, s.deleted, s.deletedCard = n.articles, n.chunks, n.chunkCounts, n.deleted, n.deletedCard
	s.feeds, s.rev, s.stale, s.loaded = n.feeds, n.rev, false, true
	s.gen++
	return true
}

// Reload reads the whole data from Redis.
func (s *Store) Reload() error {
	for i := 0; i < 3; i++ {
		n, err := s.fetch()
		if err != nil {
			return err
		}
		if s.apply(n) {
			return nil
		}
	}
	return ErrRedis
}

// CheckStale asks cheaply (one small round trip) whether somebody else changed Redis.
func (s *Store) CheckStale() bool {
	s.mu.Lock()
	if s.stale {
		s.mu.Unlock()
		return true
	}
	bs := bases(s.feeds)
	cmds := [][]string{{"GET", RevKey}, {"ZCARD", DeletedKey}, {"HLEN", FeedsKey}}
	want := []int64{s.rev, s.deletedCard, int64(len(s.feeds))}
	for _, b := range bs {
		cmds = append(cmds, []string{"LLEN", listKey(b)})
		want = append(want, int64(len(s.chunks[b])))
	}
	for ch, n := range s.chunkCounts {
		cmds = append(cmds, []string{"HLEN", ch})
		want = append(want, int64(n))
	}
	s.mu.Unlock()
	r, err := s.rc.Pipeline(cmds)
	if err != nil {
		return false // cannot tell
	}
	for i := range r {
		if _, isErr := r[i].(redisx.Error); isErr {
			continue
		}
		if redisx.Int(r[i], 0) != want[i] {
			s.mu.Lock()
			s.stale = true
			s.mu.Unlock()
			return true
		}
	}
	return false
}

// Ensure loads the data when it was never loaded, is stale or force is set.
func (s *Store) Ensure(force bool) error {
	if !s.Loaded() || force || s.CheckStale() {
		return s.Reload()
	}
	return nil
}

// exec runs write commands and bumps the shared change counter. Caller holds the lock.
func (s *Store) exec(cmds [][]string) ([]any, error) {
	cmds = append(cmds, []string{"INCR", RevKey})
	r, err := s.rc.Pipeline(cmds)
	if err != nil {
		return nil, ErrRedis
	}
	n := redisx.Int(r[len(r)-1], -1)
	if n != s.rev+1 {
		s.stale = true // somebody else wrote in between
	}
	if n >= 0 {
		s.rev = n
	}
	s.stamp++
	return r, nil
}

func chunkIndex(name string) int64 {
	n, _ := strconv.ParseInt(name[strings.LastIndexByte(name, ':')+1:], 10, 64)
	return n
}

// newChunk creates a chunk. Its name comes from a counter in Redis, so it can
// never collide with an existing chunk.
func (s *Store) newChunk(base string) (string, error) {
	var max int64
	for _, c := range s.chunks[base] {
		max = maxInt(max, chunkIndex(c))
	}
	r, err := s.rc.Do("INCR", seqKey(base))
	if err != nil {
		return "", ErrRedis
	}
	n := redisx.Int(r, 0)
	if n <= max {
		n = max + 1
		if _, err := s.rc.Do("SET", seqKey(base), itoa(n)); err != nil {
			return "", ErrRedis
		}
	}
	name := "chunk:" + base + ":" + itoa(n)
	if _, err := s.rc.Do("LPUSH", listKey(base), name); err != nil {
		return "", ErrRedis
	}
	s.chunks[base] = append([]string{name}, s.chunks[base]...)
	s.chunkCounts[name] = 0
	s.stamp++
	return name, nil
}

func maxInt(a, b int64) int64 {
	if a > b {
		return a
	}
	return b
}

// Add stores new articles and returns those that were really added.
func (s *Store) Add(items []*Article) ([]*Article, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.add(items)
}

func (s *Store) add(items []*Article) ([]*Article, error) {
	var cmds [][]string
	var pending []*Article
	tentative := map[string]int{}
	for _, a := range items {
		base := a.Base()
		if base == "" || s.articles[a.ID] != nil {
			continue
		}
		active := ""
		if l := s.chunks[base]; len(l) > 0 {
			active = l[0]
		}
		cnt, ok := tentative[active]
		if !ok {
			cnt = s.chunkCounts[active]
		}
		if active == "" || cnt >= s.MaxChunk {
			var err error
			if active, err = s.newChunk(base); err != nil {
				return nil, err
			}
			cnt = 0
		}
		a.Chunk = active
		cmds = append(cmds, []string{"HSETNX", active, a.ID, a.encode()})
		tentative[active] = cnt + 1
		pending = append(pending, a)
	}
	if len(pending) == 0 {
		return nil, nil
	}
	r, err := s.exec(cmds)
	if err != nil {
		return nil, err
	}
	var added []*Article
	for i, a := range pending {
		if redisx.Int(r[i], 0) == 1 {
			s.articles[a.ID] = a
			s.chunkCounts[a.Chunk]++
			added = append(added, a)
		} else {
			s.stale = true // existed already (added by another device)
		}
	}
	return added, nil
}

func flagPtr(a *Article, name string) *bool {
	switch name {
	case "archived":
		return &a.Archived
	case "marked":
		return &a.Marked
	case "read":
		return &a.Read
	}
	return nil
}

// SetFlag sets "archived", "marked" or "read"; value nil toggles. It returns the number of changed articles.
func (s *Store) SetFlag(ids []string, name string, value *bool) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	type undoItem struct {
		a    *Article
		old  bool
		hash uint64
	}
	var changed []undoItem
	var cmds [][]string
	for _, id := range ids {
		a := s.articles[id]
		if a == nil {
			continue
		}
		p := flagPtr(a, name)
		if p == nil {
			return 0, errors.New("store: unknown flag")
		}
		nv := !*p
		if value != nil {
			nv = *value
		}
		if nv == *p {
			continue
		}
		changed = append(changed, undoItem{a, *p, a.rawHash})
		*p = nv
		cmds = append(cmds, []string{"HSET", a.Chunk, a.ID, a.encode()})
	}
	if len(changed) == 0 {
		return 0, nil
	}
	if _, err := s.exec(cmds); err != nil {
		for _, u := range changed {
			*flagPtr(u.a, name) = u.old
			u.a.encode()
			u.a.rawHash = u.hash
		}
		return 0, err
	}
	return len(changed), nil
}

func (s *Store) baseOfChunk(chunk string) string {
	for b, l := range s.chunks {
		for _, c := range l {
			if c == chunk {
				return b
			}
		}
	}
	return ""
}

// Delete removes articles and puts them on the deleted list (so a sync does not bring them back).
func (s *Store) Delete(ids []string) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	var batch []*Article
	seen := map[string]bool{}
	for _, id := range ids {
		if a := s.articles[id]; a != nil && !seen[id] {
			seen[id] = true
			batch = append(batch, a)
		}
	}
	if len(batch) == 0 {
		return 0, nil
	}
	now := itoa(time.Now().Unix())
	var cmds [][]string
	remaining := map[string]int{}
	for _, a := range batch {
		cmds = append(cmds, []string{"HDEL", a.Chunk, a.ID}, []string{"ZADD", DeletedKey, now, a.Hash()})
		if _, ok := remaining[a.Chunk]; !ok {
			remaining[a.Chunk] = s.chunkCounts[a.Chunk]
		}
		remaining[a.Chunk]--
	}
	var emptied []string
	for ch, n := range remaining {
		if b := s.baseOfChunk(ch); n <= 0 && b != "" {
			emptied = append(emptied, ch)
			cmds = append(cmds, []string{"EVAL", cleanup, "2", ch, listKey(b)})
		}
	}
	r, err := s.exec(cmds)
	if err != nil {
		return 0, err
	}
	for i, a := range batch {
		delete(s.articles, a.ID)
		s.deleted[strings.ToLower(a.Hash())] = true
		if n, ok := r[i*2+1].(int64); ok {
			s.deletedCard += n
		}
	}
	for ch, n := range remaining {
		if n < 0 {
			n = 0
		}
		s.chunkCounts[ch] = n
	}
	for i, ch := range emptied {
		if n, ok := r[len(batch)*2+i].(int64); ok && n > 0 {
			b := s.baseOfChunk(ch)
			l := s.chunks[b][:0:0]
			for _, c := range s.chunks[b] {
				if c != ch {
					l = append(l, c)
				}
			}
			s.chunks[b] = l
			delete(s.chunkCounts, ch)
		}
	}
	s.undo = append(s.undo, batch)
	if len(s.undo) > maxUndo {
		s.undo = s.undo[1:]
	}
	return len(batch), nil
}

// UndoDelete brings back the articles of the last Delete; nil when there is nothing to undo.
// With ids it brings back exactly the Delete that removed these articles (and does nothing when
// that was undone already), so a program may safely repeat the call after a lost answer.
func (s *Store) UndoDelete(ids ...string) ([]string, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	at := len(s.undo) - 1
	if len(ids) > 0 {
		for at >= 0 {
			found := false
			for _, a := range s.undo[at] {
				found = found || a.ID == ids[0]
			}
			if found {
				break
			}
			at--
		}
	}
	if at < 0 {
		return nil, nil
	}
	batch := s.undo[at]
	cmds := make([][]string, len(batch))
	for i, a := range batch {
		cmds[i] = []string{"ZREM", DeletedKey, a.Hash()}
	}
	r, err := s.exec(cmds)
	if err != nil {
		return nil, err
	}
	restored := make([]string, len(batch))
	for i, a := range batch {
		delete(s.deleted, strings.ToLower(a.Hash()))
		if n, ok := r[i].(int64); ok {
			s.deletedCard -= n
		}
		restored[i] = a.ID
	}
	if _, err := s.add(batch); err != nil {
		return nil, err
	}
	s.undo = append(s.undo[:at:at], s.undo[at+1:]...)
	return restored, nil
}

// CanUndo tells whether a Delete can be undone.
func (s *Store) CanUndo() bool { s.mu.Lock(); defer s.mu.Unlock(); return len(s.undo) > 0 }

// ------------------------------------------------------------ feeds

// Feeds returns all feeds, sorted by name.
func (s *Store) Feeds() []Feed {
	s.mu.Lock()
	defer s.mu.Unlock()
	out := make([]Feed, 0, len(s.feeds))
	for _, f := range s.feeds {
		out = append(out, f)
	}
	sort.Slice(out, func(i, j int) bool {
		a, b := strings.ToLower(out[i].Name), strings.ToLower(out[j].Name)
		if a != b {
			return a < b
		}
		return out[i].ID < out[j].ID
	})
	return out
}

// Feed returns one feed.
func (s *Store) Feed(id string) (Feed, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	f, ok := s.feeds[id]
	return f, ok
}

// NextFeedID is the next free id of the form feed01, feed02, …
func (s *Store) NextFeedID() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.nextFeedID()
}

func (s *Store) nextFeedID() string {
	for i := 1; ; i++ {
		id := "feed" + strconv.Itoa(i)
		if i < 10 {
			id = "feed0" + strconv.Itoa(i)
		}
		if _, ok := s.feeds[id]; !ok {
			return id
		}
	}
}

// SaveFeed adds or changes a feed.
func (s *Store) SaveFeed(f Feed) error {
	if !ValidFeedID(f.ID) {
		return errors.New("store: bad feed id")
	}
	raw, _ := json.Marshal(struct {
		Name   string `json:"name"`
		URL    string `json:"url"`
		Notify bool   `json:"notify"`
	}{f.Name, f.URL, f.Notify})
	s.mu.Lock()
	defer s.mu.Unlock()
	if _, err := s.exec([][]string{{"HSET", FeedsKey, f.ID, string(raw)}}); err != nil {
		return err
	}
	s.feeds[f.ID] = f
	return nil
}

// DeleteFeed removes a feed; with purge also its stored articles (only when no other feed shares the base).
func (s *Store) DeleteFeed(id string, purge bool) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	base := BaseOf(id)
	for other := range s.feeds {
		if other != id && BaseOf(other) == base {
			purge = false
		}
	}
	cmds := [][]string{{"HDEL", FeedsKey, id}}
	if purge {
		for _, ch := range s.chunks[base] {
			cmds = append(cmds, []string{"DEL", ch})
		}
		cmds = append(cmds, []string{"DEL", listKey(base), seqKey(base)})
	}
	if _, err := s.exec(cmds); err != nil {
		return err
	}
	delete(s.feeds, id)
	if purge {
		for aid, a := range s.articles {
			if a.Base() == base {
				delete(s.articles, aid)
			}
		}
		for _, ch := range s.chunks[base] {
			delete(s.chunkCounts, ch)
		}
		delete(s.chunks, base)
	}
	return nil
}

// ------------------------------------------------------------ reading (memory only)

// Find returns a copy of an article.
func (s *Store) Find(id string) *Article {
	s.mu.Lock()
	defer s.mu.Unlock()
	if a := s.articles[id]; a != nil {
		c := *a
		return &c
	}
	return nil
}

// Has tells whether the article exists.
func (s *Store) Has(id string) bool { s.mu.Lock(); defer s.mu.Unlock(); return s.articles[id] != nil }

// IsDeleted tells whether a link hash is on the deleted list.
func (s *Store) IsDeleted(hash string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.deleted[strings.ToLower(hash)]
}

func inView(a *Article, view string) bool {
	switch view {
	case ViewArchived:
		return a.Archived
	case ViewMarked:
		return a.Marked
	}
	return !a.Archived && !a.Marked
}

// View returns copies of the articles of a view, newest first. feed "ALL" means all feeds.
func (s *Store) View(feed, view, filter, search string) []Article {
	want := BaseOf(feed)
	terms := strings.Fields(strings.ToLower(search))
	s.mu.Lock()
	out := make([]Article, 0, 64)
	for _, a := range s.articles {
		if !inView(a, view) || (filter == FilterUnread && a.Read) || (filter == FilterRead && !a.Read) {
			continue
		}
		if feed != "ALL" && a.FeedBase() != want {
			continue
		}
		ok := true
		if len(terms) > 0 {
			hay := strings.ToLower(a.Title + "\n" + a.Description)
			for _, t := range terms {
				if !strings.Contains(hay, t) {
					ok = false
					break
				}
			}
		}
		if ok {
			out = append(out, *a)
		}
	}
	s.mu.Unlock()
	sort.Slice(out, func(i, j int) bool {
		if out[i].Date != out[j].Date {
			return out[i].Date > out[j].Date
		}
		return out[i].ID < out[j].ID
	})
	return out
}

// Counts returns the counts per feed base for a view; "ALL" holds the sum.
func (s *Store) Counts(view string) map[string]*Count {
	s.mu.Lock()
	defer s.mu.Unlock()
	all := &Count{}
	out := map[string]*Count{"ALL": all}
	for _, a := range s.articles {
		if !inView(a, view) {
			continue
		}
		c := out[a.FeedBase()]
		if c == nil {
			c = &Count{}
			out[a.FeedBase()] = c
		}
		c.Total++
		all.Total++
		if !a.Read {
			c.Unread++
			all.Unread++
		}
	}
	return out
}
