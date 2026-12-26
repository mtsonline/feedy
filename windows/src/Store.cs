// Feedy RSS Reader - Artikelspeicher: Arbeitsspeicher-Cache mit Durchschreiben nach Redis
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Feedy
{
    public sealed class Article
    {
        public string Id = "";
        public string FeedId = "";
        public string Title = "";
        public string Link = "";
        public string Description = "";
        public string Content = "";
        public long Date;
        public bool Archived;
        public bool Marked;
        public bool Read;
        /// <summary>Name des Redis-Hashes, in dem der Artikel liegt.</summary>
        public string Chunk;
        /// <summary>Prüfsumme des zuletzt gelesenen/geschriebenen JSON - erkennt Änderungen ohne erneutes Parsen.</summary>
        public ulong RawHash;
        /// <summary>Alle Felder aus Redis, auch unbekannte - sie bleiben beim Speichern erhalten.</summary>
        public Dictionary<string, object> Fields;

        public string BaseId
        {
            get { int i = Id.IndexOf(':'); return i > 0 ? Id.Substring(0, i) : ""; }
        }

        public string Hash
        {
            get { int i = Id.IndexOf(':'); return i >= 0 ? Id.Substring(i + 1) : Id; }
        }

        /// <summary>Basis-ID des Feeds, zu dem der Artikel gehört.</summary>
        public string FeedBase
        {
            get { return FeedId.Length > 0 ? Config.BaseOf(FeedId) : BaseId; }
        }

        public static ulong HashOf(string s)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= 1099511628211UL;
            }
            return h ^ (ulong)s.Length;
        }

        public static Article FromJson(string id, string chunk, string raw)
        {
            Dictionary<string, object> d;
            try { d = Json.ParseObject(raw); }
            catch (FormatException) { return null; }
            if (d == null) return null;
            Article a = new Article();
            a.Fields = d;
            a.Id = id;
            a.Chunk = chunk;
            a.FeedId = Json.Str(d, "feedId");
            a.Title = Json.Str(d, "title");
            a.Link = Json.Str(d, "link");
            a.Description = Json.Str(d, "description");
            a.Content = Json.Str(d, "content");
            a.Date = Json.Long(d, "date", 0);
            a.Archived = Json.Bool(d, "archived", false);
            a.Marked = Json.Bool(d, "marked", false);
            a.Read = Json.Bool(d, "read", false);
            a.RawHash = HashOf(raw);
            return a;
        }

        /// <summary>Erzeugt das JSON im bisherigen Format (Status als "true"/"false"-Text) und merkt sich die Prüfsumme.</summary>
        public string ToJson()
        {
            if (Fields == null) Fields = new Dictionary<string, object>(StringComparer.Ordinal);
            Fields["id"] = Id;
            Fields["feedId"] = FeedId;
            Fields["title"] = Title;
            Fields["link"] = Link;
            Fields["description"] = Description;
            Fields["content"] = Content;
            Fields["date"] = Date;
            Fields["archived"] = Archived ? "true" : "false";
            Fields["marked"] = Marked ? "true" : "false";
            Fields["read"] = Read ? "true" : "false";
            string json = Json.Write(Fields, false);
            RawHash = HashOf(json);
            return json;
        }
    }

    public sealed class FeedCount
    {
        public int Total;
        public int Unread;
    }

    /// <summary>Unveränderlicher Abzug des Redis-Inhalts, im Hintergrund erstellt.</summary>
    public sealed class Snapshot
    {
        public Dictionary<string, Article> Articles = new Dictionary<string, Article>(StringComparer.Ordinal);
        public Dictionary<string, List<string>> Chunks = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        public Dictionary<string, int> ChunkCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public HashSet<string> Deleted = new HashSet<string>(StringComparer.Ordinal);
        public long DeletedCard;
        public long Rev;
        public int WriteStamp;
        public int Parsed;
        public int Reused;
    }

    /// <summary>
    /// Hält alle Artikel im Arbeitsspeicher. Lesen (Listen, Zähler, Suche) braucht dadurch
    /// keinen einzigen Redis-Zugriff. Jede Änderung wird sofort in einem Rutsch nach Redis geschrieben.
    /// Fremde Änderungen (anderes Gerät/Programm) werden über einen Zähler und Größenvergleich erkannt.
    /// </summary>
    public class Store
    {
        public const string RevKey = "feedy:rev";
        public const string DeletedKey = "deleted_articles";
        public const string MigrationKey = "migrated_to_chunks_v3";
        private const string CleanupScript =
            "if redis.call('HLEN',KEYS[1])==0 then return redis.call('LREM',KEYS[2],0,KEYS[1]) end return 0";

        protected readonly object gate = new object();
        private readonly RedisClient redis;
        protected readonly Config cfg;

        protected Dictionary<string, Article> articles = new Dictionary<string, Article>(StringComparer.Ordinal);
        private Dictionary<string, List<string>> chunks = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private Dictionary<string, int> chunkCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        protected HashSet<string> deleted = new HashSet<string>(StringComparer.Ordinal);
        private long deletedCard;
        private long knownRev;
        private int writeStamp;
        private bool stale = true;
        private readonly List<List<Article>> undo = new List<List<Article>>();

        public int MaxChunkItems = 1000;
        public int DeletedRetentionDays = 100;
        public const int MaxUndo = 20;
        public volatile bool Loaded;
        /// <summary>Wird bei jedem (Neu-)Laden aus Redis hochgezählt.</summary>
        public volatile int Generation;

        public Store(RedisClient redis, Config cfg)
        {
            this.redis = redis;
            this.cfg = cfg;
        }

        public int Count { get { lock (gate) { return articles.Count; } } }
        public virtual int UndoDepth { get { lock (gate) { return undo.Count; } } }
        public virtual bool IsStale { get { lock (gate) { return stale; } } }

        private static string ListKey(string baseId) { return "feed:" + baseId + ":chunks"; }
        private static string SeqKey(string baseId) { return "feed:" + baseId + ":chunkseq"; }
        private static string Num(long n) { return n.ToString(CultureInfo.InvariantCulture); }

        public static string NormalizeDeleted(string entry)
        {
            return entry.Replace("article:", "").Trim().ToLowerInvariant();
        }

        // ------------------------------------------------------------------ Laden

        /// <summary>
        /// Liest den kompletten Bestand in zwei Redis-Rundläufen. Unveränderte Artikel werden
        /// über die Prüfsumme wiederverwendet und nicht neu geparst. Darf im Hintergrund laufen.
        /// </summary>
        public Snapshot FetchSnapshot()
        {
            Dictionary<string, Article> prev;
            Snapshot snap = new Snapshot();
            lock (gate)
            {
                prev = new Dictionary<string, Article>(articles, StringComparer.Ordinal);
                snap.WriteStamp = writeStamp;
            }
            List<string> bases = cfg.BaseIds();

            List<string[]> c1 = new List<string[]>();
            c1.Add(new string[] { "GET", RevKey });
            c1.Add(new string[] { "TYPE", DeletedKey });
            foreach (string b in bases) c1.Add(new string[] { "LRANGE", ListKey(b), "0", "-1" });
            object[] r1 = redis.Pipeline(c1);
            if (r1 == null) return null;
            snap.Rev = RedisClient.ToLong(r1[0], 0);
            string delType = r1[1] as string;

            List<string> allChunks = new List<string>();
            List<string> repair = new List<string>();
            for (int i = 0; i < bases.Count; i++)
            {
                List<string> list = new List<string>();
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                object[] arr = r1[2 + i] as object[];
                bool dup = false;
                if (arr != null)
                {
                    foreach (object o in arr)
                    {
                        string name = o as string;
                        if (string.IsNullOrEmpty(name)) continue;
                        if (seen.Add(name)) list.Add(name); else dup = true;
                    }
                }
                snap.Chunks[bases[i]] = list;
                allChunks.AddRange(list);
                if (dup) repair.Add(bases[i]);
            }

            List<string[]> c2 = new List<string[]>();
            foreach (string ch in allChunks) c2.Add(new string[] { "HGETALL", ch });
            bool isZset = delType == "zset";
            if (isZset)
            {
                long cutoff = DateTimeOffset.UtcNow.AddDays(-DeletedRetentionDays).ToUnixTimeSeconds();
                c2.Add(new string[] { "ZREMRANGEBYSCORE", DeletedKey, "0", Num(cutoff) });
                c2.Add(new string[] { "ZRANGE", DeletedKey, "0", "-1" });
            }
            else if (delType != null && delType != "none")
            {
                Log.Error("'" + DeletedKey + "' hat in Redis den unerwarteten Typ '" + delType + "'. Die Löschliste wird ignoriert.");
            }
            object[] r2 = c2.Count > 0 ? redis.Pipeline(c2) : new object[0];
            if (r2 == null) return null;

            for (int i = 0; i < allChunks.Count; i++)
            {
                string chunk = allChunks[i];
                object[] pairs = r2[i] as object[];
                int n = 0;
                if (pairs != null)
                {
                    for (int p = 0; p + 1 < pairs.Length; p += 2)
                    {
                        string id = pairs[p] as string;
                        string raw = pairs[p + 1] as string;
                        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(raw)) continue;
                        n++;
                        Article old;
                        if (prev.TryGetValue(id, out old) && old.Chunk == chunk && old.RawHash == Article.HashOf(raw))
                        {
                            snap.Articles[id] = old;
                            snap.Reused++;
                            continue;
                        }
                        Article a = Article.FromJson(id, chunk, raw);
                        if (a == null) { Log.Error("Artikel " + id + " enthält kein gültiges JSON und wird übersprungen."); continue; }
                        snap.Articles[id] = a;
                        snap.Parsed++;
                    }
                }
                snap.ChunkCounts[chunk] = n;
            }
            if (isZset)
            {
                object[] del = r2[r2.Length - 1] as object[];
                if (del != null)
                {
                    snap.DeletedCard = del.Length;
                    foreach (object o in del)
                    {
                        string s = o as string;
                        if (!string.IsNullOrEmpty(s)) snap.Deleted.Add(NormalizeDeleted(s));
                    }
                }
            }

            // Doppelte Einträge in Chunk-Listen (Altlast eines früheren Fehlers) einmalig bereinigen
            if (repair.Count > 0)
            {
                List<string[]> c3 = new List<string[]>();
                foreach (string b in repair)
                {
                    List<string> list = snap.Chunks[b];
                    string[] push = new string[list.Count + 2];
                    push[0] = "RPUSH"; push[1] = ListKey(b);
                    for (int i = 0; i < list.Count; i++) push[i + 2] = list[i];
                    c3.Add(new string[] { "MULTI" });
                    c3.Add(new string[] { "DEL", ListKey(b) });
                    c3.Add(push);
                    c3.Add(new string[] { "EXEC" });
                    Log.Error("Doppelte Chunk-Einträge für Feed '" + b + "' wurden bereinigt.");
                }
                redis.Pipeline(c3);
            }
            return snap;
        }

        /// <summary>Übernimmt einen Abzug. Liefert false, wenn zwischenzeitlich lokal geschrieben wurde (dann neu laden).</summary>
        public bool Apply(Snapshot snap)
        {
            lock (gate)
            {
                if (snap.WriteStamp != writeStamp) return false;
                articles = snap.Articles;
                chunks = snap.Chunks;
                chunkCounts = snap.ChunkCounts;
                deleted = snap.Deleted;
                deletedCard = snap.DeletedCard;
                knownRev = snap.Rev;
                stale = false;
                Loaded = true;
                Generation++;
                return true;
            }
        }

        /// <summary>Bestand (neu) laden. Liefert false, wenn Redis nicht erreichbar ist.</summary>
        public virtual bool Reload()
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Snapshot s = FetchSnapshot();
                if (s == null) return false;
                if (Apply(s))
                {
                    Log.Debug("Bestand geladen: " + s.Articles.Count + " Artikel, neu geparst " + s.Parsed + ", wiederverwendet " + s.Reused + ".");
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Günstige Prüfung (ein Rundlauf, wenige Bytes), ob jemand anderes Redis verändert hat.
        /// </summary>
        public virtual bool CheckStale()
        {
            List<string> bases = new List<string>();
            List<int> listCounts = new List<int>();
            List<string> chunkNames = new List<string>();
            List<int> counts = new List<int>();
            long rev, card;
            lock (gate)
            {
                if (stale) return true;
                foreach (string b in cfg.BaseIds())
                {
                    List<string> list;
                    bases.Add(b);
                    listCounts.Add(chunks.TryGetValue(b, out list) ? list.Count : 0);
                }
                foreach (KeyValuePair<string, int> kv in chunkCounts) { chunkNames.Add(kv.Key); counts.Add(kv.Value); }
                rev = knownRev; card = deletedCard;
            }
            List<string[]> c = new List<string[]>();
            c.Add(new string[] { "GET", RevKey });
            c.Add(new string[] { "ZCARD", DeletedKey });
            foreach (string b in bases) c.Add(new string[] { "LLEN", ListKey(b) });
            foreach (string ch in chunkNames) c.Add(new string[] { "HLEN", ch });
            object[] r = redis.Pipeline(c);
            if (r == null) return false; // nicht feststellbar
            bool changed = RedisClient.ToLong(r[0], 0) != rev;
            if (!(r[1] is RedisError) && RedisClient.ToLong(r[1], 0) != card) changed = true;
            for (int i = 0; i < bases.Count && !changed; i++)
                if (RedisClient.ToLong(r[2 + i], -1) != listCounts[i]) changed = true;
            for (int i = 0; i < chunkNames.Count && !changed; i++)
                if (RedisClient.ToLong(r[2 + bases.Count + i], -1) != counts[i]) changed = true;
            if (changed) lock (gate) { stale = true; }
            return changed;
        }

        // ------------------------------------------------------------------ Schreiben

        /// <summary>Führt Schreibbefehle aus und zählt den gemeinsamen Änderungszähler hoch.</summary>
        private object[] Exec(List<string[]> cmds)
        {
            cmds.Add(new string[] { "INCR", RevKey });
            object[] r = redis.Pipeline(cmds);
            if (r == null) return null;
            long n = RedisClient.ToLong(r[r.Length - 1], -1);
            if (n != knownRev + 1) stale = true; // jemand anderes hat zwischenzeitlich geschrieben
            if (n >= 0) knownRev = n;
            writeStamp++;
            return r;
        }

        private static int ChunkIndex(string chunkName)
        {
            int i = chunkName.LastIndexOf(':');
            int n;
            if (i >= 0 && int.TryParse(chunkName.Substring(i + 1), NumberStyles.None, CultureInfo.InvariantCulture, out n)) return n;
            return 0;
        }

        /// <summary>
        /// Legt einen neuen Chunk an. Der Name kommt aus einem Redis-Zähler und kann daher -
        /// anders als früher (Anzahl + 1) - nie mit einem bestehenden Chunk kollidieren.
        /// </summary>
        private string NewChunk(string baseId, List<string> list)
        {
            int max = 0;
            foreach (string c in list) max = Math.Max(max, ChunkIndex(c));
            object r = redis.Command("INCR", SeqKey(baseId));
            if (r == null) return null;
            long n = RedisClient.ToLong(r, 0);
            if (n <= max)
            {
                n = max + 1;
                if (redis.Command("SET", SeqKey(baseId), Num(n)) == null) return null;
            }
            string name = "chunk:" + baseId + ":" + Num(n);
            if (redis.Command("LPUSH", ListKey(baseId), name) == null) return null;
            list.Insert(0, name);
            chunkCounts[name] = 0;
            writeStamp++;
            return name;
        }

        /// <summary>Fügt neue Artikel hinzu. Liefert die Anzahl oder -1 bei Redis-Fehler.</summary>
        public virtual int AddArticles(IList<Article> items)
        {
            if (items == null || items.Count == 0) return 0;
            lock (gate)
            {
                List<string[]> cmds = new List<string[]>();
                List<Article> pending = new List<Article>();
                Dictionary<string, int> tentative = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (Article a in items)
                {
                    if (articles.ContainsKey(a.Id)) continue;
                    string b = a.BaseId;
                    if (b.Length == 0) continue;
                    List<string> list;
                    if (!chunks.TryGetValue(b, out list)) { list = new List<string>(); chunks[b] = list; }
                    string active = list.Count > 0 ? list[0] : null;
                    int cnt = 0;
                    if (active != null && !tentative.TryGetValue(active, out cnt))
                        chunkCounts.TryGetValue(active, out cnt);
                    if (active == null || cnt >= MaxChunkItems)
                    {
                        active = NewChunk(b, list);
                        if (active == null) return -1;
                        cnt = 0;
                    }
                    a.Chunk = active;
                    cmds.Add(new string[] { "HSETNX", active, a.Id, a.ToJson() });
                    tentative[active] = cnt + 1;
                    pending.Add(a);
                }
                if (pending.Count == 0) return 0;
                object[] r = Exec(cmds);
                if (r == null) return -1;
                int added = 0;
                for (int i = 0; i < pending.Count; i++)
                {
                    if (RedisClient.ToLong(r[i], 0) == 1)
                    {
                        Article a = pending[i];
                        articles[a.Id] = a;
                        int c;
                        chunkCounts.TryGetValue(a.Chunk, out c);
                        chunkCounts[a.Chunk] = c + 1;
                        added++;
                    }
                    else stale = true; // existierte bereits (von anderem Gerät angelegt)
                }
                return added;
            }
        }

        /// <summary>
        /// Setzt ein Statusfeld ("archived", "marked", "read"). value == null schaltet um.
        /// Liefert die Anzahl geänderter Artikel oder -1 bei Redis-Fehler.
        /// </summary>
        public virtual int SetFlag(IList<string> ids, string flag, bool? value)
        {
            lock (gate)
            {
                List<string[]> cmds = new List<string[]>();
                List<Article> changed = new List<Article>();
                List<bool> oldValues = new List<bool>();
                List<ulong> oldHashes = new List<ulong>();
                foreach (string id in ids)
                {
                    Article a;
                    if (!articles.TryGetValue(id, out a) || a.Chunk == null) continue;
                    bool cur = GetFlag(a, flag);
                    bool nv = value.HasValue ? value.Value : !cur;
                    if (nv == cur) continue;
                    oldValues.Add(cur);
                    oldHashes.Add(a.RawHash);
                    PutFlag(a, flag, nv);
                    cmds.Add(new string[] { "HSET", a.Chunk, a.Id, a.ToJson() });
                    changed.Add(a);
                }
                if (changed.Count == 0) return 0;
                object[] r = Exec(cmds);
                if (r == null)
                {
                    for (int i = 0; i < changed.Count; i++)
                    {
                        PutFlag(changed[i], flag, oldValues[i]);
                        changed[i].ToJson();
                        changed[i].RawHash = oldHashes[i];
                    }
                    return -1;
                }
                return changed.Count;
            }
        }

        protected static bool GetFlag(Article a, string flag)
        {
            switch (flag)
            {
                case "archived": return a.Archived;
                case "marked": return a.Marked;
                case "read": return a.Read;
                default: throw new ArgumentException("Unbekanntes Statusfeld: " + flag);
            }
        }

        protected static void PutFlag(Article a, string flag, bool v)
        {
            switch (flag)
            {
                case "archived": a.Archived = v; break;
                case "marked": a.Marked = v; break;
                case "read": a.Read = v; break;
                default: throw new ArgumentException("Unbekanntes Statusfeld: " + flag);
            }
        }

        /// <summary>Löscht Artikel und trägt sie in die Löschliste ein. Liefert Anzahl oder -1 bei Redis-Fehler.</summary>
        public virtual int Delete(IList<string> ids)
        {
            lock (gate)
            {
                List<Article> batch = new List<Article>();
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string id in ids)
                {
                    Article a;
                    if (seen.Add(id) && articles.TryGetValue(id, out a)) batch.Add(a);
                }
                if (batch.Count == 0) return 0;
                string now = Num(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                List<string[]> cmds = new List<string[]>();
                Dictionary<string, int> remaining = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (Article a in batch)
                {
                    cmds.Add(new string[] { "HDEL", a.Chunk, a.Id });
                    cmds.Add(new string[] { "ZADD", DeletedKey, now, a.Hash });
                    int c;
                    if (!remaining.TryGetValue(a.Chunk, out c)) chunkCounts.TryGetValue(a.Chunk, out c);
                    remaining[a.Chunk] = c - 1;
                }
                // Leere Chunks atomar aus der Liste nehmen (prüft serverseitig, ob wirklich leer)
                List<string> emptied = new List<string>();
                foreach (KeyValuePair<string, int> kv in remaining)
                {
                    if (kv.Value > 0) continue;
                    string baseId = BaseOfChunk(kv.Key);
                    if (baseId == null) continue;
                    emptied.Add(kv.Key);
                    cmds.Add(new string[] { "EVAL", CleanupScript, "2", kv.Key, ListKey(baseId) });
                }
                object[] r = Exec(cmds);
                if (r == null) return -1;
                for (int i = 0; i < batch.Count; i++)
                {
                    Article a = batch[i];
                    articles.Remove(a.Id);
                    deleted.Add(a.Hash.ToLowerInvariant());
                    object z = r[i * 2 + 1];
                    if (z is long) deletedCard += (long)z;
                }
                foreach (KeyValuePair<string, int> kv in remaining) chunkCounts[kv.Key] = Math.Max(0, kv.Value);
                for (int i = 0; i < emptied.Count; i++)
                {
                    object reply = r[batch.Count * 2 + i];
                    if (reply is long && (long)reply > 0)
                    {
                        string baseId = BaseOfChunk(emptied[i]);
                        List<string> list;
                        if (chunks.TryGetValue(baseId, out list)) list.Remove(emptied[i]);
                        chunkCounts.Remove(emptied[i]);
                    }
                }
                undo.Add(batch);
                if (undo.Count > MaxUndo) undo.RemoveAt(0);
                return batch.Count;
            }
        }

        private string BaseOfChunk(string chunk)
        {
            foreach (KeyValuePair<string, List<string>> kv in chunks)
                if (kv.Value.Contains(chunk)) return kv.Key;
            return null;
        }

        /// <summary>Macht den letzten Löschvorgang rückgängig. Liefert Anzahl, 0 wenn nichts da ist, -1 bei Redis-Fehler.</summary>
        public virtual int UndoDelete()
        {
            lock (gate)
            {
                if (undo.Count == 0) return 0;
                List<Article> batch = undo[undo.Count - 1];
                List<string[]> cmds = new List<string[]>();
                foreach (Article a in batch) cmds.Add(new string[] { "ZREM", DeletedKey, a.Hash });
                object[] r = Exec(cmds);
                if (r == null) return -1;
                for (int i = 0; i < batch.Count; i++)
                {
                    deleted.Remove(batch[i].Hash.ToLowerInvariant());
                    if (r[i] is long) deletedCard -= (long)r[i];
                }
                int added = AddArticles(batch);
                if (added < 0) return -1;
                undo.RemoveAt(undo.Count - 1);
                return batch.Count;
            }
        }

        /// <summary>Entfernt alle gespeicherten Artikel eines Feeds aus Redis.</summary>
        public virtual bool PurgeFeed(string baseId)
        {
            lock (gate)
            {
                object listReply = redis.Command("LRANGE", ListKey(baseId), "0", "-1");
                if (listReply == null) return false;
                List<string[]> cmds = new List<string[]>();
                object[] arr = listReply as object[];
                if (arr != null)
                    foreach (object o in arr)
                        if (o is string) cmds.Add(new string[] { "DEL", (string)o });
                cmds.Add(new string[] { "DEL", ListKey(baseId), SeqKey(baseId) });
                if (Exec(cmds) == null) return false;
                List<string> gone = new List<string>();
                foreach (KeyValuePair<string, Article> kv in articles)
                    if (kv.Value.BaseId == baseId) gone.Add(kv.Key);
                foreach (string id in gone) articles.Remove(id);
                List<string> list;
                if (chunks.TryGetValue(baseId, out list))
                {
                    foreach (string c in list) chunkCounts.Remove(c);
                    chunks.Remove(baseId);
                }
                return true;
            }
        }

        // ------------------------------------------------------------------ Lesen (nur Arbeitsspeicher)

        public Article Find(string id)
        {
            lock (gate)
            {
                Article a;
                return articles.TryGetValue(id, out a) ? a : null;
            }
        }

        public bool Contains(string id) { lock (gate) { return articles.ContainsKey(id); } }

        public bool IsDeletedHash(string hash) { lock (gate) { return deleted.Contains(hash.ToLowerInvariant()); } }

        private static bool InView(Article a, ViewMode mode)
        {
            if (mode == ViewMode.Archived) return a.Archived;
            if (mode == ViewMode.Marked) return a.Marked;
            return !a.Archived && !a.Marked;
        }

        /// <summary>Artikel einer Ansicht, neueste zuerst. feedId "ALL" = alle Feeds.</summary>
        public List<Article> GetView(string feedId, ViewMode mode, ReadFilter filter, string search)
        {
            List<Article> result = new List<Article>();
            bool all = feedId == "ALL";
            string wanted = Config.BaseOf(feedId);
            string[] terms = null;
            if (!string.IsNullOrEmpty(search) && search.Trim().Length > 0)
                terms = search.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            lock (gate)
            {
                foreach (Article a in articles.Values)
                {
                    if (!InView(a, mode)) continue;
                    if (filter == ReadFilter.Unread && a.Read) continue;
                    if (filter == ReadFilter.Read && !a.Read) continue;
                    if (!all && a.FeedBase != wanted) continue;
                    if (terms != null)
                    {
                        bool ok = true;
                        foreach (string t in terms)
                        {
                            if (a.Title.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0 &&
                                a.Description.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0) { ok = false; break; }
                        }
                        if (!ok) continue;
                    }
                    result.Add(a);
                }
            }
            result.Sort(delegate(Article x, Article y)
            {
                int c = y.Date.CompareTo(x.Date);
                return c != 0 ? c : string.CompareOrdinal(x.Id, y.Id);
            });
            return result;
        }

        /// <summary>Zähler je Feed-Basis für eine Ansicht; Schlüssel "ALL" enthält die Summe.</summary>
        public Dictionary<string, FeedCount> Counts(ViewMode mode)
        {
            Dictionary<string, FeedCount> d = new Dictionary<string, FeedCount>(StringComparer.Ordinal);
            FeedCount all = new FeedCount();
            d["ALL"] = all;
            lock (gate)
            {
                foreach (Article a in articles.Values)
                {
                    if (!InView(a, mode)) continue;
                    string b = a.FeedBase;
                    FeedCount fc;
                    if (!d.TryGetValue(b, out fc)) { fc = new FeedCount(); d[b] = fc; }
                    fc.Total++; all.Total++;
                    if (!a.Read) { fc.Unread++; all.Unread++; }
                }
            }
            return d;
        }

        // ------------------------------------------------------------------ Migration alter Datenstände

        /// <summary>
        /// Einmalige Umstellung alter Redis-Strukturen auf Chunks mit Präfix-IDs
        /// (entspricht der bisherigen Migration des PowerShell-Skripts).
        /// </summary>
        public virtual bool Migrate()
        {
            object exists = redis.Command("EXISTS", MigrationKey);
            if (exists == null) return false;
            if (RedisClient.ToLong(exists, 0) == 1) return true;
            Log.Debug("Migration startet.");
            foreach (string baseId in cfg.BaseIds())
            {
                object[] list = redis.Command("LRANGE", ListKey(baseId), "0", "-1") as object[];
                if (list != null && list.Length > 0)
                {
                    // v2: Chunks existieren, IDs aber noch ohne Feed-Präfix
                    foreach (object co in list)
                    {
                        string chunk = co as string;
                        if (string.IsNullOrEmpty(chunk)) continue;
                        object[] pairs = redis.Command("HGETALL", chunk) as object[];
                        if (pairs == null) continue;
                        List<string[]> cmds = new List<string[]>();
                        for (int p = 0; p + 1 < pairs.Length; p += 2)
                        {
                            string field = pairs[p] as string;
                            string raw = pairs[p + 1] as string;
                            if (string.IsNullOrEmpty(field) || string.IsNullOrEmpty(raw) || field.IndexOf(':') >= 0) continue;
                            string newId = baseId + ":" + field;
                            Article a = Article.FromJson(newId, chunk, raw);
                            if (a == null) continue;
                            if (a.FeedId.Length == 0) a.FeedId = baseId;
                            if (a.Title.Length == 0) a.Title = "Kein Titel";
                            cmds.Add(new string[] { "HDEL", chunk, field });
                            cmds.Add(new string[] { "HSET", chunk, newId, a.ToJson() });
                        }
                        if (cmds.Count > 0 && redis.Pipeline(cmds) == null) return false;
                    }
                }
                else
                {
                    // v1: sortierte Menge feed:<id> mit Einzel-Hashes article:<hash>
                    object[] keys = redis.Command("ZREVRANGE", "feed:" + baseId, "0", "-1") as object[];
                    if (keys == null || keys.Length == 0) continue;
                    List<string> hashes = new List<string>();
                    List<string[]> get = new List<string[]>();
                    foreach (object ko in keys)
                    {
                        string k = ko as string;
                        if (string.IsNullOrEmpty(k)) continue;
                        string h = k.Replace("article:", "").Trim();
                        hashes.Add(h);
                        get.Add(new string[] { "HGETALL", "article:" + h });
                    }
                    object[] data = redis.Pipeline(get);
                    if (data == null) return false;
                    List<Article> migrated = new List<Article>();
                    List<string[]> del = new List<string[]>();
                    for (int i = 0; i < hashes.Count; i++)
                    {
                        object[] kv = data[i] as object[];
                        if (kv == null || kv.Length < 2) continue;
                        Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);
                        for (int p = 0; p + 1 < kv.Length; p += 2)
                            if (kv[p] is string) map[(string)kv[p]] = kv[p + 1];
                        Article a = new Article();
                        a.Id = baseId + ":" + hashes[i];
                        a.FeedId = Json.Str(map, "feedId");
                        if (a.FeedId.Length == 0) a.FeedId = baseId;
                        a.Title = Json.Str(map, "title");
                        if (a.Title.Length == 0) a.Title = "Kein Titel";
                        a.Date = Json.Long(map, "date", 0);
                        a.Archived = Json.Bool(map, "archived", false);
                        a.Marked = Json.Bool(map, "marked", false);
                        string inner = Json.Str(map, "json");
                        if (inner.Length > 0)
                        {
                            try
                            {
                                Dictionary<string, object> j = Json.ParseObject(inner);
                                a.Link = Json.Str(j, "link");
                                a.Description = Json.Str(j, "description");
                                a.Content = Json.Str(j, "content");
                            }
                            catch (FormatException) { }
                        }
                        migrated.Add(a);
                        del.Add(new string[] { "DEL", "article:" + hashes[i] });
                    }
                    if (AddArticles(migrated) < 0) return false;
                    del.Add(new string[] { "DEL", "feed:" + baseId });
                    if (redis.Pipeline(del) == null) return false;
                }
            }
            if (redis.Command("SET", MigrationKey, "true") == null) return false;
            lock (gate) { stale = true; }
            Log.Debug("Migration abgeschlossen.");
            return true;
        }
    }
}
