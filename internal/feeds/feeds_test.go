package feeds

import (
	"context"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"strings"
	"testing"
	"time"
)

func item(link, title, date string) string {
	s := "<item><title>" + title + "</title><link>" + link + "</link><description>Kurz " + title + "</description>"
	if date != "" {
		s += "<pubDate>" + date + "</pubDate>"
	}
	return s + "</item>"
}

func rss(items ...string) []byte {
	return []byte(`<?xml version="1.0" encoding="UTF-8"?><rss version="2.0" xmlns:content="http://purl.org/rss/1.0/modules/content/"><channel><title>T</title>` + strings.Join(items, "") + "</channel></rss>")
}

func TestParseRSS(t *testing.T) {
	before := time.Now().Unix()
	items, err := Parse(rss(item("https://example.com/1", "Eins", "Wed, 11 Nov 2026 07:00:00 +0100"), item("https://example.com/2", "Zwei", "völlig kaputt"),
		item("https://example.com/3", "Drei", "Wed, 11 Nov 2026 08:00:00 CEST"), item("https://example.com/4", "Vier", ""), "<item><title>Ohne Link</title></item>"))
	if err != nil || len(items) != 4 {
		t.Fatalf("items %d, err %v", len(items), err)
	}
	want := time.Date(2026, 11, 11, 6, 0, 0, 0, time.UTC).Unix()
	if items[0].Date != want || items[2].Date != want {
		t.Errorf("dates %d %d, want %d", items[0].Date, items[2].Date, want)
	}
	if items[1].Date < before || items[3].Date < before {
		t.Error("a broken or missing date must become now, not an error")
	}
	if items[0].Description != "Kurz Eins" || items[0].Content != "Kurz Eins" {
		t.Errorf("content falls back to the description: %+v", items[0])
	}
}

func TestParseAtomAndContent(t *testing.T) {
	atom := `<?xml version="1.0"?><feed xmlns="http://www.w3.org/2005/Atom"><title>A</title><entry><title>Atom Eins</title><link href="https://example.com/a"/><link rel="self" href="https://example.com/self"/>` +
		`<summary>S</summary><content type="html">&lt;p&gt;Voll&lt;/p&gt;</content><updated>2026-11-11T06:00:00Z</updated></entry></feed>`
	items, err := Parse([]byte(atom))
	if err != nil || len(items) != 1 || items[0].Link != "https://example.com/a" || items[0].Content != "<p>Voll</p>" || items[0].Date != time.Date(2026, 11, 11, 6, 0, 0, 0, time.UTC).Unix() {
		t.Fatalf("atom: %+v %v", items, err)
	}
	enc := `<?xml version="1.0"?><rss xmlns:content="http://purl.org/rss/1.0/modules/content/" xmlns:media="http://search.yahoo.com/mrss/"><channel><item><title>T</title><link> https://example.com/c </link>` +
		`<description>kurz</description><media:content url="x.jpg"/><content:encoded><![CDATA[<p>lang</p>]]></content:encoded></item></channel></rss>`
	items, err = Parse([]byte(enc))
	if err != nil || items[0].Content != "<p>lang</p>" || items[0].Link != "https://example.com/c" {
		t.Fatalf("encoded: %+v %v", items, err)
	}
	latin := append([]byte(`<?xml version="1.0" encoding="ISO-8859-1"?><rss><channel><item><title>Gr`), 0xf6, 0xdf, 'e')
	latin = append(latin, []byte(`</title><link>https://example.com/l</link></item></channel></rss>`)...)
	items, err = Parse(latin)
	if err != nil || items[0].Title != "Größe" {
		t.Fatalf("latin1: %+v %v", items, err)
	}
	if _, err := Parse([]byte("<rss><channel><item>")); err == nil {
		t.Error("broken XML must be an error")
	}
}

