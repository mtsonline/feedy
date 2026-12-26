// Package feeds fetches and parses RSS, RDF and Atom feeds and adds new
// articles to the store.
package feeds

import (
	"bytes"
	"context"
	"crypto/md5"
	"crypto/sha256"
	"encoding/hex"
	"encoding/xml"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"net/url"
	"regexp"
	"strings"
	"sync"
	"syscall"
	"time"

	"github.com/mtsonline/feedy/internal/store"
)

// MaxBody is the largest response that is read (feeds and article pages).
const MaxBody = 10 << 20

// Item is one entry of a feed.
type Item struct {
	Link, Title, Description, Content string
	Date                              int64
}

// LinkHash is the article key: MD5 of the link in lower-case hex (an id, no security function).
func LinkHash(link string) string { s := md5.Sum([]byte(link)); return hex.EncodeToString(s[:]) }

// HTTPURL parses an absolute http or https address; nil for anything else.
func HTTPURL(raw string) *url.URL {
	u, err := url.Parse(strings.TrimSpace(raw))
	if err != nil || (u.Scheme != "http" && u.Scheme != "https") || u.Hostname() == "" || u.User != nil {
		return nil
	}
	return u
}

// ------------------------------------------------------------ safe HTTP client

var cgnat = net.IPNet{IP: net.IPv4(100, 64, 0, 0), Mask: net.CIDRMask(10, 32)} // carrier-grade NAT, often internal

func publicIP(ip net.IP) bool {
	return !(cgnat.Contains(ip) || ip.IsLoopback() || ip.IsPrivate() || ip.IsLinkLocalUnicast() || ip.IsLinkLocalMulticast() ||
		ip.IsMulticast() || ip.IsUnspecified() || ip.IsInterfaceLocalMulticast())
}

// NewClient is the HTTP client for feeds and article pages. Unless
// allowPrivate is set, it refuses to connect to loopback, private and
// link-local addresses; the check runs on the resolved address at connect
// time, so a host name cannot be swapped afterwards (SSRF, DNS rebinding).
func NewClient(timeout time.Duration, allowPrivate bool) *http.Client {
	d := &net.Dialer{Timeout: 10 * time.Second}
	if !allowPrivate {
		d.Control = func(network, address string, _ syscall.RawConn) error {
			host, _, err := net.SplitHostPort(address)
			ip := net.ParseIP(host)
			if err != nil || ip == nil || !publicIP(ip) {
				return fmt.Errorf("address %s is not allowed (private network)", host)
			}
			return nil
		}
	}
	tr := &http.Transport{DialContext: d.DialContext, Proxy: nil, MaxIdleConnsPerHost: 2, IdleConnTimeout: 60 * time.Second,
		TLSHandshakeTimeout: 10 * time.Second, ResponseHeaderTimeout: timeout, MaxResponseHeaderBytes: 64 << 10}
	return &http.Client{Timeout: timeout, Transport: tr, CheckRedirect: func(req *http.Request, via []*http.Request) error {
		if len(via) >= 5 {
			return errors.New("too many redirects")
		}
		if req.URL.Scheme != "http" && req.URL.Scheme != "https" {
			return errors.New("redirect to a forbidden address")
		}
		return nil
	}}
}

const userAgent = "Mozilla/5.0 (compatible; FeedyRSSReader; +https://github.com/mtsonline/feedy)"

// Get fetches a page with the size limit; header adds request headers.
func Get(ctx context.Context, c *http.Client, u *url.URL, header map[string]string) (*http.Response, []byte, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u.String(), nil)
	if err != nil {
		return nil, nil, err
	}
	req.Header.Set("User-Agent", userAgent)
	for k, v := range header {
		req.Header.Set(k, v)
	}
	res, err := c.Do(req)
	if err != nil {
		return nil, nil, err
	}
	defer res.Body.Close()
	body, err := io.ReadAll(io.LimitReader(res.Body, MaxBody+1))
	if err != nil {
		return nil, nil, err
	}
	if len(body) > MaxBody {
		return nil, nil, errors.New("response too large")
	}
	return res, body, nil
}

// ------------------------------------------------------------ parser

// cp1252 maps the bytes 0x80–0x9F; all others equal ISO-8859-1.
var cp1252 = [32]rune{0x20AC, 0x81, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021, 0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0x8D, 0x017D, 0x8F,
	0x90, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014, 0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0x9D, 0x017E, 0x0178}

