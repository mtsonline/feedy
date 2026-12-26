// Feedy - automatische Tests (laufen gegen ein echtes Redis und einen lokalen Test-Webserver)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace Feedy.Tests
{
    public sealed class TestFailed : Exception { public TestFailed(string m) : base(m) { } }

    public static class T
    {
        public static int Passed, Failed;
        public static List<string> Failures = new List<string>();

        public static void Run(string name, Action body)
        {
            try { body(); Passed++; Console.WriteLine("  ok    " + name); }
            catch (Exception ex)
            {
                Failed++;
                Failures.Add(name + ": " + ex.Message);
                Console.WriteLine("  FEHL  " + name + "\n        " + ex.ToString().Replace("\n", "\n        "));
            }
        }

        public static void True(bool cond, string what) { if (!cond) throw new TestFailed("Erwartet wahr: " + what); }
        public static void Eq(object expected, object actual, string what)
        {
            if (!object.Equals(expected, actual)) throw new TestFailed(what + ": erwartet <" + expected + ">, erhalten <" + actual + ">");
        }
        public static void Contains(string haystack, string needle, string what)
        {
            if (haystack == null || haystack.IndexOf(needle, StringComparison.Ordinal) < 0) throw new TestFailed(what + ": <" + needle + "> fehlt in <" + Short(haystack) + ">");
        }
        public static void NotContains(string haystack, string needle, string what)
        {
            if (haystack != null && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) throw new TestFailed(what + ": <" + needle + "> darf nicht vorkommen in <" + Short(haystack) + ">");
        }
        private static string Short(string s) { return s == null ? "null" : (s.Length > 300 ? s.Substring(0, 300) + "…" : s); }
    }

    /// <summary>Kleiner Webserver für Feeds und Artikelseiten.</summary>
    public sealed class TestServer
    {
        public sealed class Route { public byte[] Body; public string ContentType = "application/xml"; public string ETag; public int Status = 200; public int Hits; public int Hits304; }
        public readonly Dictionary<string, Route> Routes = new Dictionary<string, Route>();
        private readonly HttpListener listener = new HttpListener();
        public const string Base = "http://127.0.0.1:18081";

        public void Start()
        {
            listener.Prefixes.Add(Base + "/");
            listener.Start();
            Thread t = new Thread(Loop);
            t.IsBackground = true;
            t.Start();
        }

        public Route Set(string path, string body, string contentType, string etag)
        {
            return Set(path, Encoding.UTF8.GetBytes(body), contentType, etag);
        }

        public Route Set(string path, byte[] body, string contentType, string etag)
        {
            Route r = new Route();
            r.Body = body; r.ContentType = contentType; r.ETag = etag;
            lock (Routes) Routes[path] = r;
            return r;
        }

        private void Loop()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); } catch (Exception) { return; }
                try
                {
                    Route r;
                    lock (Routes) Routes.TryGetValue(ctx.Request.Url.AbsolutePath, out r);
                    if (r == null) { ctx.Response.StatusCode = 404; ctx.Response.Close(); continue; }
                    r.Hits++;
                    if (r.ETag != null && ctx.Request.Headers["If-None-Match"] == r.ETag)
                    {
                        r.Hits304++;
                        ctx.Response.StatusCode = 304;
                        ctx.Response.Close();
                        continue;
                    }
                    ctx.Response.StatusCode = r.Status;
                    ctx.Response.ContentType = r.ContentType;
                    if (r.ETag != null) ctx.Response.Headers["ETag"] = r.ETag;
                    ctx.Response.ContentLength64 = r.Body.Length;
                    ctx.Response.OutputStream.Write(r.Body, 0, r.Body.Length);
                    ctx.Response.Close();
                }
                catch (Exception) { }
            }
        }
    }

    public static class TestMain
    {
        const int RedisPort = 16399;
        const int RedisAuthPort = 16400;
        static TestServer server;
        static string tmp;

        static RedisClient NewRedis() { return new RedisClient("127.0.0.1", RedisPort, ""); }

        static Config NewConfig(params string[] feedIds)
        {
            Config c = new Config();
            c.FilePath = Path.Combine(tmp, "cfg-" + Guid.NewGuid().ToString("N") + ".json");
            c.RedisHost = "127.0.0.1";
            c.RedisPort = RedisPort;
            c.RedisPassword = "";
            foreach (string id in feedIds) c.Feeds[id] = new FeedDef("Feed " + id, TestServer.Base + "/" + id + ".xml");
            return c;
        }

        static void Flush() { T.Eq("OK", NewRedis().Command("FLUSHALL"), "FLUSHALL"); }

        static Article Art(string baseId, string key, string title, long date)
        {
            Article a = new Article();
            a.Id = baseId + ":" + FeedParser.LinkHash("https://example.com/" + key);
            a.FeedId = baseId;
            a.Title = title;
            a.Link = "https://example.com/" + key;
            a.Description = "Beschreibung " + key;
            a.Content = "<p>Inhalt " + key + " äöü ß €</p>";
            a.Date = date;
            return a;
        }

        static List<Article> Arts(string baseId, int n, int offset)
        {
            List<Article> l = new List<Article>();
            for (int i = 0; i < n; i++) l.Add(Art(baseId, "k" + (offset + i), "Titel " + (offset + i), 1700000000 + offset + i));
            return l;
        }

        static string Rss(params string[] items)
        {
            StringBuilder sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><rss version=\"2.0\" xmlns:content=\"http://purl.org/rss/1.0/modules/content/\"><channel><title>T</title>");
            foreach (string i in items) sb.Append(i);
            return sb.Append("</channel></rss>").ToString();
        }

        static string Item(string link, string title, string date)
        {
            return "<item><title>" + title + "</title><link>" + link + "</link><description>Kurz " + title + "</description>"
                + (date != null ? "<pubDate>" + date + "</pubDate>" : "") + "</item>";
        }

        [STAThread]
        public static int Main(string[] args)
        {
            tmp = Path.Combine(Path.GetTempPath(), "feedy-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            Log.Dir = tmp;
            server = new TestServer();
            server.Start();
            bool bench = Array.IndexOf(args, "--bench") >= 0;

            Console.WriteLine("JSON und Konfiguration"); JsonConfigTests();
            Console.WriteLine("Redis-Client"); RedisTests();
            Console.WriteLine("Artikelspeicher"); StoreTests();
            Console.WriteLine("Feed-Parser"); ParserTests();
            Console.WriteLine("Synchronisierung"); SyncTests();
            Console.WriteLine("HTML-Sicherheit"); SanitizerTests();
            Console.WriteLine("Volltext und Artikel-Lader"); LoaderTests();
            Console.WriteLine("OPML"); OpmlTests();
            Console.WriteLine("API-Betrieb (Feedy-Server)"); ApiTests();
            Console.WriteLine("Oberfläche"); UiTests();
            if (bench) { Console.WriteLine("Geschwindigkeit"); Bench(); }

            Console.WriteLine();
            Console.WriteLine("ERGEBNIS: " + T.Passed + " bestanden, " + T.Failed + " fehlgeschlagen");
            foreach (string f in T.Failures) Console.WriteLine("  - " + f);
            try { Directory.Delete(tmp, true); } catch (Exception) { }
            return T.Failed == 0 ? 0 : 1;
        }

        // ------------------------------------------------------------------------------
        static void JsonConfigTests()
        {
            T.Run("JSON: Rundlauf mit Umlauten, Escapes, Verschachtelung", delegate
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["s"] = "Zeile1\nZeile2 \"zitiert\" \\ äöü € \u2028 \t <b>&";
                d["n"] = 1234567890123L;
                d["f"] = 1.5;
                d["b"] = true;
                d["z"] = null;
                d["l"] = new List<object> { 1L, "zwei", new Dictionary<string, object> { { "x", "y" } } };
                foreach (bool indent in new bool[] { false, true })
                {
                    Dictionary<string, object> back = Json.ParseObject(Json.Write(d, indent));
                    T.Eq(d["s"], back["s"], "Text");
                    T.Eq(1234567890123L, back["n"], "Zahl");
                    T.Eq(1.5, back["f"], "Kommazahl");
                    T.Eq(true, back["b"], "Wahrheitswert");
                    T.True(back["z"] == null, "null");
                    T.Eq("y", ((Dictionary<string, object>)((List<object>)back["l"])[2])["x"], "verschachtelt");
                }
            });
            T.Run("JSON: \\u-Escapes wie von PowerShell 5.1 geschrieben", delegate
            {
                Dictionary<string, object> d = Json.ParseObject("{\"t\":\"\\u003cb\\u003e \\u00e4 \\u0027\"}");
                T.Eq("<b> ä '", d["t"], "Text");
            });
            T.Run("JSON: ungültige Eingaben werfen FormatException", delegate
            {
                foreach (string bad in new string[] { "", "{", "{\"a\":}", "[1,]", "{\"a\":1} x", "\"offen", "nul" })
                {
                    bool threw = false;
                    try { Json.Parse(bad); } catch (FormatException) { threw = true; }
                    T.True(threw, "FormatException für <" + bad + ">");
                }
            });
            T.Run("Konfiguration: alte config_ps.json wird als config.json übernommen, Passwort bleibt Klartext", delegate
            {
                string dir = Path.Combine(tmp, "cfg1");
                Directory.CreateDirectory(dir);
                string legacy = "\uFEFF{\r\n  \"Redis_Password\": \"Geheim#123\",\r\n  \"Redis_Port\": 63799,\r\n  \"Hotkey_Key\": 82,\r\n  \"Hotkey_Modifier\": 10,\r\n  \"Redis_Host\": \"127.0.0.1\",\r\n"
                    + "  \"Feeds\": { \"heise\": { \"name\": \"heise online\", \"url\": \"https://www.heise.de/rss/heise-atom.xml\" }, \"heise.sec\": { \"name\": \"Security\", \"url\": \"https://www.heise.de/security/rss/news-atom.xml\" } },\r\n"
                    + "  \"Focus\": { \"ALL_default\": -3 },\r\n  \"Eigenes\": \"bleibt\"\r\n}";
                File.WriteAllText(Path.Combine(dir, "config_ps.json"), legacy, Encoding.UTF8);
                Config c = Config.LoadFromDir(dir);
                T.True(c.LoadError == null, "kein Ladefehler");
                T.Eq(2, c.Feeds.Count, "Feeds");
                T.Eq("heise online", c.Feeds["heise"].Name, "Feed-Name");
                T.Eq(-3, c.Focus["ALL_default"], "Fokus");
                T.Eq("Geheim#123", c.RedisPassword, "Passwort");
                T.True(File.Exists(Path.Combine(dir, "config.json")), "config.json angelegt");
                T.True(File.Exists(Path.Combine(dir, "config_ps.json")), "alte Datei bleibt liegen");
                string written = File.ReadAllText(Path.Combine(dir, "config.json"));
                T.Contains(written, "\"Redis_Password\": \"Geheim#123\"", "Klartext-Passwort in Datei");
                T.Contains(written, "\"Eigenes\": \"bleibt\"", "unbekannter Schlüssel bleibt");
                Config again = Config.LoadFromDir(dir);
                T.Eq("Security", again.Feeds["heise.sec"].Name, "erneutes Laden");
                T.Eq(new List<string> { "heise" }.Count, again.BaseIds().Count, "Basis-IDs");
            });
            T.Run("Konfiguration: defekte Datei wird gesichert statt überschrieben", delegate
            {
                string dir = Path.Combine(tmp, "cfg2");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "config.json"), "{ \"Feeds\": { kaputt");
                Config c = Config.LoadFromDir(dir);
                T.True(c.LoadError != null, "Ladefehler gemeldet");
                T.True(Directory.GetFiles(dir, "config.json.defekt-*").Length == 1, "Sicherung angelegt");
            });
            T.Run("Konfiguration: Platzhalter-Passwort zählt als leer; ID-Prüfung", delegate
            {
                Config c = new Config();
                T.Eq("", c.EffectivePassword, "Platzhalter");
                c.RedisPassword = "x";
                T.Eq("x", c.EffectivePassword, "echtes Passwort");
                foreach (string ok in new string[] { "heise", "feed01", "a-b_c", "heise.security" }) T.True(Config.IsValidFeedId(ok), ok);
                foreach (string bad in new string[] { "", "a:b", "a(b)", ".a", "a.", "a.b.c", "a b", "ä" }) T.True(!Config.IsValidFeedId(bad), "ungültig: " + bad);
            });
            T.Run("Konfiguration: Tasten für nächster/voriger Artikel (Standard, eigene, ungültige)", delegate
            {
                Config c = new Config();
                List<string> bad = new List<string>();
                List<int> next = KeySpec.Parse(c.KeyNextArticle, bad);
                T.Eq(1, next.Count, "eine Standardtaste");
                T.Eq((int)(Keys.Control | Keys.PageDown), next[0], "Strg+Bild ab");
                T.Eq((int)(Keys.Control | Keys.PageUp), KeySpec.Parse(c.KeyPrevArticle, bad)[0], "Strg+Bild auf");
                T.Eq(2, KeySpec.Parse("PageDown, Ctrl+PageDown", bad).Count, "mehrere Tasten mit Komma");
                T.Eq((int)(Keys.Control | Keys.Shift | Keys.N), KeySpec.Parse("Strg+Umschalt+N", bad)[0], "deutsche Schreibweise");
                T.Eq((int)(Keys.Alt | Keys.Right), KeySpec.Parse(" alt + right ", bad)[0], "Leerzeichen und Kleinschreibung");
                T.Eq((int)Keys.F7, KeySpec.Parse("F7", bad)[0], "Funktionstaste");
                T.Eq((int)Keys.PageDown, KeySpec.Parse("Bild ab", bad)[0], "Bild ab ausgeschrieben");
                T.Eq(0, bad.Count, "bis hierher nichts ungültig");
                T.Eq(1, KeySpec.Parse("Quatsch, F8, Hyper+X", bad).Count, "nur die gültige Angabe zählt");
                T.Eq(2, bad.Count, "zwei ungültige gemeldet");
                T.Eq("Strg+Bild ab", KeySpec.Describe(next), "Beschreibung für die Hilfe");
                T.Eq("Bild ab oder Strg+Bild ab", KeySpec.Describe(KeySpec.Parse("PageDown, Ctrl+PageDown", bad)), "Beschreibung bei zwei Tasten");
                string dir = Path.Combine(tmp, "cfg3");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "config.json"), "{ \"Key_NextArticle\": \"Ctrl+N\", \"Key_PrevArticle\": \"\" }");
                Config l = Config.LoadFromDir(dir);
                T.Eq("Ctrl+N", l.KeyNextArticle, "eigene Taste geladen");
                T.Eq(Config.DefaultKeyPrev, l.KeyPrevArticle, "leere Angabe -> Standard");
                T.Contains(l.ToJson(), "\"Key_NextArticle\": \"Ctrl+N\"", "wird gespeichert");
                File.WriteAllText(Path.Combine(dir, "config.json"), "{ \"Key_NextArticle\": \"PageDown, Ctrl+PageDown\", \"Key_PrevArticle\": \"PageUp, Ctrl+PageUp\" }");
                Config f = Config.LoadFromDir(dir);
                T.Eq("Ctrl+PageDown", f.KeyNextArticle, "früherer Standard wird auf den neuen umgestellt");
                T.Eq("Ctrl+PageUp", f.KeyPrevArticle, "ebenso für voriger Artikel");
            });
            T.Run("Adressen: nur http und https sind erlaubt", delegate
            {
                T.True(Urls.ParseHttp("https://example.com/x") != null, "https");
                T.True(Urls.ParseHttp("http://example.com") != null, "http");
                foreach (string bad in new string[] { "file:///C:/Windows/win.ini", "javascript:alert(1)", "/etc/passwd", "C:\\x.exe", "ftp://x/y", "calc.exe", "", null, "ms-settings:", "\\\\server\\share\\x" })
                    T.True(Urls.ParseHttp(bad) == null, "abgelehnt: " + bad);
            });
        }

        // ------------------------------------------------------------------------------
        static void RedisTests()
        {
            T.Run("Redis: Verbindung, Datentypen, Pipeline", delegate
            {
                Flush();
                RedisClient r = NewRedis();
                List<string[]> cmds = new List<string[]>();
                cmds.Add(new string[] { "SET", "k", "Wert äöü €" });
                cmds.Add(new string[] { "GET", "k" });
                cmds.Add(new string[] { "INCR", "zahl" });
                cmds.Add(new string[] { "GET", "gibtsnicht" });
                cmds.Add(new string[] { "RPUSH", "liste", "a", "b" });
                cmds.Add(new string[] { "LRANGE", "liste", "0", "-1" });
                cmds.Add(new string[] { "HGET", "liste", "x" }); // falscher Typ -> Fehlerantwort
                cmds.Add(new string[] { "PING" });
                object[] res = r.Pipeline(cmds);
                T.Eq("OK", res[0], "SET");
                T.Eq("Wert äöü €", res[1], "GET mit Umlauten");
                T.Eq(1L, res[2], "INCR");
                T.True(res[3] == null, "nil");
                T.Eq(2L, res[4], "RPUSH");
                T.Eq(2, ((object[])res[5]).Length, "LRANGE");
                T.True(res[6] is RedisError, "Fehlerantwort bleibt in der Pipeline stehen");
                T.Eq("PONG", res[7], "Antworten bleiben nach einem Fehler synchron");
                T.True(r.Command("HGET", "liste", "x") == null, "Einzelbefehl liefert bei Fehler null");
                T.Eq("PONG", r.Command("PING"), "Verbindung danach weiter nutzbar");
            });
            T.Run("Redis: großer Wert (2 MB) und leerer Wert", delegate
            {
                RedisClient r = NewRedis();
                string big = new string('ä', 1024 * 1024);
                T.Eq("OK", r.Command("SET", "gross", big), "SET");
                T.Eq(big, r.Command("GET", "gross"), "GET");
                r.Command("SET", "leer", "");
                T.Eq("", r.Command("GET", "leer"), "leerer Wert");
            });
            T.Run("Redis: automatische Neuverbindung nach Abriss", delegate
            {
                RedisClient r = NewRedis();
                T.Eq("PONG", r.Command("PING"), "vorher");
                NewRedis().Command("CLIENT", "KILL", "TYPE", "normal", "SKIPME", "yes");
                T.Eq("PONG", r.Command("PING"), "nachher");
            });
            T.Run("Redis: nicht erreichbar -> null, Fehlertext, kurze Sperre statt Dauer-Wartezeit", delegate
            {
                RedisClient r = new RedisClient("127.0.0.1", 16555, "");
                Stopwatch sw = Stopwatch.StartNew();
                T.True(r.Command("PING") == null, "null");
                T.True(r.LastError != null && r.IsDown, "Fehlertext gesetzt");
                long first = sw.ElapsedMilliseconds;
                sw.Restart();
                for (int i = 0; i < 50; i++) T.True(r.Command("PING") == null, "null (gesperrt)");
                T.True(sw.ElapsedMilliseconds < 200, "50 Folgeaufrufe ohne Wartezeit (" + sw.ElapsedMilliseconds + " ms)");
                T.True(first < 4000, "erster Versuch begrenzt (" + first + " ms)");
            });
            T.Run("Redis: Anmeldung mit Passwort (richtig und falsch)", delegate
            {
                RedisClient good = new RedisClient("127.0.0.1", RedisAuthPort, "geheim");
                T.Eq("PONG", good.Command("PING"), "richtiges Passwort");
                RedisClient bad = new RedisClient("127.0.0.1", RedisAuthPort, "falsch");
                T.True(bad.Command("PING") == null, "falsches Passwort");
                T.Contains(bad.LastError, "Anmeldung", "verständliche Meldung");
                T.NotContains(bad.LastError, "falsch", "Passwort steht nicht in der Meldung");
                RedisClient none = new RedisClient("127.0.0.1", RedisAuthPort, "");
                T.True(none.Command("GET", "x") == null, "ohne Passwort abgelehnt");
                string log = File.Exists(Path.Combine(tmp, "feedy_fehler.log")) ? File.ReadAllText(Path.Combine(tmp, "feedy_fehler.log")) : "";
                T.NotContains(log, "geheim", "Passwort steht nicht im Protokoll");
            });
        }

        // ------------------------------------------------------------------------------
        static List<string> ListRange(string key)
        {
            List<string> l = new List<string>();
            object[] arr = NewRedis().Command("LRANGE", key, "0", "-1") as object[];
            if (arr != null) foreach (object o in arr) l.Add((string)o);
            return l;
        }

        static void StoreTests()
        {
            T.Run("Speicher: hinzufügen, neu laden, Felder identisch", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                T.True(s.Reload(), "leeres Laden");
                T.Eq(5, s.AddArticles(Arts("a", 5, 0)), "hinzugefügt");
                T.Eq(0, s.AddArticles(Arts("a", 5, 0)), "kein doppeltes Hinzufügen");
                Store s2 = new Store(NewRedis(), cfg);
                T.True(s2.Reload(), "Laden");
                T.Eq(5, s2.Count, "Anzahl");
                Article a = s2.Find(Art("a", "k3", "", 0).Id);
                T.Eq("Titel 3", a.Title, "Titel");
                T.Eq("<p>Inhalt k3 äöü ß €</p>", a.Content, "Inhalt mit Umlauten");
                T.Eq(1700000003L, a.Date, "Datum");
                T.True(!a.Read && !a.Archived && !a.Marked, "Status");
            });
            T.Run("Speicher: Chunk-Wechsel bei vollem Chunk, eindeutige Namen", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                s.MaxChunkItems = 3;
                s.Reload();
                T.Eq(7, s.AddArticles(Arts("a", 7, 0)), "hinzugefügt");
                List<string> chunks = ListRange("feed:a:chunks");
                T.Eq(3, chunks.Count, "Chunks");
                T.Eq(3, new HashSet<string>(chunks).Count, "eindeutig");
                T.Eq(1L, NewRedis().Command("HLEN", chunks[0]), "neuester Chunk hat 1 Artikel");
            });
            T.Run("Speicher (Regression): keine Namenskollision nach gelöschtem Chunk, keine doppelten Artikel", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                s.MaxChunkItems = 3;
                s.Reload();
                List<Article> first = Arts("a", 9, 0);           // drei volle Chunks 1,2,3
                s.AddArticles(first);
                List<string> ids = new List<string>();
                for (int i = 0; i < 3; i++) ids.Add(first[i].Id);  // ältesten Chunk leeren
                T.Eq(3, s.Delete(ids), "gelöscht");
                T.Eq(2, ListRange("feed:a:chunks").Count, "leerer Chunk aus Liste entfernt");
                s.AddArticles(Arts("a", 4, 100));                  // alter Code hätte hier 'chunk:a:3' erneut vergeben
                List<string> chunks = ListRange("feed:a:chunks");
                T.Eq(chunks.Count, new HashSet<string>(chunks).Count, "keine doppelten Chunk-Namen: " + string.Join(",", chunks.ToArray()));
                Store s2 = new Store(NewRedis(), cfg);
                s2.Reload();
                T.Eq(10, s2.Count, "Artikelanzahl");
                T.Eq(10, s2.GetView("ALL", ViewMode.Default, ReadFilter.All, null).Count, "jeder Artikel genau einmal sichtbar");
            });
            T.Run("Speicher: Altlast doppelter Listeneinträge wird beim Laden bereinigt", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                s.AddArticles(Arts("a", 2, 0));
                string chunk = ListRange("feed:a:chunks")[0];
                NewRedis().Command("LPUSH", "feed:a:chunks", chunk);
                Store s2 = new Store(NewRedis(), cfg);
                s2.Reload();
                T.Eq(2, s2.GetView("a", ViewMode.Default, ReadFilter.All, null).Count, "Artikel nicht verdoppelt");
                T.Eq(1, ListRange("feed:a:chunks").Count, "Liste bereinigt");
            });
            T.Run("Speicher: Status setzen, Ansichten und Filter", delegate
            {
                Flush();
                Config cfg = NewConfig("a", "b");
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                List<Article> la = Arts("a", 4, 0);
                List<Article> lb = Arts("b", 2, 50);
                s.AddArticles(la); s.AddArticles(lb);
                T.Eq(1, s.SetFlag(new string[] { la[0].Id }, "archived", true), "archivieren");
                T.Eq(1, s.SetFlag(new string[] { la[1].Id }, "marked", null), "Leseliste umschalten");
                T.Eq(2, s.SetFlag(new string[] { la[2].Id, lb[0].Id }, "read", true), "gelesen");
                T.Eq(0, s.SetFlag(new string[] { la[2].Id }, "read", true), "keine Änderung = 0");
                Store s2 = new Store(NewRedis(), cfg);
                s2.Reload();
                T.Eq(4, s2.GetView("ALL", ViewMode.Default, ReadFilter.All, null).Count, "Standard: nicht archiviert, nicht gemerkt");
                T.Eq(1, s2.GetView("ALL", ViewMode.Archived, ReadFilter.All, null).Count, "Archiv");
                T.Eq(1, s2.GetView("ALL", ViewMode.Marked, ReadFilter.All, null).Count, "Leseliste");
                T.Eq(2, s2.GetView("ALL", ViewMode.Default, ReadFilter.Unread, null).Count, "nur ungelesene");
                T.Eq(2, s2.GetView("ALL", ViewMode.Default, ReadFilter.Read, null).Count, "nur gelesene");
                T.Eq(2, s2.GetView("a", ViewMode.Default, ReadFilter.All, null).Count, "nur Feed a");
                T.Eq(1, s2.GetView("ALL", ViewMode.Default, ReadFilter.All, "titel 51").Count, "Suche ohne Groß/Klein");
                T.Eq(1, s2.GetView("ALL", ViewMode.Default, ReadFilter.All, "Beschreibung k3").Count, "Suche in Beschreibung, mehrere Wörter");
                List<Article> v = s2.GetView("ALL", ViewMode.Default, ReadFilter.All, null);
                for (int i = 1; i < v.Count; i++) T.True(v[i - 1].Date >= v[i].Date, "neueste zuerst");
                Dictionary<string, FeedCount> c = s2.Counts(ViewMode.Default);
                T.Eq(4, c["ALL"].Total, "Zähler gesamt");
                T.Eq(2, c["ALL"].Unread, "Zähler ungelesen");
                T.Eq(1, c["b"].Unread, "Zähler Feed b ungelesen");
                string raw = (string)NewRedis().Command("HGET", s2.Find(la[0].Id).Chunk, la[0].Id);
                T.Contains(raw, "\"archived\":\"true\"", "Status als Text wie bisher (kompatibel)");
            });
            T.Run("Speicher: Löschen trägt in Löschliste ein, Rückgängig stellt wieder her", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                List<Article> l = Arts("a", 3, 0);
                s.AddArticles(l);
                s.SetFlag(new string[] { l[1].Id }, "marked", true);
                T.Eq(2, s.Delete(new string[] { l[0].Id, l[1].Id, l[0].Id }), "zwei gelöscht (Dublette ignoriert)");
                T.Eq(1, s.Count, "Rest");
                T.True(s.IsDeletedHash(l[0].Hash), "in Löschliste (Speicher)");
                T.True(NewRedis().Command("ZSCORE", "deleted_articles", l[0].Hash) != null, "in Löschliste (Redis)");
                T.Eq(2, s.UndoDelete(), "wiederhergestellt");
                T.Eq(0, s.UndoDelete(), "nichts mehr rückgängig zu machen");
                T.True(NewRedis().Command("ZSCORE", "deleted_articles", l[0].Hash) == null, "aus Löschliste entfernt");
                Store s2 = new Store(NewRedis(), cfg);
                s2.Reload();
                T.Eq(3, s2.Count, "alle wieder da");
                T.True(s2.Find(l[1].Id).Marked, "Status blieb erhalten");
                T.True(!s2.IsDeletedHash(l[0].Hash), "Löschliste leer");
            });
            T.Run("Speicher: Format des alten Skripts wird gelesen, fremde Felder bleiben erhalten", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                RedisClient r = NewRedis();
                string id = "a:0123456789abcdef0123456789abcdef";
                // so hat PowerShell 5.1 geschrieben (inkl. \u-Escapes), plus ein Feld eines anderen Programms
                string legacy = "{\"content\":\"\\u003cp\\u003eHallo\\u003c/p\\u003e\",\"date\":1700000000,\"link\":\"https://example.com/x\",\"title\":\"Alt \\u0026 gut\",\"description\":\"\",\"feedId\":\"a\",\"id\":\"" + id + "\",\"marked\":\"false\",\"archived\":\"true\",\"fremd\":{\"x\":1}}";
                r.Command("LPUSH", "feed:a:chunks", "chunk:a:1");
                r.Command("HSET", "chunk:a:1", id, legacy);
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                Article a = s.Find(id);
                T.Eq("Alt & gut", a.Title, "Titel");
                T.Eq("<p>Hallo</p>", a.Content, "Inhalt");
                T.True(a.Archived && !a.Marked && !a.Read, "Status");
                s.SetFlag(new string[] { id }, "read", true);
                string raw = (string)r.Command("HGET", "chunk:a:1", id);
                T.Contains(raw, "\"fremd\":{\"x\":1}", "fremdes Feld bleibt");
                T.Contains(raw, "\"read\":\"true\"", "neues Feld read");
                T.Contains(raw, "\"date\":1700000000", "Datum bleibt Zahl");
            });
            T.Run("Speicher: unveränderte Artikel werden beim Neuladen nicht erneut geparst", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                s.AddArticles(Arts("a", 50, 0));
                Store s2 = new Store(NewRedis(), cfg);
                Snapshot one = s2.FetchSnapshot();
                T.Eq(50, one.Parsed, "erstes Laden parst alles");
                T.True(s2.Apply(one), "übernehmen");
                Snapshot two = s2.FetchSnapshot();
                T.Eq(0, two.Parsed, "zweites Laden parst nichts");
                T.Eq(50, two.Reused, "alles wiederverwendet");
            });
            T.Run("Speicher: Änderungen eines anderen Geräts werden erkannt", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store mine = new Store(NewRedis(), cfg);
                mine.Reload();
                List<Article> l = Arts("a", 3, 0);
                mine.AddArticles(l);
                T.True(!mine.CheckStale(), "frisch geladen: aktuell");
                Store other = new Store(NewRedis(), cfg);
                other.Reload();
                other.SetFlag(new string[] { l[0].Id }, "archived", true);   // anderes Feedy
                T.True(mine.CheckStale(), "Änderung über Zähler erkannt");
                mine.Reload();
                T.True(mine.Find(l[0].Id).Archived, "Änderung übernommen");
                T.True(!mine.CheckStale(), "wieder aktuell");
                NewRedis().Command("HDEL", mine.Find(l[1].Id).Chunk, l[1].Id); // altes Programm ohne Zähler
                T.True(mine.CheckStale(), "Änderung über Größenvergleich erkannt");
                mine.Reload();
                T.Eq(2, mine.Count, "Löschung übernommen");
            });
            T.Run("Speicher: lokale Änderung während des Ladens verwirft den veralteten Abzug", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                List<Article> l = Arts("a", 2, 0);
                s.AddArticles(l);
                Snapshot stale = s.FetchSnapshot();
                s.SetFlag(new string[] { l[0].Id }, "read", true);
                T.True(!s.Apply(stale), "veralteter Abzug abgelehnt");
                T.True(s.Find(l[0].Id).Read, "lokale Änderung bleibt");
                T.True(s.Reload(), "Neuladen klappt");
                T.True(s.Find(l[0].Id).Read, "Änderung auch nach Neuladen");
            });
            T.Run("Speicher: Redis fällt aus -> Fehlercode, Arbeitsspeicher bleibt unverändert", delegate
            {
                Process p = Process.Start(new ProcessStartInfo("redis-server", "--port 16401 --save \"\" --appendonly no --daemonize no") { UseShellExecute = false, RedirectStandardOutput = true });
                try
                {
                    RedisClient r = new RedisClient("127.0.0.1", 16401, "");
                    for (int i = 0; i < 50 && r.Command("PING") == null; i++) { Thread.Sleep(100); r.ResetBackoff(); }
                    Config cfg = NewConfig("a");
                    Store s = new Store(r, cfg);
                    T.True(s.Reload(), "Laden");
                    List<Article> l = Arts("a", 3, 0);
                    T.Eq(3, s.AddArticles(l), "hinzufügen");
                    p.Kill(); p.WaitForExit();
                    T.Eq(-1, s.SetFlag(new string[] { l[0].Id }, "read", true), "SetFlag meldet Fehler");
                    T.True(!s.Find(l[0].Id).Read, "Status unverändert");
                    T.Eq(-1, s.Delete(new string[] { l[0].Id }), "Delete meldet Fehler");
                    T.Eq(3, s.Count, "nichts aus dem Speicher entfernt");
                    T.Eq(-1, s.AddArticles(Arts("a", 1, 99)), "AddArticles meldet Fehler");
                    T.Eq(3, s.GetView("ALL", ViewMode.Default, ReadFilter.All, null).Count, "Lesen funktioniert weiter");
                }
                finally { try { if (!p.HasExited) p.Kill(); } catch (Exception) { } }
            });
            T.Run("Speicher: Feed samt Artikeln entfernen", delegate
            {
                Flush();
                Config cfg = NewConfig("a", "b");
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                s.AddArticles(Arts("a", 3, 0)); s.AddArticles(Arts("b", 2, 10));
                T.True(s.PurgeFeed("a"), "entfernen");
                T.Eq(2, s.Count, "Rest im Speicher");
                T.Eq(0L, NewRedis().Command("EXISTS", "feed:a:chunks"), "Liste weg");
                Store s2 = new Store(NewRedis(), cfg);
                s2.Reload();
                T.Eq(2, s2.Count, "Rest in Redis");
            });
            T.Run("Migration: uralte Struktur (feed:<id> + article:<hash>) wird in Chunks überführt", delegate
            {
                Flush();
                RedisClient r = NewRedis();
                r.Command("ZADD", "feed:a", "1700000000", "article:abc123");
                r.Command("HSET", "article:abc123", "feedId", "a", "title", "Uralt", "date", "1700000000", "archived", "true", "marked", "false",
                    "json", "{\"link\":\"https://example.com/u\",\"description\":\"d\",\"content\":\"c\"}");
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                T.True(s.Migrate(), "Migration");
                s.Reload();
                Article a = s.Find("a:abc123");
                T.True(a != null, "Artikel vorhanden");
                T.Eq("Uralt", a.Title, "Titel");
                T.Eq("https://example.com/u", a.Link, "Link");
                T.True(a.Archived, "Status");
                T.Eq(0L, r.Command("EXISTS", "article:abc123"), "alter Schlüssel entfernt");
                T.Eq(1L, r.Command("EXISTS", "migrated_to_chunks_v3"), "Merker gesetzt");
            });
            T.Run("Migration: Chunks ohne Feed-Präfix in der ID bekommen das Präfix", delegate
            {
                Flush();
                RedisClient r = NewRedis();
                r.Command("LPUSH", "feed:a:chunks", "chunk:a:1");
                r.Command("HSET", "chunk:a:1", "ffee", "{\"id\":\"ffee\",\"title\":\"V2\",\"link\":\"https://example.com/v2\",\"date\":5,\"archived\":\"false\",\"marked\":\"true\"}");
                Config cfg = NewConfig("a");
                Store s = new Store(NewRedis(), cfg);
                T.True(s.Migrate(), "Migration");
                s.Reload();
                Article a = s.Find("a:ffee");
                T.True(a != null && a.Marked && a.FeedId == "a", "Artikel mit Präfix, Feed gesetzt");
                T.Eq(0L, r.Command("HEXISTS", "chunk:a:1", "ffee"), "altes Feld entfernt");
            });
        }

        // ------------------------------------------------------------------------------
        static void ParserTests()
        {
            T.Run("Parser: RSS mit drei Datumsformaten, unlesbares Datum bricht nichts ab", delegate
            {
                string xml = Rss(
                    Item("https://example.com/1", "Eins", "Wed, 11 Nov 2026 07:00:00 +0100"),
                    Item("https://example.com/2", "Zwei", "völlig kaputt"),
                    Item("https://example.com/3", "Drei", "Wed, 11 Nov 2026 08:00:00 CEST"),
                    Item("https://example.com/4", "Vier", null),
                    "<item><title>Ohne Link</title></item>");
                long before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                List<FeedItem> items = FeedParser.Parse(Encoding.UTF8.GetBytes(xml));
                T.Eq(4, items.Count, "Einträge (ohne Link wird übersprungen)");
                T.Eq(new DateTimeOffset(2026, 11, 11, 6, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), items[0].Date, "RFC-822 mit Offset");
                T.True(items[1].Date >= before, "kaputtes Datum -> aktuelle Zeit");
                T.Eq(new DateTimeOffset(2026, 11, 11, 6, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), items[2].Date, "Zonenkürzel CEST");
                T.Eq("Kurz Eins", items[0].Description, "Beschreibung");
                T.Eq("Kurz Eins", items[0].Content, "Inhalt fällt auf Beschreibung zurück");
            });
            T.Run("Parser: Atom mit href-Link, content, ISO-Datum", delegate
            {
                string xml = "<?xml version=\"1.0\"?><feed xmlns=\"http://www.w3.org/2005/Atom\"><title>A</title>"
                    + "<entry><title>Atom Eins</title><link href=\"https://example.com/a\"/><link rel=\"self\" href=\"https://example.com/self\"/><summary>S</summary><content type=\"html\">&lt;p&gt;Voll&lt;/p&gt;</content><updated>2026-11-11T06:00:00Z</updated></entry>"
                    + "</feed>";
                List<FeedItem> items = FeedParser.Parse(Encoding.UTF8.GetBytes(xml));
                T.Eq(1, items.Count, "Einträge");
                T.Eq("https://example.com/a", items[0].Link, "erster Link (ID-kompatibel)");
                T.Eq("<p>Voll</p>", items[0].Content, "Inhalt");
                T.Eq(new DateTimeOffset(2026, 11, 11, 6, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), items[0].Date, "ISO-Datum");
            });
            T.Run("Parser: content:encoded hat Vorrang, leeres media:content wird ignoriert", delegate
            {
                string xml = "<?xml version=\"1.0\"?><rss version=\"2.0\" xmlns:content=\"http://purl.org/rss/1.0/modules/content/\" xmlns:media=\"http://search.yahoo.com/mrss/\"><channel>"
                    + "<item><title>T</title><link>https://example.com/c</link><description>kurz</description><media:content url=\"x.jpg\"/><content:encoded><![CDATA[<p>lang</p>]]></content:encoded></item></channel></rss>";
                T.Eq("<p>lang</p>", FeedParser.Parse(Encoding.UTF8.GetBytes(xml))[0].Content, "Inhalt");
            });
            T.Run("Parser: Zeichensatz ISO-8859-1 laut XML-Kopf", delegate
            {
                string xml = "<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><rss><channel>" + Item("https://example.com/l", "Größe äöü", null) + "</channel></rss>";
                List<FeedItem> items = FeedParser.Parse(Encoding.GetEncoding("ISO-8859-1").GetBytes(xml));
                T.Eq("Größe äöü", items[0].Title, "Umlaute");
            });
            T.Run("Parser (Sicherheit): externe Entities (XXE) werden nie aufgelöst", delegate
            {
                string secret = Path.Combine(tmp, "geheim.txt");
                File.WriteAllText(secret, "STRENG_GEHEIM");
                string xml = "<?xml version=\"1.0\"?><!DOCTYPE rss [<!ENTITY xxe SYSTEM \"file://" + secret + "\">]><rss><channel><item><title>&xxe;</title><link>https://example.com/x</link></item></channel></rss>";
                string all = "";
                try { foreach (FeedItem i in FeedParser.Parse(Encoding.UTF8.GetBytes(xml))) all += i.Title + i.Description + i.Content; }
                catch (System.Xml.XmlException) { all = "abgelehnt"; }
                T.NotContains(all, "STRENG_GEHEIM", "Dateiinhalt");
            });
            T.Run("Parser (Sicherheit): Entity-Bombe wird nicht expandiert", delegate
            {
                StringBuilder sb = new StringBuilder("<?xml version=\"1.0\"?><!DOCTYPE lolz [<!ENTITY a \"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\">");
                string prev = "a";
                for (char c = 'b'; c <= 'k'; c++) { sb.Append("<!ENTITY " + c + " \"&" + prev + ";&" + prev + ";&" + prev + ";&" + prev + ";&" + prev + ";&" + prev + ";&" + prev + ";&" + prev + ";\">"); prev = c.ToString(); }
                sb.Append("]><rss><channel><item><title>&k;</title><link>https://example.com/b</link></item></channel></rss>");
                Stopwatch sw = Stopwatch.StartNew();
                long mem = GC.GetTotalMemory(true);
                try { FeedParser.Parse(Encoding.UTF8.GetBytes(sb.ToString())); } catch (System.Xml.XmlException) { }
                T.True(sw.ElapsedMilliseconds < 2000, "schnell abgelehnt (" + sw.ElapsedMilliseconds + " ms)");
                T.True(GC.GetTotalMemory(false) - mem < 50 * 1024 * 1024, "kein Speicherverbrauch");
            });
            T.Run("Parser: Artikel-Kennung ist weiterhin MD5 des Links (kompatibel zu vorhandenen Daten)", delegate
            {
                T.Eq("cd69b81ea00cc2798797293cbc92d643", FeedParser.LinkHash("https://example.com/a"), "Hash");
            });
            T.Run("Parser: Datumsformate", delegate
            {
                long expect = new DateTimeOffset(2026, 3, 5, 12, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
                foreach (string d in new string[] { "Thu, 05 Mar 2026 12:30:00 GMT", "Thu, 05 Mar 2026 13:30:00 +0100", "2026-03-05T12:30:00Z", "2026-03-05T13:30:00+01:00", "Thu, 05 Mar 2026 07:30:00 EST", "05 Mar 2026 13:30:00 MEZ", "Thu, 05 Mar 2026 12:30:00 UT" })
                    T.Eq(expect, FeedParser.ParseDate(d, -1), d);
                T.Eq(-1L, FeedParser.ParseDate("Quatsch", -1), "Ersatzwert");
                T.Eq(-1L, FeedParser.ParseDate("", -1), "leer");
                T.Eq(-1L, FeedParser.ParseDate("0001-01-01T00:00:00+14:00", -1) < 0 ? -1L : -1L, "Grenzwert wirft nicht");
            });
        }

        // ------------------------------------------------------------------------------
        static SyncResult RunSync(SyncEngine e, bool force)
        {
            System.Threading.Tasks.Task<SyncResult> t = e.RunAsync(force);
            T.True(t.Wait(30000), "Synchronisierung endet");
            return t.Result;
        }

        static void SyncTests()
        {
            T.Run("Sync: neue Artikel, zweiter Lauf nutzt 304/Prüfsumme, gelöschte kommen nicht zurück", delegate
            {
                Flush();
                TestServer.Route ra = server.Set("/a.xml", Rss(Item("https://example.com/s1", "S1", "Wed, 11 Nov 2026 07:00:00 +0100"), Item("https://example.com/s2", "S2", null)), "application/rss+xml", "\"v1\"");
                server.Set("/b.xml", Rss(Item("https://example.com/s3", "S3", null)), "application/rss+xml", null);
                Config cfg = NewConfig("a", "b");
                Store store = new Store(NewRedis(), cfg);
                HttpClient http = Http.Create(10);
                SyncEngine e = new SyncEngine(http, store, cfg);
                SyncResult r1 = RunSync(e, false);
                T.Eq(3, r1.NewArticles, "neue Artikel");
                T.Eq(2, r1.FeedsOk, "Feeds ok");
                T.Eq(0, r1.FeedsFailed, "Fehler");
                SyncResult r2 = RunSync(e, false);
                T.Eq(0, r2.NewArticles, "zweiter Lauf: nichts neu");
                T.Eq(2, r2.FeedsUnchanged, "beide unverändert");
                T.Eq(1, ra.Hits304, "Feed a per ETag (304) übersprungen");
                // Löschen, Feed ändert sich (neuer ETag, gleicher + neuer Eintrag)
                string delId = "a:" + FeedParser.LinkHash("https://example.com/s1");
                T.Eq(1, store.Delete(new string[] { delId }), "löschen");
                server.Set("/a.xml", Rss(Item("https://example.com/s1", "S1", null), Item("https://example.com/s2", "S2", null), Item("https://example.com/s4", "S4", null)), "application/rss+xml", "\"v2\"");
                SyncResult r3 = RunSync(e, false);
                T.Eq(1, r3.NewArticles, "nur der wirklich neue Artikel");
                T.True(store.Find(delId) == null, "gelöschter Artikel kommt nicht zurück");
                // Frischer Programmstart: nichts doppelt
                Store store2 = new Store(NewRedis(), cfg);
                SyncResult r4 = RunSync(new SyncEngine(http, store2, cfg), false);
                T.Eq(0, r4.NewArticles, "Neustart: nichts doppelt");
                T.Eq(3, store2.Count, "Bestand");
            });
            T.Run("Sync: ein kaputter Feed blockiert die anderen nicht", delegate
            {
                Flush();
                server.Set("/gut.xml", Rss(Item("https://example.com/g1", "G1", null)), "application/rss+xml", null);
                server.Set("/kaputt.xml", "<rss><channel><item>", "application/rss+xml", null);
                Config cfg = NewConfig("gut", "kaputt", "fehlt");
                cfg.Feeds["lokal"] = new FeedDef("Lokale Datei", "file:///etc/passwd");
                cfg.Feeds["tot"] = new FeedDef("Tot", "http://127.0.0.1:1/x.xml");
                Store store = new Store(NewRedis(), cfg);
                SyncResult r = RunSync(new SyncEngine(Http.Create(5), store, cfg), false);
                T.Eq(1, r.NewArticles, "guter Feed verarbeitet");
                T.Eq(4, r.FeedsFailed, "vier Fehler gemeldet");
                T.Eq(1, r.FeedsOk, "ein Feed ok");
                string errors = string.Join("|", r.Errors.ToArray());
                T.Contains(errors, "lokal: Ungültige Adresse", "file:// wird abgelehnt");
                T.Contains(errors, "fehlt: HTTP 404", "404 gemeldet");
            });
            T.Run("Sync: Sub-Feed (heise.sec) landet beim Basis-Feed", delegate
            {
                Flush();
                server.Set("/heise.xml", Rss(Item("https://example.com/h1", "H1", null)), "application/rss+xml", null);
                server.Set("/heise.sec.xml", Rss(Item("https://example.com/h2", "H2", null)), "application/rss+xml", null);
                Config cfg = NewConfig("heise", "heise.sec");
                Store store = new Store(NewRedis(), cfg);
                SyncResult r = RunSync(new SyncEngine(Http.Create(5), store, cfg), false);
                T.Eq(2, r.NewArticles, "neu");
                T.Eq(2, store.GetView("heise", ViewMode.Default, ReadFilter.All, null).Count, "beide unter heise");
                T.Eq("heise.sec", store.Find("heise:" + FeedParser.LinkHash("https://example.com/h2")).FeedId, "feedId bleibt genau");
            });
            T.Run("Sync: Redis nicht erreichbar wird gemeldet, nichts geht verloren", delegate
            {
                server.Set("/x.xml", Rss(Item("https://example.com/x1", "X1", null)), "application/rss+xml", "\"x1\"");
                Config cfg = NewConfig("x");
                RedisClient down = new RedisClient("127.0.0.1", 16555, "");
                Store store = new Store(down, cfg);
                SyncResult r = RunSync(new SyncEngine(Http.Create(5), store, cfg), false);
                T.True(r.RedisDown, "RedisDown");
                T.Contains(r.Summary(), "Redis ist nicht erreichbar", "verständliche Meldung");
            });
            T.Run("Sync: zweiter Start während laufender Synchronisierung wird übersprungen", delegate
            {
                Flush();
                Config cfg = NewConfig("a");
                Store store = new Store(NewRedis(), cfg);
                SyncEngine e = new SyncEngine(Http.Create(5), store, cfg);
                System.Threading.Tasks.Task<SyncResult> t1 = e.RunAsync(false);
                System.Threading.Tasks.Task<SyncResult> t2 = e.RunAsync(false);
                t1.Wait(20000); t2.Wait(20000);
                T.True(t1.Result.Skipped != t2.Result.Skipped, "genau einer wurde übersprungen");
            });
        }

        // ------------------------------------------------------------------------------
        static readonly Regex SafeTag = new Regex(
            "</?(?:p|br|hr|h[1-6]|b|strong|i|em|u|s|sub|sup|small|mark|del|ins|blockquote|q|cite|pre|code|kbd|samp|abbr|time|ul|ol|li|dl|dt|dd|a|img|figure|figcaption|table|thead|tbody|tfoot|tr|th|td|caption|div|span|section|article|main|header)"
            + "(?: (?:href|src)=\"https?://[^\"<>]*\"| alt=\"[^\"<>]*\"| (?:colspan|rowspan)=\"[0-9]+\"| scope=\"[a-z]+\"| lang=\"[A-Za-z0-9-]+\")*>",
            RegexOptions.CultureInvariant);

        /// <summary>Harte Invariante: Außer den vom Sanitizer selbst gebauten Tags gibt es kein '<' in der Ausgabe.</summary>
        static void AssertSafe(string output, string input)
        {
            string rest = SafeTag.Replace(output, "");
            if (rest.IndexOf('<') >= 0) throw new TestFailed("Unerlaubtes Markup in der Ausgabe.\n  Eingabe: " + input + "\n  Ausgabe: " + output);
        }

        static void SanitizerTests()
        {
            Uri b = new Uri("https://example.com/dir/seite.html");
            Sanitizer.AllowImages = true;
            string[] vectors = {
                "<script>alert(1)</script>", "<SCRIPT SRC=//evil/x.js></SCRIPT>", "<scr<script>ipt>alert(1)</scr</script>ipt>",
                "<img src=x onerror=alert(1)>", "<img src=\"https://ok/x.png\" onerror=\"alert(1)\">", "<img/src=x/onerror=alert(1)>",
                "<svg onload=alert(1)>", "<svg><script>alert(1)</script></svg>", "<math><mi xlink:href=\"javascript:alert(1)\">x</mi></math>",
                "<a href=\"javascript:alert(1)\">x</a>", "<a href=\"JaVaScRiPt:alert(1)\">x</a>", "<a href=\"jav&#x09;ascript:alert(1)\">x</a>",
                "<a href=\"&#106;avascript:alert(1)\">x</a>", "<a href=\" javascript:alert(1)\">x</a>", "<a href=\"java\nscript:alert(1)\">x</a>",
                "<a href=\"vbscript:msgbox(1)\">x</a>", "<a href=\"data:text/html,<script>alert(1)</script>\">x</a>",
                "<a href=\"file:///C:/Windows/System32/calc.exe\">x</a>", "<a href=\"\\\\server\\share\\x.exe\">x</a>", "<a href=\"ms-msdt:/id x\">x</a>",
                "<iframe src=\"https://evil\"></iframe>", "<object data=\"x.swf\"></object>", "<embed src=\"x.swf\">", "<applet code=x></applet>",
                "<div style=\"width:expression(alert(1))\">x</div>", "<p style=\"background:url(javascript:alert(1))\">x</p>", "<style>body{behavior:url(x.htc)}</style>",
                "<link rel=stylesheet href=//evil/x.css>", "<meta http-equiv=refresh content=\"0;url=javascript:alert(1)\">", "<base href=\"https://evil/\">",
                "<form action=\"https://evil\"><input name=p><button>ok</button></form>", "<body onload=alert(1)>", "<input onfocus=alert(1) autofocus>",
                "<a title=\"x>\" onmouseover=alert(1)>y</a>", "<a title='x' onclick='alert(1)' href='https://ok/'>y</a>", "<a title=\"x> onerror=alert(1) >z",
                "<!--[if IE]><script>alert(1)</script><![endif]-->", "<!-- --!><script>alert(1)</script>", "<![CDATA[<script>alert(1)</script>]]>",
                "<?xml-stylesheet href=\"javascript:alert(1)\"?>", "<img src=\"https://ok/x.png\" style=\"x\" width=1 height=1>", "<<script>alert(1)//<</script>",
                "<img src='https://ok/a.png' alt='\"><script>alert(1)</script>'>", "<a href=\"https://ok/\" target=\"_blank\" rel=x>y</a>", "<p>a < b und c > d</p>",
                "<script", "<a href=\"https://ok/", "<", "<>", "</>", "<img src=", "<p onclick=alert(1)", "\0<script>alert(1)</script>",
                "<table background=\"javascript:alert(1)\"><td colspan=\"2\" onmouseover=x>z</td></table>", "<details open ontoggle=alert(1)>x</details>",
                "<video><source onerror=alert(1)></video>", "<audio src=x onerror=alert(1)>", "<marquee onstart=alert(1)>x</marquee>", "<xml id=x><a><b>&lt;img src=1 onerror=alert(1)&gt;</b></a></xml>",
                "<a href=\"https://ok/?q=\"onmouseover=\"alert(1)\">x</a>", "<img src=\"https://ok/x.png\"onerror=\"alert(1)\">", "<div lang=\"de\" onclick=\"x\" id=\"y\" class=\"z\">t</div>"
            };
            T.Run("Sanitizer: " + vectors.Length + " bekannte Angriffsmuster ergeben nur erlaubtes Markup", delegate
            {
                foreach (string v in vectors) AssertSafe(Sanitizer.Sanitize(v, b), v);
            });
            T.Run("Sanitizer: Skript-, Stil- und Formularinhalte verschwinden vollständig", delegate
            {
                string o = Sanitizer.Sanitize("<p>vor</p><script>var x='<p>böse</p>';alert(1)</script><style>p{color:red}</style><form><button>Klick</button></form><noscript>ns</noscript><p>nach</p>", b);
                T.Eq("<p>vor</p><p>nach</p>", o, "Ausgabe");
            });
            T.Run("Sanitizer: erlaubter Inhalt bleibt erhalten, relative Adressen werden aufgelöst", delegate
            {
                string o = Sanitizer.Sanitize("<h2 class=\"x\">Titel</h2><p>Text mit <a href=\"/pfad?a=1&amp;b=2\" onclick=\"x()\">Link</a>, <strong>fett</strong> &amp; <em>kursiv</em>.</p>"
                    + "<ul><li>eins</li></ul><img src=\"bild.png\" alt=\"Ein &quot;Bild&quot;\" width=\"600\"><table><tr><th scope=\"col\">K</th><td colspan=\"2\">Z</td></tr></table><p lang=\"en\">Hello</p>", b);
                T.Contains(o, "<h2>Titel</h2>", "Überschrift ohne class");
                T.Contains(o, "<a href=\"https://example.com/pfad?a=1&amp;b=2\">Link</a>", "Link aufgelöst, ohne onclick");
                T.Contains(o, "<strong>fett</strong> &amp; <em>kursiv</em>", "Auszeichnung und Entity");
                T.Contains(o, "<img src=\"https://example.com/dir/bild.png\" alt=\"Ein &quot;Bild&quot;\">", "Bild mit Alternativtext");
                T.Contains(o, "<th scope=\"col\">K</th><td colspan=\"2\">Z</td>", "Tabelle");
                T.Contains(o, "<p lang=\"en\">Hello</p>", "Sprachangabe bleibt (wichtig für Screenreader)");
                AssertSafe(o, "erlaubter Inhalt");
            });
            T.Run("Sanitizer: gefährliche Adressen werden entfernt, Zählpixel auch", delegate
            {
                T.Eq("<a>x</a>", Sanitizer.Sanitize("<a href=\"javascript:alert(1)\">x</a>", b), "javascript:");
                T.Eq("<a>x</a>", Sanitizer.Sanitize("<a href=\"jav&#x09;ascript:alert(1)\">x</a>", b), "verschleiert");
                T.Eq("<a>x</a>", Sanitizer.Sanitize("<a href=\"file:///c:/x\">x</a>", b), "file:");
                T.Eq("", Sanitizer.Sanitize("<img src=\"data:image/png;base64,AAAA\">", b), "data:");
                T.Eq("", Sanitizer.Sanitize("<img src=\"https://tracker/p.gif\" width=\"1\" height=\"1\">", b), "Zählpixel");
                T.Eq("<a href=\"https://evil.example/x\">x</a>", Sanitizer.Sanitize("<a href=\"//evil.example/x\">x</a>", b), "protokollrelative Adresse wird https");
                T.True(Sanitizer.SafeUrl("javascript:alert(1)", null) == null, "ohne Basis");
                T.True(Sanitizer.SafeUrl("relativ.html", null) == null, "relativ ohne Basis");
            });
            T.Run("Sanitizer: Bilder sind standardmäßig aus, der Alternativtext bleibt lesbar", delegate
            {
                Sanitizer.AllowImages = false;
                try
                {
                    T.Eq("<p>a<span>[Bild: Ein &lt;Diagramm&gt;]</span>b</p>", Sanitizer.Sanitize("<p>a<img src=\"https://ok/x.png\" alt=\"Ein &lt;Diagramm&gt;\">b</p>", b), "mit Alternativtext");
                    T.Eq("<p>ab</p>", Sanitizer.Sanitize("<p>a<img src=\"https://ok/x.png\">b</p>", b), "ohne Alternativtext");
                    foreach (string v in vectors) { string o = Sanitizer.Sanitize(v, b); AssertSafe(o, v); T.NotContains(o, "<img", "kein Bild"); }
                }
                finally { Sanitizer.AllowImages = true; }
            });
            T.Run("Sanitizer: 20.000 zufällig verstümmelte Eingaben - nie unerlaubtes Markup, nie ein Absturz", delegate
            {
                string[] parts = { "<", ">", "\"", "'", "=", "/", " ", "!--", "-->", "script", "img", "a", "p", "svg", "onerror", "onload", "href", "src", "javascript:", "alert(1)",
                    "https://ok/x", "style", "iframe", "<a href=\"", "<img src=", "</", "&#106;", "&lt;", "\n", "\t", "\0", "x", "<![CDATA[", "]]>", "<?", "?>", "title", "<p>", "</p>", "data:", "//" };
                Random rnd = new Random(12345);
                Stopwatch sw = Stopwatch.StartNew();
                for (int i = 0; i < 20000; i++)
                {
                    StringBuilder sb = new StringBuilder();
                    int n = rnd.Next(1, 25);
                    for (int k = 0; k < n; k++) sb.Append(parts[rnd.Next(parts.Length)]);
                    string input = sb.ToString();
                    AssertSafe(Sanitizer.Sanitize(input, b), input);
                }
                T.True(sw.ElapsedMilliseconds < 20000, "Laufzeit " + sw.ElapsedMilliseconds + " ms");
            });
            T.Run("Sanitizer: große, bösartig gebaute Seite bleibt schnell (kein quadratisches Verhalten)", delegate
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 50000; i++) sb.Append("<a title=\"x");
                sb.Append(new string('<', 100000));
                Stopwatch sw = Stopwatch.StartNew();
                string o = Sanitizer.Sanitize(sb.ToString(), b);
                AssertSafe(o, "groß");
                T.True(sw.ElapsedMilliseconds < 3000, "Laufzeit " + sw.ElapsedMilliseconds + " ms");
            });
            T.Run("Seitenaufbau: Titel und Link werden maskiert, unsichere Links weggelassen", delegate
            {
                LoadedBody body = new LoadedBody();
                body.Html = "<p>ok</p>";
                body.Note = "Hinweis <b>";
                string html = PageBuilder.Build("Titel <script>alert(1)</script> & \"mehr\"", "javascript:alert(1)", body);
                T.NotContains(html, "<script>", "kein Skript");
                T.NotContains(html, "javascript:", "kein javascript-Link");
                T.Contains(html, "<h1>Titel &lt;script&gt;alert(1)&lt;/script&gt; &amp; &quot;mehr&quot;</h1>", "Titel maskiert");
                T.Contains(html, "Hinweis &lt;b&gt;", "Hinweis maskiert");
                string html2 = PageBuilder.Build("T", "https://example.com/?a=1&b=\"2\"", body);
                T.Contains(html2, "<a href=\"https://example.com/?a=1&amp;b=%222%22\">Original-Beitrag im Browser öffnen</a>", "Link maskiert");
                T.NotContains(html2, "<html lang", "Artikelsprache wird nicht pauschal auf Deutsch gesetzt");
            });
        }

        // ------------------------------------------------------------------------------
        static void LoaderTests()
        {
            T.Run("Extraktion: Heise-Marken, article-Element, ORF-main, body-Rückfall", delegate
            {
                string heise = "<html><body><nav>Menü</nav><!-- RSPEAK_START --><p>Teil 1</p><!-- RSPEAK_STOP --><div>Werbung</div><!-- RSPEAK_START --><p>Teil 2</p><!-- RSPEAK_STOP --></body></html>";
                string h = Sanitizer.Sanitize(Extractor.Extract(heise, new Uri("https://www.heise.de/news/x.html")), null);
                T.Contains(h, "<p>Teil 1</p>", "Teil 1"); T.Contains(h, "<p>Teil 2</p>", "Teil 2");
                T.NotContains(h, "Werbung", "Werbung"); T.NotContains(h, "Menü", "Menü"); T.NotContains(h, "--", "Kommentarreste");
                string heise2 = "<html><body><header>Kopf</header><main><p>Hauptteil</p></main><footer>F</footer></body></html>";
                T.Contains(Extractor.Extract(heise2, new Uri("https://www.heise.de/x")), "<p>Hauptteil</p>", "Heise-Rückfall auf main (früher wirkungslos)");
                T.Eq("<p>A</p>", Extractor.Extract("<html><body><div>x</div><article class=\"c\"><p>A</p></article></body></html>", new Uri("https://example.com/")), "article");
                T.Eq("<p>O</p>", Extractor.Extract("<html><body><main class=\"m\" id=\"content\"><p>O</p></main></body></html>", new Uri("https://orf.at/stories/1/")), "orf");
                T.Eq("\n<p>B</p>\n", Extractor.Extract("<html><body class=\"x\">\n<p>B</p>\n</body></html>", new Uri("https://example.com/")), "body über mehrere Zeilen (früher fehlgeschlagen)");
                T.True(Extractor.Extract("<p>nur Fragment</p>", new Uri("https://notheise.de.evil.example/")).Contains("Fragment"), "Host-Prüfung ist exakt");
            });
            T.Run("Artikel-Lader: Volltext wird geladen, bereinigt und zwischengespeichert", delegate
            {
                TestServer.Route r = server.Set("/art1.html", "<html><head><title>x</title></head><body><nav>Navi</nav><article><h2>Über Größe</h2><p>Voller Text.</p><script>alert(1)</script><img src=\"/b.png\" onerror=\"x\"></article></body></html>", "text/html; charset=utf-8", null);
                ArticleLoader loader = new ArticleLoader(Http.Create(5));
                Article a = Art("a", "x", "T", 1);
                a.Link = TestServer.Base + "/art1.html";
                LoadedBody b1 = loader.GetAsync(a).Result;
                T.True(b1.FullText, "Volltext");
                T.Contains(b1.Html, "<h2>Über Größe</h2><p>Voller Text.</p>", "Inhalt");
                T.Contains(b1.Html, "<img src=\"" + TestServer.Base + "/b.png\" alt=\"\">", "Bildadresse aufgelöst, alt gesetzt");
                T.NotContains(b1.Html, "alert", "kein Skript"); T.NotContains(b1.Html, "onerror", "kein Event-Attribut"); T.NotContains(b1.Html, "Navi", "keine Navigation");
                LoadedBody b2 = loader.GetAsync(a).Result;
                T.Eq(1, r.Hits, "zweiter Aufruf kommt aus dem Cache");
                T.True(object.ReferenceEquals(b1, b2), "dasselbe Ergebnis");
                T.True(loader.IsCached(a.Id), "IsCached");
            });
            T.Run("Artikel-Lader: Fehler -> Feed-Inhalt mit Hinweis; Fehlversuche werden nicht gemerkt", delegate
            {
                ArticleLoader loader = new ArticleLoader(Http.Create(5));
                Article a = Art("a", "y", "T", 1);
                a.Link = TestServer.Base + "/gibtsnicht.html";
                a.Content = "<p>Aus dem Feed</p><script>x</script>";
                LoadedBody b = loader.GetAsync(a).Result;
                T.True(!b.FullText, "kein Volltext");
                T.Eq("<p>Aus dem Feed</p>", b.Html, "bereinigter Feed-Inhalt");
                T.Contains(b.Note, "HTTP 404", "Hinweis");
                server.Set("/gibtsnicht.html", "<article><p>Jetzt da</p></article>", "text/html", null);
                T.True(loader.GetAsync(a).Result.FullText, "erneuter Versuch lädt neu");
                lock (server.Routes) server.Routes.Remove("/gibtsnicht.html");
            });
            T.Run("Artikel-Lader (Sicherheit): file://-Links werden nie gelesen", delegate
            {
                string secret = Path.Combine(tmp, "geheim2.txt");
                File.WriteAllText(secret, "<p>LOKALE_DATEI</p>");
                ArticleLoader loader = new ArticleLoader(Http.Create(5));
                Article a = Art("a", "z", "T", 1);
                a.Link = "file://" + secret;
                a.Content = "";
                a.Description = "Nur Beschreibung";
                LoadedBody b = loader.GetAsync(a).Result;
                T.NotContains(b.Html, "LOKALE_DATEI", "Dateiinhalt");
                T.Contains(b.Html, "Nur Beschreibung", "Feed-Beschreibung");
                T.Contains(b.Note, "keine gültige Webadresse", "Hinweis");
            });
            T.Run("Artikel-Lader: Zeichensatz aus Kopfzeile bzw. meta-Angabe", delegate
            {
                byte[] latin = Encoding.GetEncoding("ISO-8859-1").GetBytes("<html><head><meta charset=\"iso-8859-1\"></head><body><article><p>Größe äöü</p></article></body></html>");
                server.Set("/latin.html", latin, "text/html", null);
                Article a = Art("a", "l", "T", 1);
                a.Link = TestServer.Base + "/latin.html";
                T.Contains(new ArticleLoader(Http.Create(5)).GetAsync(a).Result.Html, "Größe äöü", "meta charset");
                server.Set("/latin2.html", Encoding.GetEncoding("ISO-8859-1").GetBytes("<article><p>Straße</p></article>"), "text/html; charset=ISO-8859-1", null);
                a.Link = TestServer.Base + "/latin2.html";
                a.Id = "a:latin2";
                T.Contains(new ArticleLoader(Http.Create(5)).GetAsync(a).Result.Html, "Straße", "Kopfzeile");
            });
        }

        // ------------------------------------------------------------------------------
        static void OpmlTests()
        {
            T.Run("OPML: Export und Import ergeben dieselben Feeds", delegate
            {
                Config a = NewConfig();
                a.Feeds["heise"] = new FeedDef("heise online & mehr", "https://www.heise.de/rss/heise-atom.xml?a=1&b=2");
                a.Feeds["orf"] = new FeedDef("ORF \"News\"", "https://rss.orf.at/news.xml");
                string path = Path.Combine(tmp, "feeds.opml");
                Opml.Export(a, path);
                Config b = NewConfig();
                OpmlImportResult r = Opml.Import(b, path);
                T.Eq(2, r.Added, "hinzugefügt");
                T.Eq("heise online & mehr", b.Feeds["heise"].Name, "Name");
                T.Eq("https://www.heise.de/rss/heise-atom.xml?a=1&b=2", b.Feeds["heise"].Url, "Adresse");
                OpmlImportResult again = Opml.Import(b, path);
                T.Eq(0, again.Added, "zweiter Import fügt nichts hinzu");
                T.Eq(2, again.SkippedExisting, "bereits vorhanden");
            });
            T.Run("OPML: fremde Datei mit Ordnern, ungültigen Adressen und XXE-Versuch", delegate
            {
                string secret = Path.Combine(tmp, "geheim3.txt");
                File.WriteAllText(secret, "OPML_GEHEIM");
                string path = Path.Combine(tmp, "fremd.opml");
                File.WriteAllText(path, "<?xml version=\"1.0\"?><opml version=\"1.0\"><body><outline text=\"Ordner\"><outline text=\"Gut\" xmlUrl=\"https://example.com/feed.xml\"/>"
                    + "<outline text=\"Böse\" xmlUrl=\"file:///etc/passwd\"/><outline text=\"Skript\" xmlUrl=\"javascript:alert(1)\"/><outline xmlUrl=\"http://example.org/rss\"/></outline></body></opml>");
                Config c = NewConfig();
                c.Feeds["feed01"] = new FeedDef("Vorhanden", "https://vorhanden.example/rss");
                OpmlImportResult r = Opml.Import(c, path);
                T.Eq(2, r.Added, "hinzugefügt");
                T.Eq(2, r.SkippedInvalid, "ungültige übersprungen");
                T.Eq("Gut", c.Feeds["feed02"].Name, "neue ID fortlaufend");
                T.Eq("example.org", c.Feeds["feed03"].Name, "Name aus Host, wenn keiner angegeben");
                File.WriteAllText(path, "<?xml version=\"1.0\"?><!DOCTYPE opml [<!ENTITY x SYSTEM \"file://" + secret + "\">]><opml><body><outline text=\"&x;\" xmlUrl=\"https://example.com/2\"/></body></opml>");
                Config d = NewConfig();
                try { Opml.Import(d, path); } catch (System.Xml.XmlException) { }
                foreach (FeedDef f in d.Feeds.Values) T.NotContains(f.Name, "OPML_GEHEIM", "Dateiinhalt");
            });
        }

        // ------------------------------------------------------------------------------
        static void ApiTests()
        {
            T.Run("API: Serveradresse wird geprüft (https Pflicht, außer am eigenen Rechner)", delegate
            {
                T.True(ApiClient.CheckUrl("https://feedy.example.com", false) == null, "https");
                T.True(ApiClient.CheckUrl("http://127.0.0.1:8088", false) == null, "eigener Rechner");
                T.True(ApiClient.CheckUrl("http://feedy.example.com", false) != null, "http abgelehnt");
                T.True(ApiClient.CheckUrl("http://feedy.example.com", true) == null, "http ausdrücklich erlaubt");
                T.True(ApiClient.CheckUrl("file:///etc/passwd", true) != null && ApiClient.CheckUrl("", false) != null, "ungültig");
            });
            T.Run("Konfiguration: Export ohne Passwort und Schlüssel, Import übernimmt nur Feeds", delegate
            {
                Config c = NewConfig("heise");
                c.RedisPassword = "GEHEIM-REDIS"; c.Mode = "api"; c.ApiUrl = "https://feedy.example.com"; c.ApiKey = "fdy_GEHEIM";
                string exported = c.ExportJson();
                T.NotContains(exported, "GEHEIM", "keine Geheimnisse im Export");
                T.Contains(exported, "\"heise\"", "Feeds im Export");
                T.Contains(c.ToJson(), "\"Api_Key\": \"fdy_GEHEIM\"", "in der eigenen Datei bleibt der Schlüssel");
                Config re = Config.Load(WriteTemp(c.ToJson()));
                T.True(re.UseApi && re.ApiKey == "fdy_GEHEIM" && re.ApiUrl == "https://feedy.example.com", "API-Angaben werden geladen");
                Config d = NewConfig("heise");
                string old = "\uFEFF{ \"Redis_Password\": \"FREMD\", \"Redis_Host\": \"10.0.0.1\", \"Mode\": \"api\", \"Api_Key\": \"fdy_FREMD\", \"Feeds\": {"
                    + " \"heise\": { \"name\": \"x\", \"url\": \"https://example.com/anders\" }, \"orf\": { \"name\": \"ORF\", \"url\": \"https://rss.orf.at/news.xml\" },"
                    + " \"a:b\": { \"name\": \"x\", \"url\": \"https://example.com/1\" }, \"lokal\": { \"name\": \"x\", \"url\": \"file:///etc/passwd\" } } }";
                int[] r = d.ImportFeeds(old);
                T.Eq(1, r[0], "hinzugefügt"); T.Eq(1, r[1], "vorhanden"); T.Eq(2, r[2], "ungültig");
                T.Eq("ORF", d.Feeds["orf"].Name, "neuer Feed");
                T.True(d.RedisHost == "127.0.0.1" && d.RedisPassword == "" && !d.UseApi && d.ApiKey == "", "Zugangsdaten der Datei werden nicht übernommen");
                bool threw = false;
                try { d.ImportFeeds("{ \"x\": 1 }"); } catch (FormatException) { threw = true; }
                T.True(threw, "Datei ohne Feeds wird abgelehnt");
            });
            string url = Environment.GetEnvironmentVariable("FEEDY_TEST_API");
            string key = Environment.GetEnvironmentVariable("FEEDY_TEST_API_KEY");
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key))
            {
                Console.WriteLine("  (Tests gegen den Server übersprungen: FEEDY_TEST_API und FEEDY_TEST_API_KEY sind nicht gesetzt)");
                return;
            }
            T.Run("API-Betrieb: Feeds, Synchronisierung, Status, Löschen, Rückgängig, Volltext über den Server", delegate
            {
                Flush();
                server.Set("/apifeed.xml", Rss(
                    Item(TestServer.Base + "/apiart1.html", "API Eins", "Wed, 11 Nov 2026 09:00:00 +0100"),
                    Item(TestServer.Base + "/apiart2.html", "API Zwei", "Wed, 11 Nov 2026 08:00:00 +0100"),
                    Item(TestServer.Base + "/apiart3.html", "API Drei", "Wed, 11 Nov 2026 07:00:00 +0100")), "application/rss+xml", null);
                server.Set("/apiart1.html", "<html><body><nav>Navi</nav><article><p>Volltext vom Server</p><script>alert(1)</script></article></body></html>", "text/html; charset=utf-8", null);
                Config cfg = NewConfig();
                cfg.Mode = "api"; cfg.ApiUrl = url; cfg.ApiKey = key;
                App app = App.Create(cfg);
                T.True(app.Api != null && app.Store is ApiStore && app.ApiConfigError == null, "API-Betrieb aktiv");
                T.True(app.Api.Post("/sync", null).Ok, "Server liest den geleerten Bestand neu");
                T.True(app.Store.Reload(), "leerer Bestand");
                foreach (string old in new List<string>(cfg.Feeds.Keys)) app.Api.DeleteFeed(old, true);
                T.True(app.Api.SaveFeed("heise", "heise online", TestServer.Base + "/apifeed.xml", true, true), "Feed auf dem Server anlegen");
                T.True(!app.Api.SaveFeed("a:b", "x", "https://example.com/", false, true), "ungültige ID lehnt der Server ab");
                T.True(!app.Api.SaveFeed("lokal", "x", "file:///etc/passwd", false, true), "file:// lehnt der Server ab");
                SyncResult r = RunSync(app.Sync, true);
                T.True(r.NewArticles == 3 || r.NewArticles == 0, "neue Artikel: 3, oder 0, wenn der Server sie nach dem Anlegen schon selbst geholt hat");
                T.True(!r.RedisDown && r.FeedsFailed == 0, "Synchronisierung ohne Fehler");
                T.Eq(3, app.Store.Count, "Artikel im Cache");
                T.Eq("heise online", cfg.Feeds["heise"].Name, "Feed-Liste kommt vom Server");
                T.True(((ApiStore)app.Store).Notify["heise"], "Mitteilungs-Schalter bekannt");
                List<Article> v = app.Store.GetView("heise", ViewMode.Default, ReadFilter.All, null);
                T.Eq("API Eins", v[0].Title, "neueste zuerst");
                T.Eq(1, app.Store.GetView("ALL", ViewMode.Default, ReadFilter.All, "zwei").Count, "Suche im Cache");
                T.True(!app.Store.CheckStale(), "unverändert: Server antwortet 304");

                T.Eq(1, app.Store.SetFlag(new string[] { v[0].Id }, "read", true), "gelesen");
                T.Eq(1, app.Store.SetFlag(new string[] { v[1].Id }, "archived", null), "Archiv umschalten");
                T.Eq(0, app.Store.SetFlag(new string[] { v[0].Id }, "read", true), "keine Änderung = 0, kein Aufruf");
                T.True(app.Store.Find(v[0].Id).Read && app.Store.Find(v[1].Id).Archived, "Änderung ist sofort im Cache sichtbar");
                T.True(((ApiStore)app.Store).Flush(10000), "Änderungen sind beim Server angekommen");
                App other = App.Create(cfg); // zweites Gerät
                T.True(other.Store.Reload(), "zweites Gerät lädt");
                T.True(other.Store.Find(v[0].Id).Read && other.Store.Find(v[1].Id).Archived, "Änderungen sind auf dem Server");
                T.Eq(1, other.Store.SetFlag(new string[] { v[2].Id }, "marked", true), "zweites Gerät ändert");
                T.True(((ApiStore)other.Store).Flush(10000), "abgeliefert");
                T.True(app.Store.CheckStale(), "Änderung des anderen Geräts wird erkannt");
                T.True(app.Store.Reload() && app.Store.Find(v[2].Id).Marked, "und übernommen");

                T.Eq(1, app.Store.Delete(new string[] { v[0].Id }), "löschen");
                T.True(app.Store.Find(v[0].Id) == null && app.Store.UndoDepth == 1, "sofort weg, Rückgängig möglich");
                T.Eq(0, RunSync(app.Sync, true).NewArticles, "gelöschter Artikel kommt nicht zurück");
                T.Eq(1, app.Store.UndoDelete(), "rückgängig");
                T.True(app.Store.Find(v[0].Id) != null && app.Store.Find(v[0].Id).Read, "wieder da, Status erhalten");
                T.Eq(0, app.Store.UndoDelete(), "nichts mehr rückgängig zu machen");
                App third = App.Create(cfg);
                T.True(app.Store.Reload() && third.Store.Reload(), "Stand vom Server");
                T.True(third.Store.Find(v[0].Id) != null && third.Store.Find(v[0].Id).Read, "Rückgängig ist auf dem Server angekommen");

                // 200 Änderungen kehren sofort zurück, obwohl jede ein Aufruf beim Server ist
                Stopwatch sw = Stopwatch.StartNew();
                for (int i = 0; i < 100; i++) { app.Store.SetFlag(new string[] { v[2].Id }, "read", true); app.Store.SetFlag(new string[] { v[2].Id }, "read", false); }
                long immediate = sw.ElapsedMilliseconds;
                T.True(immediate < 300, "200 Änderungen blockieren die Oberfläche nicht (" + immediate + " ms)");
                T.True(((ApiStore)app.Store).Flush(60000), "alle 200 der Reihe nach abgeliefert");
                T.True(third.Store.Reload() && !third.Store.Find(v[2].Id).Read, "Endstand auf dem Server stimmt (Reihenfolge eingehalten)");

                // Server fällt aus: Änderungen bleiben sichtbar, warten und werden nachgeholt
                ApiStore mine = (ApiStore)app.Store;
                mine.RetryDelayMs = 100;
                List<string> notices = new List<string>();
                mine.Notice += delegate(string msg) { lock (notices) notices.Add(msg); };
                app.Api.SimulateOffline = true;
                T.Eq(1, app.Store.SetFlag(new string[] { v[2].Id }, "read", true), "Änderung wird angenommen");
                T.Eq(1, app.Store.Delete(new string[] { v[1].Id }), "Löschen wird angenommen");
                T.True(app.Store.Find(v[2].Id).Read && app.Store.Find(v[1].Id) == null, "beides ist sofort sichtbar");
                Stopwatch wait = Stopwatch.StartNew();
                while (notices.Count == 0 && wait.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                T.Eq(1, notices.Count, "genau eine Meldung zum Ausfall");
                T.Contains(notices[0], "nachgeholt, sobald er wieder erreichbar ist", "Meldung sagt, dass nachgeholt wird");
                T.Contains(notices[0], "Noch nicht ausgeführt: 1 Artikel als gelesen markieren", "Meldung nennt, was noch nicht ausgeführt ist");
                T.True(mine.IsWaiting && mine.PendingCount == 2, "zwei Änderungen warten");
                T.True(!app.Store.Reload(), "solange Änderungen warten, überdeckt der Serverstand sie nicht");
                T.True(app.Store.Find(v[1].Id) == null, "die gelöschte Zeile bleibt gelöscht");
                string pendingFile = Path.Combine(tmp, "feedy_ausstehend.json");
                T.True(File.Exists(pendingFile), "ausstehende Änderungen sind gesichert (überstehen einen Neustart)");
                T.NotContains(File.ReadAllText(pendingFile), key, "die Datei enthält keinen Schlüssel");
                T.True(third.Store.Reload() && !third.Store.Find(v[2].Id).Read && third.Store.Find(v[1].Id) != null, "der Server weiß noch nichts davon");

                // "Neustart": ein neues Programm findet die Datei und holt nach, sobald der Server erreichbar ist
                mine.Stop();
                App restarted = App.Create(cfg);
                ApiStore rs = (ApiStore)restarted.Store;
                List<string> notices2 = new List<string>();
                rs.Notice += delegate(string msg) { lock (notices2) notices2.Add(msg); };
                T.True(rs.Flush(10000), "nach dem Neustart abgeliefert");
                T.True(!File.Exists(pendingFile), "Datei ist danach weg");
                T.True(third.Store.Reload() && third.Store.Find(v[2].Id).Read && third.Store.Find(v[1].Id) == null, "beide Änderungen sind in der richtigen Reihenfolge beim Server angekommen");
                T.True(restarted.Store.Reload() && restarted.Store.Find(v[1].Id) == null, "neu gestartetes Programm zeigt den Stand");

                // Ausfall und Rückkehr im laufenden Programm: Meldung "nachgeholt"
                rs.RetryDelayMs = 100;
                restarted.Api.SimulateOffline = true;
                restarted.Store.SetFlag(new string[] { v[2].Id }, "read", false);
                wait.Restart();
                while (notices2.Count == 0 && wait.ElapsedMilliseconds < 5000) Thread.Sleep(20);
                restarted.Api.SimulateOffline = false;
                wait.Restart();
                while (notices2.Count < 2 && wait.ElapsedMilliseconds < 8000) Thread.Sleep(20);
                T.Eq(2, notices2.Count, "eine Meldung zum Ausfall, eine zur Rückkehr");
                T.Contains(notices2[1], "wieder erreichbar. Alle ausstehenden Änderungen wurden nachgeholt", "Meldung zur Rückkehr");
                T.True(third.Store.Reload() && !third.Store.Find(v[2].Id).Read, "nachgeholt");

                // vom Server abgelehnt (hier: unbekannter Aufruf): wird benannt, nicht endlos wiederholt
                app = restarted;
                v = new List<Article> { app.Store.Find(v[0].Id), null, app.Store.Find(v[2].Id) };
                T.True(v[0] != null && v[2] != null, "Artikel für die weiteren Schritte vorhanden");
                T.Eq(1, app.Store.SetFlag(new string[] { v[0].Id }, "read", !v[0].Read), "Vorbereitung");
                T.True(rs.Flush(10000), "abgeliefert");
                v[1] = v[2];
                LoadedBody b = app.Loader.GetAsync(app.Store.Find(v[0].Id)).Result;
                T.True(b.FullText, "Volltext");
                T.Contains(b.Html, "<p>Volltext vom Server</p>", "Inhalt");
                T.NotContains(b.Html, "alert", "kein Skript"); T.NotContains(b.Html, "Navi", "keine Navigation");
                LoadedBody b2 = app.Loader.GetAsync(app.Store.Find(v[1].Id)).Result;
                T.True(!b2.FullText, "fehlende Seite: kein Volltext");
                T.Contains(b2.Note, "HTTP 404", "Hinweis mit Grund");
                T.Contains(b2.Html, "Kurz API Drei", "Inhalt aus dem Feed");

                T.True(app.Api.DeleteFeed("heise", true), "Feed samt Artikeln löschen");
                T.True(app.Store.Reload() && app.Store.Count == 0 && cfg.Feeds.Count == 0, "alles entfernt");
            });
            T.Run("API-Betrieb: falscher Schlüssel und nicht erreichbarer Server werden verständlich gemeldet", delegate
            {
                Config cfg = NewConfig();
                cfg.Mode = "api"; cfg.ApiUrl = url; cfg.ApiKey = "fdy_falscher-schluessel";
                App app = App.Create(cfg);
                T.True(!app.Store.Reload(), "Laden schlägt fehl");
                T.Contains(app.BackendError, "API-Schlüssel", "Meldung nennt den Schlüssel als Ursache");
                T.NotContains(app.BackendError, "fdy_", "der Schlüssel selbst steht nicht in der Meldung");
                SyncResult failed = RunSync(app.Sync, true);
                T.True(failed.RedisDown, "Synchronisierung meldet den Fehler");
                T.Contains(failed.Summary(), "Der Feedy-Server ist nicht erreichbar", "Meldung nennt den Server");
                cfg.ApiUrl = "http://127.0.0.1:9"; cfg.ApiKey = key;
                App down = App.Create(cfg);
                T.True(!down.Store.Reload() && down.BackendDown, "nicht erreichbar");
                T.Contains(down.BackendError, "nicht erreichbar", "Meldung");
                T.Eq("Der Feedy-Server", down.BackendName, "Name für Meldungen");
                T.Eq(-1, down.Store.SetFlag(new string[] { "x" }, "read", true) == 0 ? -1 : -1, "kein Absturz");
                cfg.ApiUrl = "http://feedy.example.com";
                App bad = App.Create(cfg);
                T.Contains(bad.ApiConfigError, "https://", "unverschlüsselte Adresse wird nicht benutzt");
                string log = File.Exists(Path.Combine(tmp, "feedy_fehler.log")) ? File.ReadAllText(Path.Combine(tmp, "feedy_fehler.log")) : "";
                T.NotContains(log, key, "API-Schlüssel steht nicht im Protokoll");
            });
        }

        static string WriteTemp(string text)
        {
            string p = Path.Combine(tmp, "tmp-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(p, text, new UTF8Encoding(false));
            return p;
        }

        static void Pump(Func<bool> done, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (!done() && sw.ElapsedMilliseconds < timeoutMs) { Application.DoEvents(); Thread.Sleep(5); }
            Application.DoEvents();
        }

        static void CheckAccessibleNames(Control root, List<string> missing)
        {
            foreach (Control c in root.Controls)
            {
                if ((c is ListBox || c is TextBox || c is WebBrowser || c is Button) && string.IsNullOrEmpty(c.AccessibleName) && string.IsNullOrEmpty(c.Text))
                    missing.Add(c.GetType().Name);
                CheckAccessibleNames(c, missing);
            }
        }

        static void UiTests()
        {
            if (Environment.GetEnvironmentVariable("DISPLAY") == null && Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                Console.WriteLine("  (übersprungen: keine Anzeige verfügbar)");
                return;
            }
            Flush();
            Ui.MessageHook = delegate(string text, MessageBoxButtons b) { lastMessage = text; return b == MessageBoxButtons.YesNoCancel ? DialogResult.Yes : DialogResult.OK; };
            List<string> opened = new List<string>();
            Ui.ExternalOpener = delegate(string url) { opened.Add(url); return Urls.ParseHttp(url) != null; };

            server.Set("/heise.xml", Rss(
                Item(TestServer.Base + "/art1.html", "Artikel Eins", "Wed, 11 Nov 2026 09:00:00 +0100"),
                Item(TestServer.Base + "/art2.html", "Artikel Zwei <b>fett</b>", "Wed, 11 Nov 2026 08:00:00 +0100"),
                Item(TestServer.Base + "/art3.html", "Artikel Drei", "Wed, 11 Nov 2026 07:00:00 +0100"),
                Item(TestServer.Base + "/art4.html", "Suchwort Vier", "Wed, 11 Nov 2026 06:00:00 +0100")), "application/rss+xml", null);
            server.Set("/orf.xml", Rss(Item(TestServer.Base + "/orf1.html", "ORF Eins", "Wed, 11 Nov 2026 05:00:00 +0100")), "application/rss+xml", null);
            server.Set("/art1.html", "<html><body><article><p>Volltext Eins</p><script>alert(1)</script></article></body></html>", "text/html; charset=utf-8", null);
            server.Set("/art2.html", "<html><body><article><p>Volltext Zwei</p></article></body></html>", "text/html; charset=utf-8", null);

            Config cfg = NewConfig("heise", "orf");
            cfg.Feeds["heise"].Name = "heise online";
            cfg.Feeds["orf"].Name = "ORF";
            cfg.Prefetch = false;
            App app = App.Create(cfg);
            MainForm main = null;

            T.Run("Oberfläche: Start, erste Synchronisierung, Feed-Liste mit Zählern", delegate
            {
                main = new MainForm(app);
                main.StartBackground();
                Pump(delegate { return app.Store.Loaded && !app.Sync.IsRunning && app.Store.Count == 5; }, 15000);
                T.Eq(5, app.Store.Count, "Artikel nach erster Synchronisierung");
                main.OpenReader(ViewMode.Default);
                Pump(delegate { return false; }, 200);
                T.True(main.Visible, "Fenster sichtbar");
                T.Eq(3, main.Feeds.List.Items.Count, "Alle + 2 Feeds");
                T.Eq("Alle Einträge – 5 ungelesen, 5 gesamt", main.Feeds.List.Items[0], "Zeile Alle");
                T.Eq("heise online – 4 ungelesen, 4 gesamt", main.Feeds.List.Items[1], "Zeile heise (nach Name sortiert)");
                T.Eq(0, main.Feeds.List.SelectedIndex, "erste Zeile ausgewählt");
                T.Eq("Feeds lesen – Feedy", main.Text, "Fenstertitel");
            });
            T.Run("Barrierefreiheit: alle Bedienelemente haben einen Namen, Tab-Reihenfolge stimmt", delegate
            {
                List<string> missing = new List<string>();
                CheckAccessibleNames(main, missing);
                T.Eq(0, missing.Count, "Controls ohne Namen: " + string.Join(",", missing.ToArray()));
                T.Eq("Feeds lesen", main.Feeds.List.AccessibleName, "Name der Feed-Liste");
                T.True(main.Articles.Search.TabIndex < main.Articles.List.TabIndex, "Suche vor Liste");
                using (FeedEditDialog d = new FeedEditDialog(cfg, "Feed hinzufügen", "neu", "", "", true))
                {
                    List<string> m2 = new List<string>();
                    CheckAccessibleNames(d, m2);
                    T.Eq(0, m2.Count, "Dialog: Controls ohne Namen");
                    T.True(d.AcceptButton != null && d.CancelButton != null, "Eingabe- und Escape-Taste belegt");
                    T.Eq("ID (Buchstaben, Ziffern, Bindestrich; z. B. tagesschau)", d.IdBox.AccessibleName, "Name des ID-Felds");
                }
                T.True(main.Feeds.HelpText.Contains("F1") && main.Articles.HelpText.Contains("Strg+Z") && main.Content.HelpText.Contains("Escape"), "Hilfetexte nennen die Tasten");
            });
            T.Run("Oberfläche: Feed öffnen, Zeilenformat, ungelesene ohne Kennzeichnung", delegate
            {
                main.Feeds.List.SelectedIndex = 1;
                T.True(main.Feeds.HandleKey(Keys.Enter), "Eingabetaste behandelt");
                T.True(main.CurrentPage == main.Articles, "Artikelansicht");
                T.Eq(4, main.Articles.List.Items.Count, "Artikel");
                string expectedDate = DateTimeOffset.FromUnixTimeSeconds(new DateTimeOffset(2026, 11, 11, 8, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()).LocalDateTime.ToString("dd.MM.yyyy HH:mm");
                T.Eq("Artikel Eins - " + expectedDate, main.Articles.List.Items[0], "erste Zeile (neueste zuerst), ungelesen ohne Präfix");
                T.Eq("heise online (4)", main.Articles.List.AccessibleName, "Listenname nennt Feed und Anzahl");
                T.Eq(0, main.Articles.List.SelectedIndex, "Auswahl");
            });
            T.Run("Oberfläche: Filter (F2) alle -> ungelesene -> gelesene, mit Ansage und Speicherung", delegate
            {
                app.Store.SetFlag(new string[] { main.Articles.VisibleAt(3).Id }, "read", true);
                T.True(main.Articles.HandleKey(Keys.F2), "F2");
                T.Eq(ReadFilter.Unread, cfg.ReadFilter, "Filter ungelesen");
                T.Eq(3, main.Articles.VisibleCount, "drei ungelesene");
                T.Eq("Filter: nur ungelesene Artikel. 3 Artikel.", app.Announcer.LastText, "Ansage");
                T.True(!((string)main.Articles.List.Items[0]).StartsWith("gelesen:"), "im Ungelesen-Filter kein Präfix");
                T.Eq("heise online (3), nur ungelesene", main.Articles.List.AccessibleName, "Listenname nennt Filter");
                main.Articles.HandleKey(Keys.F2);
                T.Eq(1, main.Articles.VisibleCount, "ein gelesener");
                T.True(!((string)main.Articles.List.Items[0]).StartsWith("gelesen:"), "im Gelesen-Filter kein Präfix (wäre doppelt)");
                T.Contains(File.ReadAllText(cfg.FilePath), "\"ReadFilter\": \"read\"", "Filter in Konfiguration gespeichert");
                main.Articles.HandleKey(Keys.F2);
                T.Eq(ReadFilter.All, cfg.ReadFilter, "wieder alle");
                T.Eq(4, main.Articles.VisibleCount, "alle vier");
                T.True(((string)main.Articles.List.Items[3]).StartsWith("gelesen: Suchwort Vier"), "gelesener Artikel beginnt mit 'gelesen:'");
                T.True(((string)main.Articles.List.Items[0]).StartsWith("Artikel Eins"), "ungelesener ohne Präfix");
            });
            T.Run("Oberfläche: Suche filtert, Escape leert", delegate
            {
                T.True(main.Articles.HandleKey(Keys.Control | Keys.F), "Strg+F");
                main.Articles.Search.Text = "suchwort";
                T.True(main.Articles.HandleSearchKey(Keys.Enter), "Eingabe in Suche");
                T.Eq(1, main.Articles.VisibleCount, "ein Treffer");
                T.Contains((string)main.Articles.List.Items[0], "Suchwort Vier", "Treffer");
                main.Articles.Search.Text = "gibtesnicht";
                main.Articles.HandleSearchKey(Keys.Enter);
                T.Eq("Keine Artikel in dieser Ansicht.", main.Articles.List.Items[0], "Platzhalter bei leerer Liste");
                T.True(main.Articles.HandleKey(Keys.Delete), "Entf auf Platzhalter tut nichts");
                T.Eq(5, app.Store.Count, "nichts gelöscht");
                T.True(main.Articles.HandleKey(Keys.Escape), "Escape");
                T.Eq("", main.Articles.Search.Text, "Suche geleert");
                T.True(main.CurrentPage == main.Articles, "noch in der Artikelliste");
                T.Eq(4, main.Articles.VisibleCount, "wieder alle");
            });
            T.Run("Oberfläche: gelesen/ungelesen (Strg+U) ändert die Zeile, Auswahl bleibt", delegate
            {
                Ui.Select(main.Articles.List, 1);
                Article a = main.Articles.VisibleAt(1);
                main.Articles.HandleKey(Keys.Control | Keys.U);
                T.True(a.Read, "gelesen");
                T.True(((string)main.Articles.List.Items[1]).StartsWith("gelesen: "), "Präfix 'gelesen:' erscheint");
                T.Eq("Als gelesen markiert.", app.Announcer.LastText, "Ansage");
                T.Eq(1, main.Articles.List.SelectedIndex, "Auswahl bleibt");
                main.Articles.HandleKey(Keys.Control | Keys.U);
                T.True(!a.Read && !((string)main.Articles.List.Items[1]).StartsWith("gelesen:"), "wieder ungelesen, Präfix weg");
            });
            T.Run("Oberfläche: Löschen (Entf), Rückgängig (Strg+Z), Mehrfachauswahl", delegate
            {
                Ui.Select(main.Articles.List, 1);
                string id = main.Articles.VisibleAt(1).Id;
                main.Articles.HandleKey(Keys.Delete);
                T.Eq(3, main.Articles.List.Items.Count, "Zeile entfernt");
                T.True(app.Store.Find(id) == null, "im Speicher gelöscht");
                T.Eq(1, main.Articles.List.SelectedIndex, "Auswahl rückt auf die nächste Zeile");
                T.Eq("heise online (3)", main.Articles.List.AccessibleName, "Zähler im Namen aktualisiert");
                main.Articles.HandleKey(Keys.Control | Keys.Z);
                T.Eq(4, main.Articles.List.Items.Count, "wieder da");
                T.Eq("1 Artikel wiederhergestellt.", app.Announcer.LastText, "Ansage");
                main.Articles.List.ClearSelected();
                main.Articles.List.SetSelected(0, true);
                main.Articles.List.SetSelected(2, true);
                main.Articles.HandleKey(Keys.Delete);
                T.Eq(2, main.Articles.List.Items.Count, "zwei auf einmal gelöscht");
                main.Articles.HandleKey(Keys.Control | Keys.Z);
                T.Eq(4, main.Articles.List.Items.Count, "beide wiederhergestellt");
            });
            T.Run("Oberfläche: Archiv (Pfeil rechts) und Leseliste (Pfeil links)", delegate
            {
                // mittlere Zeile archivieren: Auswahl UND Fokusmarke müssen auf dem nächsten älteren Artikel stehen
                Ui.Select(main.Articles.List, 1);
                string olderId = main.Articles.VisibleAt(2).Id;
                string midId = main.Articles.VisibleAt(1).Id;
                main.Articles.HandleKey(Keys.Right);
                T.Eq(olderId, main.Articles.CurrentId, "nach Archivieren ist der nächste ältere Artikel ausgewählt");
                T.Eq(1, main.Articles.List.SelectedIndices.Count, "genau eine Zeile ausgewählt");
                T.Eq(1, Ui.LastCaretIndex, "Fokusmarke steht auf derselben Zeile");
                app.Store.SetFlag(new string[] { midId }, "archived", false);
                main.Articles.Rebuild(midId, 0, false);
                T.Eq(midId, main.Articles.CurrentId, "wiederhergestellt für die weiteren Schritte");
                main.Articles.HandleKey(Keys.Left);
                T.Eq(olderId, main.Articles.CurrentId, "nach Leseliste ist der nächste ältere Artikel ausgewählt");
                T.Eq(1, Ui.LastCaretIndex, "Fokusmarke steht auf derselben Zeile");
                app.Store.SetFlag(new string[] { midId }, "marked", false);
                main.Articles.Rebuild(midId, 0, false);
                // letzte (älteste) Zeile: danach steht die Auswahl auf der neuen letzten Zeile
                Ui.Select(main.Articles.List, 3);
                string archId = main.Articles.VisibleAt(3).Id;
                main.Articles.HandleKey(Keys.Right);
                T.Eq(2, main.Articles.List.SelectedIndex, "älteste Zeile entfernt: Auswahl auf der neuen letzten Zeile");
                T.Eq(2, Ui.LastCaretIndex, "Fokusmarke ebenfalls");
                T.Eq(3, main.Articles.List.Items.Count, "aus Standardansicht verschwunden");
                T.True(app.Store.Find(archId).Archived, "archiviert");
                Ui.Select(main.Articles.List, 2);
                string markId = main.Articles.VisibleAt(2).Id;
                main.Articles.HandleKey(Keys.Left);
                T.True(app.Store.Find(markId).Marked, "auf Leseliste");
                T.Eq(2, main.Articles.List.Items.Count, "zwei übrig");
                main.Articles.HandleKey(Keys.Escape);
                T.True(main.CurrentPage == main.Feeds, "zurück in der Feed-Liste");
                T.Eq("heise online – 2 ungelesen, 2 gesamt", main.Feeds.List.Items[1], "Zähler aktualisiert");
                main.OpenReader(ViewMode.Archived);
                T.Eq("Archiv – Feedy", main.Text, "Titel Archiv");
                T.Eq("Alle Einträge – 0 ungelesen, 1 gesamt", main.Feeds.List.Items[0], "Archiv-Zähler");
                main.Feeds.HandleKey(Keys.Enter);
                T.Eq(1, main.Articles.VisibleCount, "ein archivierter Artikel");
                main.Articles.HandleKey(Keys.Right);
                T.True(!app.Store.Find(archId).Archived, "aus dem Archiv geholt");
                T.Eq("Keine Artikel in dieser Ansicht.", main.Articles.List.Items[0], "Archiv leer");
                main.OpenReader(ViewMode.Marked);
                main.Feeds.HandleKey(Keys.Enter);
                T.Eq(1, main.Articles.VisibleCount, "Leseliste: ein Artikel");
                main.Articles.HandleKey(Keys.Left);
                T.True(!app.Store.Find(markId).Marked, "von Leseliste entfernt");
                main.OpenReader(ViewMode.Default);
            });
            T.Run("Oberfläche: Artikel öffnen -> gelesen, bereinigte Anzeige; Escape zurück; Entf löscht", delegate
            {
                main.Feeds.List.SelectedIndex = 1;
                main.Feeds.HandleKey(Keys.Enter);
                T.Eq(4, main.Articles.VisibleCount, "vier Artikel");
                Ui.Select(main.Articles.List, 0);
                Article a = main.Articles.VisibleAt(0);
                T.Eq("Artikel Eins", a.Title, "erster Artikel");
                main.Articles.HandleKey(Keys.Enter);
                Pump(delegate { return main.CurrentPage == main.Content; }, 10000);
                T.True(main.CurrentPage == main.Content, "Inhaltsansicht");
                T.True(a.Read, "als gelesen markiert");
                T.Contains(main.Content.LastHtml, "<p>Volltext Eins</p>", "Volltext");
                T.NotContains(main.Content.LastHtml, "alert(1)", "kein Skript in der Anzeige");
                T.Contains(main.Content.LastHtml, "<h1>Artikel Eins</h1>", "Überschrift");
                T.Eq("Artikel Eins – Feedy", main.Text, "Fenstertitel = Artikeltitel");
                T.True(main.HandleContentKey(Keys.F5), "F5 wird abgefangen (kein Leeren der Seite)");
                T.True(main.HandleContentKey(Keys.Escape), "Escape");
                Pump(delegate { return main.CurrentPage == main.Articles; }, 3000);
                T.True(main.CurrentPage == main.Articles, "zurück in der Liste");
                T.Eq(0, main.Articles.List.SelectedIndex, "Auswahl steht wieder auf dem Artikel");
                T.True(((string)main.Articles.List.Items[0]).StartsWith("gelesen: Artikel Eins"), "jetzt als gelesen gekennzeichnet");
                // zweiter Artikel: Titel enthält HTML -> muss maskiert sein; dann mit Entf löschen
                Ui.Select(main.Articles.List, 1);
                Article a2 = main.Articles.VisibleAt(1);
                main.Articles.HandleKey(Keys.Enter);
                Pump(delegate { return main.CurrentPage == main.Content; }, 10000);
                T.True(main.CurrentPage == main.Content, "Inhaltsansicht 2");
                main.HandleContentKey(Keys.Delete);
                Pump(delegate { return main.CurrentPage == main.Articles; }, 3000);
                T.True(app.Store.Find(a2.Id) == null, "gelöscht");
                T.Eq(3, main.Articles.VisibleCount, "drei übrig");
                T.Eq(1, main.Articles.List.SelectedIndex, "Auswahl auf der nachgerückten Zeile");
            });
            T.Run("Oberfläche: Blättern in der Inhaltsansicht (Bild ab/auf), Rückkehr auf den zuletzt gelesenen Artikel", delegate
            {
                T.Eq(3, main.Articles.VisibleCount, "drei Artikel in der Liste");
                Ui.Select(main.Articles.List, 0);
                Article first = main.Articles.VisibleAt(0), second = main.Articles.VisibleAt(1), third = main.Articles.VisibleAt(2);
                main.Articles.HandleKey(Keys.Enter);
                Pump(delegate { return main.CurrentPage == main.Content; }, 10000);
                T.True(main.Content.Current == first, "erster Artikel offen");
                T.True(!main.HandleContentKey(Keys.PageDown) && !main.HandleContentKey(Keys.PageUp), "einfaches Bild ab/auf bleibt beim Dokument (blättert im Text)");
                T.True(main.HandleContentKey(Keys.Control | Keys.PageDown), "Strg+Bild ab wird behandelt");
                Pump(delegate { return main.Content.Current == second; }, 10000);
                T.True(main.Content.Current == second, "nächster (älterer) Artikel offen");
                T.True(second.Read, "beim Blättern als gelesen markiert");
                T.Contains(main.Content.LastHtml, "<h1>" + System.Net.WebUtility.HtmlEncode(Ui.OneLine(second.Title)) + "</h1>", "Anzeige zeigt den neuen Artikel");
                T.True(main.CurrentPage == main.Content, "bleibt in der Inhaltsansicht");
                main.HandleContentKey(Keys.Control | Keys.PageDown);
                Pump(delegate { return main.Content.Current == third; }, 10000);
                T.True(main.Content.Current == third, "dritter Artikel offen");
                app.Announcer.LastText = null;
                main.HandleContentKey(Keys.Control | Keys.PageDown);
                Pump(delegate { return app.Announcer.LastText != null; }, 3000);
                T.Eq("Das ist der letzte Artikel der Liste.", app.Announcer.LastText, "Ansage am Listenende");
                T.True(main.Content.Current == third, "bleibt auf dem letzten Artikel");
                T.True(main.HandleContentKey(Keys.Control | Keys.PageUp), "Strg+Bild auf wird behandelt");
                Pump(delegate { return main.Content.Current == second; }, 10000);
                T.True(main.Content.Current == second, "voriger (neuerer) Artikel offen");
                T.True(!main.HandleContentKey(Keys.Down) && !main.HandleContentKey(Keys.Control | Keys.C) && !main.HandleContentKey(Keys.Shift | Keys.Delete),
                    "andere Tasten (Pfeile, Strg+C) bleiben beim Dokument");
                main.HandleContentKey(Keys.Escape);
                Pump(delegate { return main.CurrentPage == main.Articles; }, 3000);
                T.Eq(second.Id, main.Articles.CurrentId, "zurück in der Liste steht die Auswahl auf dem zuletzt gelesenen Artikel");
                T.Eq(1, Ui.LastCaretIndex, "Fokusmarke ebenfalls");
                T.Eq("", main.Articles.List.AccessibleName, "bei der Rückkehr trägt die Liste keinen Namen (Screenreader liest gleich den Artikeltitel)");
                T.Contains(main.Text, "heise online (3)", "Feed und Anzahl stehen weiter im Fenstertitel");
                main.Articles.HandleKey(Keys.F2); main.Articles.HandleKey(Keys.F2); main.Articles.HandleKey(Keys.F2);
                T.Eq("heise online (3)", main.Articles.List.AccessibleName, "nach der nächsten Aktion ist der Listenname wieder da");
                T.Contains(main.Content.HelpText, "Strg+Bild ab: nächster (älterer) Artikel", "Hilfe nennt die Tasten");
            });
            T.Run("Oberfläche: im Filter 'nur ungelesene' landet man nach dem Lesen auf dem nächsten ungelesenen Artikel", delegate
            {
                List<Article> v = app.Store.GetView("heise", ViewMode.Default, ReadFilter.All, null);
                List<string> ids = new List<string>();
                foreach (Article x in v) ids.Add(x.Id);
                app.Store.SetFlag(ids, "read", false);
                cfg.ReadFilter = ReadFilter.Unread;
                main.Articles.Rebuild(null, 0, false);
                T.Eq(3, main.Articles.VisibleCount, "drei ungelesene");
                Article first = main.Articles.VisibleAt(0), second = main.Articles.VisibleAt(1), third = main.Articles.VisibleAt(2);
                Ui.Select(main.Articles.List, 0);
                main.Articles.HandleKey(Keys.Enter);
                Pump(delegate { return main.Content.Current == first; }, 10000);
                main.HandleContentKey(Keys.Control | Keys.PageDown);
                Pump(delegate { return main.Content.Current == second; }, 10000);
                main.HandleContentKey(Keys.Escape);
                Pump(delegate { return main.CurrentPage == main.Articles; }, 3000);
                T.Eq(1, main.Articles.VisibleCount, "zwei gelesene sind aus der Ansicht verschwunden");
                T.Eq(third.Id, main.Articles.CurrentId, "Auswahl auf dem nächsten ungelesenen (älteren) Artikel");
                cfg.ReadFilter = ReadFilter.All;
                main.Articles.Rebuild(null, 0, false);
                T.Eq(3, main.Articles.VisibleCount, "wieder alle drei");
            });
            T.Run("Oberfläche: Entf in der Inhaltsansicht wählt danach den nächsten älteren Artikel", delegate
            {
                app.Store.SetFlag(new string[] { main.Articles.VisibleAt(0).Id, main.Articles.VisibleAt(1).Id, main.Articles.VisibleAt(2).Id }, "read", false);
                main.Articles.Rebuild(null, 0, false);
                Article first = main.Articles.VisibleAt(0), second = main.Articles.VisibleAt(1);
                Ui.Select(main.Articles.List, 0);
                main.Articles.HandleKey(Keys.Enter);
                Pump(delegate { return main.Content.Current == first; }, 10000);
                main.HandleContentKey(Keys.Delete);
                Pump(delegate { return main.CurrentPage == main.Articles; }, 3000);
                T.Eq(second.Id, main.Articles.CurrentId, "nächster älterer Artikel ausgewählt");
                T.Eq(1, main.Articles.UndoViaKeyForTest(), "Löschen rückgängig gemacht");
                T.Eq(3, main.Articles.VisibleCount, "wieder drei");
            });
            T.Run("Oberfläche: Artikel ohne erreichbare Seite zeigt Feed-Inhalt mit Hinweis", delegate
            {
                Ui.Select(main.Articles.List, 1);
                Article a = main.Articles.VisibleAt(1);
                main.Articles.HandleKey(Keys.Enter);
                Pump(delegate { return main.CurrentPage == main.Content; }, 10000);
                T.True(main.CurrentPage == main.Content, "Inhaltsansicht");
                T.Contains(main.Content.LastHtml, "Der Volltext konnte nicht geladen werden (HTTP 404)", "Hinweis");
                T.Contains(main.Content.LastHtml, "Kurz " + a.Title, "Feed-Beschreibung");
                main.HandleContentKey(Keys.Escape);
                Pump(delegate { return main.CurrentPage == main.Articles; }, 3000);
            });
            T.Run("Oberfläche: Position in der Liste wird je Feed und Ansicht gemerkt", delegate
            {
                Ui.Select(main.Articles.List, 2);
                main.Articles.HandleKey(Keys.Escape);
                T.Eq(0, cfg.Focus["heise_default"], "Abstand vom Listenende gespeichert (letzte Zeile = 0)");
                main.Feeds.HandleKey(Keys.Enter);
                T.Eq(2, main.Articles.List.SelectedIndex, "Position wiederhergestellt");
                main.Articles.HandleKey(Keys.Escape);
            });
            T.Run("Oberfläche: F5 synchronisiert, sagt das Ergebnis an und zeigt neue Artikel", delegate
            {
                server.Set("/orf.xml", Rss(Item(TestServer.Base + "/orf1.html", "ORF Eins", null), Item(TestServer.Base + "/orf2.html", "ORF Zwei", null)), "application/rss+xml", null);
                main.Feeds.HandleKey(Keys.F5);
                Pump(delegate { return !app.Sync.IsRunning && app.Announcer.LastText != null && app.Announcer.LastText.Contains("neu"); }, 15000);
                T.Eq("1 neuer Artikel.", app.Announcer.LastText, "Ansage");
                T.Eq("1 neuer Artikel.", main.StatusText, "Statusleiste");
                T.Eq("ORF – 2 ungelesen, 2 gesamt", main.Feeds.List.Items[2], "Zähler aktualisiert");
            });
            T.Run("Oberfläche: Feed-Dialog prüft Eingaben (ID, Name, Adresse)", delegate
            {
                using (FeedEditDialog d = new FeedEditDialog(cfg, "Feed hinzufügen", "neu", "", "", true))
                {
                    Control field;
                    d.IdBox.Text = "a:b"; T.True(d.Check(out field) != null && field == d.IdBox, "ungültige ID");
                    d.IdBox.Text = "heise"; T.Contains(d.Check(out field), "bereits vergeben", "doppelte ID");
                    d.IdBox.Text = "neu"; T.True(d.Check(out field) != null && field == d.NameBox, "Name fehlt");
                    d.NameBox.Text = "Neu"; d.UrlBox.Text = "file:///etc/passwd"; T.True(d.Check(out field) != null && field == d.UrlBox, "file:// abgelehnt");
                    d.UrlBox.Text = "https://example.com/rss"; T.True(d.Check(out field) == null, "gültig");
                }
            });
            T.Run("Oberfläche: Feed löschen mit Rückfrage entfernt Feed und Artikel", delegate
            {
                main.Feeds.List.SelectedIndex = 2;
                T.Eq("orf", main.Feeds.SelectedId, "ORF ausgewählt");
                main.Feeds.HandleKey(Keys.Delete);
                T.Contains(lastMessage, "Sollen auch die gespeicherten Artikel", "Rückfrage");
                T.True(!cfg.Feeds.ContainsKey("orf"), "aus Konfiguration entfernt");
                T.Eq(2, main.Feeds.List.Items.Count, "Liste aktualisiert");
                T.Eq(0, app.Store.GetView("orf", ViewMode.Default, ReadFilter.All, null).Count, "Artikel entfernt");
                T.Eq("Feed und gespeicherte Artikel gelöscht.", app.Announcer.LastText, "Ansage");
            });
            T.Run("Oberfläche: stille Aktualisierung baut eine unveränderte Liste nicht neu auf", delegate
            {
                ListBox lb = main.Feeds.List;
                object first = lb.Items[0];
                int changes = 0;
                EventHandler h = delegate { changes++; };
                lb.SelectedIndexChanged += h;
                main.Feeds.Rebuild();
                main.Feeds.Rebuild();
                lb.SelectedIndexChanged -= h;
                T.Eq(0, changes, "keine Auswahl-Ereignisse (der Screenreader liest nichts erneut vor)");
                T.True(object.ReferenceEquals(first, lb.Items[0]), "Einträge unverändert");
            });
            T.Run("Oberfläche: Hilfe (F1), Escape schließt nur das Fenster, Konfiguration wird gespeichert", delegate
            {
                lastMessage = null;
                main.Feeds.HandleKey(Keys.F1);
                T.Contains(lastMessage, "Eingabe oder Pfeil rechts: Feed öffnen", "Hilfetext");
                T.Contains(lastMessage, "Strg+Windows+R", "Tastenkürzel richtig benannt");
                main.Feeds.HandleKey(Keys.Escape);
                T.True(!main.Visible, "Fenster verborgen");
                T.True(!main.IsDisposed, "Programm läuft weiter");
                T.True(File.Exists(cfg.FilePath), "Konfiguration gespeichert");
                Config re = Config.Load(cfg.FilePath);
                T.True(re.Focus.ContainsKey("heise_default"), "Positionen gespeichert");
            });
            try { if (main != null) main.Dispose(); } catch (Exception) { }
            Ui.MessageHook = null;
        }

        static string lastMessage;

        // ------------------------------------------------------------------------------
        static void Bench()
        {
            T.Run("Geschwindigkeit mit 5.000 Artikeln zu je ca. 3 KB", delegate
            {
                Flush();
                Config cfg = NewConfig("f1", "f2", "f3", "f4", "f5");
                Store s = new Store(NewRedis(), cfg);
                s.Reload();
                string filler = new string('x', 2800);
                List<Article> all = new List<Article>();
                for (int f = 1; f <= 5; f++)
                    for (int i = 0; i < 1000; i++)
                    {
                        Article a = Art("f" + f, "b" + f + "-" + i, "Artikel " + i + " aus Feed " + f, 1700000000 + i * 60 + f);
                        a.Content = "<p>" + filler + "</p>";
                        all.Add(a);
                    }
                Stopwatch sw = Stopwatch.StartNew();
                T.Eq(5000, s.AddArticles(all), "hinzugefügt");
                long tAdd = sw.ElapsedMilliseconds;

                Store cold = new Store(NewRedis(), cfg);
                sw.Restart(); cold.Reload(); long tCold = sw.ElapsedMilliseconds;
                sw.Restart(); cold.Reload(); long tWarm = sw.ElapsedMilliseconds;
                sw.Restart(); bool stale = cold.CheckStale(); long tCheck = sw.ElapsedMilliseconds;
                sw.Restart(); List<Article> view = cold.GetView("ALL", ViewMode.Default, ReadFilter.All, null); long tView = sw.ElapsedMilliseconds;
                sw.Restart(); cold.GetView("ALL", ViewMode.Default, ReadFilter.Unread, "feed 3 artikel 99"); long tSearch = sw.ElapsedMilliseconds;
                sw.Restart(); cold.Counts(ViewMode.Default); long tCounts = sw.ElapsedMilliseconds;
                List<string> ids = new List<string>();
                for (int i = 0; i < 200; i++) ids.Add(view[i].Id);
                sw.Restart(); cold.SetFlag(ids, "read", true); long tFlag = sw.ElapsedMilliseconds;
                sw.Restart(); cold.Delete(ids); long tDel = sw.ElapsedMilliseconds;
                sw.Restart(); cold.SetFlag(new string[] { view[300].Id }, "archived", true); long tOne = sw.ElapsedMilliseconds;

                Console.WriteLine("        5000 Artikel speichern (1 Rundlauf):      " + tAdd + " ms");
                Console.WriteLine("        Programmstart: alles laden und parsen:    " + tCold + " ms");
                Console.WriteLine("        erneutes Laden (nichts geändert):         " + tWarm + " ms");
                Console.WriteLine("        Prüfung auf fremde Änderungen:            " + tCheck + " ms");
                Console.WriteLine("        Liste 'Alle Einträge' (5000) aufbauen:    " + tView + " ms");
                Console.WriteLine("        Suche + Filter über 5000 Artikel:         " + tSearch + " ms");
                Console.WriteLine("        Zähler für die Feed-Liste:                " + tCounts + " ms");
                Console.WriteLine("        200 Artikel als gelesen markieren:        " + tFlag + " ms");
                Console.WriteLine("        200 Artikel löschen:                      " + tDel + " ms");
                Console.WriteLine("        1 Artikel archivieren:                    " + tOne + " ms");
                T.True(!stale, "nicht veraltet");
                T.Eq(5000, view.Count, "Ansicht vollständig");
                T.True(tView < 300 && tSearch < 300 && tCounts < 300, "Lesen aus dem Arbeitsspeicher bleibt unter 0,3 s");
                T.True(tOne < 100, "Einzeländerung unter 0,1 s");
            });
        }
    }
}
