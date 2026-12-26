// Feedy RSS Reader - schlanker Redis-Client (RESP) mit Pipelining
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Feedy
{
    /// <summary>Fehlerantwort des Servers innerhalb einer Pipeline.</summary>
    public sealed class RedisError
    {
        public readonly string Message;
        public RedisError(string message) { Message = message; }
        public override string ToString() { return Message; }
    }

    /// <summary>
    /// Persistente Verbindung zu Redis. Mehrere Befehle werden in einem Rutsch gesendet
    /// (Pipeline) - das spart gegenüber Einzelbefehlen fast alle Wartezeiten.
    /// Thread-sicher über eine interne Sperre.
    /// </summary>
    public sealed class RedisClient : IDisposable
    {
        private readonly object gate = new object();
        private readonly string host;
        private readonly int port;
        private readonly string password;
        private TcpClient client;
        private NetworkStream net;
        private BufferedStream input;
        private DateTime retryAfter = DateTime.MinValue;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private const int MaxBulkBytes = 512 * 1024 * 1024;

        public int ConnectTimeoutMs = 3000;
        public int IoTimeoutMs = 8000;
        public int BackoffSeconds = 10;
        /// <summary>Letzte Fehlermeldung (ohne Geheimnisse), null wenn alles in Ordnung ist.</summary>
        public volatile string LastError;

        public RedisClient(string host, int port, string password)
        {
            this.host = host;
            this.port = port;
            this.password = password ?? "";
        }

        public bool IsDown { get { return LastError != null; } }

        /// <summary>Wartezeit nach einem Verbindungsfehler aufheben (z. B. bei F5).</summary>
        public void ResetBackoff() { lock (gate) { retryAfter = DateTime.MinValue; } }

        private void CloseNoLock()
        {
            try { if (input != null) input.Dispose(); } catch (Exception) { }
            try { if (net != null) net.Dispose(); } catch (Exception) { }
            try { if (client != null) client.Close(); } catch (Exception) { }
            input = null; net = null; client = null;
        }

        public void Dispose() { lock (gate) { CloseNoLock(); } }

        private void EnsureConnected()
        {
            if (client != null && client.Connected && net != null) return;
            CloseNoLock();
            TcpClient c = new TcpClient();
            c.NoDelay = true;
            IAsyncResult ar = c.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
            {
                try { c.Close(); } catch (Exception) { }
                throw new IOException("Zeitüberschreitung beim Verbinden mit " + host + ":" + port.ToString(CultureInfo.InvariantCulture));
            }
            c.EndConnect(ar);
            client = c;
            net = c.GetStream();
            net.ReadTimeout = IoTimeoutMs;
            net.WriteTimeout = IoTimeoutMs;
            input = new BufferedStream(net, 64 * 1024);
            if (password.Length > 0)
            {
                List<string[]> auth = new List<string[]>();
                auth.Add(new string[] { "AUTH", password });
                object[] r = Exchange(auth);
                RedisError err = r[0] as RedisError;
                if (err != null) throw new InvalidOperationException("Redis-Anmeldung abgelehnt: " + err.Message);
            }
        }

        private object[] Exchange(IList<string[]> commands)
        {
            MemoryStream ms = new MemoryStream(256);
            for (int c = 0; c < commands.Count; c++)
            {
                string[] args = commands[c];
                WriteAscii(ms, "*" + args.Length.ToString(CultureInfo.InvariantCulture) + "\r\n");
                for (int a = 0; a < args.Length; a++)
                {
                    byte[] b = Utf8.GetBytes(args[a] ?? "");
                    WriteAscii(ms, "$" + b.Length.ToString(CultureInfo.InvariantCulture) + "\r\n");
                    ms.Write(b, 0, b.Length);
                    ms.WriteByte(13); ms.WriteByte(10);
                }
            }
            net.Write(ms.GetBuffer(), 0, (int)ms.Length);
            net.Flush();
            object[] result = new object[commands.Count];
            for (int c = 0; c < commands.Count; c++) result[c] = ReadReply(0);
            return result;
        }

        private static void WriteAscii(MemoryStream ms, string s)
        {
            for (int i = 0; i < s.Length; i++) ms.WriteByte((byte)s[i]);
        }

        private string ReadLine()
        {
            MemoryStream ms = new MemoryStream(32);
            while (true)
            {
                int b = input.ReadByte();
                if (b < 0) throw new IOException("Redis-Verbindung wurde geschlossen.");
                if (b == 13)
                {
                    int n = input.ReadByte();
                    if (n != 10) throw new IOException("Ungültige Redis-Antwort (CRLF erwartet).");
                    break;
                }
                ms.WriteByte((byte)b);
                if (ms.Length > 64 * 1024) throw new IOException("Redis-Antwortzeile ist zu lang.");
            }
            return Utf8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        private object ReadReply(int depth)
        {
            if (depth > 8) throw new IOException("Redis-Antwort ist zu tief verschachtelt.");
            string line = ReadLine();
            if (line.Length == 0) throw new IOException("Leere Redis-Antwort.");
            char type = line[0];
            string data = line.Substring(1);
            switch (type)
            {
                case '+': return data;
                case '-': return new RedisError(data);
                case ':': return long.Parse(data, CultureInfo.InvariantCulture);
                case '$':
                    {
                        int len = int.Parse(data, CultureInfo.InvariantCulture);
                        if (len < 0) return null;
                        if (len > MaxBulkBytes) throw new IOException("Redis-Antwort ist zu groß.");
                        byte[] buf = new byte[len];
                        int total = 0;
                        while (total < len)
                        {
                            int read = input.Read(buf, total, len - total);
                            if (read <= 0) throw new IOException("Redis-Verbindung wurde geschlossen.");
                            total += read;
                        }
                        if (input.ReadByte() != 13 || input.ReadByte() != 10) throw new IOException("Ungültige Redis-Antwort (CRLF erwartet).");
                        return Utf8.GetString(buf, 0, len);
                    }
                case '*':
                    {
                        int count = int.Parse(data, CultureInfo.InvariantCulture);
                        if (count < 0) return null;
                        object[] arr = new object[count];
                        for (int i = 0; i < count; i++) arr[i] = ReadReply(depth + 1);
                        return arr;
                    }
                default:
                    throw new IOException("Unbekannter Redis-Antworttyp '" + type + "'.");
            }
        }

        /// <summary>
        /// Sendet alle Befehle in einem Rutsch. Liefert pro Befehl eine Antwort
        /// (string, long, null, object[] oder RedisError) - oder null, wenn Redis nicht erreichbar ist.
        /// </summary>
        public object[] Pipeline(IList<string[]> commands)
        {
            if (commands == null || commands.Count == 0) return new object[0];
            lock (gate)
            {
                if (DateTime.UtcNow < retryAfter) return null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        EnsureConnected();
                        object[] r = Exchange(commands);
                        LastError = null;
                        return r;
                    }
                    catch (Exception ex)
                    {
                        bool wasConnected = client != null;
                        CloseNoLock();
                        // Ein zweiter Versuch lohnt nur, wenn eine bestehende (evtl. veraltete) Verbindung abgerissen ist.
                        if (attempt == 1 || !wasConnected || ex is InvalidOperationException)
                        {
                            LastError = ex.Message;
                            retryAfter = DateTime.UtcNow.AddSeconds(BackoffSeconds);
                            Log.Error("Redis: " + ex.Message + " (Befehl: " + commands[0][0] + ", Anzahl: " + commands.Count.ToString(CultureInfo.InvariantCulture) + ")");
                            return null;
                        }
                    }
                }
                return null;
            }
        }

        /// <summary>Einzelbefehl. Liefert null bei Verbindungsfehler oder Fehlerantwort (wird protokolliert).</summary>
        public object Command(params string[] args)
        {
            List<string[]> l = new List<string[]>(1);
            l.Add(args);
            object[] r = Pipeline(l);
            if (r == null) return null;
            RedisError err = r[0] as RedisError;
            if (err != null)
            {
                Log.Error("Redis-Fehlerantwort auf " + args[0] + ": " + err.Message);
                return null;
            }
            return r[0];
        }

        public static long ToLong(object reply, long fallback)
        {
            if (reply is long) return (long)reply;
            string s = reply as string;
            long l;
            if (s != null && long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l)) return l;
            return fallback;
        }
    }
}