// DecodeLatin converts ISO-8859-1 or Windows-1252 bytes to UTF-8.
func DecodeLatin(b []byte, windows bool) string {
	var sb strings.Builder
	sb.Grow(len(b) + len(b)/8)
	for _, c := range b {
		if windows && c >= 0x80 && c <= 0x9F {
			sb.WriteRune(cp1252[c-0x80])
		} else {
			sb.WriteRune(rune(c))
		}
	}
	return sb.String()
}

// Charset tells how a named charset is decoded: "utf8", "latin1", "cp1252" or "".
func Charset(name string) string {
	switch strings.ToLower(strings.TrimSpace(name)) {
	case "utf-8", "utf8", "us-ascii", "ascii":
		return "utf8"
	case "iso-8859-1", "latin1", "iso8859-1", "iso-8859-15":
		return "latin1"
	case "windows-1252", "cp1252":
		return "cp1252"
	}
	return ""
}

func charsetReader(label string, in io.Reader) (io.Reader, error) {
	cs := Charset(label)
	if cs == "" {
		return nil, fmt.Errorf("unsupported charset %q", label)
	}
	if cs == "utf8" {
		return in, nil
	}
	b, err := io.ReadAll(in)
	if err != nil {
		return nil, err
	}
	return strings.NewReader(DecodeLatin(b, cs == "cp1252")), nil
}

type node struct {
	name     string
	href     *string
	text     strings.Builder
	children []*node
}

func (n *node) first(names ...string) *node {
	for _, c := range n.children {
		for _, nm := range names {
			if c.name == nm {
				return c
			}
		}
	}
	return nil
}

// Parse reads a feed. The XML decoder never loads DTDs or external entities.
// The link of an entry is found exactly as in the Windows version, because
// the article id is derived from it.
func Parse(data []byte) ([]Item, error) {
	d := xml.NewDecoder(bytes.NewReader(data))
	d.CharsetReader = charsetReader
	d.Entity = xml.HTMLEntity
	var items []Item
	var stack []*node // open elements of the current entry (stack[0] is the entry itself)
	now := time.Now().Unix()
	depth, seen := 0, false
	for {
		tok, err := d.Token()
		if err == io.EOF {
			break
		}
		if err != nil {
			return nil, err
		}
		switch t := tok.(type) {
		case xml.StartElement:
			seen = true
			if depth++; depth > 200 {
				return nil, errors.New("feed nested too deep")
			}
			if len(stack) == 0 {
				if t.Name.Local == "item" || t.Name.Local == "entry" {
					stack = append(stack, &node{name: t.Name.Local})
				}
				continue
			}
			n := &node{name: t.Name.Local}
			for _, a := range t.Attr {
				if a.Name.Local == "href" && a.Name.Space == "" {
					v := a.Value
					n.href = &v
				}
			}
			if len(stack) == 1 {
				stack[0].children = append(stack[0].children, n)
			}
			stack = append(stack, n)
		case xml.CharData:
			for i := 1; i < len(stack); i++ {
				stack[i].text.Write(t) // inner text of every open element below the entry
			}
		case xml.EndElement:
			depth--
			if len(stack) == 0 {
				continue
			}
			top := stack[len(stack)-1]
			stack = stack[:len(stack)-1]
			if len(stack) == 0 {
				if it, ok := build(top, now); ok {
					items = append(items, it)
				}
			}
		}
	}
	if !seen {
		return nil, errors.New("no XML found")
	}
	return items, nil
}

func build(n *node, now int64) (Item, bool) {
	ln := n.first("link")
	if ln == nil {
		return Item{}, false
	}
	link := strings.TrimSpace(ln.text.String())
	if ln.href != nil {
		link = *ln.href
	}
	if link == "" {
		return Item{}, false
	}
	it := Item{Link: link, Title: "Kein Titel", Date: now}
	if t := n.first("title"); t != nil {
		it.Title = t.text.String()
	}
	if d := n.first("description", "summary"); d != nil {
		it.Description = d.text.String()
	}
	it.Content = it.Description
	for _, c := range n.children {
		if (c.name == "encoded" || c.name == "content") && strings.TrimSpace(c.text.String()) != "" {
			it.Content = c.text.String()
			break
		}
	}
	if p := n.first("pubDate", "date", "updated", "published"); p != nil {
		it.Date = ParseDate(p.text.String(), now)
	}
	return it, true
}

