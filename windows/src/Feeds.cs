// Feedy RSS Reader - Feeds abrufen, parsen und synchronisieren
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;

namespace Feedy
{
    public sealed class FeedItem
    {
        public string Link;
        public string Title;
        public string Description;
        public string Content;
        public long Date;
    }

    public static class FeedParser
    {
        public static XmlReaderSettings SafeXmlSettings()
        {
            XmlReaderSettings s = new XmlReaderSettings();
            s.DtdProcessing = DtdProcessing.Ignore;   // keine DTDs, keine Entity-Bomben
            s.XmlResolver = null;                     // keine externen Zugriffe (XXE)
            s.MaxCharactersInDocument = 64L * 1024 * 1024;
            s.MaxCharactersFromEntities = 1024;
            s.IgnoreComments = true;
            s.CloseInput = true;
            return s;
        }

        private static XmlNode FirstChild(XmlNode parent, params string[] localNames)
        {
            foreach (XmlNode n in parent.ChildNodes)
            {
                if (n.NodeType != XmlNodeType.Element) continue;
                for (int i = 0; i < localNames.Length; i++)
                    if (n.LocalName == localNames[i]) return n;
            }
            return null;
        }

        private static void CollectItems(XmlNode node, List<XmlNode> result, int depth)
        {
            if (depth > 32) return;
            foreach (XmlNode n in node.ChildNodes)
            {
                if (n.NodeType != XmlNodeType.Element) continue;
                if (n.LocalName == "item" || n.LocalName == "entry") result.Add(n);
                CollectItems(n, result, depth + 1);
            }
        }

        /// <summary>Liest RSS-, RDF- und Atom-Feeds. Wirft bei ungültigem XML.</summary>
        public static List<FeedItem> Parse(byte[] data)
        {
            XmlDocument doc = new XmlDocument();
            doc.XmlResolver = null;
            using (XmlReader reader = XmlReader.Create(new MemoryStream(data), SafeXmlSettings()))
            {
                doc.Load(reader);
            }
            List<XmlNode> nodes = new List<XmlNode>();
            CollectItems(doc, nodes, 0);
            List<FeedItem> items = new List<FeedItem>(nodes.Count);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (XmlNode item in nodes)
            {
                // Wichtig: Die Link-Ermittlung bleibt exakt wie bisher, weil die Artikel-ID
                // aus dem Link berechnet wird (sonst kämen alte Artikel doppelt zurück).
                XmlNode linkNode = FirstChild(item, "link");
                string link = null;
                if (linkNode != null)
                {
                    XmlAttribute href = linkNode.Attributes != null ? linkNode.Attributes["href"] : null;
                    link = href != null ? href.Value : linkNode.InnerText.Trim();
                }
                if (string.IsNullOrEmpty(link)) continue;

                FeedItem fi = new FeedItem();
                fi.Link = link;
                XmlNode t = FirstChild(item, "title");
                fi.Title = t != null ? t.InnerText : "Kein Titel";
                XmlNode d = FirstChild(item, "description", "summary");
                fi.Description = d != null ? d.InnerText : "";
                fi.Content = fi.Description;
                foreach (XmlNode n in item.ChildNodes)
                {
                    if (n.NodeType != XmlNodeType.Element) continue;
                    if ((n.LocalName == "encoded" || n.LocalName == "content") && n.InnerText.Trim().Length > 0)
                    {
                        fi.Content = n.InnerText;
                        break;
                    }
                }
                XmlNode p = FirstChild(item, "pubDate", "date", "updated", "published");
                fi.Date = p != null ? ParseDate(p.InnerText, now) : now;
                items.Add(fi);
            }
            return items;
        }

