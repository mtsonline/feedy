package htmlx

import (
	"math/rand"
	"net/url"
	"regexp"
	"strings"
	"testing"
	"time"
)

// Hard invariant: apart from the tags the sanitizer builds itself there is no '<' in the output.
var safeTag = regexp.MustCompile(`</?(?:p|br|hr|h[2-6]|b|strong|i|em|u|s|sub|sup|small|mark|del|ins|blockquote|q|cite|pre|code|kbd|samp|abbr|time|ul|ol|li|dl|dt|dd|a|img|figure|figcaption|table|thead|tbody|tfoot|tr|th|td|caption|div|span|section|article|main|header)` +
	`(?: href="https?://[^"<>]*" target="_blank" rel="noopener noreferrer"| src="https://[^"<>]*" alt="[^"<>]*" loading="lazy" referrerpolicy="no-referrer"| (?:colspan|rowspan)="[0-9]+"| scope="[a-z]+"| lang="[A-Za-z0-9-]+")*>`)

func assertSafe(t *testing.T, out, in string) {
	t.Helper()
	if rest := safeTag.ReplaceAllString(out, ""); strings.Contains(rest, "<") {
		t.Fatalf("forbidden markup\n in:  %q\n out: %q", in, out)
	}
}

var base, _ = url.Parse("https://example.com/dir/page.html")

var vectors = []string{
	"<script>alert(1)</script>", "<SCRIPT SRC=//evil/x.js></SCRIPT>", "<scr<script>ipt>alert(1)</scr</script>ipt>",
	"<img src=x onerror=alert(1)>", `<img src="https://ok/x.png" onerror="alert(1)">`, "<img/src=x/onerror=alert(1)>",
	"<svg onload=alert(1)>", "<svg><script>alert(1)</script></svg>", `<math><mi xlink:href="javascript:alert(1)">x</mi></math>`,
	`<a href="javascript:alert(1)">x</a>`, `<a href="JaVaScRiPt:alert(1)">x</a>`, `<a href="jav&#x09;ascript:alert(1)">x</a>`,
	`<a href="&#106;avascript:alert(1)">x</a>`, `<a href=" javascript:alert(1)">x</a>`, "<a href=\"java\nscript:alert(1)\">x</a>",
	`<a href="vbscript:msgbox(1)">x</a>`, `<a href="data:text/html,<script>alert(1)</script>">x</a>`,
	`<a href="file:///C:/Windows/System32/calc.exe">x</a>`, `<a href="\\server\share\x.exe">x</a>`, `<a href="ms-msdt:/id x">x</a>`,
	`<iframe src="https://evil"></iframe>`, `<object data="x.swf"></object>`, `<embed src="x.swf">`, "<applet code=x></applet>",
	`<div style="width:expression(alert(1))">x</div>`, `<p style="background:url(javascript:alert(1))">x</p>`, "<style>body{behavior:url(x.htc)}</style>",
	"<link rel=stylesheet href=//evil/x.css>", `<meta http-equiv=refresh content="0;url=javascript:alert(1)">`, `<base href="https://evil/">`,
	`<form action="https://evil"><input name=p><button>ok</button></form>`, "<body onload=alert(1)>", "<input onfocus=alert(1) autofocus>",
	`<a title="x>" onmouseover=alert(1)>y</a>`, `<a title='x' onclick='alert(1)' href='https://ok/'>y</a>`, `<a title="x> onerror=alert(1) >z`,
	"<!--[if IE]><script>alert(1)</script><![endif]-->", "<!-- --!><script>alert(1)</script>", "<![CDATA[<script>alert(1)</script>]]>",
	`<?xml-stylesheet href="javascript:alert(1)"?>`, `<img src="https://ok/x.png" style="x" width=1 height=1>`, "<<script>alert(1)//<</script>",
	`<img src='https://ok/a.png' alt='"><script>alert(1)</script>'>`, `<a href="https://ok/" target="_top" rel=x>y</a>`, "<p>a < b und c > d</p>",
	"<script", `<a href="https://ok/`, "<", "<>", "</>", "<img src=", "<p onclick=alert(1)", "\x00<script>alert(1)</script>",
	`<table background="javascript:alert(1)"><td colspan="2" onmouseover=x>z</td></table>`, "<details open ontoggle=alert(1)>x</details>",
	"<video><source onerror=alert(1)></video>", "<audio src=x onerror=alert(1)>", "<marquee onstart=alert(1)>x</marquee>",
	`<a href="https://ok/?q="onmouseover="alert(1)">x</a>`, `<img src="https://ok/x.png"onerror="alert(1)">`, `<div lang="de" onclick="x" id="y" class="z">t</div>`,
	`<a href="https://user:pw@evil.example/">x</a>`, `<img src="http://plain.example/x.png">`, "<h1 onclick=x>Titel</h1>",
}