var zoneName = regexp.MustCompile(`\s*\(?\b([A-Za-z]{1,5})\)?\s*$`)

var zones = map[string]string{"UT": "+0000", "UTC": "+0000", "GMT": "+0000", "Z": "+0000", "EST": "-0500", "EDT": "-0400",
	"CST": "-0600", "CDT": "-0500", "MST": "-0700", "MDT": "-0600", "PST": "-0800", "PDT": "-0700", "CET": "+0100", "CEST": "+0200",
	"MEZ": "+0100", "MESZ": "+0200", "WET": "+0000", "WEST": "+0100", "EET": "+0200", "EEST": "+0300", "BST": "+0100"}

var layouts = []string{time.RFC3339Nano, "2006-01-02T15:04:05", "2006-01-02 15:04:05", "2006-01-02",
	"Mon, 2 Jan 2006 15:04:05 -0700", "Mon, 2 Jan 2006 15:04 -0700", "2 Jan 2006 15:04:05 -0700", "2 Jan 2006 15:04 -0700",
	"Mon, 2 Jan 2006 15:04:05 -07:00", "2 Jan 2006 15:04:05 -07:00", "Mon, 2 Jan 06 15:04:05 -0700", "2 Jan 06 15:04:05 -0700",
	"Mon, 2 Jan 2006 15:04:05", "2 Jan 2006 15:04:05", "02.01.2006 15:04:05", "02.01.2006 15:04", "02.01.2006"}

func tryLayouts(text string) (int64, bool) {
	for _, l := range layouts {
		if t, err := time.ParseInLocation(l, text, time.Local); err == nil {
			return t.Unix(), true
		}
	}
	return 0, false
}

// ParseDate reads the usual date formats of feeds. An unreadable date never
// fails; it returns fallback. Zone names (CEST, EST …) become numeric
// offsets here, because Go would silently read unknown names as UTC.
func ParseDate(text string, fallback int64) int64 {
	text = strings.TrimSpace(text)
	if text == "" {
		return fallback
	}
	if n, ok := tryLayouts(text); ok {
		return n
	}
	if m := zoneName.FindStringSubmatchIndex(text); m != nil {
		if off, ok := zones[strings.ToUpper(text[m[2]:m[3]])]; ok {
			if n, ok := tryLayouts(text[:m[0]] + " " + off); ok {
				return n
			}
		}
	}
	return fallback
}

// ------------------------------------------------------------ synchronisation

// Result is the outcome of one synchronisation.
type Result struct {
	Skipped   bool                `json:"skipped"`
	RedisDown bool                `json:"redisDown"`
	New       int                 `json:"new"`
	OK        int                 `json:"ok"`
	Unchanged int                 `json:"unchanged"`
	Failed    int                 `json:"failed"`
	Errors    []string            `json:"errors"`
	At        int64               `json:"at"`
	Added     map[string][]string `json:"-"` // feed id -> titles of new articles (for notifications)
	AddedIDs  map[string]string   `json:"-"` // feed id -> id of its first new article
}

type feedState struct{ etag, lastModified, bodyHash string }

// Engine synchronises all feeds at the same time; unchanged feeds are
// skipped by ETag, Last-Modified or the checksum of the body.
type Engine struct {
	Client *http.Client
	Store  *store.Store

	mu      sync.Mutex
	running bool
	states  map[string]feedState
	last    Result
}

// Last is the result of the last finished run.
func (e *Engine) Last() Result { e.mu.Lock(); defer e.mu.Unlock(); return e.last }

// Running tells whether a run is in progress.
func (e *Engine) Running() bool { e.mu.Lock(); defer e.mu.Unlock(); return e.running }

type outcome struct {
	feed      store.Feed
	items     []Item
	unchanged bool
	err       string
	state     *feedState
}

