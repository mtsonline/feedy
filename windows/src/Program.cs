// Feedy RSS Reader - Programmstart
using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Feedy RSS Reader")]
[assembly: AssemblyProduct("Feedy")]
[assembly: AssemblyVersion("12.1.1.0")]
[assembly: AssemblyFileVersion("12.1.1.0")]
// Sorgt dafür, dass die neueren Barrierefreiheits-Funktionen von Windows Forms aktiv sind.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace Feedy
{
    /// <summary>Bündelt alle Dienste der Anwendung.</summary>
    public sealed class App : IDisposable
    {
        public Config Cfg;
        public RedisClient Redis;
        public Store Store;
        public HttpClient FeedHttp;
        public HttpClient PageHttp;
        public SyncEngine Sync;
        public ArticleLoader Loader;
        public Announcer Announcer;
        /// <summary>Gesetzt im API-Betrieb (Feedy-Server statt Redis).</summary>
        public ApiClient Api;
        /// <summary>Fehler in der Konfiguration des API-Betriebs; dann läuft Feedy nicht an den Daten.</summary>
        public string ApiConfigError;

        public bool BackendDown { get { return Api != null ? Api.IsDown : Redis.IsDown; } }
        public string BackendError { get { return ApiConfigError ?? (Api != null ? Api.LastError : Redis.LastError); } }
        public string BackendName { get { return Api != null ? "Der Feedy-Server" : "Redis"; } }
        public void ResetBackoff() { if (Api == null) Redis.ResetBackoff(); }

        public static App Create(Config cfg)
        {
            App a = new App();
            a.Cfg = cfg;
            Log.DebugEnabled = cfg.Debug;
            Sanitizer.AllowImages = cfg.Images;
            a.Redis = new RedisClient(cfg.RedisHost, cfg.RedisPort, cfg.EffectivePassword);
            if (cfg.UseApi)
            {
                a.ApiConfigError = ApiClient.CheckUrl(cfg.ApiUrl, cfg.ApiAllowHttp);
                if (a.ApiConfigError == null && cfg.ApiKey.Length == 0) a.ApiConfigError = "In der Konfiguration fehlt der API-Schlüssel (Api_Key).";
                // Bei fehlerhafter Angabe wird nichts gesendet: Adresse auf den eigenen Rechner, die nicht antwortet.
                a.Api = new ApiClient(a.ApiConfigError == null ? cfg.ApiUrl : "http://127.0.0.1:9", cfg.ApiKey);
                a.Store = new ApiStore(a.Api, cfg);
            }
            else a.Store = new Store(a.Redis, cfg);
            a.FeedHttp = Http.Create(15);
            a.PageHttp = Http.Create(12);
            a.Sync = new SyncEngine(a.FeedHttp, a.Store, cfg);
            a.Loader = new ArticleLoader(a.PageHttp);
            a.Sync.Api = a.Api;
            a.Loader.Api = a.Api;
            a.Announcer = new Announcer();
            a.Announcer.Enabled = cfg.Announce;
            return a;
        }

        public void Dispose()
        {
            try { if (Redis != null) Redis.Dispose(); } catch (Exception) { }
            // Beim Beenden noch ausstehende Änderungen abliefern (höchstens 5 Sekunden)
            try { ApiStore st = Store as ApiStore; if (st != null) st.Flush(5000); } catch (Exception) { }
            try { if (Api != null) Api.Dispose(); } catch (Exception) { }
            try { if (FeedHttp != null) FeedHttp.Dispose(); } catch (Exception) { }
            try { if (PageHttp != null) PageHttp.Dispose(); } catch (Exception) { }
        }
    }

    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            bool created;
            using (Mutex mutex = new Mutex(true, "Local\\FeedyRssReader_SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Feedy läuft bereits. Sie finden es im Infobereich neben der Uhr.", "Feedy",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }
                try
                {
                    // Neue Barrierefreiheits-Funktionen von Windows Forms einschalten (u. a. Ansagen per UI Automation)
                    AppContext.SetSwitch("Switch.UseLegacyAccessibilityFeatures", false);
                    AppContext.SetSwitch("Switch.UseLegacyAccessibilityFeatures.2", false);
                    AppContext.SetSwitch("Switch.UseLegacyAccessibilityFeatures.3", false);
                    AppContext.SetSwitch("Switch.UseLegacyAccessibilityFeatures.4", false);
                }
                catch (Exception) { }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    Log.Error("Unbehandelter Fehler: " + e.Exception);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                {
                    Log.Error("Schwerer Fehler: " + e.ExceptionObject);
                };

                string dir = AppDomain.CurrentDomain.BaseDirectory;
                Log.Dir = dir;
                Config cfg = Config.LoadFromDir(dir);
                App app = App.Create(cfg);
                MainForm main = new MainForm(app);
                main.StartBackground();
                Application.Run();
                GC.KeepAlive(mutex);
                return 0;
            }
        }
    }
}
