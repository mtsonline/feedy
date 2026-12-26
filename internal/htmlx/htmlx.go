// Package htmlx cleans foreign HTML (allowlist), cuts the article out of a
// web page and loads full texts with a small cache.
package htmlx

import (
	"container/list"
	"context"
	"fmt"
	"html"
	"net/http"
	"net/url"
	"regexp"
	"strconv"
	"strings"
	"sync"

	"github.com/mtsonline/feedy/internal/feeds"
)

var allowed = set("p", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "b", "strong", "i", "em", "u", "s", "sub", "sup", "small", "mark", "del", "ins",
	"blockquote", "q", "cite", "pre", "code", "kbd", "samp", "abbr", "time", "ul", "ol", "li", "dl", "dt", "dd", "a", "img", "figure", "figcaption",
	"table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption", "div", "span", "section", "article", "main", "header")

var voidTags = set("br", "hr", "img")

// dropped together with their content
var dropWithContent = set("script", "style", "iframe", "object", "embed", "applet", "noscript", "svg", "math", "template", "head", "title", "form",
	"button", "select", "textarea", "nav", "footer", "aside", "video", "audio", "canvas", "frameset", "noframes", "dialog", "menu")

func set(names ...string) map[string]bool {
	m := make(map[string]bool, len(names))
	for _, n := range names {
		m[n] = true
	}
	return m
}