        private static readonly Regex ZoneName = new Regex(@"\s*\(?\b([A-Za-z]{2,5})\)?\s*$", RegexOptions.CultureInvariant);
        private static readonly Dictionary<string, string> Zones = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "UT", "+0000" }, { "UTC", "+0000" }, { "GMT", "+0000" }, { "Z", "+0000" },
            { "EST", "-0500" }, { "EDT", "-0400" }, { "CST", "-0600" }, { "CDT", "-0500" },
            { "MST", "-0700" }, { "MDT", "-0600" }, { "PST", "-0800" }, { "PDT", "-0700" },
            { "CET", "+0100" }, { "CEST", "+0200" }, { "MEZ", "+0100" }, { "MESZ", "+0200" },
            { "WET", "+0000" }, { "WEST", "+0100" }, { "EET", "+0200" }, { "EEST", "+0300" }, { "BST", "+0100" }
        };

        /// <summary>
        /// Datum robust lesen. Ein unlesbares Datum führt nie zu einem Fehler,
        /// sondern liefert den Ersatzwert (aktuelle Zeit).
        /// </summary>
        public static long ParseDate(string text, long fallback)
        {
            if (string.IsNullOrEmpty(text)) return fallback;
            text = text.Trim();
            DateTimeOffset dto;
            const DateTimeStyles Styles = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal;
            try
            {
                if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, Styles, out dto)) return dto.ToUnixTimeSeconds();
                Match m = ZoneName.Match(text);
                string offset;
                if (m.Success && Zones.TryGetValue(m.Groups[1].Value, out offset))
                {
                    string replaced = text.Substring(0, m.Index) + " " + offset;
                    if (DateTimeOffset.TryParse(replaced, CultureInfo.InvariantCulture, Styles, out dto)) return dto.ToUnixTimeSeconds();
                }
                if (DateTimeOffset.TryParse(text, CultureInfo.GetCultureInfo("de-DE"), Styles, out dto)) return dto.ToUnixTimeSeconds();
            }
            catch (ArgumentException) { }
            catch (FormatException) { }
            return fallback;
        }

        [ThreadStatic]
        private static MD5 md5;

        /// <summary>Artikel-Hash wie bisher: MD5 des Links als Hex in Kleinbuchstaben (nur Kennung, keine Sicherheitsfunktion).</summary>
        public static string LinkHash(string link)
        {
            if (md5 == null) md5 = MD5.Create();
            byte[] h = md5.ComputeHash(Encoding.UTF8.GetBytes(link));
            StringBuilder sb = new StringBuilder(32);
            for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    public static class Http
    {
        public const int MaxResponseBytes = 10 * 1024 * 1024;

        public static HttpClient Create(int timeoutSeconds)
        {
            try
            {
                // TLS 1.2 erzwingen, TLS 1.3 zulassen, wo vorhanden
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)12288; } catch (Exception) { }
                ServicePointManager.DefaultConnectionLimit = 16;
            }
            catch (Exception) { }
            HttpClientHandler h = new HttpClientHandler();
            h.AllowAutoRedirect = true;
            h.MaxAutomaticRedirections = 5;
            try { h.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate; } catch (Exception) { }
            HttpClient c = new HttpClient(h);
            c.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            c.MaxResponseContentBufferSize = MaxResponseBytes;
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) FeedyRSSReader");
            return c;
        }

        public static string Describe(Exception ex)
        {
            AggregateException ae = ex as AggregateException;
            if (ae != null && ae.InnerException != null) ex = ae.InnerException;
            if (ex is TaskCanceledException || ex is OperationCanceledException) return "Zeitüberschreitung";
            while (ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }
    }

    public sealed class SyncResult
    {
        public bool Skipped;       // es lief bereits eine Synchronisierung
        public bool RedisDown;
        /// <summary>Name der Datenquelle für Meldungen: "Redis" oder "Der Feedy-Server".</summary>
        public string Backend = "Redis";
        public int NewArticles;
        public int FeedsOk;
        public int FeedsUnchanged;
        public int FeedsFailed;
        public List<string> Errors = new List<string>();

        public string Summary()
        {
            if (Skipped) return "Synchronisierung läuft bereits.";
            if (RedisDown) return Backend + " ist nicht erreichbar. Es konnte nicht synchronisiert werden.";
            string s = NewArticles == 0 ? "Keine neuen Artikel" : (NewArticles == 1 ? "1 neuer Artikel" : NewArticles.ToString(CultureInfo.InvariantCulture) + " neue Artikel");
            if (FeedsFailed > 0)
                s += ", " + FeedsFailed.ToString(CultureInfo.InvariantCulture) + (FeedsFailed == 1 ? " Feed fehlgeschlagen" : " Feeds fehlgeschlagen");
            return s + ".";
        }
    }

    /// <summary>
    /// Synchronisierung: alle Feeds werden gleichzeitig geladen (statt nacheinander),
    /// unveränderte Feeds werden über ETag/Last-Modified bzw. Prüfsumme übersprungen,
    /// neue Artikel landen in einem einzigen Redis-Rundlauf im Speicher.
    /// Die Oberfläche bleibt währenddessen bedienbar.
    /// </summary>
    public sealed class SyncEngine
    {
        private sealed class FeedState
        {
            public string ETag;
            public string LastModified;
            public string BodyHash;
        }

        private sealed class Outcome
        {
            public string FeedId;
            public string Url;
            public List<FeedItem> Items;
            public bool Unchanged;
            public string Error;
            public FeedState NewState;
        }

        private readonly HttpClient http;
        private readonly Store store;
        private readonly Config cfg;
        private readonly Dictionary<string, FeedState> states = new Dictionary<string, FeedState>(StringComparer.Ordinal);
        private bool running;
        private bool migrated;
        /// <summary>Gesetzt im API-Betrieb: dann holt der Server die Feeds.</summary>
        public ApiClient Api;

        public SyncEngine(HttpClient http, Store store, Config cfg)
        {
            this.http = http;
            this.store = store;
            this.cfg = cfg;
        }

        public bool IsRunning { get { return running; } }

        /// <summary>Bestand laden bzw. auffrischen, ohne Feeds abzurufen.</summary>
        public Task<bool> EnsureStoreAsync(bool force)
        {
            return Task.Run(delegate
            {
                if (!migrated)
                {
                    if (!store.Migrate()) return false;
                    migrated = true;
                }
                if (!store.Loaded || force || store.CheckStale()) return store.Reload();
                return true;
            });
        }

        public async Task<SyncResult> RunAsync(bool forceReload)
        {
            SyncResult result = new SyncResult();
            if (running) { result.Skipped = true; return result; }
            running = true;
            try
            {
                if (Api != null)
                {
                    result.Backend = "Der Feedy-Server";
                    // Der Server aktualisiert und antwortet mit dem Ergebnis; danach den eigenen Cache auffrischen.
                    ApiResult ar = await Task.Run(delegate { return Api.Send("POST", "/sync", new Dictionary<string, object>(), null, 120); });
                    if (!ar.Ok || ar.Json == null || Json.Bool(ar.Json, "redisDown", false)) { result.RedisDown = true; return result; }
                    result.NewArticles = (int)Json.Long(ar.Json, "new", 0);
                    result.FeedsOk = (int)Json.Long(ar.Json, "ok", 0);
                    result.FeedsUnchanged = (int)Json.Long(ar.Json, "unchanged", 0);
                    result.FeedsFailed = (int)Json.Long(ar.Json, "failed", 0);
                    object eo;
                    List<object> errs = ar.Json.TryGetValue("errors", out eo) ? eo as List<object> : null;
                    if (errs != null) foreach (object e in errs) result.Errors.Add(Convert.ToString(e, CultureInfo.InvariantCulture));
                    bool reloaded = await Task.Run(delegate { return store.Reload(); });
                    if (!reloaded) result.RedisDown = true;
                    return result;
                }
                bool ok = await EnsureStoreAsync(forceReload);
                if (!ok) { result.RedisDown = true; return result; }

                List<KeyValuePair<string, FeedDef>> feeds = new List<KeyValuePair<string, FeedDef>>(cfg.Feeds);
                Task<Outcome>[] tasks = new Task<Outcome>[feeds.Count];
                for (int i = 0; i < feeds.Count; i++) tasks[i] = FetchAsync(feeds[i].Key, feeds[i].Value.Url);
                Outcome[] outcomes = await Task.WhenAll(tasks);

                List<Article> fresh = new List<Article>();
                HashSet<string> batchIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (Outcome o in outcomes)
                {
                    if (o.Error != null)
                    {
                        result.FeedsFailed++;
                        result.Errors.Add(o.FeedId + ": " + o.Error);
                        Log.Error("Feed " + o.FeedId + " (" + o.Url + "): " + o.Error);
                        continue;
                    }
                    if (o.Unchanged) { result.FeedsUnchanged++; continue; }
                    result.FeedsOk++;
                    string baseId = Config.BaseOf(o.FeedId);
                    foreach (FeedItem fi in o.Items)
                    {
                        string hash = FeedParser.LinkHash(fi.Link);
                        if (store.IsDeletedHash(hash)) continue;
                        string id = baseId + ":" + hash;
                        if (store.Contains(id) || !batchIds.Add(id)) continue;
                        Article a = new Article();
                        a.Id = id;
                        a.FeedId = o.FeedId;
                        a.Title = fi.Title;
                        a.Link = fi.Link;
                        a.Description = fi.Description;
                        a.Content = fi.Content;
                        a.Date = fi.Date;
                        fresh.Add(a);
                    }
                }
                int added = store.AddArticles(fresh);
                if (added < 0)
                {
                    // Nichts gespeichert: Merker verwerfen, damit beim nächsten Mal nichts verloren geht.
                    states.Clear();
                    result.RedisDown = true;
                    return result;
                }
                result.NewArticles = added;
                foreach (Outcome o in outcomes)
                    if (o.Error == null && o.NewState != null) states[o.Url] = o.NewState;
                return result;
            }
            catch (Exception ex)
            {
                Log.Error("Synchronisierung: " + ex);
                result.Errors.Add(Http.Describe(ex));
                result.FeedsFailed++;
                return result;
            }
            finally
            {
                running = false;
            }
        }

        private async Task<Outcome> FetchAsync(string feedId, string url)
        {
            Outcome o = new Outcome();
            o.FeedId = feedId;
            o.Url = url ?? "";
            Uri uri = Urls.ParseHttp(url);
            if (uri == null) { o.Error = "Ungültige Adresse (nur http und https sind erlaubt)."; return o; }
            try
            {
                FeedState known;
                states.TryGetValue(o.Url, out known);
                HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, uri);
                if (known != null && known.ETag != null) req.Headers.TryAddWithoutValidation("If-None-Match", known.ETag);
                if (known != null && known.LastModified != null) req.Headers.TryAddWithoutValidation("If-Modified-Since", known.LastModified);
                using (HttpResponseMessage resp = await http.SendAsync(req).ConfigureAwait(false))
                {
                    if (resp.StatusCode == HttpStatusCode.NotModified) { o.Unchanged = true; return o; }
                    if (!resp.IsSuccessStatusCode)
                    {
                        o.Error = "HTTP " + ((int)resp.StatusCode).ToString(CultureInfo.InvariantCulture) + " " + resp.ReasonPhrase;
                        return o;
                    }
                    byte[] data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (data.Length == 0) { o.Error = "Leere Antwort."; return o; }
                    FeedState ns = new FeedState();
                    IEnumerable<string> vals;
                    if (resp.Headers.TryGetValues("ETag", out vals)) foreach (string v in vals) { ns.ETag = v; break; }
                    if (resp.Content.Headers.TryGetValues("Last-Modified", out vals)) foreach (string v in vals) { ns.LastModified = v; break; }
                    using (SHA256 sha = SHA256.Create()) ns.BodyHash = Convert.ToBase64String(sha.ComputeHash(data));
                    o.NewState = ns;
                    if (known != null && known.BodyHash == ns.BodyHash) { o.Unchanged = true; return o; }
                    o.Items = await Task.Run(delegate { return FeedParser.Parse(data); }).ConfigureAwait(false);
                    if (o.Items.Count == 0) Log.Debug("Feed " + feedId + ": keine Einträge im XML gefunden.");
                    return o;
                }
            }
            catch (Exception ex)
            {
                o.Error = Http.Describe(ex);
                o.NewState = null;
                return o;
            }
        }
    }
}
