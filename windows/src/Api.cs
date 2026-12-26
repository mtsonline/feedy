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

        /// <summary>Nur für Tests: tut so, als wäre der Server nicht erreichbar.</summary>
        public volatile bool SimulateOffline;

        /// <summary>Ein Aufruf, synchron. Wirft nie; bei Verbindungsfehlern ist Status 0.</summary>
        public ApiResult Send(string method, string path, object body, string etag, int timeoutSeconds)
        {
            ApiResult r = new ApiResult();
            if (SimulateOffline)
            {
                LastError = "Der Feedy-Server ist nicht erreichbar (Test).";
                return r;
            }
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
        // Änderungen wirken sofort im Arbeitsspeicher und gehen der Reihe nach im Hintergrund an den Server.
        private readonly Queue<Func<bool>> queue = new Queue<Func<bool>>();
        private readonly System.Threading.AutoResetEvent wake = new System.Threading.AutoResetEvent(false);
        private System.Threading.Thread worker;
        private bool busy;
        private bool anyFailed;
        private readonly List<List<Article>> localUndo = new List<List<Article>>();
        /// <summary>
        /// Meldet (aus dem Hintergrund-Thread), dass eine Änderung den Server nicht erreicht hat.
        /// Der Cache wurde dann, wenn möglich, wieder auf den Stand des Servers gebracht.
        /// </summary>
        public event Action<string> WriteFailed;
        /// <summary>Je Feed: Mitteilungen eingeschaltet (wird beim Bearbeiten unverändert zurückgeschickt).</summary>
        public readonly Dictionary<string, bool> Notify = new Dictionary<string, bool>(StringComparer.Ordinal);

        public ApiStore(ApiClient api, Config cfg) : base(null, cfg) { this.api = api; }

        public override int UndoDepth { get { lock (gate) { return localUndo.Count; } } }

        private void Enqueue(Func<bool> op)
        {
            lock (queue)
            {
                queue.Enqueue(op);
                busy = true;
                if (worker == null)
                {
                    worker = new System.Threading.Thread(Work);
                    worker.IsBackground = true;
                    worker.Name = "Feedy-API";
                    worker.Start();
                }
            }
            wake.Set();
        }

        private void Work()
        {
            while (true)
            {
                Func<bool> op = null;
                bool failed = false;
                lock (queue)
                {
                    if (queue.Count > 0) op = queue.Dequeue();
                    else if (anyFailed) { failed = true; anyFailed = false; }
                    else { busy = false; System.Threading.Monitor.PulseAll(queue); }
                }
                if (op != null)
                {
                    bool ok;
                    try { ok = op(); } catch (Exception ex) { ok = false; Log.Error("API-Änderung: " + ex.Message); }
                    if (!ok) lock (queue) { anyFailed = true; }
                    continue;
                }
                if (failed)
                {
                    // Der Server hat den Stand nicht übernommen: Cache wieder an den Server angleichen.
                    etag = null;
                    bool reloaded = false;
                    try { reloaded = ReloadCore(); } catch (Exception) { }
                    Action<string> h = WriteFailed;
                    if (h != null)
                    {
                        try
                        {
                            h(reloaded
                                ? "Eine Änderung konnte nicht gespeichert werden. Die Liste zeigt wieder den Stand des Servers."
                                : "Eine Änderung konnte nicht gespeichert werden: " + (api.LastError ?? "Der Feedy-Server ist nicht erreichbar."));
                        }
                        catch (Exception) { }
                    }
                    continue;
                }
                wake.WaitOne();
            }
        }

        /// <summary>Wartet, bis alle Änderungen beim Server angekommen sind. Liefert false bei Zeitüberschreitung.</summary>
        public bool Flush(int timeoutMs)
        {
            if (System.Threading.Thread.CurrentThread == worker) return true;
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (queue)
            {
                while (busy)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return false;
                    System.Threading.Monitor.Wait(queue, left);
                }
            }
            return true;
        }
        public override bool IsStale { get { return !Loaded; } }
        public override bool Migrate() { return true; }
        public override int AddArticles(IList<Article> items) { return 0; } // neue Artikel holt der Server
        public override bool PurgeFeed(string baseId) { return true; }      // erledigt ApiClient.DeleteFeed

        public override bool CheckStale()
        {
            Flush(15000); // erst eigene Änderungen abliefern, sonst sähe der Vergleich einen alten Stand
            ApiResult r = api.Send("GET", "/articles?full=1", null, etag, 60);
            if (r.Status == 304) return false;
            if (!r.Ok) return false; // nicht feststellbar
            pendingBody = r.Body; pendingEtag = r.ETag;
            return true;
        }

        public override bool Reload()
        {
            Flush(15000);
            return ReloadCore();
        }

        private bool ReloadCore()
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
            List<object> send = new List<object>();
            lock (gate)
            {
                foreach (string id in ids)
                {
                    Article a;
                    if (!articles.TryGetValue(id, out a)) continue;
                    bool cur = GetFlag(a, flag);
                    bool nv = value.HasValue ? value.Value : !cur;
                    if (nv == cur) continue;
                    PutFlag(a, flag, nv); // sofort sichtbar
                    send.Add(a.Id);
                }
            }
            if (send.Count == 0) return 0;
            Dictionary<string, object> body = ApiClient.Obj("ids", send, "flag", flag);
            if (value.HasValue) body["value"] = value.Value;
            Enqueue(delegate { return api.Post("/articles/flag", body).Ok; });
            return send.Count;
        }

        public override int Delete(IList<string> ids)
        {
            List<Article> batch = new List<Article>();
            List<object> send = new List<object>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            lock (gate)
            {
                foreach (string id in ids)
                {
                    Article a;
                    if (!seen.Add(id) || !articles.TryGetValue(id, out a)) continue;
                    batch.Add(a);
                    send.Add(a.Id);
                    articles.Remove(a.Id);
                    deleted.Add(a.Hash.ToLowerInvariant());
                }
                if (batch.Count == 0) return 0;
                localUndo.Add(batch);
                if (localUndo.Count > MaxUndo) localUndo.RemoveAt(0);
            }
            Enqueue(delegate { return api.Post("/articles/delete", ApiClient.Obj("ids", send)).Ok; });
            return batch.Count;
        }

        public override int UndoDelete()
        {
            List<Article> batch;
            lock (gate)
            {
                if (localUndo.Count == 0) return 0;
                batch = localUndo[localUndo.Count - 1];
                localUndo.RemoveAt(localUndo.Count - 1);
                foreach (Article a in batch)
                {
                    articles[a.Id] = a;
                    deleted.Remove(a.Hash.ToLowerInvariant());
                }
            }
            Enqueue(delegate
            {
                bool ok = api.Post("/articles/undo", null).Ok;
                etag = null; // beim nächsten Vergleich sicherheitshalber den Stand des Servers holen
                return ok;
            });
            return batch.Count;
        }
    }
}
