// A small website for the browser tests: two feeds and article pages on
// 127.0.0.1:8094. At start it empties the test Redis given as argument.
package main

import (
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"strconv"
	"strings"

	"github.com/mtsonline/feedy/internal/redisx"
)

const base = "http://127.0.0.1:8094"

func item(n int, feed, title string) string {
	return fmt.Sprintf("<item><title>%s</title><link>%s/%s%d.html</link><description>Kurz zu %s</description><pubDate>Wed, 11 Nov 2026 %02d:00:00 +0100</pubDate></item>", title, base, feed, n, title, 20-n)
}

func main() {
	host, port, _ := net.SplitHostPort(os.Args[1])
	p, _ := strconv.Atoi(port)
	if _, err := redisx.New(host, p, "").Do("FLUSHALL"); err != nil {
		fmt.Fprintln(os.Stderr, "test redis:", err)
		os.Exit(1)
	}
	extra := false
	http.HandleFunc("/", func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.URL.Path == "/more": // the next sync finds one more article
			extra = true
		case r.URL.Path == "/heise.xml":
			items := item(1, "h", "Heise Eins") + item(2, "h", "Heise Zwei &lt;b&gt;fett&lt;/b&gt;") + item(3, "h", "Heise Drei") + item(4, "h", "Suchwort Vier")
			if extra {
				items += item(0, "h", "Heise Neu")
			}
			_, _ = io.WriteString(w, `<?xml version="1.0"?><rss version="2.0"><channel><title>heise</title>`+items+`</channel></rss>`)
		case r.URL.Path == "/orf.xml":
			_, _ = io.WriteString(w, `<?xml version="1.0"?><rss version="2.0"><channel><title>orf</title>`+item(1, "o", "ORF Eins")+`</channel></rss>`)
		case strings.HasSuffix(r.URL.Path, "4.html"):
			w.WriteHeader(404)
		case strings.HasSuffix(r.URL.Path, ".html"):
			w.Header().Set("Content-Type", "text/html; charset=utf-8")
			_, _ = io.WriteString(w, `<html><body><nav>Navigation der Seite</nav><article><h1>Überschrift im Artikel</h1><p>Volltext von `+r.URL.Path+`.</p>`+
				`<script>document.title='GEHACKT'</script><img src="x" onerror="document.title='GEHACKT'" alt="Ein Bild"><a href="javascript:document.title='GEHACKT'">böser Link</a> <a href="/weiter.html">guter Link</a></article></body></html>`)
		default:
			w.WriteHeader(404)
		}
	})
	if err := http.ListenAndServe("127.0.0.1:8094", nil); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