func TestSanitizeVectors(t *testing.T) {
	for _, images := range []bool{true, false} {
		for _, v := range vectors {
			out := Sanitize(v, base, images)
			assertSafe(t, out, v)
			if !images && strings.Contains(out, "<img") {
				t.Fatalf("image although images are off: %q", out)
			}
		}
	}
}

func TestSanitizeKeepsContent(t *testing.T) {
	out := Sanitize(`<h1 class="x">Titel</h1><p>Text mit <a href="/pfad?a=1&amp;b=2" onclick="x()">Link</a>, <strong>fett</strong> &amp; <em>kursiv</em>.</p>`+
		`<ul><li>eins</li></ul><img src="bild.png" alt="Ein &quot;Bild&quot;" width="600"><table><tr><th scope="col">K</th><td colspan="2">Z</td></tr></table><p lang="en">Hello</p>`, base, true)
	for _, want := range []string{
		"<h2>Titel</h2>", // the page has its own h1
		`<a href="https://example.com/pfad?a=1&amp;b=2" target="_blank" rel="noopener noreferrer">Link</a>`,
		"<strong>fett</strong> &amp; <em>kursiv</em>",
		`<img src="https://example.com/dir/bild.png" alt="Ein &#34;Bild&#34;" loading="lazy" referrerpolicy="no-referrer">`,
		`<th scope="col">K</th><td colspan="2">Z</td>`, `<p lang="en">Hello</p>`,
	} {
		if !strings.Contains(out, want) {
			t.Errorf("missing %q in %q", want, out)
		}
	}
	assertSafe(t, out, "content")
	if got := Sanitize("<p>vor</p><script>var x='<p>böse</p>';alert(1)</script><style>p{}</style><form><button>K</button></form><p>nach</p>", base, true); got != "<p>vor</p><p>nach</p>" {
		t.Errorf("script content left: %q", got)
	}
	if got := Sanitize(`<p>a<img src="https://ok/x.png" alt="Ein &lt;Diagramm&gt;">b</p>`, base, false); got != "<p>a<span>[Bild: Ein &lt;Diagramm&gt;]</span>b</p>" {
		t.Errorf("alt text: %q", got)
	}
	for in, want := range map[string]string{
		`<a href="javascript:alert(1)">x</a>`: "<a>x</a>", `<a href="file:///c:/x">x</a>`: "<a>x</a>",
		`<img src="data:image/png;base64,AAAA">`: "", `<img src="https://t/p.gif" width="1" height="1">`: "",
		`<a href="//evil.example/x">x</a>`: `<a href="https://evil.example/x" target="_blank" rel="noopener noreferrer">x</a>`,
	} {
		if got := Sanitize(in, base, true); got != want {
			t.Errorf("%q: got %q, want %q", in, got, want)
		}
	}
	if SafeURL("javascript:alert(1)", nil) != "" || SafeURL("relativ.html", nil) != "" {
		t.Error("unsafe address accepted without base")
	}
}

