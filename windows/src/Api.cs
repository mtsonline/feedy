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
        // Ist der Server nicht erreichbar, bleiben sie in der Warteschlange (auch über einen Neustart hinweg,
        // Datei feedy_ausstehend.json) und werden nachgeholt, sobald er wieder antwortet.
        private sealed class PendingOp
        {
            public string Path;
            public string Body;   // JSON
            public string Label;  // für Meldungen, z. B. "Löschen von 2 Artikeln"
        }

        private readonly List<PendingOp> queue = new List<PendingOp>();
        private readonly System.Threading.AutoResetEvent wake = new System.Threading.AutoResetEvent(false);
        private System.Threading.Thread worker;
        private bool busy;
        private volatile bool waiting;       // Server nicht erreichbar, es wird wieder versucht
        private volatile bool stopped;
        private readonly List<string> rejected = new List<string>();
        private readonly List<List<Article>> localUndo = new List<List<Article>>();
        private readonly string pendingFile;
        /// <summary>Wartezeit vor dem nächsten Versuch in Millisekunden (wächst bis zum Achtfachen).</summary>
        public int RetryDelayMs = 4000;
        /// <summary>
        /// Meldungen aus dem Hintergrund-Thread: Server nicht erreichbar (Änderungen warten),
        /// Änderungen nachgeholt, oder eine Änderung wurde vom Server abgelehnt und nicht ausgeführt.
        /// </summary>
        public event Action<string> Notice;
        /// <summary>Anzahl der Änderungen, die noch nicht beim Server angekommen sind.</summary>
        public int PendingCount { get { lock (queue) { return queue.Count; } } }
        /// <summary>Wahr, solange Änderungen warten, weil der Server nicht erreichbar ist.</summary>
        public bool IsWaiting { get { return waiting; } }
        /// <summary>Je Feed: Mitteilungen eingeschaltet (wird beim Bearbeiten unverändert zurückgeschickt).</summary>
        public readonly Dictionary<string, bool> Notify = new Dictionary<string, bool>(StringComparer.Ordinal);

        public ApiStore(ApiClient api, Config cfg) : base(null, cfg)
        {
            this.api = api;
            pendingFile = System.IO.Path.Combine(Log.Dir, "feedy_ausstehend.json");
            LoadPending();
        }

        /// <summary>Beendet den Hintergrund-Thread (ausstehende Änderungen bleiben in der Datei).</summary>
        public void Stop() { stopped = true; wake.Set(); }

        public override int UndoDepth { get { lock (gate) { return localUndo.Count; } } }

        private void Say(string message)
        {
            Action<string> h = Notice;
            if (h == null) return;
            try { h(message); } catch (Exception) { }
        }

        /// <summary>Ausstehende Änderungen sichern. Enthält nur Artikel-IDs, keine Zugangsdaten. Aufrufer hält die Sperre.</summary>
        private void SavePending()
        {
            try
            {
                if (queue.Count == 0) { if (System.IO.File.Exists(pendingFile)) System.IO.File.Delete(pendingFile); return; }
                List<object> list = new List<object>();
                foreach (PendingOp op in queue) list.Add(ApiClient.Obj("path", op.Path, "body", op.Body, "label", op.Label));
                string tmp = pendingFile + ".tmp";
                System.IO.File.WriteAllText(tmp, Json.Write(list, true), new UTF8Encoding(false));
                if (System.IO.File.Exists(pendingFile)) System.IO.File.Delete(pendingFile);
                System.IO.File.Move(tmp, pendingFile);
            }
            catch (Exception ex) { Log.Error("Ausstehende Änderungen konnten nicht gesichert werden: " + ex.Message); }
        }

        private void LoadPending()
        {
            try
            {
                if (!System.IO.File.Exists(pendingFile)) return;
                List<object> list = Json.Parse(System.IO.File.ReadAllText(pendingFile, Encoding.UTF8)) as List<object>;
                if (list == null) return;
                lock (queue)
                {
                    foreach (object o in list)
                    {
                        Dictionary<string, object> m = o as Dictionary<string, object>;
                        PendingOp op = new PendingOp();
                        op.Path = Json.Str(m, "path"); op.Body = Json.Str(m, "body"); op.Label = Json.Str(m, "label");
                        // nur die bekannten Aufrufe zulassen (die Datei könnte verändert worden sein)
                        if (op.Path == "/articles/flag" || op.Path == "/articles/delete" || op.Path == "/articles/undo") queue.Add(op);
                    }
                    if (queue.Count > 0) StartWorker();
                }
            }
            catch (Exception ex) { Log.Error("Ausstehende Änderungen konnten nicht gelesen werden: " + ex.Message); }
        }

        private void StartWorker()
        {
            busy = true;
            if (worker == null)
            {
                worker = new System.Threading.Thread(Work);
                worker.IsBackground = true;
                worker.Name = "Feedy-API";
                worker.Start();
            }
            wake.Set();
        }

        private void Enqueue(string path, Dictionary<string, object> body, string label)
        {
            PendingOp op = new PendingOp();
            op.Path = path; op.Body = Json.Write(body, false); op.Label = label;
            lock (queue)
            {
                queue.Add(op);
                SavePending();
                StartWorker();
            }
        }

        private void Work()
        {
            int delay = RetryDelayMs;
            while (!stopped)
            {
                PendingOp op = null;
                string[] refused = null;
                lock (queue)
                {
                    if (queue.Count > 0) op = queue[0];
                    else if (rejected.Count > 0) { refused = rejected.ToArray(); rejected.Clear(); }
                    else { busy = false; System.Threading.Monitor.PulseAll(queue); }
                }
                if (op != null)
                {
                    ApiResult r;
                    try { r = api.Send("POST", op.Path, op.Body, null, 30); }
                    catch (Exception ex) { r = new ApiResult(); Log.Error("API-Änderung: " + ex.Message); }
                    bool refusedByServer = r.Status == 400 || r.Status == 404 || r.Status == 409 || r.Status == 413 || r.Status == 422;
                    if (r.Ok || refusedByServer)
                    {
                        lock (queue)
                        {
                            if (queue.Count > 0 && queue[0] == op) queue.RemoveAt(0);
                            SavePending();
                            if (!r.Ok) rejected.Add(op.Label);
                            if (waiting && queue.Count == 0)
                            {
                                waiting = false;
                                System.Threading.Monitor.PulseAll(queue);
                            }
                            else if (waiting) continue;
                            else { delay = RetryDelayMs; continue; }
                        }
                        delay = RetryDelayMs;
                        Say("Der Feedy-Server ist wieder erreichbar. Alle ausstehenden Änderungen wurden nachgeholt.");
                        continue;
                    }
                    // Nicht erreichbar, Serverfehler oder Schlüssel abgelehnt: nichts verwerfen, später erneut versuchen
                    if (!waiting)
                    {
                        waiting = true;
                        int n;
                        lock (queue) { n = queue.Count; System.Threading.Monitor.PulseAll(queue); }
                        Say((api.LastError ?? "Der Feedy-Server ist nicht erreichbar.") + " "
                            + (n == 1 ? "1 Änderung wartet und wird nachgeholt" : n.ToString(CultureInfo.InvariantCulture) + " Änderungen warten und werden nachgeholt")
                            + ", sobald er wieder erreichbar ist. Noch nicht ausgeführt: " + op.Label + ".");
                    }
                    wake.WaitOne(delay);
                    delay = Math.Min(delay * 2, RetryDelayMs * 8);
                    continue;
                }
                if (refused != null)
                {
                    // Der Server hat etwas abgelehnt: Cache wieder an den Server angleichen und sagen, was nicht ausgeführt wurde.
                    etag = null;
                    bool reloaded = false;
                    try { reloaded = ReloadCore(); } catch (Exception) { }
                    Say("Nicht ausgeführt: " + string.Join("; ", refused) + ". Der Server hat die Änderung abgelehnt."
                        + (reloaded ? " Die Liste zeigt wieder den Stand des Servers." : ""));
                    continue;
                }
                wake.WaitOne();
            }
        }

        /// <summary>
        /// Wartet, bis alle Änderungen beim Server angekommen sind. Liefert false bei Zeitüberschreitung
        /// und sofort, wenn der Server gerade nicht erreichbar ist (dann warten die Änderungen weiter).
        /// </summary>
        public bool Flush(int timeoutMs)
        {
            if (System.Threading.Thread.CurrentThread == worker) return true;
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (queue)
            {
                while (busy)
                {
                    if (waiting) return false;
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return false;
                    System.Threading.Monitor.Wait(queue, left);
                }
            }
            return true;
        }

        /// <summary>Sofort erneut versuchen (z. B. bei F5), statt die Wartezeit abzuwarten.</summary>
        public void RetryNow() { wake.Set(); }

        public override bool IsStale { get { return !Loaded; } }
        public override bool Migrate() { return true; }
        public override int AddArticles(IList<Article> items) { return 0; } // neue Artikel holt der Server
        public override bool PurgeFeed(string baseId) { return true; }      // erledigt ApiClient.DeleteFeed

        public override bool CheckStale()
        {
            // erst eigene Änderungen abliefern, sonst sähe der Vergleich einen alten Stand
            if (!Flush(15000)) return false;
            ApiResult r = api.Send("GET", "/articles?full=1", null, etag, 60);
            if (r.Status == 304) return false;
            if (!r.Ok) return false; // nicht feststellbar
            pendingBody = r.Body; pendingEtag = r.ETag;
            return true;
        }

        public override bool Reload()
        {
            RetryNow();
            // Solange eigene Änderungen noch nicht angekommen sind, würde der Stand des Servers sie überdecken.
            if (!Flush(15000)) return false;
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

        private static string FlagLabel(string flag, bool value, int n)
        {
            string what = flag == "read" ? (value ? "als gelesen markieren" : "als ungelesen markieren")
                : flag == "archived" ? (value ? "ins Archiv verschieben" : "aus dem Archiv holen")
                : (value ? "auf die Leseliste setzen" : "von der Leseliste nehmen");
            return (n == 1 ? "1 Artikel " : n.ToString(CultureInfo.InvariantCulture) + " Artikel ") + what;
        }

        public override int SetFlag(IList<string> ids, string flag, bool? value)
        {
            // Immer den Zielwert senden, nie "umschalten": so darf ein Aufruf gefahrlos wiederholt werden.
            List<object> on = new List<object>(), off = new List<object>();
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
                    (nv ? on : off).Add(a.Id);
                }
            }
            if (on.Count > 0) Enqueue("/articles/flag", ApiClient.Obj("ids", on, "flag", flag, "value", true), FlagLabel(flag, true, on.Count));
            if (off.Count > 0) Enqueue("/articles/flag", ApiClient.Obj("ids", off, "flag", flag, "value", false), FlagLabel(flag, false, off.Count));
            return on.Count + off.Count;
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
            Enqueue("/articles/delete", ApiClient.Obj("ids", send),
                batch.Count == 1 ? "Löschen von 1 Artikel" : "Löschen von " + batch.Count.ToString(CultureInfo.InvariantCulture) + " Artikeln");
            return batch.Count;
        }

        public override int UndoDelete()
        {
            List<Article> batch;
            List<object> send = new List<object>();
            lock (gate)
            {
                if (localUndo.Count == 0) return 0;
                batch = localUndo[localUndo.Count - 1];
                localUndo.RemoveAt(localUndo.Count - 1);
                foreach (Article a in batch)
                {
                    articles[a.Id] = a;
                    deleted.Remove(a.Hash.ToLowerInvariant());
                    send.Add(a.Id);
                }
            }
            // Mit IDs: der Server stellt genau dieses Löschen wieder her, auch wenn der Aufruf wiederholt wird.
            Enqueue("/articles/undo", ApiClient.Obj("ids", send),
                batch.Count == 1 ? "Wiederherstellen von 1 Artikel" : "Wiederherstellen von " + batch.Count.ToString(CultureInfo.InvariantCulture) + " Artikeln");
            return batch.Count;
        }
    }
}
