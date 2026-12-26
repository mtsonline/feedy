// Feedy RSS Reader - HTML: Bereinigung (Allowlist), Volltext-Extraktion, Artikel-Lader mit Cache
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Feedy
{
    /// <summary>
    /// HTML-Bereinigung nach dem Allowlist-Prinzip: Nur ausdrücklich erlaubte Elemente und
    /// Attribute bleiben erhalten. Jedes erlaubte Tag wird komplett neu aufgebaut; in Textteilen
    /// wird jedes '&lt;' maskiert. Dadurch kann kein Skript, kein Event-Attribut, kein
    /// javascript:-Link und kein eingebettetes Objekt die Anzeige erreichen.
    /// </summary>
    public static class Sanitizer
    {
        private static readonly HashSet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "p", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6",
            "b", "strong", "i", "em", "u", "s", "sub", "sup", "small", "mark", "del", "ins",
            "blockquote", "q", "cite", "pre", "code", "kbd", "samp", "abbr", "time",
            "ul", "ol", "li", "dl", "dt", "dd",
            "a", "img", "figure", "figcaption",
            "table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption",
            "div", "span", "section", "article", "main", "header"
        };

        private static readonly HashSet<string> VoidTags = new HashSet<string>(StringComparer.Ordinal) { "br", "hr", "img" };

        /// <summary>Elemente, die samt Inhalt entfernt werden.</summary>
        private static readonly HashSet<string> DropWithContent = new HashSet<string>(StringComparer.Ordinal)
        {
            "script", "style", "iframe", "object", "embed", "applet", "noscript", "svg", "math", "template",
            "head", "title", "form", "button", "select", "textarea", "nav", "footer", "aside",
            "video", "audio", "canvas", "frameset", "noframes", "dialog", "menu"
        };

        /// <summary>
        /// Bilder aus dem Netz nachladen? Standard: nein. Stattdessen erscheint der Alternativtext.
        /// Das ist schneller, verhindert Zählpixel und verkleinert die Angriffsfläche.
        /// </summary>
        public static bool AllowImages = false;

        public static string Sanitize(string html, Uri baseUri)
        {
            if (string.IsNullOrEmpty(html)) return "";
            StringBuilder sb = new StringBuilder(html.Length);
            int n = html.Length;
            int i = 0;
            string skipName = null; // aktuell wird der Inhalt dieses Elements verworfen
            int skipDepth = 0;
            while (i < n)
            {
                int lt = html.IndexOf('<', i);
                if (lt < 0) { if (skipName == null) AppendText(sb, html, i, n - i); break; }
                if (lt > i && skipName == null) AppendText(sb, html, i, lt - i);
                i = lt;
                if (i + 1 >= n) { if (skipName == null) sb.Append("&lt;"); break; }
                char c = html[i + 1];

                // Kommentare, DOCTYPE, CDATA, Verarbeitungsanweisungen: komplett verwerfen
                if (c == '!' || c == '?')
                {
                    int end;
                    if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
                    {
                        end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                        i = end < 0 ? n : end + 3;
                    }
                    else
                    {
                        end = html.IndexOf('>', i + 2);
                        i = end < 0 ? n : end + 1;
                    }
                    continue;
                }

                bool closing = c == '/';
                int nameStart = closing ? i + 2 : i + 1;
                if (nameStart >= n || !IsAsciiLetter(html[nameStart]))
                {
                    // kein Tag - das Zeichen ist Text
                    if (skipName == null) sb.Append("&lt;");
                    i++;
                    continue;
                }
                int p = nameStart;
                while (p < n && (IsAsciiLetter(html[p]) || (html[p] >= '0' && html[p] <= '9') || html[p] == ':' || html[p] == '-')) p++;
                string name = html.Substring(nameStart, p - nameStart).ToLowerInvariant();
                int tagEnd = FindTagEnd(html, p);
                if (tagEnd < 0)
                {
                    // nie geschlossenes Tag: Rest verwerfen (sicherste Variante)
                    break;
                }
                string attrs = html.Substring(p, tagEnd - p);
                i = tagEnd + 1;

                if (skipName != null)
                {
                    if (name == skipName)
                    {
                        if (closing) { skipDepth--; if (skipDepth <= 0) skipName = null; }
                        else if (!attrs.TrimEnd().EndsWith("/", StringComparison.Ordinal)) skipDepth++;
                    }
                    continue;
                }
                if (DropWithContent.Contains(name))
                {
                    if (!closing && !attrs.TrimEnd().EndsWith("/", StringComparison.Ordinal)) { skipName = name; skipDepth = 1; }
                    continue;
                }
                if (!Allowed.Contains(name)) continue; // Tag weglassen, Inhalt behalten
                if (closing)
                {
                    if (!VoidTags.Contains(name)) sb.Append("</").Append(name).Append('>');
                    continue;
                }
                AppendOpenTag(sb, name, attrs, baseUri);
            }
            return sb.ToString();
        }

        private static bool IsAsciiLetter(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }

        private static void AppendText(StringBuilder sb, string s, int start, int len)
        {
            // Text bleibt wie er ist (inkl. Entities); nur '<' kann hier nicht vorkommen.
            sb.Append(s, start, len);
        }

        /// <summary>Ende des Tags suchen, Anführungszeichen beachten. Fällt bei offenem Zitat auf das erste '>' zurück.</summary>
        private static int FindTagEnd(string s, int from)
        {
            char quote = '\0';
            for (int i = from; i < s.Length; i++)
            {
                char c = s[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c == '"' || c == '\'') { quote = c; continue; }
                if (c == '>') return i;
            }
            return s.IndexOf('>', from);
        }

        private static void AppendOpenTag(StringBuilder sb, string name, string attrs, Uri baseUri)
        {
            Dictionary<string, string> a = ParseAttributes(attrs);
            string v;
            if (name == "img")
            {
                if (!AllowImages)
                {
                    string altText = a.TryGetValue("alt", out v) ? WebUtility.HtmlDecode(v).Trim() : "";
                    if (altText.Length > 0) sb.Append("<span>[Bild: ").Append(Enc(altText)).Append("]</span>");
                    return;
                }
                if (!a.TryGetValue("src", out v)) return;
                string src = SafeUrl(v, baseUri);
                if (src == null) return;
                // Zählpixel weglassen
                int w, h;
                if (a.TryGetValue("width", out v) && int.TryParse(v.Trim(), out w) && w <= 2) return;
                if (a.TryGetValue("height", out v) && int.TryParse(v.Trim(), out h) && h <= 2) return;
                sb.Append("<img src=\"").Append(Enc(src)).Append("\" alt=\"");
                if (a.TryGetValue("alt", out v)) sb.Append(Enc(WebUtility.HtmlDecode(v)));
                sb.Append("\">");
                return;
            }
            sb.Append('<').Append(name);
            if (name == "a" && a.TryGetValue("href", out v))
            {
                string href = SafeUrl(v, baseUri);
                if (href != null) sb.Append(" href=\"").Append(Enc(href)).Append('"');
            }
            if (name == "td" || name == "th")
            {
                AppendNumber(sb, a, "colspan");
                AppendNumber(sb, a, "rowspan");
                if (name == "th" && a.TryGetValue("scope", out v))
                {
                    v = v.Trim().ToLowerInvariant();
                    if (v == "row" || v == "col" || v == "rowgroup" || v == "colgroup") sb.Append(" scope=\"").Append(v).Append('"');
                }
            }
            if (a.TryGetValue("lang", out v))
            {
                v = v.Trim();
                if (v.Length > 0 && v.Length <= 16 && IsLangTag(v)) sb.Append(" lang=\"").Append(v).Append('"');
            }
            sb.Append('>');
        }

        private static bool IsLangTag(string v)
        {
            foreach (char c in v) if (!(IsAsciiLetter(c) || (c >= '0' && c <= '9') || c == '-')) return false;
            return true;
        }

        private static void AppendNumber(StringBuilder sb, Dictionary<string, string> a, string key)
        {
            string v; int n;
            if (a.TryGetValue(key, out v) && int.TryParse(v.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out n) && n > 0 && n <= 100)
                sb.Append(' ').Append(key).Append("=\"").Append(n.ToString(CultureInfo.InvariantCulture)).Append('"');
        }

        private static string Enc(string s) { return WebUtility.HtmlEncode(s); }

        /// <summary>Nur http/https; relative Adressen werden gegen die Artikeladresse aufgelöst.</summary>
        public static string SafeUrl(string raw, Uri baseUri)
        {
            if (raw == null) return null;
            string decoded = WebUtility.HtmlDecode(raw);
            StringBuilder clean = new StringBuilder(decoded.Length);
            foreach (char c in decoded) if (c > ' ' && c != '\u007f') clean.Append(c);
            string s = clean.ToString();
            if (s.Length == 0 || s.Length > 4000) return null;
            Uri u;
            if (!Uri.TryCreate(s, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https"))
            {
                // Absolute Adressen mit anderem Schema (javascript:, data:, file:, vbscript: ...) strikt ablehnen
                int colon = s.IndexOf(':');
                int slash = s.IndexOfAny(new char[] { '/', '?', '#' });
                if (colon >= 0 && (slash < 0 || colon < slash)) return null;
                if (s.StartsWith("\\", StringComparison.Ordinal)) return null;
                if (baseUri == null) return null;
                if (!Uri.TryCreate(baseUri, s, out u)) return null;
            }
            if (u.Scheme != "http" && u.Scheme != "https") return null;
            return u.AbsoluteUri;
        }

        private static Dictionary<string, string> ParseAttributes(string s)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.Ordinal);
            int i = 0, n = s.Length;
            while (i < n)
            {
                while (i < n && (char.IsWhiteSpace(s[i]) || s[i] == '/')) i++;
                if (i >= n) break;
                int ns = i;
                while (i < n && !char.IsWhiteSpace(s[i]) && s[i] != '=' && s[i] != '/') i++;
                if (i == ns) { i++; continue; }
                string name = s.Substring(ns, i - ns).ToLowerInvariant();
                while (i < n && char.IsWhiteSpace(s[i])) i++;
                string value = "";
                if (i < n && s[i] == '=')
                {
                    i++;
                    while (i < n && char.IsWhiteSpace(s[i])) i++;
                    if (i < n && (s[i] == '"' || s[i] == '\''))
                    {
                        char q = s[i++];
                        int vs = i;
                        while (i < n && s[i] != q) i++;
                        value = s.Substring(vs, i - vs);
                        if (i < n) i++;
                    }
                    else
                    {
                        int vs = i;
                        while (i < n && !char.IsWhiteSpace(s[i])) i++;
                        value = s.Substring(vs, i - vs);
                    }
                }
                if (!d.ContainsKey(name)) d[name] = value; // wie im Browser: erstes Vorkommen gilt
            }
            return d;
        }

        private static readonly Regex TagStripper = new Regex("<[^>]*>", RegexOptions.CultureInvariant);

        /// <summary>Prüft, ob nach dem Entfernen aller Tags noch sichtbarer Text oder ein Bild übrig ist.</summary>
        public static bool HasVisibleContent(string sanitized)
        {
            if (string.IsNullOrEmpty(sanitized)) return false;
            if (sanitized.IndexOf("<img ", StringComparison.Ordinal) >= 0) return true;
            string text = WebUtility.HtmlDecode(TagStripper.Replace(sanitized, " "));
            foreach (char c in text) if (!char.IsWhiteSpace(c) && c != '\u00a0') return true;
            return false;
        }
    }

    /// <summary>Schneidet aus einer Webseite den eigentlichen Artikel heraus.</summary>
    public static class Extractor
    {
        private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex HeiseMain = new Regex(@"(<main\b[\s\S]*?)</body>", Opt);
        private static readonly Regex OrfMain = new Regex(@"<main\b[^>]*?id\s*=\s*[""'](?:content|siteMain)[""'][^>]*>([\s\S]*?)</main>", Opt);
        private static readonly Regex ArticleTag = new Regex(@"<article\b[^>]*>([\s\S]*?)</article>", Opt);
        private static readonly Regex MainTag = new Regex(@"<main\b[^>]*>([\s\S]*?)</main>", Opt);
        private static readonly Regex BodyTag = new Regex(@"<body\b[^>]*>([\s\S]*?)</body>", Opt);

        private static bool HostIs(Uri uri, string domain)
        {
            if (uri == null) return false;
            string h = uri.Host.ToLowerInvariant();
            return h == domain || h.EndsWith("." + domain, StringComparison.Ordinal);
        }

        public static string Extract(string rawHtml, Uri uri)
        {
            if (string.IsNullOrEmpty(rawHtml)) return "";
            string body = "";
            if (HostIs(uri, "heise.de"))
            {
                const string Start = "RSPEAK_START";
                const string Stop = "RSPEAK_STOP";
                StringBuilder sb = new StringBuilder();
                int pos = 0;
                while (true)
                {
                    int s = rawHtml.IndexOf(Start, pos, StringComparison.Ordinal);
                    if (s < 0) break;
                    s += Start.Length;
                    int e = rawHtml.IndexOf(Stop, s, StringComparison.Ordinal);
                    if (e < 0) break;
                    sb.Append(CloseDanglingComment(rawHtml.Substring(s, e - s))).Append("<br>");
                    pos = e + Stop.Length;
                }
                body = sb.ToString();
                if (body.Length == 0)
                {
                    Match m = HeiseMain.Match(rawHtml);
                    if (m.Success) body = m.Groups[1].Value;
                }
            }
            else if (HostIs(uri, "orf.at") || HostIs(uri, "futurezone.at"))
            {
                Match m = OrfMain.Match(rawHtml);
                if (m.Success) body = m.Groups[1].Value;
            }
            if (body.Trim().Length == 0)
            {
                Match m = ArticleTag.Match(rawHtml);
                if (!m.Success) m = MainTag.Match(rawHtml);
                if (!m.Success) m = BodyTag.Match(rawHtml);
                body = m.Success ? m.Groups[1].Value : rawHtml;
            }
            return body;
        }

        /// <summary>
        /// Die Heise-Marken stehen in HTML-Kommentaren ("&lt;!-- RSPEAK_START --&gt;").
        /// Der Ausschnitt beginnt daher mit dem Rest " --&gt;" und endet mit "&lt;!-- ". Beides entfernen.
        /// </summary>
        private static string CloseDanglingComment(string part)
        {
            string t = part.TrimStart();
            if (t.StartsWith("-->", StringComparison.Ordinal)) t = t.Substring(3);
            string e = t.TrimEnd();
            if (e.EndsWith("<!--", StringComparison.Ordinal)) e = e.Substring(0, e.Length - 4);
            return e.Trim();
        }
    }

    public sealed class LoadedBody
    {
        /// <summary>Bereits bereinigtes HTML.</summary>
        public string Html;
        public bool FullText;
        /// <summary>Hinweis für die Anzeige, z. B. warum nur der Feed-Inhalt gezeigt wird.</summary>
        public string Note;
    }

    /// <summary>
    /// Lädt den Volltext eines Artikels im Hintergrund und merkt sich das Ergebnis.
    /// Wird der Artikel schon beim Auswählen vorgeladen, öffnet er sich ohne Wartezeit.
    /// </summary>
    public sealed class ArticleLoader
    {
        private readonly HttpClient http;
        private readonly Dictionary<string, Task<LoadedBody>> cache = new Dictionary<string, Task<LoadedBody>>(StringComparer.Ordinal);
        private readonly LinkedList<string> order = new LinkedList<string>();
        public int Capacity = 60;

        public ArticleLoader(HttpClient http) { this.http = http; }

        public bool IsCached(string id)
        {
            lock (cache)
            {
                Task<LoadedBody> t;
                return cache.TryGetValue(id, out t) && t.Status == TaskStatus.RanToCompletion && t.Result.FullText;
            }
        }

        public void Forget(string id)
        {
            lock (cache) { if (cache.Remove(id)) order.Remove(id); }
        }

        public Task<LoadedBody> GetAsync(Article a)
        {
            lock (cache)
            {
                Task<LoadedBody> t;
                if (cache.TryGetValue(a.Id, out t))
                {
                    bool failed = t.IsFaulted || t.IsCanceled || (t.Status == TaskStatus.RanToCompletion && !t.Result.FullText);
                    if (!failed)
                    {
                        order.Remove(a.Id);
                        order.AddLast(a.Id);
                        return t;
                    }
                    cache.Remove(a.Id);
                    order.Remove(a.Id);
                }
                t = Api != null ? LoadRemoteAsync(a.Id, a.Link, a.Description) : LoadAsync(a.Link, a.Content, a.Description);
                cache[a.Id] = t;
                order.AddLast(a.Id);
                while (order.Count > Capacity)
                {
                    cache.Remove(order.First.Value);
                    order.RemoveFirst();
                }
                return t;
            }
        }

        public static LoadedBody Fallback(string content, string description, Uri baseUri, string reason)
        {
            LoadedBody b = new LoadedBody();
            string src = !string.IsNullOrEmpty(content) ? content : description;
            b.Html = Sanitizer.Sanitize(src ?? "", baseUri);
            if (!Sanitizer.HasVisibleContent(b.Html)) b.Html = "<p lang=\"de\">Kein Inhalt verfügbar.</p>";
            b.Note = reason;
            return b;
        }

        /// <summary>Gesetzt im API-Betrieb: dann lädt und bereinigt der Server den Volltext.</summary>
        public ApiClient Api;

        private async Task<LoadedBody> LoadRemoteAsync(string id, string link, string description)
        {
            Uri uri = Urls.ParseHttp(link);
            ApiClient api = Api;
            ApiResult r = await Task.Run(delegate { return api.Send("GET", "/articles/" + Uri.EscapeDataString(id), null, null, 40); }).ConfigureAwait(false);
            object o;
            Dictionary<string, object> body = r.Ok && r.Json != null && r.Json.TryGetValue("body", out o) ? o as Dictionary<string, object> : null;
            if (body == null)
                return Fallback("", description, uri, "Der Artikel konnte nicht vom Feedy-Server geladen werden. Angezeigt wird die Beschreibung aus dem Feed.");
            LoadedBody b = new LoadedBody();
            // Auch dem eigenen Server wird nicht blind vertraut: das HTML läuft noch einmal durch die Bereinigung.
            b.Html = Sanitizer.Sanitize(Json.Str(body, "html"), uri);
            b.FullText = Json.Bool(body, "fullText", false);
            string detail = Json.Str(body, "detail");
            switch (Json.Str(body, "note"))
            {
                case "note.failed": b.Note = "Der Volltext konnte nicht geladen werden" + (detail.Length > 0 ? " (" + detail + ")" : "") + ". Angezeigt wird der Inhalt aus dem Feed."; break;
                case "note.nolink": b.Note = "Der Artikel hat keine gültige Webadresse. Angezeigt wird der Inhalt aus dem Feed."; break;
                case "note.notext": b.Note = "Aus der Webseite konnte kein Text gelesen werden. Angezeigt wird der Inhalt aus dem Feed."; break;
            }
            if (!Sanitizer.HasVisibleContent(b.Html)) b.Html = "<p lang=\"de\">Kein Inhalt verfügbar.</p>";
            return b;
        }

        private async Task<LoadedBody> LoadAsync(string link, string content, string description)
        {
            Uri uri = Urls.ParseHttp(link);
            if (uri == null)
                return Fallback(content, description, null, "Der Artikel hat keine gültige Webadresse. Angezeigt wird der Inhalt aus dem Feed.");
            try
            {
                using (HttpResponseMessage resp = await http.GetAsync(uri).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                        return Fallback(content, description, uri, "Der Volltext konnte nicht geladen werden (HTTP "
                            + ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture) + "). Angezeigt wird der Inhalt aus dem Feed.");
                    byte[] data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    string charset = resp.Content.Headers.ContentType != null ? resp.Content.Headers.ContentType.CharSet : null;
                    Uri finalUri = resp.RequestMessage != null && resp.RequestMessage.RequestUri != null ? resp.RequestMessage.RequestUri : uri;
                    string html = Decode(data, charset);
                    string clean = await Task.Run(delegate { return Sanitizer.Sanitize(Extractor.Extract(html, uri), finalUri); }).ConfigureAwait(false);
                    if (!Sanitizer.HasVisibleContent(clean))
                        return Fallback(content, description, uri, "Aus der Webseite konnte kein Text gelesen werden. Angezeigt wird der Inhalt aus dem Feed.");
                    LoadedBody b = new LoadedBody();
                    b.Html = clean;
                    b.FullText = true;
                    return b;
                }
            }
            catch (Exception ex)
            {
                return Fallback(content, description, uri, "Der Volltext konnte nicht geladen werden (" + Http.Describe(ex) + "). Angezeigt wird der Inhalt aus dem Feed.");
            }
        }

        private static readonly Regex MetaCharset = new Regex(@"charset\s*=\s*[""']?\s*([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string Decode(byte[] data, string headerCharset)
        {
            Encoding enc = null;
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) enc = Encoding.UTF8;
            if (enc == null) enc = TryEncoding(headerCharset);
            if (enc == null)
            {
                string head = Encoding.ASCII.GetString(data, 0, Math.Min(data.Length, 4096));
                Match m = MetaCharset.Match(head);
                if (m.Success) enc = TryEncoding(m.Groups[1].Value);
            }
            return (enc ?? Encoding.UTF8).GetString(data);
        }

        private static Encoding TryEncoding(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try { return Encoding.GetEncoding(name.Trim().Trim('"', '\'')); }
            catch (Exception) { return null; }
        }
    }

    public static class PageBuilder
    {
        /// <summary>
        /// Baut die Anzeigeseite. Titel und Link werden maskiert. Es werden keine Farben gesetzt,
        /// damit Windows-Kontrastdesigns greifen. Nur die eigenen (deutschen) Bedientexte tragen
        /// lang="de", damit Screenreader fremdsprachige Artikel nicht falsch aussprechen.
        /// </summary>
        public static string Build(string title, string link, LoadedBody body)
        {
            StringBuilder sb = new StringBuilder(body.Html.Length + 1024);
            sb.Append("<!DOCTYPE html>\r\n<html><head><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\">");
            sb.Append("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=utf-8\">");
            sb.Append("<title>").Append(WebUtility.HtmlEncode(title)).Append("</title>");
            sb.Append("<style>body{font-family:'Segoe UI',sans-serif;font-size:100%;line-height:1.6;margin:1.5em;max-width:50em}");
            sb.Append("img{max-width:100%;height:auto}pre{white-space:pre-wrap}table{border-collapse:collapse}td,th{border:1px solid;padding:.3em}</style>");
            sb.Append("</head><body>");
            sb.Append("<h1>").Append(WebUtility.HtmlEncode(title)).Append("</h1>");
            Uri u = Urls.ParseHttp(link);
            if (u != null)
                sb.Append("<p lang=\"de\"><a href=\"").Append(WebUtility.HtmlEncode(u.AbsoluteUri)).Append("\">Original-Beitrag im Browser öffnen</a></p>");
            if (!string.IsNullOrEmpty(body.Note))
                sb.Append("<p lang=\"de\"><em>").Append(WebUtility.HtmlEncode(body.Note)).Append("</em></p>");
            sb.Append("<hr><div>").Append(body.Html).Append("</div></body></html>");
            return sb.ToString();
        }
    }
}
