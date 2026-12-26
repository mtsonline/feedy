// Feedy RSS Reader - Hilfsklassen: Protokoll, JSON, Konfiguration
// Hinweis: Der gesamte Quelltext ist bewusst C#-5-kompatibel, damit er mit dem
// in Windows enthaltenen Compiler (csc.exe aus .NET Framework 4.x) gebaut werden kann.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Feedy
{
    /// <summary>Protokollierung. Fehler werden immer geschrieben, Debug nur bei Bedarf.</summary>
    public static class Log
    {
        private static readonly object Gate = new object();
        public static string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static bool DebugEnabled;
        private const long MaxBytes = 1024 * 1024;

        public static void Debug(string message)
        {
            if (!DebugEnabled) return;
            Write("feedy_debug.txt", "DEBUG", message);
        }

        public static void Error(string message)
        {
            Write("feedy_fehler.log", "FEHLER", message);
            if (DebugEnabled) Write("feedy_debug.txt", "FEHLER", message);
        }

        private static void Write(string file, string level, string message)
        {
            try
            {
                lock (Gate)
                {
                    string path = Path.Combine(Dir, file);
                    try
                    {
                        FileInfo fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > MaxBytes)
                        {
                            string old = path + ".alt";
                            if (File.Exists(old)) File.Delete(old);
                            File.Move(path, old);
                        }
                    }
                    catch (Exception) { }
                    File.AppendAllText(path,
                        "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "] [" + level + "] " + message + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>Kleiner, eigenständiger JSON-Parser und -Schreiber (keine Fremdbibliothek).</summary>
    public static class Json
    {
        private const int MaxDepth = 64;

        public static object Parse(string s)
        {
            if (s == null) throw new FormatException("JSON ist leer.");
            int i = 0;
            // BOM tolerieren
            if (s.Length > 0 && s[0] == '\uFEFF') i = 1;
            object v = ParseValue(s, ref i, 0);
            SkipWs(s, ref i);
            if (i != s.Length) throw new FormatException("Unerwartete Zeichen nach JSON-Ende an Position " + i + ".");
            return v;
        }

        public static Dictionary<string, object> ParseObject(string s)
        {
            return Parse(s) as Dictionary<string, object>;
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') i++; else break;
            }
        }

        private static object ParseValue(string s, ref int i, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("JSON ist zu tief verschachtelt.");
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("Unerwartetes JSON-Ende.");
            char c = s[i];
            if (c == '{')
            {
                i++;
                Dictionary<string, object> d = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return d; }
                while (true)
                {
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] != '"') throw new FormatException("Schlüssel erwartet an Position " + i + ".");
                    string key = ParseString(s, ref i);
                    SkipWs(s, ref i);
                    if (i >= s.Length || s[i] != ':') throw new FormatException("':' erwartet an Position " + i + ".");
                    i++;
                    d[key] = ParseValue(s, ref i, depth + 1);
                    SkipWs(s, ref i);
                    if (i >= s.Length) throw new FormatException("Unerwartetes JSON-Ende.");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return d; }
                    throw new FormatException("',' oder '}' erwartet an Position " + i + ".");
                }
            }
            if (c == '[')
            {
                i++;
                List<object> l = new List<object>();
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(ParseValue(s, ref i, depth + 1));
                    SkipWs(s, ref i);
                    if (i >= s.Length) throw new FormatException("Unerwartetes JSON-Ende.");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return l; }
                    throw new FormatException("',' oder ']' erwartet an Position " + i + ".");
                }
            }
            if (c == '"') return ParseString(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            return ParseNumber(s, ref i);
        }

        private static object ParseNumber(string s, ref int i)
        {
            int start = i;
            bool isFloat = false;
            while (i < s.Length)
            {
                char c = s[i];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+') { i++; }
                else if (c == '.' || c == 'e' || c == 'E') { isFloat = true; i++; }
                else break;
            }
            if (i == start) throw new FormatException("Ungültiges JSON-Zeichen an Position " + start + ".");
            string num = s.Substring(start, i - start);
            long l;
            if (!isFloat && long.TryParse(num, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l)) return l;
            double d;
            if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            throw new FormatException("Ungültige Zahl an Position " + start + ".");
        }

        private static string ParseString(string s, ref int i)
        {
            i++; // öffnendes Anführungszeichen
            int start = i;
            // Schneller Pfad ohne Escapes
            while (i < s.Length && s[i] != '"' && s[i] != '\\') i++;
            if (i >= s.Length) throw new FormatException("Nicht abgeschlossene Zeichenkette.");
            if (s[i] == '"')
            {
                string fast = s.Substring(start, i - start);
                i++;
                return fast;
            }
            StringBuilder sb = new StringBuilder(s.Length - start > 256 ? 256 : 32);
            sb.Append(s, start, i - start);
            while (true)
            {
                if (i >= s.Length) throw new FormatException("Nicht abgeschlossene Zeichenkette.");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw new FormatException("Nicht abgeschlossene Escape-Sequenz.");
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("Ungültige \\u-Sequenz.");
                        int code;
                        if (!int.TryParse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                            throw new FormatException("Ungültige \\u-Sequenz.");
                        sb.Append((char)code);
                        i += 4;
                        break;
                    default: throw new FormatException("Unbekannte Escape-Sequenz \\" + e + ".");
                }
            }
        }

        public static string Write(object value, bool indent)
        {
            StringBuilder sb = new StringBuilder(256);
            WriteValue(sb, value, indent ? 0 : -1);
            return sb.ToString();
        }

        private static void NewLine(StringBuilder sb, int level)
        {
            if (level < 0) return;
            sb.Append("\r\n");
            sb.Append(' ', level * 2);
        }

        private static void WriteValue(StringBuilder sb, object v, int level)
        {
            if (v == null) { sb.Append("null"); return; }
            string str = v as string;
            if (str != null) { WriteString(sb, str); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is int || v is long || v is short || v is byte || v is uint || v is ulong || v is ushort || v is sbyte)
            {
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                return;
            }
            if (v is double || v is float || v is decimal)
            {
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d)) sb.Append("null");
                else sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            IDictionary dict = v as IDictionary;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                int inner = level < 0 ? -1 : level + 1;
                foreach (DictionaryEntry de in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    NewLine(sb, inner);
                    WriteString(sb, Convert.ToString(de.Key, CultureInfo.InvariantCulture));
                    sb.Append(level < 0 ? ":" : ": ");
                    WriteValue(sb, de.Value, inner);
                }
                if (!first) NewLine(sb, level);
                sb.Append('}');
                return;
            }
            IEnumerable en = v as IEnumerable;
            if (en != null)
            {
                sb.Append('[');
                bool first = true;
                int inner = level < 0 ? -1 : level + 1;
                foreach (object o in en)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    NewLine(sb, inner);
                    WriteValue(sb, o, inner);
                }
                if (!first) NewLine(sb, level);
                sb.Append(']');
                return;
            }
            WriteString(sb, Convert.ToString(v, CultureInfo.InvariantCulture));
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            int runStart = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                string esc = null;
                switch (c)
                {
                    case '"': esc = "\\\""; break;
                    case '\\': esc = "\\\\"; break;
                    case '\n': esc = "\\n"; break;
                    case '\r': esc = "\\r"; break;
                    case '\t': esc = "\\t"; break;
                    case '\b': esc = "\\b"; break;
                    case '\f': esc = "\\f"; break;
                    default:
                        if (c < ' ' || c == '\u2028' || c == '\u2029')
                            esc = "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture);
                        break;
                }
                if (esc != null)
                {
                    if (i > runStart) sb.Append(s, runStart, i - runStart);
                    sb.Append(esc);
                    runStart = i + 1;
                }
            }
            if (s.Length > runStart) sb.Append(s, runStart, s.Length - runStart);
            sb.Append('"');
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o) || o == null) return "";
            string s = o as string;
            if (s != null) return s;
            if (o is bool) return (bool)o ? "true" : "false";
            if (o is IDictionary || (o is IEnumerable)) return "";
            return Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        public static long Long(Dictionary<string, object> d, string key, long fallback)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o) || o == null) return fallback;
            if (o is long) return (long)o;
            if (o is double)
            {
                double dv = (double)o;
                if (dv > long.MinValue && dv < long.MaxValue) return (long)dv;
                return fallback;
            }
            string s = o as string;
            long l;
            if (s != null && long.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l)) return l;
            return fallback;
        }

        public static bool Bool(Dictionary<string, object> d, string key, bool fallback)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o) || o == null) return fallback;
            if (o is bool) return (bool)o;
            string s = o as string;
            if (s != null)
            {
                s = s.Trim();
                if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1") return true;
                if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || s == "0" || s.Length == 0) return false;
                return fallback;
            }
            if (o is long) return (long)o != 0;
            return fallback;
        }
    }

    public enum ViewMode { Default, Marked, Archived }
    public enum ReadFilter { All, Unread, Read }

    public sealed class FeedDef
    {
        public string Name;
        public string Url;
        public FeedDef(string name, string url) { Name = name ?? ""; Url = url ?? ""; }
    }

    /// <summary>
    /// Konfiguration (config.json). Das Format ist kompatibel zur früheren config_ps.json,
    /// die beim ersten Start automatisch übernommen wird.
    /// Das Redis-Passwort bleibt auf Wunsch im Klartext in der Datei.
    /// </summary>
    public sealed class Config
    {
        public const string PasswordPlaceholder = "DEIN_EXTREM_STARKES_PASSWORT_HIER_EINFUEGEN";
        public const string FileName = "config.json";
        /// <summary>Name der Datei des früheren PowerShell-Skripts; wird beim ersten Start übernommen.</summary>
        public const string LegacyFileName = "config_ps.json";

        public string FilePath;
        public int HotkeyModifier = 10;   // 2 = Strg, 8 = Windows-Taste => Strg+Win
        public int HotkeyKey = 82;        // R
        public string RedisHost = "127.0.0.1";
        public int RedisPort = 63799;
        public string RedisPassword = PasswordPlaceholder;
        public Dictionary<string, FeedDef> Feeds = new Dictionary<string, FeedDef>(StringComparer.Ordinal);
        public Dictionary<string, int> Focus = new Dictionary<string, int>(StringComparer.Ordinal);
        public ReadFilter ReadFilter = ReadFilter.All;
        public bool Prefetch = true;
        public bool Announce = true;
        public bool Debug = false;
        /// <summary>Bilder in Artikeln aus dem Netz laden (Standard: aus, es wird der Alternativtext gezeigt).</summary>
        public bool Images = false;
        /// <summary>Tasten in der Artikelansicht für "nächster" und "voriger" Artikel (mehrere mit Komma getrennt).</summary>
        /// <summary>"redis" (direkt) oder "api" (über den Feedy-Server, nur https/Port 443 nötig).</summary>
        public string Mode = "redis";
        public string ApiUrl = "";
        /// <summary>API-Schlüssel des Servers; liegt wie das Redis-Passwort im Klartext in der Datei.</summary>
        public string ApiKey = "";
        public bool ApiAllowHttp = false;
        public bool UseApi { get { return string.Equals(Mode, "api", StringComparison.OrdinalIgnoreCase) && ApiUrl.Trim().Length > 0; } }
        public string KeyNextArticle = DefaultKeyNext;
        public string KeyPrevArticle = DefaultKeyPrev;
        // Bewusst mit Strg: Die einfachen Bild-Tasten blättern im Lesemodus der Screenreader im Text.
        public const string DefaultKeyNext = "Ctrl+PageDown";
        public const string DefaultKeyPrev = "Ctrl+PageUp";
        // Standard einer früheren Fassung; wird beim Laden auf den heutigen Standard umgestellt.
        private const string FormerDefaultKeyNext = "PageDown, Ctrl+PageDown";
        private const string FormerDefaultKeyPrev = "PageUp, Ctrl+PageUp";
        public int SyncMinutes = 10;
        /// <summary>Unbekannte Schlüssel bleiben beim Speichern erhalten.</summary>
        public Dictionary<string, object> Extra = new Dictionary<string, object>(StringComparer.Ordinal);
        /// <summary>Gesetzt, wenn die Datei beim Laden defekt war (Sicherung wurde angelegt).</summary>
        public string LoadError;

        private static readonly string[] KnownKeys = {
            "Hotkey_Modifier", "Hotkey_Key", "Redis_Host", "Redis_Port", "Redis_Password",
            "Feeds", "Focus", "ReadFilter", "Prefetch", "Announce", "Debug", "SyncMinutes", "Images", "Key_NextArticle", "Key_PrevArticle", "Mode", "Api_Url", "Api_Key", "Api_AllowHttp"
        };

        public string EffectivePassword
        {
            get
            {
                if (string.IsNullOrEmpty(RedisPassword) || RedisPassword == PasswordPlaceholder) return "";
                return RedisPassword;
            }
        }

        public static bool IsValidFeedId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
            int dots = 0;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (c == '.')
                {
                    dots++;
                    if (i == 0 || i == id.Length - 1 || dots > 1) return false;
                    continue;
                }
                if (!ok) return false;
            }
            return true;
        }

        public static string BaseOf(string feedId)
        {
            if (string.IsNullOrEmpty(feedId)) return "";
            int i = feedId.IndexOf('.');
            return i >= 0 ? feedId.Substring(0, i) : feedId;
        }

        /// <summary>Alle Basis-IDs (Teil vor dem Punkt), ohne Duplikate, sortiert.</summary>
        public List<string> BaseIds()
        {
            SortedDictionary<string, bool> set = new SortedDictionary<string, bool>(StringComparer.Ordinal);
            foreach (string k in Feeds.Keys) set[BaseOf(k)] = true;
            return new List<string>(set.Keys);
        }

        public string NextFreeFeedId()
        {
            for (int i = 1; ; i++)
            {
                string id = "feed" + i.ToString("D2", CultureInfo.InvariantCulture);
                if (!Feeds.ContainsKey(id)) return id;
            }
        }

        /// <summary>
        /// Lädt config.json aus dem Ordner. Fehlt sie, wird eine vorhandene config_ps.json
        /// übernommen und als config.json gespeichert (die alte Datei bleibt unverändert liegen).
        /// </summary>
        public static Config LoadFromDir(string dir)
        {
            string path = System.IO.Path.Combine(dir, FileName);
            string legacy = System.IO.Path.Combine(dir, LegacyFileName);
            if (!File.Exists(path) && File.Exists(legacy))
            {
                Config c = Load(legacy);
                c.FilePath = path;
                if (c.LoadError == null) c.Save();
                return c;
            }
            return Load(path);
        }

        public static Config Load(string path)
        {
            Config c = new Config();
            c.FilePath = path;
            if (!File.Exists(path)) return c;
            try
            {
                string text = File.ReadAllText(path, Encoding.UTF8);
                Dictionary<string, object> d = Json.ParseObject(text);
                if (d == null) throw new FormatException("Die Konfiguration ist kein JSON-Objekt.");
                c.HotkeyModifier = (int)Json.Long(d, "Hotkey_Modifier", c.HotkeyModifier);
                c.HotkeyKey = (int)Json.Long(d, "Hotkey_Key", c.HotkeyKey);
                string host = Json.Str(d, "Redis_Host");
                if (host.Length > 0) c.RedisHost = host;
                int port = (int)Json.Long(d, "Redis_Port", c.RedisPort);
                if (port > 0 && port < 65536) c.RedisPort = port;
                if (d.ContainsKey("Redis_Password") && d["Redis_Password"] != null) c.RedisPassword = Json.Str(d, "Redis_Password");
                object o;
                if (d.TryGetValue("Feeds", out o))
                {
                    Dictionary<string, object> feeds = o as Dictionary<string, object>;
                    if (feeds != null)
                    {
                        foreach (KeyValuePair<string, object> kv in feeds)
                        {
                            Dictionary<string, object> f = kv.Value as Dictionary<string, object>;
                            if (f == null) continue;
                            c.Feeds[kv.Key] = new FeedDef(Json.Str(f, "name"), Json.Str(f, "url"));
                        }
                    }
                }
                if (d.TryGetValue("Focus", out o))
                {
                    Dictionary<string, object> focus = o as Dictionary<string, object>;
                    if (focus != null)
                        foreach (KeyValuePair<string, object> kv in focus)
                            c.Focus[kv.Key] = (int)Json.Long(focus, kv.Key, 0);
                }
                string rf = Json.Str(d, "ReadFilter").ToLowerInvariant();
                c.ReadFilter = rf == "unread" ? ReadFilter.Unread : (rf == "read" ? ReadFilter.Read : ReadFilter.All);
                c.Prefetch = Json.Bool(d, "Prefetch", true);
                c.Announce = Json.Bool(d, "Announce", true);
                c.Debug = Json.Bool(d, "Debug", false);
                c.Images = Json.Bool(d, "Images", false);
                string mode = Json.Str(d, "Mode").Trim().ToLowerInvariant();
                c.Mode = mode == "api" ? "api" : "redis";
                c.ApiUrl = Json.Str(d, "Api_Url").Trim();
                c.ApiKey = Json.Str(d, "Api_Key").Trim();
                c.ApiAllowHttp = Json.Bool(d, "Api_AllowHttp", false);
                string kn = Json.Str(d, "Key_NextArticle");
                if (kn.Trim().Length > 0 && kn.Trim() != FormerDefaultKeyNext) c.KeyNextArticle = kn;
                string kp = Json.Str(d, "Key_PrevArticle");
                if (kp.Trim().Length > 0 && kp.Trim() != FormerDefaultKeyPrev) c.KeyPrevArticle = kp;
                int sm = (int)Json.Long(d, "SyncMinutes", 10);
                c.SyncMinutes = sm < 1 ? 1 : (sm > 1440 ? 1440 : sm);
                foreach (KeyValuePair<string, object> kv in d)
                    if (Array.IndexOf(KnownKeys, kv.Key) < 0) c.Extra[kv.Key] = kv.Value;
            }
            catch (Exception ex)
            {
                // Defekte Datei nie stillschweigend überschreiben: Sicherung anlegen.
                string backup = path + ".defekt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                try { File.Copy(path, backup, true); } catch (Exception) { backup = null; }
                c = new Config();
                c.FilePath = path;
                c.LoadError = "Die Konfiguration konnte nicht gelesen werden (" + ex.Message + ")."
                    + (backup != null ? " Eine Sicherung wurde angelegt: " + System.IO.Path.GetFileName(backup) : "");
                Log.Error("Konfiguration defekt: " + ex.Message);
            }
            return c;
        }

        public string ToJson()
        {
            // Feste, gut lesbare Reihenfolge der Schlüssel
            Dictionary<string, object> feeds = new Dictionary<string, object>(StringComparer.Ordinal);
            List<string> ids = new List<string>(Feeds.Keys);
            ids.Sort(StringComparer.Ordinal);
            foreach (string id in ids)
            {
                Dictionary<string, object> f = new Dictionary<string, object>(StringComparer.Ordinal);
                f["name"] = Feeds[id].Name;
                f["url"] = Feeds[id].Url;
                feeds[id] = f;
            }
            Dictionary<string, object> focus = new Dictionary<string, object>(StringComparer.Ordinal);
            List<string> fk = new List<string>(Focus.Keys);
            fk.Sort(StringComparer.Ordinal);
            foreach (string k in fk) focus[k] = (long)Focus[k];

            Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal);
            root["Hotkey_Modifier"] = (long)HotkeyModifier;
            root["Hotkey_Key"] = (long)HotkeyKey;
            root["Redis_Host"] = RedisHost;
            root["Redis_Port"] = (long)RedisPort;
            root["Redis_Password"] = RedisPassword;
            root["Mode"] = Mode;
            root["Api_Url"] = ApiUrl;
            root["Api_Key"] = ApiKey;
            if (ApiAllowHttp) root["Api_AllowHttp"] = true;
            root["SyncMinutes"] = (long)SyncMinutes;
            root["ReadFilter"] = ReadFilter == ReadFilter.Unread ? "unread" : (ReadFilter == ReadFilter.Read ? "read" : "all");
            root["Prefetch"] = Prefetch;
            root["Announce"] = Announce;
            root["Images"] = Images;
            root["Key_NextArticle"] = KeyNextArticle;
            root["Key_PrevArticle"] = KeyPrevArticle;
            root["Debug"] = Debug;
            root["Feeds"] = feeds;
            root["Focus"] = focus;
            foreach (KeyValuePair<string, object> kv in Extra)
                if (!root.ContainsKey(kv.Key)) root[kv.Key] = kv.Value;
            return Json.Write(root, true);
        }

        /// <summary>
        /// Konfiguration zum Weitergeben: Feeds und Einstellungen, aber ohne Redis-Passwort und ohne API-Schlüssel.
        /// Das Format versteht auch der Feedy-Server ("Konfiguration importieren").
        /// </summary>
        public string ExportJson()
        {
            Config c = new Config();
            c.HotkeyModifier = HotkeyModifier; c.HotkeyKey = HotkeyKey;
            c.RedisHost = RedisHost; c.RedisPort = RedisPort; c.RedisPassword = "";
            c.Mode = Mode; c.ApiUrl = ApiUrl; c.ApiKey = "";
            c.Feeds = Feeds; c.ReadFilter = ReadFilter; c.Prefetch = Prefetch; c.Announce = Announce; c.Images = Images;
            c.SyncMinutes = SyncMinutes; c.KeyNextArticle = KeyNextArticle; c.KeyPrevArticle = KeyPrevArticle;
            return c.ToJson();
        }

        /// <summary>
        /// Übernimmt Feeds aus einer Konfigurationsdatei (config.json, config_ps.json oder Export des Servers).
        /// Vorhandene IDs und Adressen bleiben unberührt; Zugangsdaten der Datei werden nicht übernommen.
        /// Liefert {hinzugefügt, schon vorhanden, ungültig}; wirft FormatException bei ungültiger Datei.
        /// </summary>
        public int[] ImportFeeds(string json)
        {
            Dictionary<string, object> d = Json.ParseObject(json);
            object o;
            Dictionary<string, object> feeds = d != null && d.TryGetValue("Feeds", out o) ? o as Dictionary<string, object> : null;
            if (feeds == null) throw new FormatException("Die Datei enthält keine Feeds.");
            int[] result = new int[3];
            HashSet<string> urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FeedDef f in Feeds.Values) urls.Add(f.Url.Trim());
            foreach (KeyValuePair<string, object> kv in feeds)
            {
                Dictionary<string, object> f = kv.Value as Dictionary<string, object>;
                string url = Json.Str(f, "url").Trim();
                if (!IsValidFeedId(kv.Key) || Urls.ParseHttp(url) == null) { result[2]++; continue; }
                if (Feeds.ContainsKey(kv.Key) || urls.Contains(url)) { result[1]++; continue; }
                string name = Json.Str(f, "name").Trim();
                Feeds[kv.Key] = new FeedDef(name.Length > 0 ? name : kv.Key, url);
                urls.Add(url);
                result[0]++;
            }
            return result;
        }

        /// <summary>Atomar speichern: erst in eine temporäre Datei, dann ersetzen.</summary>
        public bool Save()
        {
            try
            {
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, ToJson(), new UTF8Encoding(false));
                if (File.Exists(FilePath))
                {
                    try { File.Replace(tmp, FilePath, null); }
                    catch (Exception)
                    {
                        File.Copy(tmp, FilePath, true);
                        File.Delete(tmp);
                    }
                }
                else File.Move(tmp, FilePath);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Konfiguration konnte nicht gespeichert werden: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// Liest Tastenangaben aus der Konfiguration, z. B. "PageDown, Ctrl+PageDown" oder "Strg+N".
    /// Die Werte entsprechen System.Windows.Forms.Keys (als Zahl), damit diese Klasse ohne Oberfläche testbar bleibt.
    /// </summary>
    public static class KeySpec
    {
        public const int Shift = 0x10000, Control = 0x20000, Alt = 0x40000;

        private static readonly Dictionary<string, int> Names = BuildNames();

        private static Dictionary<string, int> BuildNames()
        {
            Dictionary<string, int> d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            d["PageUp"] = 33; d["BildAuf"] = 33; d["Prior"] = 33; d["PgUp"] = 33;
            d["PageDown"] = 34; d["BildAb"] = 34; d["Next"] = 34; d["PgDn"] = 34;
            d["End"] = 35; d["Ende"] = 35; d["Home"] = 36; d["Pos1"] = 36;
            d["Left"] = 37; d["Links"] = 37; d["Up"] = 38; d["Hoch"] = 38;
            d["Right"] = 39; d["Rechts"] = 39; d["Down"] = 40; d["Runter"] = 40;
            d["Insert"] = 45; d["Einfg"] = 45; d["Space"] = 32; d["Leertaste"] = 32;
            d["Tab"] = 9; d["Back"] = 8; d["Backspace"] = 8;
            d["Plus"] = 187; d["Minus"] = 189; d["Comma"] = 188; d["Komma"] = 188; d["Period"] = 190; d["Punkt"] = 190;
            for (int i = 1; i <= 24; i++) d["F" + i.ToString(CultureInfo.InvariantCulture)] = 111 + i;
            for (char c = 'A'; c <= 'Z'; c++) d[c.ToString()] = c;
            for (char c = '0'; c <= '9'; c++) d[c.ToString()] = c;
            return d;
        }

        /// <summary>Liefert die Tastencodes (inkl. Zusatztasten). Ungültige Teile werden in 'invalid' gesammelt.</summary>
        public static List<int> Parse(string spec, List<string> invalid)
        {
            List<int> result = new List<int>();
            if (string.IsNullOrEmpty(spec)) return result;
            foreach (string alt in spec.Split(','))
            {
                string a = alt.Trim();
                if (a.Length == 0) continue;
                int mods = 0, key = 0;
                bool ok = true;
                string[] parts = a.Split('+');
                for (int i = 0; i < parts.Length; i++)
                {
                    string p = parts[i].Trim().Replace(" ", "");
                    string l = p.ToLowerInvariant();
                    if (i < parts.Length - 1)
                    {
                        if (l == "ctrl" || l == "strg" || l == "control") mods |= Control;
                        else if (l == "alt") mods |= Alt;
                        else if (l == "shift" || l == "umschalt") mods |= Shift;
                        else ok = false;
                    }
                    else if (!Names.TryGetValue(p, out key)) ok = false;
                }
                if (ok && key != 0) { if (!result.Contains(key | mods)) result.Add(key | mods); }
                else if (invalid != null) invalid.Add(a);
            }
            return result;
        }

        /// <summary>Deutsche Bezeichnung für Hilfe und Ansagen, z. B. "Bild ab oder Strg+Bild ab".</summary>
        public static string Describe(List<int> keys)
        {
            StringBuilder sb = new StringBuilder();
            foreach (int k in keys)
            {
                if (sb.Length > 0) sb.Append(" oder ");
                if ((k & Control) != 0) sb.Append("Strg+");
                if ((k & Alt) != 0) sb.Append("Alt+");
                if ((k & Shift) != 0) sb.Append("Umschalt+");
                int code = k & 0xFFFF;
                string name = null;
                switch (code)
                {
                    case 33: name = "Bild auf"; break;
                    case 34: name = "Bild ab"; break;
                    case 35: name = "Ende"; break;
                    case 36: name = "Pos1"; break;
                    case 37: name = "Pfeil links"; break;
                    case 38: name = "Pfeil hoch"; break;
                    case 39: name = "Pfeil rechts"; break;
                    case 40: name = "Pfeil runter"; break;
                    case 45: name = "Einfg"; break;
                    case 32: name = "Leertaste"; break;
                    case 9: name = "Tab"; break;
                    case 8: name = "Rücktaste"; break;
                    case 187: name = "Plus"; break;
                    case 189: name = "Minus"; break;
                    case 188: name = "Komma"; break;
                    case 190: name = "Punkt"; break;
                }
                if (name == null)
                {
                    if (code >= 112 && code <= 135) name = "F" + (code - 111).ToString(CultureInfo.InvariantCulture);
                    else name = ((char)code).ToString();
                }
                sb.Append(name);
            }
            return sb.ToString();
        }
    }

    public static class Urls
    {
        /// <summary>Nur absolute http/https-Adressen sind erlaubt (kein file://, keine Protokoll-Handler).</summary>
        public static Uri ParseHttp(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            Uri u;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)) return null;
            if (u.Scheme != "http" && u.Scheme != "https") return null;
            if (string.IsNullOrEmpty(u.Host)) return null;
            return u;
        }
    }
}