func TestSanitizeFuzzAndSpeed(t *testing.T) {
	parts := []string{"<", ">", `"`, "'", "=", "/", " ", "!--", "-->", "script", "img", "a", "p", "svg", "onerror", "onload", "href", "src", "javascript:", "alert(1)",
		"https://ok/x", "style", "iframe", `<a href="`, "<img src=", "</", "&#106;", "&lt;", "\n", "\t", "\x00", "x", "<![CDATA[", "]]>", "<?", "?>", "title", "<p>", "</p>", "data:", "//", "h1"}
	rnd := rand.New(rand.NewSource(12345))
	for i := 0; i < 20000; i++ {
		var sb strings.Builder
		for k, n := 0, 1+rnd.Intn(24); k < n; k++ {
			sb.WriteString(parts[rnd.Intn(len(parts))])
		}
		assertSafe(t, Sanitize(sb.String(), base, i%2 == 0), sb.String())
	}
	big := strings.Repeat(`<a title="x`, 50000) + strings.Repeat("<", 100000)
	start := time.Now()
	assertSafe(t, Sanitize(big, base, true), "big")
	if d := time.Since(start); d > 3*time.Second {
		t.Errorf("hostile page took %v", d)
	}
}

func FuzzSanitize(f *testing.F) {
	for _, v := range vectors {
		f.Add(v)
	}
	f.Fuzz(func(t *testing.T, in string) { assertSafe(t, Sanitize(in, base, true), in) })
}

func TestExtract(t *testing.T) {
	u := func(s string) *url.URL { x, _ := url.Parse(s); return x }
	heise := "<html><body><nav>Menü</nav><!-- RSPEAK_START --><p>Teil 1</p><!-- RSPEAK_STOP --><div>Werbung</div><!-- RSPEAK_START --><p>Teil 2</p><!-- RSPEAK_STOP --></body></html>"
	h := Sanitize(Extract(heise, u("https://www.heise.de/news/x.html")), nil, false)
	if !strings.Contains(h, "<p>Teil 1</p>") || !strings.Contains(h, "<p>Teil 2</p>") || strings.Contains(h, "Werbung") || strings.Contains(h, "--") {
		t.Errorf("heise: %q", h)
	}
	if got := Extract("<html><body><header>K</header><main><p>Haupt</p></main></body></html>", u("https://www.heise.de/x")); !strings.Contains(got, "<p>Haupt</p>") {
		t.Errorf("heise fallback: %q", got)
	}
	if got := Extract(`<html><body><div>x</div><article class="c"><p>A</p></article></body></html>`, u("https://example.com/")); got != "<p>A</p>" {
		t.Errorf("article: %q", got)
	}
	if got := Extract(`<html><body><main class="m" id="content"><p>O</p></main></body></html>`, u("https://orf.at/stories/1/")); got != "<p>O</p>" {
		t.Errorf("orf: %q", got)
	}
	if got := Extract("<html><body class=\"x\">\n<p>B</p>\n</body></html>", u("https://example.com/")); got != "\n<p>B</p>\n" {
		t.Errorf("body: %q", got)
	}
	if got := Extract("<p>RSPEAK_START x RSPEAK_STOP</p>", u("https://notheise.de.evil.example/")); !strings.Contains(got, "<p>") {
		t.Errorf("host check must be exact: %q", got)
	}
}

func TestDecode(t *testing.T) {
	latin := []byte("<meta charset=\"iso-8859-1\"><p>Gr\xf6\xdfe \x80</p>")
	if got := Decode(latin, "text/html"); !strings.Contains(got, "Größe €") {
		t.Errorf("meta charset: %q", got)
	}
	if got := Decode([]byte("Stra\xdfe"), "text/html; charset=ISO-8859-1"); got != "Straße" {
		t.Errorf("header charset: %q", got)
	}
	if got := Decode([]byte("\xef\xbb\xbfGrö\xffße"), ""); got != "Grö\uFFFDße" {
		t.Errorf("utf-8: %q", got)
	}
}