func letter(c byte) bool { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') }

// Sanitize keeps only allowed elements and attributes. Every allowed tag is
// built anew and every '<' in text is masked, so no script, event attribute,
// javascript: link or embedded object can reach the page. Headings start at
// h2 (the page has its own h1). With images false, an image becomes its alt text.
func Sanitize(in string, base *url.URL, images bool) string {
	var sb strings.Builder
	sb.Grow(len(in))
	n, i := len(in), 0
	skip, skipDepth := "", 0
	for i < n {
		lt := strings.IndexByte(in[i:], '<')
		if lt < 0 {
			if skip == "" {
				sb.WriteString(in[i:])
			}
			break
		}
		lt += i
		if skip == "" {
			sb.WriteString(in[i:lt])
		}
		i = lt
		if i+1 >= n {
			if skip == "" {
				sb.WriteString("&lt;")
			}
			break
		}
		c := in[i+1]
		if c == '!' || c == '?' { // comments, doctype, CDATA, processing instructions
			var end int
			if strings.HasPrefix(in[i:], "<!--") {
				if end = strings.Index(in[i+4:], "-->"); end >= 0 {
					end += i + 4 + 3
				}
			} else if end = strings.IndexByte(in[i+2:], '>'); end >= 0 {
				end += i + 2 + 1
			}
			if end < 0 {
				break
			}
			i = end
			continue
		}
		closing := c == '/'
		ns := i + 1
		if closing {
			ns++
		}
		if ns >= n || !letter(in[ns]) { // not a tag: the character is text
			if skip == "" {
				sb.WriteString("&lt;")
			}
			i++
			continue
		}
		p := ns
		for p < n && (letter(in[p]) || (in[p] >= '0' && in[p] <= '9') || in[p] == ':' || in[p] == '-') {
			p++
		}
		name := strings.ToLower(in[ns:p])
		end := tagEnd(in, p)
		if end < 0 {
			break // tag never closed: drop the rest
		}
		attrs := in[p:end]
		i = end + 1
		selfClosed := strings.HasSuffix(strings.TrimRight(attrs, " \t\r\n"), "/")
		if skip != "" {
			if name == skip {
				if closing {
					if skipDepth--; skipDepth <= 0 {
						skip = ""
					}
				} else if !selfClosed {
					skipDepth++
				}
			}
			continue
		}
		if dropWithContent[name] {
			if !closing && !selfClosed {
				skip, skipDepth = name, 1
			}
			continue
		}
		if !allowed[name] {
			continue // drop the tag, keep its content
		}
		if name == "h1" {
			name = "h2"
		}
		if closing {
			if !voidTags[name] {
				sb.WriteString("</" + name + ">")
			}
			continue
		}
		openTag(&sb, name, attrs, base, images)
	}
	return sb.String()
}

// tagEnd finds the '>' that ends a tag, minding quotes; with an open quote it falls back to the first '>'.
func tagEnd(s string, from int) int {
	var q byte
	for i := from; i < len(s); i++ {
		c := s[i]
		switch {
		case q != 0:
			if c == q {
				q = 0
			}
		case c == '"' || c == '\'':
			q = c
		case c == '>':
			return i
		}
	}
	if j := strings.IndexByte(s[from:], '>'); j >= 0 {
		return from + j
	}
	return -1
}

func space(c byte) bool { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f' }

func parseAttrs(s string) map[string]string {
	m := map[string]string{}
	i, n := 0, len(s)
	for i < n {
		for i < n && (space(s[i]) || s[i] == '/') {
			i++
		}
		st := i
		for i < n && !space(s[i]) && s[i] != '=' && s[i] != '/' {
			i++
		}
		if i == st {
			i++
			continue
		}
		name := strings.ToLower(s[st:i])
		for i < n && space(s[i]) {
			i++
		}
		val := ""
		if i < n && s[i] == '=' {
			i++
			for i < n && space(s[i]) {
				i++
			}
			if i < n && (s[i] == '"' || s[i] == '\'') {
				q := s[i]
				i++
				vs := i
				for i < n && s[i] != q {
					i++
				}
				val = s[vs:i]
				if i < n {
					i++
				}
			} else {
				vs := i
				for i < n && !space(s[i]) {
					i++
				}
				val = s[vs:i]
			}
		}
		if _, dup := m[name]; !dup {
			m[name] = val // as in browsers: the first one counts
		}
	}
	return m
}

var langTag = regexp.MustCompile(`^[A-Za-z0-9-]{1,16}$`)

func openTag(sb *strings.Builder, name, attrs string, base *url.URL, images bool) {
	a := parseAttrs(attrs)
	if name == "img" {
		alt := strings.TrimSpace(html.UnescapeString(a["alt"]))
		if !images {
			if alt != "" {
				sb.WriteString("<span>[Bild: " + html.EscapeString(alt) + "]</span>")
			}
			return
		}
		src := SafeURL(a["src"], base)
		if src == "" || strings.HasPrefix(src, "http://") {
			return // images only over https (no mixed content)
		}
		for _, k := range []string{"width", "height"} {
			if n, err := strconv.Atoi(strings.TrimSpace(a[k])); err == nil && n <= 2 {
				return // tracking pixel
			}
		}
		sb.WriteString(`<img src="` + html.EscapeString(src) + `" alt="` + html.EscapeString(alt) + `" loading="lazy" referrerpolicy="no-referrer">`)
		return
	}
	sb.WriteString("<" + name)
	if name == "a" {
		if href := SafeURL(a["href"], base); href != "" {
			sb.WriteString(` href="` + html.EscapeString(href) + `" target="_blank" rel="noopener noreferrer"`)
		}
	}
	if name == "td" || name == "th" {
		for _, k := range []string{"colspan", "rowspan"} {
			if n, err := strconv.Atoi(strings.TrimSpace(a[k])); err == nil && n > 0 && n <= 100 {
				sb.WriteString(" " + k + `="` + strconv.Itoa(n) + `"`)
			}
		}
		if s := strings.ToLower(strings.TrimSpace(a["scope"])); name == "th" && (s == "row" || s == "col" || s == "rowgroup" || s == "colgroup") {
			sb.WriteString(` scope="` + s + `"`)
		}
	}
	if l := strings.TrimSpace(a["lang"]); langTag.MatchString(l) {
		sb.WriteString(` lang="` + l + `"`)
	}
	sb.WriteString(">")
}

// SafeURL returns an absolute http(s) address or "". Relative addresses are
// resolved against base; every other scheme (javascript:, data:, file: …) is refused.
func SafeURL(raw string, base *url.URL) string {
	dec := html.UnescapeString(raw)
	var sb strings.Builder
	for _, r := range dec {
		if r > ' ' && r != 0x7f {
			sb.WriteRune(r)
		}
	}
	s := sb.String()
	if s == "" || len(s) > 4000 || strings.HasPrefix(s, `\`) {
		return ""
	}
	colon, slash := strings.IndexByte(s, ':'), strings.IndexAny(s, "/?#")
	if colon >= 0 && (slash < 0 || colon < slash) { // has a scheme
		low := strings.ToLower(s)
		if !strings.HasPrefix(low, "http://") && !strings.HasPrefix(low, "https://") {
			return ""
		}
	}
	u, err := url.Parse(s)
	if err != nil {
		return ""
	}
	if !u.IsAbs() {
		if base == nil {
			return ""
		}
		u = base.ResolveReference(u)
	}
	if (u.Scheme != "http" && u.Scheme != "https") || u.Hostname() == "" || u.User != nil {
		return ""
	}
	return u.String()
}

var tagStripper = regexp.MustCompile(`<[^>]*>`)

// Visible tells whether cleaned HTML still has text or an image.
func Visible(clean string) bool {
	if strings.Contains(clean, "<img ") {
		return true
	}
	return strings.TrimSpace(strings.ReplaceAll(html.UnescapeString(tagStripper.ReplaceAllString(clean, " ")), "\u00a0", " ")) != ""
}

// Text returns the plain text of cleaned HTML (for notifications and previews).
func Text(clean string) string {
	return strings.Join(strings.Fields(html.UnescapeString(tagStripper.ReplaceAllString(clean, " "))), " ")
}

// ------------------------------------------------------------ extraction

var (
	heiseMain  = regexp.MustCompile(`(?is)(<main\b.*?)</body>`)
	orfMain    = regexp.MustCompile(`(?is)<main\b[^>]*?id\s*=\s*["'](?:content|siteMain)["'][^>]*>(.*?)</main>`)
	articleTag = regexp.MustCompile(`(?is)<article\b[^>]*>(.*?)</article>`)
	mainTag    = regexp.MustCompile(`(?is)<main\b[^>]*>(.*?)</main>`)
	bodyTag    = regexp.MustCompile(`(?is)<body\b[^>]*>(.*?)</body>`)
)

func hostIs(u *url.URL, domain string) bool {
	if u == nil {
		return false
	}
	h := strings.ToLower(u.Hostname())
	return h == domain || strings.HasSuffix(h, "."+domain)
}

// Extract cuts the article out of a page (special rules for heise.de and orf.at, then article, main, body).
func Extract(raw string, u *url.URL) string {
	body := ""
	switch {
	case hostIs(u, "heise.de"):
		const start, stop = "RSPEAK_START", "RSPEAK_STOP"
		var sb strings.Builder
		for pos := 0; ; {
			s := strings.Index(raw[pos:], start)
			if s < 0 {
				break
			}
			s += pos + len(start)
			e := strings.Index(raw[s:], stop)
			if e < 0 {
				break
			}
			e += s
			// the markers sit in HTML comments: cut the rests " -->" and "<!-- "
			part := strings.TrimSpace(raw[s:e])
			part = strings.TrimSpace(strings.TrimSuffix(strings.TrimSpace(strings.TrimPrefix(part, "-->")), "<!--"))
			sb.WriteString(part + "<br>")
			pos = e + len(stop)
		}
		if body = sb.String(); body == "" {
			if m := heiseMain.FindStringSubmatch(raw); m != nil {
				body = m[1]
			}
		}
	case hostIs(u, "orf.at") || hostIs(u, "futurezone.at"):
		if m := orfMain.FindStringSubmatch(raw); m != nil {
			body = m[1]
		}
	}
	if strings.TrimSpace(body) != "" {
		return body
	}
	for _, re := range []*regexp.Regexp{articleTag, mainTag, bodyTag} {
		if m := re.FindStringSubmatch(raw); m != nil {
			return m[1]
		}
	}
	return raw
}

// ------------------------------------------------------------ loader

// Body is the cleaned content of an article.
type Body struct {
	HTML     string `json:"html"`
	FullText bool   `json:"fullText"`
	Note     string `json:"note"` // key of a hint, e.g. why only the feed content is shown
	Detail   string `json:"detail"`
}

// Loader loads full texts and remembers the last ones.
type Loader struct {
	Client *http.Client
	Images func() bool
	Cap    int

	mu    sync.Mutex
	cache map[string]*list.Element
	order *list.List
}

type entry struct {
	key  string
	body Body
}

func (l *Loader) images() bool { return l.Images != nil && l.Images() }

// Fallback builds the body from the feed's own content.
func (l *Loader) Fallback(content, description string, base *url.URL, note, detail string) Body {
	src := content
	if strings.TrimSpace(src) == "" {
		src = description
	}
	b := Body{HTML: Sanitize(src, base, l.images()), Note: note, Detail: detail}
	if !Visible(b.HTML) {
		b.HTML, b.Note = "", "note.empty"
	}
	return b
}

var metaCharset = regexp.MustCompile(`(?i)charset\s*=\s*["']?\s*([A-Za-z0-9_\-]+)`)

// Decode turns the bytes of a page into text (BOM, header, meta tag; UTF-8 otherwise).
func Decode(data []byte, contentType string) string {
	cs := ""
	if m := metaCharset.FindStringSubmatch(contentType); m != nil {
		cs = feeds.Charset(m[1])
	}
	if cs == "" {
		if m := metaCharset.FindSubmatch(data[:min(len(data), 4096)]); m != nil {
			cs = feeds.Charset(string(m[1]))
		}
	}
	if cs == "latin1" || cs == "cp1252" {
		return feeds.DecodeLatin(data, true)
	}
	return strings.ToValidUTF8(strings.TrimPrefix(string(data), "\ufeff"), "\uFFFD")
}

// Get returns the body of an article: the full text of its page, or the feed content with a note.
func (l *Loader) Get(ctx context.Context, id, link, content, description string) Body {
	key := id + "|" + strconv.FormatBool(l.images())
	l.mu.Lock()
	if l.cache == nil {
		l.cache, l.order = map[string]*list.Element{}, list.New()
	}
	if e := l.cache[key]; e != nil {
		l.order.MoveToBack(e)
		b := e.Value.(*entry).body
		l.mu.Unlock()
		return b
	}
	l.mu.Unlock()
	b := l.load(ctx, link, content, description)
	if b.FullText { // failures are not remembered
		l.mu.Lock()
		if l.cache[key] == nil {
			l.cache[key] = l.order.PushBack(&entry{key, b})
			max := l.Cap
			if max <= 0 {
				max = 100
			}
			for l.order.Len() > max {
				old := l.order.Remove(l.order.Front()).(*entry)
				delete(l.cache, old.key)
			}
		}
		l.mu.Unlock()
	}
	return b
}

func (l *Loader) load(ctx context.Context, link, content, description string) Body {
	u := feeds.HTTPURL(link)
	if u == nil {
		return l.Fallback(content, description, nil, "note.nolink", "")
	}
	res, data, err := feeds.Get(ctx, l.Client, u, nil)
	if err != nil {
		return l.Fallback(content, description, u, "note.failed", "")
	}
	if res.StatusCode < 200 || res.StatusCode > 299 {
		return l.Fallback(content, description, u, "note.failed", fmt.Sprintf("HTTP %d", res.StatusCode))
	}
	final := u
	if res.Request != nil && res.Request.URL != nil {
		final = res.Request.URL
	}
	clean := Sanitize(Extract(Decode(data, res.Header.Get("Content-Type")), u), final, l.images())
	if !Visible(clean) {
		return l.Fallback(content, description, u, "note.notext", "")
	}
	return Body{HTML: clean, FullText: true}
}