func TestParseNeverResolvesEntities(t *testing.T) {
	secret := t.TempDir() + "/geheim.txt"
	_ = os.WriteFile(secret, []byte("STRENG_GEHEIM"), 0o600)
	xxe := `<?xml version="1.0"?><!DOCTYPE rss [<!ENTITY xxe SYSTEM "file://` + secret + `">]><rss><channel><item><title>&xxe;</title><link>https://example.com/x</link></item></channel></rss>`
	items, _ := Parse([]byte(xxe))
	for _, it := range items {
		if strings.Contains(it.Title+it.Description+it.Content, "STRENG_GEHEIM") {
			t.Fatal("external entity was resolved")
		}
	}
	bomb := `<?xml version="1.0"?><!DOCTYPE l [<!ENTITY a "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa">`
	prev := "a"
	for c := 'b'; c <= 'k'; c++ {
		bomb += "<!ENTITY " + string(c) + ` "` + strings.Repeat("&"+prev+";", 8) + `">`
		prev = string(c)
	}
	start := time.Now()
	_, _ = Parse([]byte(bomb + `]><rss><channel><item><title>&k;</title><link>https://example.com/b</link></item></channel></rss>`))
	if time.Since(start) > 2*time.Second {
		t.Error("entity bomb was expanded")
	}
}

func TestLinkHashAndDates(t *testing.T) {
	if LinkHash("https://example.com/a") != "cd69b81ea00cc2798797293cbc92d643" {
		t.Error("the article key must stay the MD5 of the link (same as the Windows version)")
	}
	want := time.Date(2026, 3, 5, 12, 30, 0, 0, time.UTC).Unix()
	for _, d := range []string{"Thu, 05 Mar 2026 12:30:00 GMT", "Thu, 05 Mar 2026 13:30:00 +0100", "2026-03-05T12:30:00Z", "2026-03-05T13:30:00+01:00",
		"Thu, 05 Mar 2026 07:30:00 EST", "05 Mar 2026 13:30:00 MEZ", "Thu, 05 Mar 2026 12:30:00 UT", "Thu, 5 Mar 2026 12:30:00 +0000"} {
		if got := ParseDate(d, -1); got != want {
			t.Errorf("%q: %d, want %d", d, got, want)
		}
	}
	for _, d := range []string{"Quatsch", "", "Thu, 05 Mar 2026 12:30:00 XYZ"} {
		if ParseDate(d, -1) != -1 {
			t.Errorf("%q must give the fallback", d)
		}
	}
}

func TestHTTPURL(t *testing.T) {
	for _, ok := range []string{"https://example.com/x", "http://example.com"} {
		if HTTPURL(ok) == nil {
			t.Errorf("refused %s", ok)
		}
	}
	for _, bad := range []string{"file:///etc/passwd", "javascript:alert(1)", "/etc/passwd", `C:\x.exe`, "ftp://x/y", "", "https://user:pw@example.com/", "ms-settings:"} {
		if HTTPURL(bad) != nil {
			t.Errorf("accepted %s", bad)
		}
	}
}

// The client must refuse private addresses unless they are allowed (SSRF), also after a redirect.
func TestClientRefusesPrivateAddresses(t *testing.T) {
	inner := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { _, _ = w.Write([]byte("INTERN")) }))
	defer inner.Close()
	u, _ := url.Parse(inner.URL)
	if _, _, err := Get(context.Background(), NewClient(5*time.Second, false), u, nil); err == nil || !strings.Contains(err.Error(), "not allowed") {
		t.Fatalf("loopback address was fetched: %v", err)
	}
	if _, body, err := Get(context.Background(), NewClient(5*time.Second, true), u, nil); err != nil || string(body) != "INTERN" {
		t.Fatalf("allowed client failed: %v", err)
	}
	for _, ip := range []string{"127.0.0.1", "10.0.0.1", "192.168.1.1", "172.16.0.1", "169.254.169.254", "100.64.0.1", "::1", "fd00::1", "fe80::1", "0.0.0.0", "::ffff:127.0.0.1", "::ffff:10.0.0.1", "224.0.0.1"} {
		if publicIP(net.ParseIP(ip)) {
			t.Errorf("%s counts as public", ip)
		}
	}
	for _, ip := range []string{"1.1.1.1", "93.184.216.34", "2606:4700:4700::1111"} {
		if !publicIP(net.ParseIP(ip)) {
			t.Errorf("%s counts as private", ip)
		}
	}
}
