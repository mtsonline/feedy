package feeds

import (
	"bytes"
	"encoding/xml"
	"io"
	"strings"

	"github.com/mtsonline/feedy/internal/store"
)

type opmlOutline struct {
	Type    string `xml:"type,attr"`
	Text    string `xml:"text,attr"`
	Title   string `xml:"title,attr"`
	XMLURL  string `xml:"xmlUrl,attr"`
	FeedyID string `xml:"feedyId,attr"`
}

// ExportOPML writes the feed list; feedyId keeps the ids, so the articles stay the same on import.
func ExportOPML(list []store.Feed) []byte {
	var b bytes.Buffer
	b.WriteString(xml.Header + `<opml version="2.0"><head><title>Feedy Feeds</title></head><body>` + "\n")
	e := xml.NewEncoder(&b)
	for _, f := range list {
		_ = e.EncodeElement(opmlOutline{Type: "rss", Text: f.Name, Title: f.Name, XMLURL: f.URL, FeedyID: f.ID}, xml.StartElement{Name: xml.Name{Local: "outline"}})
		b.WriteString("\n")
	}
	b.WriteString("</body></opml>\n")
	return b.Bytes()
}

// ImportResult counts what an import did.
type ImportResult struct {
	Added    int `json:"added"`
	Existing int `json:"existing"`
	Invalid  int `json:"invalid"`
}

// ImportOPML adds the feeds of an OPML file that are not there yet (by address).
func ImportOPML(data []byte, st *store.Store) (ImportResult, error) {
	var r ImportResult
	urls := map[string]bool{}
	for _, f := range st.Feeds() {
		urls[strings.ToLower(strings.TrimSpace(f.URL))] = true
	}
	d := xml.NewDecoder(bytes.NewReader(data))
	d.CharsetReader = charsetReader
	d.Entity = xml.HTMLEntity
	for {
		tok, err := d.Token()
		if err == io.EOF {
			return r, nil
		}
		if err != nil {
			return r, err
		}
		se, ok := tok.(xml.StartElement)
		if !ok || se.Name.Local != "outline" {
			continue
		}
		var o opmlOutline
		for _, a := range se.Attr {
			switch a.Name.Local {
			case "text":
				o.Text = a.Value
			case "title":
				o.Title = a.Value
			case "xmlUrl":
				o.XMLURL = a.Value
			case "feedyId":
				o.FeedyID = a.Value
			}
		}
		if o.XMLURL == "" {
			continue // a folder
		}
		u := HTTPURL(o.XMLURL)
		if u == nil {
			r.Invalid++
			continue
		}
		key := strings.ToLower(strings.TrimSpace(o.XMLURL))
		if urls[key] {
			r.Existing++
			continue
		}
		name := strings.TrimSpace(o.Title)
		if name == "" {
			name = strings.TrimSpace(o.Text)
		}
		if name == "" {
			name = u.Hostname()
		}
		id := strings.TrimSpace(o.FeedyID)
		if _, taken := st.Feed(id); !store.ValidFeedID(id) || taken {
			id = st.NextFeedID()
		}
		if err := st.SaveFeed(store.Feed{ID: id, Name: name, URL: strings.TrimSpace(o.XMLURL)}); err != nil {
			return r, err
		}
		urls[key] = true
		r.Added++
	}
}