func (e *Engine) fetch(ctx context.Context, f store.Feed, known feedState, has bool) (o outcome) {
	o.feed = f
	u := HTTPURL(f.URL)
	if u == nil {
		o.err = "Ungültige Adresse (nur http und https sind erlaubt)."
		return
	}
	hd := map[string]string{}
	if has && known.etag != "" {
		hd["If-None-Match"] = known.etag
	}
	if has && known.lastModified != "" {
		hd["If-Modified-Since"] = known.lastModified
	}
	res, body, err := Get(ctx, e.Client, u, hd)
	if err != nil {
		o.err = describe(err)
		return
	}
	if res.StatusCode == http.StatusNotModified {
		o.unchanged = true
		return
	}
	if res.StatusCode < 200 || res.StatusCode > 299 {
		o.err = fmt.Sprintf("HTTP %d", res.StatusCode)
		return
	}
	if len(body) == 0 {
		o.err = "Leere Antwort."
		return
	}
	sum := sha256.Sum256(body)
	st := feedState{etag: res.Header.Get("ETag"), lastModified: res.Header.Get("Last-Modified"), bodyHash: hex.EncodeToString(sum[:])}
	if has && known.bodyHash == st.bodyHash {
		o.unchanged, o.state = true, &st
		return
	}
	items, err := Parse(body)
	if err != nil {
		o.err = "Ungültiges XML: " + err.Error()
		return
	}
	o.items, o.state = items, &st
	return
}

func describe(err error) string {
	var ne net.Error
	if errors.Is(err, context.DeadlineExceeded) || (errors.As(err, &ne) && ne.Timeout()) {
		return "Zeitüberschreitung"
	}
	var ue *url.Error
	if errors.As(err, &ue) {
		return ue.Err.Error()
	}
	return err.Error()
}

// Run synchronises once. A second call during a run is skipped.
func (e *Engine) Run(ctx context.Context, force bool) Result {
	e.mu.Lock()
	if e.running {
		e.mu.Unlock()
		return Result{Skipped: true}
	}
	e.running = true
	if e.states == nil {
		e.states = map[string]feedState{}
	}
	e.mu.Unlock()
	res := Result{At: time.Now().Unix(), Added: map[string][]string{}, AddedIDs: map[string]string{}, Errors: []string{}}
	defer func() {
		e.mu.Lock()
		e.running = false
		e.last = res
		e.mu.Unlock()
	}()
	if err := e.Store.Ensure(force); err != nil {
		res.RedisDown = true
		return res
	}
	feeds := e.Store.Feeds()
	outs := make([]outcome, len(feeds))
	var wg sync.WaitGroup
	sem := make(chan struct{}, 8)
	for i, f := range feeds {
		e.mu.Lock()
		known, has := e.states[f.URL]
		e.mu.Unlock()
		wg.Add(1)
		go func() {
			defer wg.Done()
			sem <- struct{}{}
			defer func() { <-sem }()
			outs[i] = e.fetch(ctx, f, known, has)
		}()
	}
	wg.Wait()

	var fresh []*store.Article
	batch := map[string]bool{}
	for _, o := range outs {
		switch {
		case o.err != "":
			res.Failed++
			res.Errors = append(res.Errors, o.feed.ID+": "+o.err)
			slog.Warn("feed failed", "feed", o.feed.ID, "err", o.err)
			continue
		case o.unchanged:
			res.Unchanged++
			continue
		}
		res.OK++
		base := store.BaseOf(o.feed.ID)
		for _, it := range o.items {
			hash := LinkHash(it.Link)
			id := base + ":" + hash
			if e.Store.IsDeleted(hash) || e.Store.Has(id) || batch[id] {
				continue
			}
			batch[id] = true
			fresh = append(fresh, &store.Article{ID: id, FeedID: o.feed.ID, Title: it.Title, Link: it.Link,
				Description: it.Description, Content: it.Content, Date: it.Date})
		}
	}
	added, err := e.Store.Add(fresh)
	if err != nil {
		// nothing was saved: forget the markers so that nothing is lost next time
		e.mu.Lock()
		e.states = map[string]feedState{}
		e.mu.Unlock()
		res.RedisDown = true
		return res
	}
	res.New = len(added)
	for _, a := range added {
		res.Added[a.FeedID] = append(res.Added[a.FeedID], a.Title)
		if _, ok := res.AddedIDs[a.FeedID]; !ok {
			res.AddedIDs[a.FeedID] = a.ID
		}
	}
	e.mu.Lock()
	for _, o := range outs {
		if o.err == "" && o.state != nil {
			e.states[o.feed.URL] = *o.state
		}
	}
	e.mu.Unlock()
	return res
}
