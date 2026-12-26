// Feedy RSS Reader - Oberfläche (Windows Forms, vollständig per Tastatur und Screenreader bedienbar)
//
// Grundsätze der Barrierefreiheit in dieser Datei:
//  - Nur Standard-Controls (ListBox, TextBox, Label, Button, StatusStrip), die NVDA, JAWS und
//    die Windows-Sprachausgabe von Haus aus kennen.
//  - Jedes Control hat einen sprechenden AccessibleName; Beschriftungen stehen direkt vor ihrem Feld.
//  - Ein einziges Fenster mit drei Ansichten (Feeds, Artikel, Inhalt) statt verschachtelter Dialoge:
//    der Fokus landet nach jedem Schritt verlässlich auf dem richtigen Element.
//  - Alles ist per Tastatur erreichbar; F1 nennt in jeder Ansicht die Tasten.
//  - Rückmeldungen stehen in der Statusleiste und werden zusätzlich angesagt.
//  - Listen werden nur dann neu aufgebaut, wenn sich wirklich etwas geändert hat - der
//    Screenreader liest also nichts unnötig doppelt vor.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Feedy
{
    public static class Ui
    {
        /// <summary>Für Tests austauschbar.</summary>
        public static Func<string, bool> ExternalOpener = DefaultOpen;
        /// <summary>Für Tests: Meldungsfenster unterdrücken und stattdessen diese Antwort liefern.</summary>
        public static Func<string, MessageBoxButtons, DialogResult> MessageHook;

        private static bool DefaultOpen(string url)
        {
            Uri u = Urls.ParseHttp(url);
            if (u == null) return false;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(u.AbsoluteUri);
                psi.UseShellExecute = true;
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Browser konnte nicht geöffnet werden: " + ex.Message);
                return false;
            }
        }

        public static DialogResult Message(IWin32Window owner, string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            if (MessageHook != null) return MessageHook(text, buttons);
            Form temp = null;
            Form f = owner as Form;
            if (f == null || !f.Visible)
            {
                temp = new Form();
                temp.TopMost = true;
                temp.ShowInTaskbar = false;
                temp.StartPosition = FormStartPosition.Manual;
                temp.Location = new Point(-32000, -32000);
                temp.Size = new Size(1, 1);
                temp.Show();
                owner = temp;
            }
            try { return MessageBox.Show(owner, text, caption, buttons, icon); }
            finally { if (temp != null) temp.Dispose(); }
        }

        public static string OneLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length);
            bool space = false;
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = sb.Length > 0; continue; }
                if (space) { sb.Append(' '); space = false; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Setzt den Listeninhalt nur dann neu, wenn er sich unterscheidet. So liest der
        /// Screenreader nach einer stillen Aktualisierung nichts erneut vor.
        /// </summary>
        public static void SetItems(ListBox list, string[] items, int selectIndex)
        {
            bool same = list.Items.Count == items.Length;
            for (int i = 0; same && i < items.Length; i++)
                if (!string.Equals(list.Items[i] as string, items[i], StringComparison.Ordinal)) same = false;
            if (!same)
            {
                list.BeginUpdate();
                try
                {
                    list.Items.Clear();
                    list.Items.AddRange(items);
                }
                finally { list.EndUpdate(); }
            }
            Select(list, selectIndex);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        private const int LB_GETCARETINDEX = 0x019F, LB_SETCARETINDEX = 0x019E, LB_SETANCHORINDEX = 0x019C;
        private static bool nativeCaretUnavailable = Environment.OSVersion.Platform != PlatformID.Win32NT;
        /// <summary>Für Tests: zuletzt gesetzte Fokusmarke je Aufruf.</summary>
        public static int LastCaretIndex = -1;

        public static void Select(ListBox list, int index)
        {
            if (list.Items.Count == 0) return;
            if (index < 0) index = 0;
            if (index >= list.Items.Count) index = list.Items.Count - 1;
            if (list.SelectionMode == SelectionMode.One)
            {
                if (list.SelectedIndex != index) list.SelectedIndex = index;
                return;
            }
            if (!(list.SelectedIndices.Count == 1 && list.SelectedIndices[0] == index))
            {
                list.ClearSelected();
                list.SelectedIndex = index;
            }
            SetCaret(list, index);
        }

        /// <summary>
        /// Listen mit Mehrfachauswahl führen neben der Auswahl eine eigene Fokusmarke. Diese liest der
        /// Screenreader vor, und von ihr aus bewegen sich die Pfeiltasten. Nach dem Entfernen von Zeilen
        /// bleibt sie sonst auf einer falschen Zeile stehen - deshalb wird sie hier ausdrücklich mitgeführt.
        /// </summary>
        public static void SetCaret(ListBox list, int index)
        {
            LastCaretIndex = index;
            if (nativeCaretUnavailable || !list.IsHandleCreated) return;
            try
            {
                int cur = SendMessage(list.Handle, LB_GETCARETINDEX, IntPtr.Zero, IntPtr.Zero).ToInt32();
                SendMessage(list.Handle, LB_SETANCHORINDEX, (IntPtr)index, IntPtr.Zero);
                if (cur != index) SendMessage(list.Handle, LB_SETCARETINDEX, (IntPtr)index, IntPtr.Zero);
            }
            catch (Exception) { nativeCaretUnavailable = true; }
        }
    }

    public interface IPage
    {
        void FocusMain();
        string HelpText { get; }
    }

    // =====================================================================================
    // Ansicht 1: Liste der Feeds
    // =====================================================================================
    public sealed class FeedPage : UserControl, IPage
    {
        private readonly MainForm main;
        public readonly ListBox List = new ListBox();
        private readonly List<string> ids = new List<string>();
        private readonly List<string> names = new List<string>();

        public FeedPage(MainForm main)
        {
            this.main = main;
            Dock = DockStyle.Fill;
            List.Dock = DockStyle.Fill;
            List.IntegralHeight = false;
            List.Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 12f);
            List.AccessibleName = "Feeds";
            List.AccessibleDescription = "Eingabetaste öffnet den Feed. F1 nennt alle Tasten.";
            List.TabIndex = 0;
            List.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (HandleKey(e.KeyData)) { e.Handled = true; e.SuppressKeyPress = true; }
            };
            Controls.Add(List);
        }

        public string HelpText
        {
            get
            {
                return "Feed-Liste\r\n\r\n"
                    + "Eingabe oder Pfeil rechts: Feed öffnen\r\n"
                    + "Pfeil links: Menü öffnen\r\n"
                    + "F2: Filter wechseln (alle, nur ungelesene, nur gelesene)\r\n"
                    + "F5: Feeds jetzt aktualisieren\r\n"
                    + "Einfg: Feed hinzufügen\r\n"
                    + "F4: Feed bearbeiten\r\n"
                    + "Entf: Feed löschen\r\n"
                    + "Escape: Fenster schließen (Feedy läuft im Infobereich weiter)\r\n"
                    + "F1: diese Hilfe";
            }
        }

        public void FocusMain() { List.Focus(); }

        public string SelectedId
        {
            get { int i = List.SelectedIndex; return i >= 0 && i < ids.Count ? ids[i] : null; }
        }

        public static string ModeTitle(ViewMode m)
        {
            return m == ViewMode.Archived ? "Archiv" : (m == ViewMode.Marked ? "Leseliste" : "Feeds lesen");
        }

        private string Describe(FeedCount c)
        {
            if (!main.App.Store.Loaded) return main.App.BackendDown ? "nicht verfügbar" : "wird geladen";
            if (c == null || c.Total == 0) return "leer";
            return c.Unread.ToString(CultureInfo.InvariantCulture) + " ungelesen, " + c.Total.ToString(CultureInfo.InvariantCulture) + " gesamt";
        }

        public void Rebuild()
        {
            string keep = SelectedId;
            Dictionary<string, FeedCount> counts = main.App.Store.Counts(main.Mode);
            ids.Clear(); names.Clear();
            List<string> texts = new List<string>();
            FeedCount fc;
            counts.TryGetValue("ALL", out fc);
            ids.Add("ALL"); names.Add("Alle Einträge");
            texts.Add("Alle Einträge – " + Describe(fc));

            List<KeyValuePair<string, FeedDef>> feeds = new List<KeyValuePair<string, FeedDef>>();
            foreach (KeyValuePair<string, FeedDef> kv in main.App.Cfg.Feeds)
                if (kv.Key.IndexOf('.') < 0) feeds.Add(kv);
            feeds.Sort(delegate(KeyValuePair<string, FeedDef> a, KeyValuePair<string, FeedDef> b)
            {
                int c = string.Compare(a.Value.Name, b.Value.Name, StringComparison.CurrentCultureIgnoreCase);
                return c != 0 ? c : string.CompareOrdinal(a.Key, b.Key);
            });
            foreach (KeyValuePair<string, FeedDef> kv in feeds)
            {
                counts.TryGetValue(kv.Key, out fc);
                string name = kv.Value.Name.Length > 0 ? kv.Value.Name : kv.Key;
                ids.Add(kv.Key); names.Add(name);
                texts.Add(Ui.OneLine(name) + " – " + Describe(fc));
            }
            int sel = keep != null ? ids.IndexOf(keep) : 0;
            Ui.SetItems(List, texts.ToArray(), sel < 0 ? 0 : sel);
            string title = ModeTitle(main.Mode);
            List.AccessibleName = title + main.FilterSuffix();
            main.Text = title + main.FilterSuffix() + " – Feedy";
        }

        public bool HandleKey(Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Enter:
                case Keys.Right:
                    {
                        int i = List.SelectedIndex;
                        if (i >= 0 && i < ids.Count) main.OpenArticles(ids[i], names[i]);
                        return true;
                    }
                case Keys.Left: main.ShowMenu(); return true;
                case Keys.Escape: main.HideWindow(); return true;
                case Keys.F5: main.StartSync(true); return true;
                case Keys.F2: main.CycleFilter(); return true;
                case Keys.F1: main.ShowHelp(); return true;
                case Keys.Insert: main.AddFeed(); return true;
                case Keys.F4: if (SelectedId != null && SelectedId != "ALL") main.EditFeed(SelectedId); return true;
                case Keys.Delete: if (SelectedId != null && SelectedId != "ALL") main.DeleteFeed(SelectedId); return true;
            }
            return false;
        }
    }

    // =====================================================================================
    // Ansicht 2: Artikel eines Feeds
    // =====================================================================================
    public sealed class ArticlePage : UserControl, IPage
    {
        private const string EmptyText = "Keine Artikel in dieser Ansicht.";
        private readonly MainForm main;
        public readonly ListBox List = new ListBox();
        public readonly TextBox Search = new TextBox();
        private readonly Label searchLabel = new Label();
        private readonly Timer searchTimer = new Timer();
        private readonly Timer prefetchTimer = new Timer();
        private List<Article> visible = new List<Article>();
        private string feedId = "ALL";
        private string feedName = "";
        private string pendingOpenId;
        private bool suppressSearchEvent;

        public ArticlePage(MainForm main)
        {
            this.main = main;
            Dock = DockStyle.Fill;

            TableLayoutPanel top = new TableLayoutPanel();
            top.Dock = DockStyle.Top;
            top.AutoSize = true;
            top.ColumnCount = 2;
            top.RowCount = 1;
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            top.Padding = new Padding(4);

            searchLabel.Text = "&Suche:";
            searchLabel.AutoSize = true;
            searchLabel.Anchor = AnchorStyles.Left;
            searchLabel.TabIndex = 0;
            Search.Dock = DockStyle.Fill;
            Search.AccessibleName = "Suche in Titel und Beschreibung";
            Search.AccessibleDescription = "Die Liste wird beim Tippen gefiltert. Eingabetaste wechselt zur Liste, Escape leert die Suche.";
            Search.TabIndex = 1;
            top.Controls.Add(searchLabel, 0, 0);
            top.Controls.Add(Search, 1, 0);

            List.Dock = DockStyle.Fill;
            List.IntegralHeight = false;
            List.HorizontalScrollbar = true;
            List.Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 10f);
            List.SelectionMode = SelectionMode.MultiExtended;
            List.AccessibleName = "Artikel";
            List.AccessibleDescription = "Eingabetaste öffnet den Artikel. F1 nennt alle Tasten.";
            List.TabIndex = 2;

            Controls.Add(List);
            Controls.Add(top);

            List.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (HandleKey(e.KeyData)) { e.Handled = true; e.SuppressKeyPress = true; }
            };
            List.SelectedIndexChanged += delegate
            {
                pendingOpenId = null;
                prefetchTimer.Stop();
                if (main.App.Cfg.Prefetch) prefetchTimer.Start();
            };
            Search.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (HandleSearchKey(e.KeyData)) { e.Handled = true; e.SuppressKeyPress = true; }
            };
            Search.TextChanged += delegate
            {
                if (suppressSearchEvent) return;
                searchTimer.Stop();
                searchTimer.Start();
            };
            searchTimer.Interval = 250;
            searchTimer.Tick += delegate { searchTimer.Stop(); ApplySearch(); };
            prefetchTimer.Interval = 400;
            prefetchTimer.Tick += delegate { prefetchTimer.Stop(); Prefetch(); };
        }

        public string HelpText
        {
            get
            {
                return "Artikelliste\r\n\r\n"
                    + "Eingabe: Artikel öffnen (wird dabei als gelesen markiert)\r\n"
                    + "Entf: Artikel löschen\r\n"
                    + "Strg+Z: letztes Löschen rückgängig machen\r\n"
                    + "Pfeil rechts: ins Archiv verschieben bzw. zurückholen\r\n"
                    + "Pfeil links: auf die Leseliste setzen bzw. entfernen\r\n"
                    + "Strg+U: gelesen/ungelesen umschalten\r\n"
                    + "Strg+Umschalt+U: alle angezeigten als gelesen markieren\r\n"
                    + "F2: Filter wechseln (alle, nur ungelesene, nur gelesene)\r\n"
                    + "Strg+F oder Alt+S: Suche\r\n"
                    + "F5: Feeds jetzt aktualisieren\r\n"
                    + "Umschalt+Pfeiltasten: mehrere Artikel auswählen\r\n"
                    + "Escape: zurück zur Feed-Liste\r\n"
                    + "F1: diese Hilfe\r\n\r\n"
                    + "Gelesene Artikel beginnen in der Ansicht \"alle\" mit dem Wort \"gelesen\".";
            }
        }

        public void FocusMain() { List.Focus(); }
        public string FeedId { get { return feedId; } }
        public int VisibleCount { get { return visible.Count; } }
        public Article VisibleAt(int i) { return i >= 0 && i < visible.Count ? visible[i] : null; }

        private string FocusKey { get { return feedId + "_" + ModeKey(main.Mode); } }

        private static string ModeKey(ViewMode m)
        {
            // Schlüssel wie im bisherigen Skript, damit gespeicherte Positionen weiter gelten
            return m == ViewMode.Archived ? "archived" : (m == ViewMode.Marked ? "marked" : "default");
        }

        public void Open(string id, string name)
        {
            feedId = id;
            feedName = name;
            suppressSearchEvent = true;
            Search.Text = "";
            suppressSearchEvent = false;
            Rebuild(null, -1, true);
        }

        public void SaveFocus()
        {
            if (visible.Count > 0 && List.SelectedIndex >= 0)
                main.App.Cfg.Focus[FocusKey] = List.SelectedIndex - (visible.Count - 1);
        }

        private string RowText(Article a)
        {
            StringBuilder sb = new StringBuilder();
            if (main.App.Store.IsDeletedHash(a.Hash)) sb.Append("gelöscht: ");
            if (a.Read && main.App.Cfg.ReadFilter == ReadFilter.All) sb.Append("gelesen: ");
            string t = Ui.OneLine(a.Title);
            sb.Append(t.Length > 0 ? t : "Kein Titel");
            if (a.Date > 0 && a.Date < 253402300000L)
            {
                try { sb.Append(" - ").Append(DateTimeOffset.FromUnixTimeSeconds(a.Date).LocalDateTime.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)); }
                catch (ArgumentException) { }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Gesetzt bei der Rückkehr aus der Artikelansicht: Die Liste trägt dann vorübergehend keinen Namen,
        /// damit der Screenreader nicht erst "Feed-Name (Anzahl)" vorliest, sondern gleich den Artikeltitel.
        /// Feed und Anzahl stehen weiterhin im Fenstertitel. Die nächste Aktion in der Liste setzt den Namen wieder.
        /// </summary>
        private bool quietListName;

        private void UpdateTitle()
        {
            string t = feedName + " (" + visible.Count.ToString(CultureInfo.InvariantCulture) + ")" + main.FilterSuffix();
            string q = Search.Text.Trim();
            if (q.Length > 0) t += ", Suche: " + q;
            main.Text = t + " – " + FeedPage.ModeTitle(main.Mode);
            List.AccessibleName = quietListName ? "" : t;
        }

        /// <summary>Liste aus dem Arbeitsspeicher neu aufbauen (kein Redis-Zugriff).</summary>
        public void Rebuild(string keepId, int fallbackIndex, bool useSavedFocus)
        {
            RebuildKeeping(keepId != null ? new string[] { keepId } : null, fallbackIndex, useSavedFocus);
        }

        /// <summary>Nachbar in der aktuellen Liste: +1 = nächster (älterer), -1 = voriger (neuerer) Artikel.</summary>
        public Article Neighbor(string id, int delta)
        {
            for (int i = 0; i < visible.Count; i++)
                if (visible[i].Id == id) return VisibleAt(i + delta);
            return null;
        }

        /// <summary>Auswahl still auf einen Artikel setzen (während die Inhaltsansicht offen ist).</summary>
        public void SetCurrent(string id)
        {
            for (int i = 0; i < visible.Count; i++)
                if (visible[i].Id == id) { Ui.Select(List, i); return; }
        }

        /// <summary>
        /// Liste nach der Rückkehr aus der Inhaltsansicht neu aufbauen. Ist der Artikel nicht mehr in der
        /// Ansicht (gelöscht oder weggefiltert), wird der nächste ältere ausgewählt, der noch da ist.
        /// </summary>
        public void RebuildAfterContent(string currentId)
        {
            List<string> candidates = new List<string>();
            int idx = -1;
            for (int i = 0; i < visible.Count; i++) if (visible[i].Id == currentId) { idx = i; break; }
            if (idx < 0) candidates.Add(currentId);
            else for (int i = idx; i < visible.Count; i++) candidates.Add(visible[i].Id);
            quietListName = true;
            try { RebuildKeeping(candidates, int.MaxValue, false); }
            finally { quietListName = false; }
        }

        /// <summary>keepIds: der erste noch vorhandene Artikel wird ausgewählt.</summary>
        public void RebuildKeeping(IList<string> keepIds, int fallbackIndex, bool useSavedFocus)
        {
            visible = main.App.Store.GetView(feedId, main.Mode, main.App.Cfg.ReadFilter, Search.Text);
            string[] items;
            int sel = 0;
            if (visible.Count == 0)
            {
                string empty = main.App.Store.Loaded ? EmptyText
                    : (main.App.BackendDown ? main.App.BackendName + " ist nicht erreichbar. Mit F5 erneut versuchen." : "Artikel werden geladen …");
                items = new string[] { empty };
            }
            else
            {
                items = new string[visible.Count];
                for (int i = 0; i < visible.Count; i++) items[i] = RowText(visible[i]);
                int found = -1;
                if (keepIds != null && keepIds.Count > 0)
                {
                    Dictionary<string, int> pos = new Dictionary<string, int>(StringComparer.Ordinal);
                    for (int i = 0; i < visible.Count; i++) pos[visible[i].Id] = i;
                    foreach (string k in keepIds)
                        if (pos.TryGetValue(k, out found)) break; else found = -1;
                }
                if (found >= 0) sel = found;
                else if (fallbackIndex >= 0) sel = fallbackIndex;
                else if (useSavedFocus)
                {
                    int offset;
                    if (main.App.Cfg.Focus.TryGetValue(FocusKey, out offset)) sel = (visible.Count - 1) + offset;
                }
            }
            Ui.SetItems(List, items, sel);
            UpdateTitle();
        }

        public string CurrentId
        {
            get { Article a = VisibleAt(List.SelectedIndex); return a != null ? a.Id : null; }
        }

        private List<int> SelectedRows()
        {
            List<int> rows = new List<int>();
            foreach (int i in List.SelectedIndices) if (i >= 0 && i < visible.Count) rows.Add(i);
            rows.Sort();
            return rows;
        }

        private void RemoveRows(List<int> rows)
        {
            if (rows.Count == 0) return;
            int target = rows[0];
            List.BeginUpdate();
            try
            {
                for (int k = rows.Count - 1; k >= 0; k--)
                {
                    visible.RemoveAt(rows[k]);
                    List.Items.RemoveAt(rows[k]);
                }
                if (visible.Count == 0) List.Items.Add(EmptyText);
            }
            finally { List.EndUpdate(); }
            Ui.Select(List, target);
            UpdateTitle();
        }

        private void ApplySearch()
        {
            Rebuild(CurrentId, 0, false);
            string n = visible.Count == 1 ? "1 Treffer" : visible.Count.ToString(CultureInfo.InvariantCulture) + " Treffer";
            main.SetStatus(Search.Text.Trim().Length > 0 ? n : "Suche geleert. " + visible.Count.ToString(CultureInfo.InvariantCulture) + " Artikel.", true);
        }

        private void Prefetch()
        {
            if (!main.Visible || main.CurrentPage != this) return;
            if (List.SelectedIndices.Count != 1) return;
            Article a = VisibleAt(List.SelectedIndex);
            if (a != null) main.App.Loader.GetAsync(a);
        }

        public bool HandleSearchKey(Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Enter:
                case Keys.Down:
                    searchTimer.Stop();
                    Rebuild(CurrentId, 0, false);
                    List.Focus();
                    return true;
                case Keys.Escape:
                    if (Search.Text.Length > 0) { Search.Text = ""; searchTimer.Stop(); Rebuild(CurrentId, 0, false); }
                    List.Focus();
                    return true;
                case Keys.F1: main.ShowHelp(); return true;
                case Keys.F2: main.CycleFilter(); return true;
                case Keys.F5: main.StartSync(true); return true;
            }
            return false;
        }

        public bool HandleKey(Keys keyData)
        {
            switch (keyData)
            {
                case Keys.F5: main.StartSync(true); return true;
                case Keys.F1: main.ShowHelp(); return true;
                case Keys.F2: main.CycleFilter(); return true;
                case Keys.F3:
                case Keys.Control | Keys.F:
                    Search.Focus(); Search.SelectAll(); return true;
                case Keys.Escape:
                    if (pendingOpenId != null) { pendingOpenId = null; main.SetStatus("Laden abgebrochen.", true); return true; }
                    if (Search.Text.Length > 0)
                    {
                        Search.Text = ""; searchTimer.Stop();
                        Rebuild(CurrentId, 0, false);
                        main.SetStatus("Suche geleert.", true);
                        return true;
                    }
                    main.BackToFeeds();
                    return true;
                case Keys.Enter: OpenSelected(); return true;
                case Keys.Delete: DeleteSelected(); return true;
                case Keys.Right: ToggleFlag("archived"); return true;
                case Keys.Left: ToggleFlag("marked"); return true;
                case Keys.Control | Keys.U: ToggleRead(); return true;
                case Keys.Control | Keys.Shift | Keys.U: MarkAllRead(); return true;
                case Keys.Control | Keys.Z: UndoDelete(); return true;
            }
            return false;
        }

        private List<string> IdsOf(List<int> rows)
        {
            List<string> l = new List<string>(rows.Count);
            foreach (int r in rows) l.Add(visible[r].Id);
            return l;
        }

        private bool RedisFailed(int result, string what)
        {
            if (result >= 0) return false;
            main.SetStatus(what + " nicht möglich: " + main.App.BackendName + " ist nicht erreichbar.", true);
            return true;
        }

        public void DeleteSelected()
        {
            List<int> rows = SelectedRows();
            if (rows.Count == 0) return;
            List<string> idsToDelete = IdsOf(rows);
            int n = main.App.Store.Delete(idsToDelete);
            if (RedisFailed(n, "Löschen")) return;
            foreach (string id in idsToDelete) main.App.Loader.Forget(id);
            RemoveRows(rows);
            main.SetStatus((n == 1 ? "1 Artikel gelöscht." : n.ToString(CultureInfo.InvariantCulture) + " Artikel gelöscht.") + " Strg+Z macht das rückgängig.", rows.Count > 1);
        }

        private static bool InView(Article a, ViewMode mode)
        {
            if (mode == ViewMode.Archived) return a.Archived;
            if (mode == ViewMode.Marked) return a.Marked;
            return !a.Archived && !a.Marked;
        }

        public void ToggleFlag(string flag)
        {
            List<int> rows = SelectedRows();
            if (rows.Count == 0) return;
            Article first = visible[rows[0]];
            int n = main.App.Store.SetFlag(IdsOf(rows), flag, null);
            if (RedisFailed(n, "Ändern")) return;
            bool nowSet = flag == "archived" ? first.Archived : first.Marked;
            string msg = flag == "archived"
                ? (nowSet ? "Ins Archiv verschoben." : "Aus dem Archiv geholt.")
                : (nowSet ? "Auf die Leseliste gesetzt." : "Von der Leseliste entfernt.");
            List<int> gone = new List<int>();
            foreach (int r in rows) if (!InView(visible[r], main.Mode)) gone.Add(r);
            RemoveRows(gone);
            // Bleibt die Zeile stehen, gibt es sonst keine hörbare Rückmeldung - dann ansagen.
            main.SetStatus(msg, gone.Count == 0 || rows.Count > 1);
        }

        public void ToggleRead()
        {
            List<int> rows = SelectedRows();
            if (rows.Count == 0) return;
            Article first = visible[rows[0]];
            int n = main.App.Store.SetFlag(IdsOf(rows), "read", null);
            if (RedisFailed(n, "Ändern")) return;
            string msg = first.Read ? "Als gelesen markiert." : "Als ungelesen markiert.";
            if (main.App.Cfg.ReadFilter != ReadFilter.All)
            {
                List<int> gone = new List<int>();
                foreach (int r in rows)
                {
                    bool keep = main.App.Cfg.ReadFilter == ReadFilter.Unread ? !visible[r].Read : visible[r].Read;
                    if (!keep) gone.Add(r);
                }
                RemoveRows(gone);
            }
            else
            {
                foreach (int r in rows)
                {
                    string t = RowText(visible[r]);
                    if (!string.Equals(List.Items[r] as string, t, StringComparison.Ordinal)) List.Items[r] = t;
                }
                // Das Ersetzen von Zeilen kann die Mehrfachauswahl verändern - wiederherstellen.
                if (rows.Count == 1) Ui.Select(List, rows[0]);
                else foreach (int r in rows) List.SetSelected(r, true);
            }
            main.SetStatus(msg, true);
        }

        public void MarkAllRead()
        {
            List<string> unread = new List<string>();
            foreach (Article a in visible) if (!a.Read) unread.Add(a.Id);
            if (unread.Count == 0) { main.SetStatus("Es gibt hier keine ungelesenen Artikel.", true); return; }
            string keep = CurrentId;
            int idx = List.SelectedIndex;
            int n = main.App.Store.SetFlag(unread, "read", true);
            if (RedisFailed(n, "Ändern")) return;
            Rebuild(keep, idx, false);
            main.SetStatus(n.ToString(CultureInfo.InvariantCulture) + " Artikel als gelesen markiert.", true);
        }

        /// <summary>Für Tests: Strg+Z auslösen und Anzahl der wiederhergestellten Zeilen liefern.</summary>
        public int UndoViaKeyForTest()
        {
            int before = visible.Count;
            HandleKey(Keys.Control | Keys.Z);
            return visible.Count - before;
        }

        public void UndoDelete()
        {
            int n = main.App.Store.UndoDelete();
            if (RedisFailed(n, "Wiederherstellen")) return;
            if (n == 0) { main.SetStatus("Es gibt nichts rückgängig zu machen.", true); return; }
            Rebuild(CurrentId, List.SelectedIndex, false);
            main.SetStatus(n == 1 ? "1 Artikel wiederhergestellt." : n.ToString(CultureInfo.InvariantCulture) + " Artikel wiederhergestellt.", true);
        }

        public async void OpenSelected()
        {
            try
            {
                Article a = VisibleAt(List.SelectedIndex);
                if (a == null) return;
                System.Threading.Tasks.Task<LoadedBody> task = main.App.Loader.GetAsync(a);
                pendingOpenId = a.Id;
                if (!task.IsCompleted) main.SetStatus("Artikel wird geladen … Escape bricht ab.", true);
                LoadedBody body = await task;
                // Nur öffnen, wenn der Benutzer inzwischen nichts anderes getan hat
                if (pendingOpenId != a.Id || main.CurrentPage != this || !main.Visible) return;
                pendingOpenId = null;
                if (!a.Read) main.App.Store.SetFlag(new string[] { a.Id }, "read", true);
                main.ShowContent(a, body);
            }
            catch (Exception ex)
            {
                pendingOpenId = null;
                Log.Error("Artikel öffnen: " + ex);
                main.SetStatus("Der Artikel konnte nicht geöffnet werden.", true);
            }
        }
    }

    // =====================================================================================
    // Ansicht 3: Artikelinhalt
    // =====================================================================================
    public sealed class ContentPage : UserControl, IPage
    {
        private readonly MainForm main;
        private WebBrowser browser;
        private TextBox plain;
        public Article Current;
        /// <summary>Zuletzt angezeigtes HTML (für Tests).</summary>
        public string LastHtml;

        public ContentPage(MainForm main)
        {
            this.main = main;
            Dock = DockStyle.Fill;
        }

        public string HelpText
        {
            get
            {
                return "Artikelansicht\r\n\r\n"
                    + "Escape: zurück zur Artikelliste\r\n"
                    + "Entf: Artikel löschen und zurück zur Liste\r\n"
                    + main.NextKeysText + ": nächster (älterer) Artikel\r\n"
                    + main.PrevKeysText + ": voriger (neuerer) Artikel\r\n"
                    + "Der Artikel wird wie eine Webseite gelesen (im Screenreader: Lesemodus).\r\n"
                    + "Der erste Link öffnet den Original-Beitrag im Standardbrowser.\r\n"
                    + "Links im Text öffnen sich ebenfalls im Standardbrowser.\r\n"
                    + "F1: diese Hilfe";
            }
        }

        public void FocusMain()
        {
            if (browser != null)
            {
                browser.Focus();
                try { if (browser.Document != null) browser.Document.Focus(); } catch (Exception) { }
            }
            else if (plain != null) plain.Focus();
        }

        private string pendingHtml;

        public void ShowArticle(Article a, LoadedBody body)
        {
            string title = Ui.OneLine(a.Title);
            if (title.Length == 0) title = "Kein Titel";
            if (browser != null && Current != null)
            {
                // Blättern: dasselbe Browser-Control behält den Fokus und lädt nur das neue Dokument.
                Current = a;
                LastHtml = PageBuilder.Build(title, a.Link, body);
                browser.AccessibleName = "Artikel: " + title;
                try
                {
                    if (browser.ReadyState == WebBrowserReadyState.Complete) browser.DocumentText = LastHtml;
                    else pendingHtml = LastHtml; // vorheriges Dokument lädt noch - danach einsetzen
                    return;
                }
                catch (Exception ex) { Log.Error("Dokument konnte nicht ersetzt werden: " + ex.Message); }
            }
            Unload();
            Current = a;
            LastHtml = PageBuilder.Build(title, a.Link, body);
            try
            {
                browser = new WebBrowser();
                browser.Dock = DockStyle.Fill;
                browser.AllowWebBrowserDrop = false;
                browser.ScriptErrorsSuppressed = true;
                browser.IsWebBrowserContextMenuEnabled = false;
                browser.AccessibleName = "Artikel: " + title;
                browser.Navigating += OnNavigating;
                browser.NewWindow += delegate(object s, System.ComponentModel.CancelEventArgs e) { e.Cancel = true; };
                browser.DocumentCompleted += delegate
                {
                    if (pendingHtml != null && browser != null)
                    {
                        string html = pendingHtml;
                        pendingHtml = null;
                        browser.DocumentText = html;
                        return;
                    }
                    if (main.CurrentPage == this) FocusMain();
                };
                Controls.Add(browser);
                browser.DocumentText = LastHtml;
            }
            catch (Exception ex)
            {
                // Ersatzanzeige als reiner Text, falls das Browser-Control nicht verfügbar ist
                Log.Error("Browser-Control nicht verfügbar: " + ex.Message);
                if (browser != null) { Controls.Remove(browser); try { browser.Dispose(); } catch (Exception) { } browser = null; }
                plain = new TextBox();
                plain.Multiline = true;
                plain.ReadOnly = true;
                plain.ScrollBars = ScrollBars.Vertical;
                plain.Dock = DockStyle.Fill;
                plain.AccessibleName = "Artikel: " + title;
                plain.Text = title + "\r\n\r\n" + System.Net.WebUtility.HtmlDecode(
                    System.Text.RegularExpressions.Regex.Replace(body.Html, "<[^>]*>", " "));
                Controls.Add(plain);
            }
        }

        private void OnNavigating(object sender, WebBrowserNavigatingEventArgs e)
        {
            // Die Seite selbst ist about:blank. Alles andere wird nie im Control geladen,
            // sondern - nur bei http/https - an den Standardbrowser übergeben.
            if (e.Url == null || e.Url.Scheme == "about") return;
            e.Cancel = true;
            if (!Ui.ExternalOpener(e.Url.ToString()))
                main.SetStatus("Diese Adresse wird aus Sicherheitsgründen nicht geöffnet.", true);
        }

        public void Unload()
        {
            Current = null;
            pendingHtml = null;
            if (browser != null)
            {
                Controls.Remove(browser);
                try { browser.Dispose(); } catch (Exception) { }
                browser = null;
            }
            if (plain != null)
            {
                Controls.Remove(plain);
                plain.Dispose();
                plain = null;
            }
        }
    }

    // =====================================================================================
    // Dialog: Feed anlegen / bearbeiten
    // =====================================================================================
    public sealed class FeedEditDialog : Form
    {
        public readonly TextBox IdBox = new TextBox();
        public readonly TextBox NameBox = new TextBox();
        public readonly TextBox UrlBox = new TextBox();
        private readonly Config cfg;
        private readonly bool isNew;

        public FeedEditDialog(Config cfg, string title, string id, string name, string url, bool isNew)
        {
            this.cfg = cfg;
            this.isNew = isNew;
            Text = title;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Font;
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(520, 10);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            TableLayoutPanel t = new TableLayoutPanel();
            t.Dock = DockStyle.Fill;
            t.AutoSize = true;
            t.ColumnCount = 1;
            t.Padding = new Padding(12);
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 500f));

            int tab = 0;
            AddField(t, "&ID (Buchstaben, Ziffern, Bindestrich; z. B. tagesschau):", IdBox, id, ref tab);
            IdBox.ReadOnly = !isNew;
            IdBox.AccessibleDescription = isNew
                ? "Eindeutige Kennung. Mit einem Punkt, zum Beispiel heise.security, wird der Feed dem Feed heise zugeordnet."
                : "Die Kennung kann nachträglich nicht geändert werden.";
            AddField(t, "&Name des Feeds:", NameBox, name, ref tab);
            AddField(t, "&Adresse des RSS-Feeds (http oder https):", UrlBox, url, ref tab);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.AutoSize = true;
            buttons.Dock = DockStyle.Fill;
            buttons.Margin = new Padding(0, 12, 0, 0);
            Button cancel = new Button();
            cancel.Text = "Abbrechen";
            cancel.AutoSize = true;
            cancel.DialogResult = DialogResult.Cancel;
            Button ok = new Button();
            ok.Text = "Speichern";
            ok.AutoSize = true;
            ok.Click += delegate { if (ValidateInput(true)) DialogResult = DialogResult.OK; };
            ok.TabIndex = tab++;
            cancel.TabIndex = tab++;
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            t.Controls.Add(buttons);
            Controls.Add(t);
            AcceptButton = ok;
            CancelButton = cancel;
            Shown += delegate { Activate(); if (isNew) IdBox.Focus(); else NameBox.Focus(); };
        }

        private static void AddField(TableLayoutPanel t, string label, TextBox box, string value, ref int tab)
        {
            Label l = new Label();
            l.Text = label;
            l.AutoSize = true;
            l.Margin = new Padding(0, 8, 0, 2);
            l.TabIndex = tab++;
            box.Text = value ?? "";
            box.Dock = DockStyle.Fill;
            box.TabIndex = tab++;
            box.AccessibleName = label.Replace("&", "").TrimEnd(':');
            t.Controls.Add(l);
            t.Controls.Add(box);
        }

        /// <summary>Prüft die Eingaben; liefert die Fehlermeldung oder null.</summary>
        public string Check(out Control field)
        {
            field = null;
            string id = IdBox.Text.Trim();
            if (isNew)
            {
                if (!Config.IsValidFeedId(id))
                {
                    field = IdBox;
                    return "Die ID darf nur Buchstaben, Ziffern, Bindestrich und Unterstrich enthalten, optional einen Punkt in der Mitte.";
                }
                if (cfg.Feeds.ContainsKey(id)) { field = IdBox; return "Diese ID ist bereits vergeben."; }
            }
            if (NameBox.Text.Trim().Length == 0) { field = NameBox; return "Bitte einen Namen eingeben."; }
            if (Urls.ParseHttp(UrlBox.Text) == null) { field = UrlBox; return "Bitte eine gültige Adresse eingeben, die mit http:// oder https:// beginnt."; }
            return null;
        }

        private bool ValidateInput(bool show)
        {
            Control field;
            string error = Check(out field);
            if (error == null) return true;
            if (show) Ui.Message(this, error, "Eingabe prüfen", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (field != null) field.Focus();
            return false;
        }
    }

    /// <summary>Einfache Auswahl eines Feeds (für die Menüpunkte Bearbeiten und Löschen).</summary>
    public sealed class FeedPickDialog : Form
    {
        private readonly ListBox list = new ListBox();
        private readonly List<string> ids = new List<string>();
        public string SelectedId;

        public FeedPickDialog(Config cfg, string title)
        {
            Text = title;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Font = SystemFonts.MessageBoxFont;
            ClientSize = new Size(420, 320);

            list.Dock = DockStyle.Fill;
            list.IntegralHeight = false;
            list.AccessibleName = title;
            list.TabIndex = 0;
            List<string> keys = new List<string>(cfg.Feeds.Keys);
            keys.Sort(delegate(string a, string b) { return string.Compare(cfg.Feeds[a].Name, cfg.Feeds[b].Name, StringComparison.CurrentCultureIgnoreCase); });
            foreach (string k in keys)
            {
                ids.Add(k);
                list.Items.Add(Ui.OneLine(cfg.Feeds[k].Name) + " (" + k + ")");
            }
            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.Dock = DockStyle.Bottom;
            buttons.AutoSize = true;
            buttons.Padding = new Padding(8);
            Button cancel = new Button();
            cancel.Text = "Abbrechen";
            cancel.AutoSize = true;
            cancel.DialogResult = DialogResult.Cancel;
            cancel.TabIndex = 2;
            Button ok = new Button();
            ok.Text = "OK";
            ok.AutoSize = true;
            ok.TabIndex = 1;
            ok.Click += delegate
            {
                if (list.SelectedIndex < 0) return;
                SelectedId = ids[list.SelectedIndex];
                DialogResult = DialogResult.OK;
            };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(ok);
            Controls.Add(list);
            Controls.Add(buttons);
            AcceptButton = ok;
            CancelButton = cancel;
            Shown += delegate { Activate(); list.Focus(); if (list.Items.Count > 0) list.SelectedIndex = 0; };
        }
    }

    // =====================================================================================
    // Hauptfenster mit Infobereich-Symbol
    // =====================================================================================
    public sealed class MainForm : Form, IMessageFilter
    {
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        private const int WM_HOTKEY = 0x0312;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int HotkeyId = 1;

        public readonly App App;
        public ViewMode Mode = ViewMode.Default;
        public readonly FeedPage Feeds;
        public readonly ArticlePage Articles;
        public readonly ContentPage Content;
        private readonly Panel host = new Panel();
        private readonly StatusStrip strip = new StatusStrip();
        private readonly ToolStripStatusLabel statusLabel = new ToolStripStatusLabel();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly Timer syncTimer = new Timer();
        private readonly Timer startTimer = new Timer();
        private ToolStripMenuItem debugItem;
        private Control current;
        private bool exiting;
        private bool firstLoadPending = true;
        private bool filterInstalled;
        private bool hotkeyOk;
        public string StatusText = "";

        public MainForm(App app)
        {
            App = app;
            Text = "Feedy";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(950, 560);
            MinimumSize = new Size(420, 300);
            TopMost = true;
            KeyPreview = false;
            Font = SystemFonts.MessageBoxFont;
            try { Icon = SystemIcons.Application; } catch (Exception) { }

            statusLabel.Spring = true;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.Text = "Bereit.";
            strip.Items.Add(statusLabel);
            strip.SizingGrip = true;
            strip.AccessibleName = "Statusleiste";
            strip.TabStop = false;

            host.Dock = DockStyle.Fill;
            Feeds = new FeedPage(this);
            Articles = new ArticlePage(this);
            Content = new ContentPage(this);
            Articles.Visible = false;
            Content.Visible = false;
            host.Controls.Add(Feeds);
            host.Controls.Add(Articles);
            host.Controls.Add(Content);
            Controls.Add(host);
            Controls.Add(strip);
            current = Feeds;

            LoadContentKeys();
            BuildMenu();
            ApiStore remote = app.Store as ApiStore;
            if (remote != null)
            {
                // Kommt aus dem Hintergrund-Thread: in den Oberflächen-Thread wechseln, melden, Liste angleichen
                remote.WriteFailed += delegate(string message)
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    try { BeginInvoke((MethodInvoker)delegate { SetStatus(message, true); if (Visible && current != Content) RebuildCurrent(); }); }
                    catch (Exception) { }
                };
            }
            try { tray.Icon = SystemIcons.Application; } catch (Exception) { }
            tray.Text = "Feedy RSS Reader";
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) OpenReader(ViewMode.Default); };

            syncTimer.Interval = Math.Max(1, app.Cfg.SyncMinutes) * 60000;
            syncTimer.Tick += delegate { StartSync(false); };
            startTimer.Interval = 150;
            startTimer.Tick += delegate { startTimer.Stop(); StartSync(false); };
        }

        /// <summary>Symbol im Infobereich anzeigen, Tastenkürzel registrieren, erste Synchronisierung starten.</summary>
        public void StartBackground()
        {
            IntPtr h = Handle; // Fensterhandle erzeugen, ohne das Fenster zu zeigen
            if (h == IntPtr.Zero) return;
            tray.Visible = true;
            syncTimer.Start();
            startTimer.Start();
            if (App.Cfg.LoadError != null)
                Ui.Message(this, App.Cfg.LoadError + "\r\n\r\nFeedy startet mit leeren Einstellungen.", "Feedy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (App.ApiConfigError != null)
                Ui.Message(this, App.ApiConfigError + "\r\n\r\nBitte Api_Url und Api_Key in config.json prüfen.", "Feedy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (InvalidKeyNote != null)
                Ui.Message(this, InvalidKeyNote + "\r\n\r\nFür diese Angabe gilt die Standardtaste.", "Feedy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (!hotkeyOk && Environment.OSVersion.Platform == PlatformID.Win32NT)
                SetStatus("Das Tastenkürzel zum Öffnen ist bereits von einem anderen Programm belegt.", false);
        }

        public Control CurrentPage { get { return current; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { hotkeyOk = RegisterHotKey(Handle, HotkeyId, (uint)App.Cfg.HotkeyModifier, (uint)App.Cfg.HotkeyKey); }
            catch (Exception) { hotkeyOk = false; }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { if (hotkeyOk) UnregisterHotKey(Handle, HotkeyId); } catch (Exception) { }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && (int)m.WParam == HotkeyId)
            {
                if (Visible && ContainsFocus) HideWindow(); else OpenReader(Mode);
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideWindow();
            }
            base.OnFormClosing(e);
        }

        // ---------------------------------------------------------------- Menü

        private void AddMenu(string text, EventHandler handler)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text);
            item.Click += handler;
            menu.Items.Add(item);
        }

        private void BuildMenu()
        {
            menu.AccessibleName = "Feedy-Menü";
            AddMenu("Feeds &lesen", delegate { OpenReader(ViewMode.Default); });
            AddMenu("Lese&liste lesen", delegate { OpenReader(ViewMode.Marked); });
            AddMenu("Im &Archiv lesen", delegate { OpenReader(ViewMode.Archived); });
            menu.Items.Add(new ToolStripSeparator());
            AddMenu("Feed &hinzufügen …", delegate { AddFeed(); });
            AddMenu("Feed &bearbeiten …", delegate { string id = PickFeed("Feed bearbeiten"); if (id != null) EditFeed(id); });
            AddMenu("Feed l&öschen …", delegate { string id = PickFeed("Feed löschen"); if (id != null) DeleteFeed(id); });
            menu.Items.Add(new ToolStripSeparator());
            AddMenu("Feeds jetzt akt&ualisieren", delegate { StartSync(true); });
            AddMenu("&Filter wechseln (alle, ungelesene, gelesene)", delegate { CycleFilter(); });
            menu.Items.Add(new ToolStripSeparator());
            AddMenu("OPML &importieren …", delegate { ImportOpml(); });
            AddMenu("OPML e&xportieren …", delegate { ExportOpml(); });
            AddMenu("&Konfiguration exportieren …", delegate { ExportConfig(); });
            AddMenu("Konfiguration i&mportieren …", delegate { ImportConfig(); });
            menu.Items.Add(new ToolStripSeparator());
            AddMenu("&Tastenkürzel anzeigen", delegate { ShowHelp(); });
            debugItem = new ToolStripMenuItem("&Debug-Protokoll");
            debugItem.CheckOnClick = true;
            debugItem.Checked = App.Cfg.Debug;
            debugItem.Click += delegate
            {
                App.Cfg.Debug = debugItem.Checked;
                Log.DebugEnabled = App.Cfg.Debug;
                App.Cfg.Save();
                SetStatus(App.Cfg.Debug ? "Debug-Protokoll eingeschaltet." : "Debug-Protokoll ausgeschaltet.", true);
            };
            menu.Items.Add(debugItem);
            AddMenu("Bee&nden", delegate { ExitApp(); });
        }

        public void ShowMenu()
        {
            menu.Show(this, new Point(16, 16));
            if (menu.Items.Count > 0) menu.Items[0].Select();
        }

        // ---------------------------------------------------------------- Navigation

        private void ShowPage(Control page)
        {
            // Reihenfolge ist für Screenreader wichtig: Erst die neue Ansicht zeigen und fokussieren,
            // dann die alte ausblenden. Sonst fällt der Fokus kurz auf das Fenster selbst zurück
            // und der Fenstertitel wird vorgelesen, bevor der eigentliche Eintrag kommt.
            Control old = current;
            current = page;
            if (old != page)
            {
                page.Visible = true;
                page.BringToFront();
            }
            SetContentFilter(page == Content);
            IPage p = page as IPage;
            if (p != null && Visible) p.FocusMain();
            if (old != null && old != page) old.Visible = false;
        }

        private void SetContentFilter(bool on)
        {
            if (on == filterInstalled) return;
            if (on) Application.AddMessageFilter(this); else Application.RemoveMessageFilter(this);
            filterInstalled = on;
        }

        public void OpenReader(ViewMode mode)
        {
            if (current == Articles) Articles.SaveFocus();
            Mode = mode;
            Feeds.Rebuild();
            ShowPage(Feeds);
            Content.Unload();
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            Feeds.FocusMain();
            RefreshIfChangedElsewhere();
        }

        public void HideWindow()
        {
            if (current == Content) { ShowPage(Articles); Content.Unload(); }
            Articles.SaveFocus();
            App.Cfg.Save();
            Hide();
        }

        public void OpenArticles(string feedId, string name)
        {
            Articles.Open(feedId, name);
            ShowPage(Articles);
        }

        public void BackToFeeds()
        {
            Articles.SaveFocus();
            Feeds.Rebuild();
            ShowPage(Feeds);
        }

        public void ShowContent(Article a, LoadedBody body)
        {
            Content.ShowArticle(a, body);
            Text = Ui.OneLine(a.Title) + " – Feedy";
            ShowPage(Content);
            SetStatus(body.Note ?? "Escape: zurück. Entf: Artikel löschen.", false);
            if (App.Cfg.Prefetch)
            {
                Article following = Articles.Neighbor(a.Id, 1);
                if (following != null) App.Loader.GetAsync(following);
            }
        }

        public void CloseContent(bool delete)
        {
            Article a = Content.Current;
            if (a == null) return;
            navToken++;
            if (delete)
            {
                int n = App.Store.Delete(new string[] { a.Id });
                if (n < 0) { SetStatus("Löschen nicht möglich: " + App.BackendName + " ist nicht erreichbar.", true); return; }
                App.Loader.Forget(a.Id);
                SetStatus("Artikel gelöscht. Strg+Z macht das rückgängig.", false);
            }
            // Erst Liste aufbauen und fokussieren, dann das Browser-Control entsorgen (siehe ShowPage).
            Articles.RebuildAfterContent(a.Id);
            ShowPage(Articles);
            Content.Unload();
        }

        private int navToken;

        /// <summary>In der Inhaltsansicht direkt zum nächsten (+1, älteren) oder vorigen (-1, neueren) Artikel wechseln.</summary>
        public async void NavigateContent(int delta)
        {
            try
            {
                Article cur = Content.Current;
                if (cur == null || current != Content) return;
                Article next = Articles.Neighbor(cur.Id, delta);
                if (next == null)
                {
                    SetStatus(delta > 0 ? "Das ist der letzte Artikel der Liste." : "Das ist der erste Artikel der Liste.", true);
                    return;
                }
                int token = ++navToken;
                System.Threading.Tasks.Task<LoadedBody> task = App.Loader.GetAsync(next);
                if (!task.IsCompleted) SetStatus("Artikel wird geladen …", true);
                LoadedBody body = await task;
                if (token != navToken || current != Content || !Visible || IsDisposed) return;
                if (!next.Read) App.Store.SetFlag(new string[] { next.Id }, "read", true);
                Articles.SetCurrent(next.Id);
                ShowContent(next, body);
            }
            catch (Exception ex)
            {
                Log.Error("NavigateContent: " + ex);
                SetStatus("Der Artikel konnte nicht geöffnet werden.", true);
            }
        }

        /// <summary>Tasten in der Artikelansicht abfangen (das Browser-Control reicht sie sonst nicht weiter).</summary>
        public bool PreFilterMessage(ref Message m)
        {
            if ((m.Msg != WM_KEYDOWN && m.Msg != WM_SYSKEYDOWN) || current != Content || ActiveForm != this) return false;
            Keys key = (Keys)((int)m.WParam & 0xFFFF) | ModifierKeys;
            return HandleContentKey(key);
        }

        private List<int> nextKeys, prevKeys;

        /// <summary>Tasten für nächster/voriger Artikel aus der Konfiguration lesen (ungültige Angaben -> Standard).</summary>
        public void LoadContentKeys()
        {
            List<string> invalid = new List<string>();
            nextKeys = KeySpec.Parse(App.Cfg.KeyNextArticle, invalid);
            prevKeys = KeySpec.Parse(App.Cfg.KeyPrevArticle, invalid);
            if (nextKeys.Count == 0) nextKeys = KeySpec.Parse(Config.DefaultKeyNext, null);
            if (prevKeys.Count == 0) prevKeys = KeySpec.Parse(Config.DefaultKeyPrev, null);
            if (invalid.Count > 0)
            {
                InvalidKeyNote = "Unbekannte Tastenangabe in config.json: " + string.Join(", ", invalid.ToArray()) + ".";
                Log.Error(InvalidKeyNote);
            }
        }

        public string InvalidKeyNote;
        public string NextKeysText { get { return KeySpec.Describe(nextKeys); } }
        public string PrevKeysText { get { return KeySpec.Describe(prevKeys); } }

        public bool HandleContentKey(Keys key)
        {
            int code = (int)key;
            if (nextKeys.Contains(code)) { BeginInvoke((MethodInvoker)delegate { NavigateContent(1); }); return true; }
            if (prevKeys.Contains(code)) { BeginInvoke((MethodInvoker)delegate { NavigateContent(-1); }); return true; }
            switch (key)
            {
                case Keys.Escape: BeginInvoke((MethodInvoker)delegate { CloseContent(false); }); return true;
                case Keys.Delete: BeginInvoke((MethodInvoker)delegate { CloseContent(true); }); return true;
                case Keys.F1: BeginInvoke((MethodInvoker)delegate { ShowHelp(); }); return true;
                case Keys.F5: return true; // Neuladen würde die Seite leeren
            }
            return false;
        }

        // ---------------------------------------------------------------- Status, Filter, Hilfe

        public string FilterSuffix()
        {
            switch (App.Cfg.ReadFilter)
            {
                case ReadFilter.Unread: return ", nur ungelesene";
                case ReadFilter.Read: return ", nur gelesene";
                default: return "";
            }
        }

        public void SetStatus(string text, bool speak)
        {
            StatusText = text ?? "";
            statusLabel.Text = StatusText;
            try
            {
                string t = "Feedy: " + StatusText;
                tray.Text = t.Length > 63 ? t.Substring(0, 62) + "…" : t;
            }
            catch (Exception) { }
            if (speak && Visible)
            {
                Control src = ActiveControl ?? this;
                App.Announcer.Enabled = App.Cfg.Announce;
                App.Announcer.Say(src, StatusText);
            }
        }

        public void CycleFilter()
        {
            ReadFilter f = App.Cfg.ReadFilter;
            f = f == ReadFilter.All ? ReadFilter.Unread : (f == ReadFilter.Unread ? ReadFilter.Read : ReadFilter.All);
            App.Cfg.ReadFilter = f;
            App.Cfg.Save();
            string name = f == ReadFilter.Unread ? "nur ungelesene Artikel" : (f == ReadFilter.Read ? "nur gelesene Artikel" : "alle Artikel");
            if (current == Articles)
            {
                Articles.Rebuild(Articles.CurrentId, Articles.List.SelectedIndex, false);
                SetStatus("Filter: " + name + ". " + Articles.VisibleCount.ToString(CultureInfo.InvariantCulture) + " Artikel.", true);
            }
            else
            {
                if (current == Feeds) Feeds.Rebuild();
                SetStatus("Filter: " + name + ".", true);
            }
        }

        public void ShowHelp()
        {
            IPage p = current as IPage;
            string text = (p != null ? p.HelpText : "")
                + "\r\n\r\nÜberall: Die Statusleiste nennt die letzte Rückmeldung (in NVDA: NVDA+Ende)."
                + "\r\nGlobales Tastenkürzel zum Öffnen und Schließen: " + HotkeyText() + ".";
            Ui.Message(this, text, "Feedy – Tastenkürzel", MessageBoxButtons.OK, MessageBoxIcon.Information);
            if (p != null && Visible) p.FocusMain();
        }

        private string HotkeyText()
        {
            int m = App.Cfg.HotkeyModifier;
            StringBuilder sb = new StringBuilder();
            if ((m & 2) != 0) sb.Append("Strg+");
            if ((m & 1) != 0) sb.Append("Alt+");
            if ((m & 4) != 0) sb.Append("Umschalt+");
            if ((m & 8) != 0) sb.Append("Windows+");
            sb.Append(((Keys)App.Cfg.HotkeyKey).ToString());
            return sb.ToString();
        }

        private void RebuildCurrent()
        {
            if (current == Feeds) Feeds.Rebuild();
            else if (current == Articles) Articles.Rebuild(Articles.CurrentId, Articles.List.SelectedIndex, false);
        }

        // ---------------------------------------------------------------- Synchronisierung

        public async void StartSync(bool manual)
        {
            try
            {
                if (App.Sync.IsRunning)
                {
                    if (manual) SetStatus("Die Synchronisierung läuft bereits.", true);
                    return;
                }
                if (manual) App.ResetBackoff();
                SetStatus("Feeds werden aktualisiert …", manual);
                SyncResult r = await App.Sync.RunAsync(manual);
                if (IsDisposed) return;
                string msg = r.Summary();
                if (r.RedisDown && App.BackendError != null) msg += " Ursache: " + App.BackendError;
                bool first = firstLoadPending && App.Store.Loaded;
                if (first) firstLoadPending = false;
                bool rebuild = manual || first;
                if (!rebuild && r.NewArticles > 0 && current != Content) msg += " F5 zeigt sie in der Liste.";
                // Automatische Läufe bleiben still, damit sie beim Lesen nicht stören.
                SetStatus(msg, manual || (first && Visible));
                if (Visible && rebuild) RebuildCurrent();
            }
            catch (Exception ex)
            {
                Log.Error("StartSync: " + ex);
                SetStatus("Bei der Aktualisierung ist ein Fehler aufgetreten.", manual);
            }
        }

        /// <summary>Beim Öffnen prüfen, ob ein anderes Gerät Daten geändert hat (ein kleiner Redis-Rundlauf im Hintergrund).</summary>
        private async void RefreshIfChangedElsewhere()
        {
            try
            {
                if (!App.Store.Loaded || App.Sync.IsRunning) return;
                int gen = App.Store.Generation;
                await App.Sync.EnsureStoreAsync(false);
                if (IsDisposed || !Visible) return;
                if (App.Store.Generation != gen) RebuildCurrent();
            }
            catch (Exception ex) { Log.Error("RefreshIfChangedElsewhere: " + ex); }
        }

        // ---------------------------------------------------------------- Feed-Verwaltung

        private string PickFeed(string title)
        {
            if (App.Cfg.Feeds.Count == 0)
            {
                Ui.Message(this, "Es sind noch keine Feeds eingerichtet.", "Feedy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }
            using (FeedPickDialog d = new FeedPickDialog(App.Cfg, title))
            {
                return d.ShowDialog(Visible ? this : null) == DialogResult.OK ? d.SelectedId : null;
            }
        }

        public void AddFeed()
        {
            using (FeedEditDialog d = new FeedEditDialog(App.Cfg, "Feed hinzufügen", App.Cfg.NextFreeFeedId(), "", "", true))
            {
                if (d.ShowDialog(Visible ? this : null) != DialogResult.OK) return;
                if (!SaveFeed(d.IdBox.Text.Trim(), d.NameBox.Text.Trim(), d.UrlBox.Text.Trim(), true)) return;
            }
            App.Cfg.Save();
            if (current == Feeds) Feeds.Rebuild();
            StartSync(true);
        }

        /// <summary>Speichert einen Feed lokal oder, im API-Betrieb, auf dem Server.</summary>
        public bool SaveFeed(string id, string name, string url, bool isNew)
        {
            if (App.Api != null)
            {
                ApiStore st = App.Store as ApiStore;
                bool notify;
                if (st == null || !st.Notify.TryGetValue(id, out notify)) notify = false;
                if (!App.Api.SaveFeed(id, name, url, notify, isNew))
                {
                    SetStatus("Der Feed konnte nicht gespeichert werden. " + (App.BackendError ?? "Der Server hat die Angaben abgelehnt."), true);
                    return false;
                }
            }
            App.Cfg.Feeds[id] = new FeedDef(name, url);
            return true;
        }

        public void EditFeed(string id)
        {
            FeedDef f;
            if (!App.Cfg.Feeds.TryGetValue(id, out f)) return;
            using (FeedEditDialog d = new FeedEditDialog(App.Cfg, "Feed bearbeiten", id, f.Name, f.Url, false))
            {
                if (d.ShowDialog(Visible ? this : null) != DialogResult.OK) return;
                if (!SaveFeed(id, d.NameBox.Text.Trim(), d.UrlBox.Text.Trim(), false)) return;
            }
            App.Cfg.Save();
            if (current == Feeds) Feeds.Rebuild();
            SetStatus("Feed gespeichert.", true);
        }

        public void DeleteFeed(string id)
        {
            FeedDef f;
            if (!App.Cfg.Feeds.TryGetValue(id, out f)) return;
            string baseId = Config.BaseOf(id);
            bool shared = false;
            foreach (string k in App.Cfg.Feeds.Keys) if (k != id && Config.BaseOf(k) == baseId) shared = true;
            DialogResult r;
            if (shared)
            {
                r = Ui.Message(this, "Feed \"" + f.Name + "\" entfernen?\r\n\r\nDie gespeicherten Artikel bleiben erhalten, weil ein weiterer Feed dieselbe Basis-ID nutzt.",
                    "Feed löschen", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
                if (r != DialogResult.OK) return;
                r = DialogResult.No;
            }
            else
            {
                r = Ui.Message(this, "Feed \"" + f.Name + "\" entfernen.\r\n\r\nSollen auch die gespeicherten Artikel dieses Feeds gelöscht werden?\r\n\r\nJa: Feed und Artikel löschen\r\nNein: nur den Feed entfernen, Artikel behalten\r\nAbbrechen: nichts ändern",
                    "Feed löschen", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (r == DialogResult.Cancel) return;
            }
            string msg = "Feed entfernt.";
            if (App.Api != null)
            {
                if (!App.Api.DeleteFeed(id, r == DialogResult.Yes))
                {
                    SetStatus("Der Feed konnte nicht gelöscht werden. " + (App.BackendError ?? ""), true);
                    return;
                }
                if (r == DialogResult.Yes) msg = "Feed und gespeicherte Artikel gelöscht.";
                App.Store.Reload();
            }
            else if (r == DialogResult.Yes)
            {
                if (App.Store.PurgeFeed(baseId)) msg = "Feed und gespeicherte Artikel gelöscht.";
                else msg = "Feed entfernt. Die Artikel konnten nicht gelöscht werden, weil " + App.BackendName + " nicht erreichbar ist.";
            }
            App.Cfg.Feeds.Remove(id);
            App.Cfg.Save();
            if (current == Feeds) Feeds.Rebuild();
            SetStatus(msg, true);
        }

        private void ImportOpml()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "OPML-Datei importieren";
                d.Filter = "OPML-Dateien (*.opml;*.xml)|*.opml;*.xml|Alle Dateien (*.*)|*.*";
                if (d.ShowDialog(Visible ? this : null) != DialogResult.OK) return;
                try
                {
                    OpmlImportResult r;
                    if (App.Api != null)
                    {
                        ApiResult ar = App.Api.Post("/opml", System.IO.File.ReadAllText(d.FileName, Encoding.UTF8));
                        if (!ar.Ok || ar.Json == null) throw new InvalidOperationException(App.BackendError ?? "Der Server hat die Datei abgelehnt.");
                        r = new OpmlImportResult();
                        r.Added = (int)Json.Long(ar.Json, "added", 0);
                        r.SkippedExisting = (int)Json.Long(ar.Json, "existing", 0);
                        r.SkippedInvalid = (int)Json.Long(ar.Json, "invalid", 0);
                        App.Store.Reload();
                    }
                    else r = Opml.Import(App.Cfg, d.FileName);
                    App.Cfg.Save();
                    if (current == Feeds) Feeds.Rebuild();
                    Ui.Message(this, r.Added + " Feeds hinzugefügt, " + r.SkippedExisting + " bereits vorhanden, " + r.SkippedInvalid + " mit ungültiger Adresse übersprungen.",
                        "OPML-Import", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    if (r.Added > 0) StartSync(true);
                }
                catch (Exception ex)
                {
                    Ui.Message(this, "Die Datei konnte nicht gelesen werden: " + ex.Message, "OPML-Import", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void ExportOpml()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Title = "Feeds als OPML exportieren";
                d.Filter = "OPML-Dateien (*.opml)|*.opml";
                d.FileName = "feedy-feeds.opml";
                if (d.ShowDialog(Visible ? this : null) != DialogResult.OK) return;
                try
                {
                    Opml.Export(App.Cfg, d.FileName);
                    SetStatus(App.Cfg.Feeds.Count + " Feeds exportiert.", true);
                }
                catch (Exception ex)
                {
                    Ui.Message(this, "Die Datei konnte nicht geschrieben werden: " + ex.Message, "OPML-Export", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        /// <summary>Schreibt Feeds und Einstellungen ohne Passwort und ohne API-Schlüssel in eine Datei.</summary>
        public void ExportConfigTo(string path)
        {
            System.IO.File.WriteAllText(path, App.Cfg.ExportJson(), new UTF8Encoding(false));
        }

        /// <summary>Übernimmt die Feeds einer Konfigurationsdatei; liefert die Meldung für den Benutzer.</summary>
        public string ImportConfigFrom(string path)
        {
            string text = System.IO.File.ReadAllText(path, Encoding.UTF8);
            int added, existing, invalid;
            if (App.Api != null)
            {
                ApiResult ar = App.Api.Post("/config", text);
                if (!ar.Ok || ar.Json == null) throw new InvalidOperationException(App.BackendError ?? "Der Server hat die Datei abgelehnt.");
                added = (int)Json.Long(ar.Json, "added", 0); existing = (int)Json.Long(ar.Json, "existing", 0); invalid = (int)Json.Long(ar.Json, "invalid", 0);
                App.Store.Reload();
            }
            else
            {
                int[] r = App.Cfg.ImportFeeds(text);
                added = r[0]; existing = r[1]; invalid = r[2];
            }
            App.Cfg.Save();
            if (current == Feeds) Feeds.Rebuild();
            return added + " Feeds hinzugefügt, " + existing + " bereits vorhanden, " + invalid + " ungültig. Zugangsdaten aus der Datei wurden nicht übernommen.";
        }

        private void ExportConfig()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Title = "Konfiguration exportieren (ohne Passwort und API-Schlüssel)";
                d.Filter = "JSON-Dateien (*.json)|*.json";
                d.FileName = "feedy-config.json";
                if (d.ShowDialog(Visible ? this : null) != DialogResult.OK) return;
                try { ExportConfigTo(d.FileName); SetStatus("Konfiguration exportiert, ohne Passwort und API-Schlüssel.", true); }
                catch (Exception ex) { Ui.Message(this, "Die Datei konnte nicht geschrieben werden: " + ex.Message, "Konfiguration exportieren", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        private void ImportConfig()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Konfiguration importieren";
                d.Filter = "JSON-Dateien (*.json)|*.json|Alle Dateien (*.*)|*.*";
                if (d.ShowDialog(Visible ? this : null) != DialogResult.OK) return;
                try
                {
                    string msg = ImportConfigFrom(d.FileName);
                    Ui.Message(this, msg, "Konfiguration importieren", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    StartSync(true);
                }
                catch (Exception ex)
                {
                    Ui.Message(this, "Die Datei konnte nicht übernommen werden: " + ex.Message, "Konfiguration importieren", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        public void ExitApp()
        {
            exiting = true;
            try { Articles.SaveFocus(); App.Cfg.Save(); } catch (Exception) { }
            syncTimer.Stop();
            SetContentFilter(false);
            tray.Visible = false;
            tray.Dispose();
            App.Dispose();
            Application.Exit();
        }
    }
}
