// Feedy RSS Reader - Betrieb über den Feedy-Server (API) statt direkt über Redis
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Feedy
{
    public sealed class ApiResult
    {
        public int Status;          // 0 = Server nicht erreichbar
        public string Body = "";
        public string ETag;
        public Dictionary<string, object> Json;
        public bool Ok { get { return Status >= 200 && Status < 300; } }

        /// <summary>Fehlercode des Servers, z. B. "redis_down", oder "".</summary>
        public string ErrorCode
        {
            get
            {
                object e;
                if (Json == null || !Json.TryGetValue("error", out e)) return "";
                return Feedy.Json.Str(e as Dictionary<string, object>, "code");
            }
        }
    }

    /// <summary>
    /// Spricht mit dem Feedy-Server (https, Port 443) über dessen API /api/v1.
    /// Der API-Schlüssel wird in jedem Aufruf mitgeschickt und nie protokolliert.
    /// </summary>
    public sealed class ApiClient : IDisposable
    {
        private readonly HttpClient http;
        private readonly string baseUrl;
        /// <summary>Letzte Fehlermeldung für die Statuszeile, null wenn alles in Ordnung ist.</summary>
        public volatile string LastError;

        /// <summary>Prüft die Serveradresse. Liefert die Fehlermeldung oder null.</summary>
        public static string CheckUrl(string url, bool allowHttp)
        {
            Uri u = Urls.ParseHttp(url);
            if (u == null) return "Die Serveradresse ist ungültig.";
            if (u.Scheme != "https" && !u.IsLoopback && !allowHttp)
                return "Die Serveradresse muss mit https:// beginnen (unverschlüsselt nur mit \"Api_AllowHttp\": true).";
            return null;
        }

        public ApiClient(string url, string key)
        {
            baseUrl = url.Trim().TrimEnd('/') + "/api/v1";
            http = Http.Create(100);
            http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + (key ?? "").Trim());
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        }

        public void Dispose() { http.Dispose(); }

        public bool IsDown { get { return LastError != null; } }

        /// <summary>Ein Aufruf, synchron. Wirft nie; bei Verbindungsfehlern ist Status 0.</summary>
        public ApiResult Send(string method, string path, object body, string etag, int timeoutSeconds)
        {
            ApiResult r = new ApiResult();
            try
            {
                // Task.Run: nie im Kontext des Oberflächen-Threads warten (sonst Verklemmung)
                Task<ApiResult> t = Task.Run(async delegate
                {
                    using (System.Threading.CancellationTokenSource cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
                    using (HttpRequestMessage req = new HttpRequestMessage(new HttpMethod(method), baseUrl + path))
                    {
                        if (etag != null) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
                        if (body != null)
                        {
                            string text = body as string;
                            req.Content = text != null
                                ? new StringContent(text, new UTF8Encoding(false), "text/plain")
                                : new StringContent(Feedy.Json.Write(body, false), new UTF8Encoding(false), "application/json");
                        }
                        using (HttpResponseMessage resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false))
                        {
                            ApiResult x = new ApiResult();
                            x.Status = (int)resp.StatusCode;
                            x.Body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            IEnumerable<string> vals;
                            if (resp.Headers.TryGetValues("ETag", out vals)) foreach (string v in vals) { x.ETag = v; break; }
                            return x;
                        }
                    }
                });
                r = t.Result;
                if (r.Body.Length > 0 && r.Body.TrimStart().StartsWith("{", StringComparison.Ordinal))
                {
                    try { r.Json = Feedy.Json.ParseObject(r.Body); } catch (FormatException) { }
                }
                if (r.Status == 401) LastError = "Der API-Schlüssel wird vom Server nicht angenommen.";
                else if (r.Status == 503 || r.ErrorCode == "redis_missing") LastError = "Der Feedy-Server erreicht sein Redis nicht.";
                else if (r.Status >= 500) LastError = "Der Feedy-Server meldet einen Fehler (HTTP " + r.Status.ToString(CultureInfo.InvariantCulture) + ").";
                else LastError = null;
            }
            catch (Exception ex)
            {
                r.Status = 0;
                LastError = "Der Feedy-Server ist nicht erreichbar (" + Http.Describe(ex) + ").";
                Log.Error("API " + method + " " + path.Split('?')[0] + ": " + Http.Describe(ex));
            }
            return r;
        }

        public ApiResult Get(string path) { return Send("GET", path, null, null, 30); }
        public ApiResult Post(string path, object body) { return Send("POST", path, body ?? new Dictionary<string, object>(), null, 30); }

        public static Dictionary<string, object> Obj(params object[] pairs)
        {
            Dictionary<string, object> d = new Dictionary<string, object>(StringComparer.Ordinal);
            for (int i = 0; i + 1 < pairs.Length; i += 2) d[(string)pairs[i]] = pairs[i + 1];
            return d;
        }

        public bool SaveFeed(string id, string name, string url, bool notify, bool isNew)
        {
            ApiResult r = isNew
                ? Send("POST", "/feeds", Obj("id", id, "name", name, "url", url, "notify", notify), null, 30)
                : Send("PUT", "/feeds/" + Uri.EscapeDataString(id), Obj("name", name, "url", url, "notify", notify), null, 30);
            return r.Ok;
        }

        public bool DeleteFeed(string id, bool purge)
        {
            return Send("DELETE", "/feeds/" + Uri.EscapeDataString(id) + (purge ? "?purge=1" : ""), null, null, 30).Ok;
        }
    }

    /// <summary>
    /// Artikelspeicher im API-Betrieb: derselbe Arbeitsspeicher-Cache wie bei Redis, gefüllt und geändert
    /// über den Server. Über den ETag fragt Feedy günstig, ob sich etwas geändert hat.
    /// Die Feed-Liste kommt ebenfalls vom Server (und wird in die lokale Konfiguration gespiegelt).
    /// </summary>
    public sealed class ApiStore : Store
    {
        private readonly ApiClient api;
        private string etag;
        private string pendingBody;
        private string pendingEtag;
        private int undoDepth;
        /// <summary>Je Feed: Mitteilungen eingeschaltet (wird beim Bearbeiten unverändert zurückgeschickt).</summary>
        public readonly Dictionary<string, bool> Notify = new Dictionary<string, bool>(StringComparer.Ordinal);

        public ApiStore(ApiClient api, Config cfg) : base(null, cfg) { this.api = api; }

        public override int UndoDepth { get { return undoDepth; } }
        public override bool IsStale { get { return !Loaded; } }
        public override bool Migrate() { return true; }
        public override int AddArticles(IList<Article> items) { return 0; } // neue Artikel holt der Server
        public override bool PurgeFeed(string baseId) { return true; }      // erledigt ApiClient.DeleteFeed

        public override bool CheckStale()
        {
            ApiResult r = api.Send("GET", "/articles?full=1", null, etag, 60);
            if (r.Status == 304) return false;
            if (!r.Ok) return false; // nicht feststellbar
            pendingBody = r.Body; pendingEtag = r.ETag;
            return true;
        }

        public override bool Reload()
        {
            ApiResult fr = api.Get("/feeds");
            if (!fr.Ok || fr.Json == null) return false;
            string body = pendingBody, tag = pendingEtag;
            pendingBody = null; pendingEtag = null;
            if (body == null)
            {
                ApiResult ar = api.Send("GET", "/articles?full=1", null, null, 60);
                if (!ar.Ok) return false;
                body = ar.Body; tag = ar.ETag;
            }
            Dictionary<string, object> data;
            try { data = Json.ParseObject(body); } catch (FormatException) { return false; }
            Dictionary<string, Article> fresh = new Dictionary<string, Article>(StringComparer.Ordinal);
            HashSet<string> del = new HashSet<string>(StringComparer.Ordinal);
            object o;
            List<object> items = data != null && data.TryGetValue("items", out o) ? o as List<object> : null;
            if (items != null)
            {
                foreach (object io in items)
                {
                    Dictionary<string, object> m = io as Dictionary<string, object>;
                    if (m == null) continue;
                    Article a = new Article();
                    a.Id = Json.Str(m, "id");
                    if (a.Id.Length == 0) continue;
                    a.FeedId = Json.Str(m, "feedId");
                    a.Title = Json.Str(m, "title");
                    a.Link = Json.Str(m, "link");
                    a.Description = Json.Str(m, "description");
                    a.Date = Json.Long(m, "date", 0);
                    a.Read = Json.Bool(m, "read", false);
                    a.Marked = Json.Bool(m, "marked", false);
                    a.Archived = Json.Bool(m, "archived", false);
                    a.Chunk = "api";
                    fresh[a.Id] = a;
                    if (Json.Bool(m, "deleted", false)) del.Add(a.Hash.ToLowerInvariant());
                }
            }
            Dictionary<string, FeedDef> feeds = new Dictionary<string, FeedDef>(StringComparer.Ordinal);
            List<object> fl = fr.Json.TryGetValue("feeds", out o) ? o as List<object> : null;
            lock (gate)
            {
                Notify.Clear();
                if (fl != null)
                {
                    foreach (object fo in fl)
                    {
                        Dictionary<string, object> m = fo as Dictionary<string, object>;
                        string id = Json.Str(m, "id");
                        if (!Config.IsValidFeedId(id)) continue;
                        feeds[id] = new FeedDef(Json.Str(m, "name"), Json.Str(m, "url"));
                        Notify[id] = Json.Bool(m, "notify", false);
                    }
                }
                cfg.Feeds = feeds;
                articles = fresh;
                deleted = del;
                etag = tag;
                Loaded = true;
                Generation++;
            }
            return true;
        }

        private static List<object> IdList(IEnumerable<string> ids)
        {
            List<object> l = new List<object>();
            foreach (string id in ids) l.Add(id);
            return l;
        }

        public override int SetFlag(IList<string> ids, string flag, bool? value)
        {
            List<Article> affected = new List<Article>();
            lock (gate)
            {
                foreach (string id in ids)
                {
                    Article a;
                    if (!articles.TryGetValue(id, out a)) continue;
                    bool cur = GetFlag(a, flag);
                    if ((value.HasValue ? value.Value : !cur) != cur) affected.Add(a);
                }
            }
            if (affected.Count == 0) return 0;
            List<string> send = new List<string>();
            foreach (Article a in affected) send.Add(a.Id);
            Dictionary<string, object> body = ApiClient.Obj("ids", IdList(send), "flag", flag);
            if (value.HasValue) body["value"] = value.Value;
            if (!api.Post("/articles/flag", body).Ok) return -1;
            lock (gate)
            {
                foreach (Article a in affected) PutFlag(a, flag, value.HasValue ? value.Value : !GetFlag(a, flag));
            }
            return affected.Count;
        }

        public override int Delete(IList<string> ids)
        {
            List<Article> batch = new List<Article>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            lock (gate)
            {
                foreach (string id in ids)
                {
                    Article a;
                    if (seen.Add(id) && articles.TryGetValue(id, out a)) batch.Add(a);
                }
            }
            if (batch.Count == 0) return 0;
            List<string> send = new List<string>();
            foreach (Article a in batch) send.Add(a.Id);
            if (!api.Post("/articles/delete", ApiClient.Obj("ids", IdList(send))).Ok) return -1;
            lock (gate)
            {
                foreach (Article a in batch)
                {
                    articles.Remove(a.Id);
                    deleted.Add(a.Hash.ToLowerInvariant());
                }
                undoDepth = Math.Min(undoDepth + 1, MaxUndo);
            }
            return batch.Count;
        }

        public override int UndoDelete()
        {
            ApiResult r = api.Post("/articles/undo", null);
            if (!r.Ok || r.Json == null) return -1;
            object o;
            List<object> restored = r.Json.TryGetValue("restored", out o) ? o as List<object> : null;
            int n = restored != null ? restored.Count : 0;
            if (n == 0) { undoDepth = 0; return 0; }
            if (undoDepth > 0) undoDepth--;
            if (!Reload()) return -1;
            return n;
        }
    }
}
