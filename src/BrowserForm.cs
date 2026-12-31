using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PrivacyBrowser
{
    class Tab
    {
        public WebView2 View;
        public string Title = "New tab";
        public Image Icon;
        public bool Loading;
        public string UpgradedFrom;   // original http:// address while trying https://
        public string UpgradeTo;      // the https:// address tried for it
        public string Level;          // tracking prevention of this tab's private session: strict | normal | off
        public bool Allow3p;          // third-party cookies allowed in this tab's session
        public string ExtOff = "";    // extensions switched off for this tab's site (lock icon), e.g. "ddkj...,jbkf..."; "" = none
        public string Session { get { return Level + Program.ExtOffSuffix(ExtOff, "+x") + (Allow3p ? "+3p" : ""); } }

        // Puts the tab in the session a site belongs in.
        public void SetSessionFor(string host)
        {
            Level = Program.TrackingFor(host);
            Allow3p = Program.Allow3pFor(host);
            ExtOff = Program.ExtOffFor(host);
        }
        public bool IsSettings;       // showing the browser's own Settings page (or Manage extensions)
        public bool IsExtensionsPage; // showing Manage extensions
        public bool Translated;       // page shown translated (address bar icon or right-click)
        public string PageLang;       // the page's language, when known
        public int TranslateRun;      // changes when a translation must stop
        public bool DpiWatch;
        // Engine session of this tab. Normal mode: every session is a normal one (extensions work there);
        // private mode: InPrivate (memory only), except sites allowed third-party cookies.
        public string ProfileName { get { return (Allow3p ? "pb3p-" : "pb-") + Level + Program.ExtOffSuffix(ExtOff, "-x"); } }
        public string BaseProfileName { get { return (Allow3p ? "pb3p-" : "pb-") + Level; } }
        public bool InPrivate { get { return Program.PrivateMode && !Allow3p; } }         // showing an AutoDPI site: its helper servers are noted (see WatchDpi)
        public string ScriptText, ScriptId;   // fingerprinting script registered in this tab's view
        public Task ScriptTask;
        // Every site this tab loaded (pages and frames), e.g. "https://mail.google.com".
        public readonly HashSet<string> Origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public CoreWebView2 Core
        {
            get { return View.IsDisposed ? null : View.CoreWebView2; }
        }
    }

    class BrowserForm : Form
    {
        public readonly List<Tab> Tabs = new List<Tab>();
        public Tab Active;
        public Palette P;
        public readonly float S;

        readonly string startUrl;
        readonly TabStrip strip;
        readonly Panel toolbar, content;
        readonly GlyphButton btnBack, btnFwd, btnReload, btnExt, btnDpi, btnSpy, btnFire, btnMenu;
        System.Threading.CancellationTokenSource dpiTest;   // AutoDPI test running in this window
        bool dpiOn;          // AutoDPI is on for the current site
        int dpiDone = -1;    // settings tried so far while testing; -1 = not testing
        Font pillFont;
        readonly AddressBox address;
        readonly ContextMenuStrip menu;
        readonly ToolTip tips = new ToolTip { OwnerDraw = true };
        float T = 1f, appliedPt;   // interface text size: T = 1 at 10 pt
        ToolStripMenuItem miZoomReset;
        bool fullscreen;
        readonly System.Windows.Forms.Timer menuWatch = new System.Windows.Forms.Timer { Interval = 50 };
        int menuClosedAt = -10000;
        SiteInfoForm siteInfo;
        int siteInfoClosedAt = -10000;
        readonly Dictionary<string, List<Action<bool>>> pendingAsks = new Dictionary<string, List<Action<bool>>>();
        FormWindowState savedState;

        public BrowserForm(string url)
        {
            startUrl = url;
            using (var g = CreateGraphics()) S = g.DpiX / 96f;

            Text = "Privacy Browser";
            Size = new Size(D(1200), D(800));
            MinimumSize = new Size(D(420), D(300));
            StartPosition = FormStartPosition.CenterScreen;
            WindowState = FormWindowState.Maximized;   // always start maximized
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            content = new Panel { Dock = DockStyle.Fill };
            toolbar = new Panel { Dock = DockStyle.Top, Height = D(40) };
            strip = new TabStrip(this) { Dock = DockStyle.Top, Height = D(40) };
            Controls.Add(content);
            Controls.Add(toolbar);
            Controls.Add(strip);

            btnBack = AddButton(Glyph.Back, "Back (Alt+Left)", () => Page?.GoBack());
            btnFwd = AddButton(Glyph.Forward, "Forward (Alt+Right)", () => Page?.GoForward());
            btnReload = AddButton(Glyph.Refresh, "Reload (F5)", ReloadOrStop);
            btnExt = AddButton(Glyph.Puzzle, "Extensions", ShowExtensions);
            btnDpi = AddButton("", "AutoDPI", OnDpiClick);
            btnDpi.CustomIcon = DrawVpnPill;
            btnSpy = AddButton("", Program.PrivateMode ? "Private mode is on (extensions off). Click to restart in normal mode"
                                                       : "Restart in private mode (memory only, extensions off)", () => Program.Restart(!Program.PrivateMode));
            btnSpy.CustomIcon = DrawSpy;
            btnExt.Visible = !Program.PrivateMode;   // extensions only run in normal mode
            btnFire = AddButton("", "Clear everything and restart", () => Program.Restart(Program.PrivateMode));
            btnFire.CustomIcon = (g, r) => Ui.DrawFire(g, r, S * T);
            btnMenu = AddButton(Glyph.More, "Settings and more", ShowMenu);

            address = new AddressBox(this);
            toolbar.Controls.Add(address);
            address.Box.KeyDown += Address_KeyDown;

            menu = BuildMenu();
            menu.Opened += (s, e) => menuWatch.Start();
            menu.Closed += (s, e) => { menuWatch.Stop(); menuClosedAt = Environment.TickCount; };
            menuWatch.Tick += (s, e) => CloseMenuOnOutsideClick();
            Resize += (s, e) => strip.Invalidate();
            tips.Popup += (s, e) => e.ToolTipSize = TextRenderer.MeasureText(tips.GetToolTip(e.AssociatedControl), Font) + new Size(D(16), D(10));
            tips.Draw += DrawTip;
            ApplySettings();
            toolbar.Resize += (s, e) => LayoutToolbar();
            LayoutToolbar();
            // Extension changes (added, removed, switched, shown in toolbar) redraw this window's buttons and pages.
            Action changed = () => { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)RefreshExtensionButtons); };
            Extensions.Changed += changed;
            FormClosed += (s, e) => Extensions.Changed -= changed;
            if (!Program.PrivateMode) Extensions.Preload();
            RefreshExtensionButtons();   // final toolbar layout from the first moment
        }

        // Screen pixels for a size designed at 100% display scaling and 10 pt text.
        public int D(int v) { return (int)Math.Round(v * S * T); }

        public void SetTip(Control c, string text) { tips.SetToolTip(c, text); }

        // Tooltips in the interface font and theme.
        void DrawTip(object sender, DrawToolTipEventArgs e)
        {
            e.Graphics.Clear(P.Menu);
            using (var pen = new Pen(P.Border)) e.Graphics.DrawRectangle(pen, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
            TextRenderer.DrawText(e.Graphics, e.ToolTipText, Font, e.Bounds, P.Text, Ui.Center);
        }

        // Interface text size: fonts, bar heights and buttons all follow it.
        void ApplyTextSize()
        {
            float pt = Program.Settings.TextPt;
            if (pt == appliedPt) return;
            appliedPt = pt;
            T = pt / 10f;
            Font = Ui.UiFont(pt);
            menu.Font = Font;
            Ui.ScaleGlyphs(T);
            strip.Height = D(40);
            toolbar.Height = D(40);
            foreach (Control c in toolbar.Controls)
                if (c is GlyphButton) c.Size = new Size(D(36), D(32));
            btnDpi.Width = D(60);
            btnSpy.Width = Program.PrivateMode ? D(104) : D(36);
            pillFont = Ui.UiFont(pt * 0.85f, FontStyle.Bold);
            LayoutToolbar();
        }

        // The engine of the active tab (null while it is starting).
        CoreWebView2 Page { get { return Active?.Core; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            var _ = AddTabAsync(startUrl);
        }

        // ---------- Toolbar ----------

        GlyphButton AddButton(string glyph, string tip, Action onClick)
        {
            var b = new GlyphButton(this, glyph) { Size = new Size(D(36), D(32)), AccessibleName = tip };
            b.Click += (s, e) => onClick();
            tips.SetToolTip(b, tip);
            toolbar.Controls.Add(b);
            return b;
        }

        void LayoutToolbar()
        {
            int y = (toolbar.Height - btnBack.Height) / 2, x = D(6);
            foreach (var b in new[] { btnBack, btnFwd, btnReload })
            {
                b.Location = new Point(x, y);
                x += b.Width + D(2);
            }
            btnMenu.Location = new Point(toolbar.Width - btnMenu.Width - D(6), y);
            btnFire.Location = new Point(btnMenu.Left - btnFire.Width - D(2), y);
            btnSpy.Location = new Point(btnFire.Left - btnSpy.Width - D(2), y);
            btnDpi.Location = new Point(btnSpy.Left - btnDpi.Width - D(2), y);
            btnExt.Location = new Point(btnDpi.Left - btnExt.Width - D(2), y);
            int right = btnExt.Visible ? btnExt.Left : btnDpi.Left;
            for (int k = pinnedButtons.Count - 1; k >= 0; k--)
            {
                pinnedButtons[k].Size = btnExt.Size;
                pinnedButtons[k].Location = new Point(right - pinnedButtons[k].Width - D(2), y);
                right = pinnedButtons[k].Left;
            }
            int ah = D(30), ax = x + D(6);
            address.Bounds = new Rectangle(ax, (toolbar.Height - ah) / 2, Math.Max(D(60), right - D(8) - ax), ah);
            address.Invalidate();
        }

        void Address_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                string url = ToUrl(address.Box.Text);
                if (url != null && Page != null)
                {
                    Navigate(url);
                    FocusPage();
                }
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                FocusPage();
                UpdateAddress(true);
            }
        }

        static readonly Regex HasScheme = new Regex(@"^(https?|file|ftp)://|^about:", RegexOptions.IgnoreCase);
        static readonly Regex LocalHost = new Regex(@"^(localhost|127\.0\.0\.1|\[::1\])(:\d+)?(/.*)?$", RegexOptions.IgnoreCase);

        // Typed text -> web address, or a search on the chosen engine.
        public static string ToUrl(string input)
        {
            input = (input ?? "").Trim();
            if (input.Length == 0) return null;
            if (HasScheme.IsMatch(input)) return input;
            bool noSpace = input.IndexOf(' ') < 0;
            if (noSpace && LocalHost.IsMatch(input)) return "http://" + input;
            Uri u;
            if (noSpace && input.Contains(".") &&
                Uri.TryCreate("https://" + input, UriKind.Absolute, out u) &&
                u.Host.Contains(".") && !u.Host.EndsWith("."))
                return "https://" + input;
            return Program.Settings.SearchUrl(input);
        }

        void Navigate(string url)
        {
            SafeNavigate(Page, url);
        }

        void ReloadOrStop()
        {
            if (Active != null && Active.Loading) Page?.Stop(); else Page?.Reload();
        }

        public void FocusPage()
        {
            if (Active != null && !Active.View.IsDisposed) Active.View.Focus();
        }

        void FocusAddress()
        {
            address.Box.Focus();
            address.Box.SelectAll();
        }

        public void UpdateAddress(bool force)
        {
            if (!force && address.Box.Focused) return;
            string src = Page?.Source ?? "";
            address.Box.Text = src == "about:blank" ? "" : src;
            address.Secure = src.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            address.Invalidate();
            UpdateDpiButton();
            UpdateTranslateIcon();
            UpdateStoreButton();
            UpdateExtIcon();
        }

        void UpdateNav()
        {
            var c = Page;
            btnBack.Enabled = c != null && c.CanGoBack;
            btnFwd.Enabled = c != null && c.CanGoForward;
            bool loading = Active != null && Active.Loading;
            btnReload.Text = loading ? Glyph.Stop : Glyph.Refresh;
            tips.SetToolTip(btnReload, loading ? "Stop" : "Reload (F5)");
        }

        void UpdateTitle()
        {
            Text = Active == null ? "Privacy Browser" : Active.Title + " - Privacy Browser";
        }

        // ---------- Tabs ----------

        public void NewTab()
        {
            var _ = AddTabAsync(null);
        }

        // sameAs: a pop-up shares its opener's session.
        public async Task<Tab> AddTabAsync(string url, bool navigate = true, Tab sameAs = null)
        {
            string target = url ?? Program.Settings.HomeUrl;
            var tab = new Tab { View = NewView(true) };
            if (sameAs != null) { tab.Level = sameAs.Level; tab.Allow3p = sameAs.Allow3p; tab.ExtOff = sameAs.ExtOff; }
            else tab.SetSessionFor(HostOf(target));
            Tabs.Add(tab);
            SelectTab(tab);
            if (!await InitView(tab)) return null;
            if (navigate) SafeNavigate(tab.Core, target);
            if (tab == Active)
            {
                UpdateAddress(false);
                UpdateNav();
                if (navigate && url == null) FocusAddress(); else if (navigate) FocusPage();
            }
            return tab;
        }

        WebView2 NewView(bool visible)
        {
            var wv = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = P.Content, Visible = visible,
                                    ZoomFactor = Program.Settings.ZoomFactor };
            content.Controls.Add(wv);
            _ = wv.Handle;   // make sure the control exists before the engine attaches
            return wv;
        }

        // Starts the engine for the tab's view in the private session of its tracking level.
        async Task<bool> InitView(Tab tab)
        {
            var wv = tab.View;
            try
            {
                var env = await Program.GetEnvironment();
                var opts = env.CreateCoreWebView2ControllerOptions();
                // Private (InPrivate) sessions keep everything in memory and always block third-party cookies.
                // Sites allowed third-party cookies need a normal session: it lives in the temporary
                // Data folder and is wiped when its last tab closes and on exit.
                opts.IsInPrivateModeEnabled = tab.InPrivate;
                opts.ProfileName = tab.ProfileName;   // one session per setting
                if (!Program.PrivateMode && tab.ExtOff != "") Extensions.Prepare(tab.ProfileName, tab.BaseProfileName);
                await wv.EnsureCoreWebView2Async(env, opts);
            }
            catch (Exception ex)
            {
                if (!wv.IsDisposed && !IsDisposed)
                    MessageBox.Show(this, "The browser engine (Microsoft Edge WebView2 Runtime) could not start.\n\n" + ex.Message,
                        "Privacy Browser", MessageBoxButtons.OK, MessageBoxIcon.Error);
                if (!IsDisposed) CloseTab(tab);
                return false;
            }
            if (wv.IsDisposed || tab.View != wv || !Tabs.Contains(tab)) return false;

            var core = wv.CoreWebView2;
            Program.NoteBrowserPid((int)core.BrowserProcessId);
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            ApplyProfile(core, tab.Level);
            if (!Program.PrivateMode) await Extensions.Load(core.Profile, tab.ProfileName, tab.ExtOff.Split(','));   // before the first page loads
            if (wv.IsDisposed || tab.View != wv) return false;
            tab.ScriptText = tab.ScriptId = null;
            await RefreshScript(tab);   // must be in place before the first page loads
            if (!Program.PrivateMode) try { await core.AddScriptToExecuteOnDocumentCreatedAsync(ExtShim.Core); } catch { }   // extension pages opened in a tab
            if (wv.IsDisposed || tab.View != wv) return false;

            core.DocumentTitleChanged += (s, e) =>
            {
                tab.Title = string.IsNullOrEmpty(core.DocumentTitle) ? "New tab" : core.DocumentTitle;
                strip.Invalidate();
                if (tab == Active) UpdateTitle();
            };
            core.SourceChanged += (s, e) => { if (tab == Active) UpdateAddress(false); };
            core.HistoryChanged += (s, e) => { if (tab == Active) UpdateNav(); };
            core.NavigationStarting += (s, e) => OnNavigationStarting(tab, e);
            core.NavigationCompleted += (s, e) => OnNavigationCompleted(tab, e);
            core.FrameNavigationStarting += (s, e) => AddOrigin(tab, e.Uri);
            core.NewWindowRequested += (s, e) => OnNewWindow(tab, e);
            core.PermissionRequested += (s, e) => OnPermission(e);
            core.DownloadStarting += (s, e) => OnDownload(e);
            core.WebMessageReceived += (s, e) => OnSettingsMessage(tab, e);
            core.ContextMenuRequested += (s, e) => AddTranslateItem(tab, e);
            core.WindowCloseRequested += (s, e) => BeginInvoke((Action)(() => CloseTab(tab)));
            core.FaviconChanged += (s, e) => LoadFavicon(tab);
            core.ContainsFullScreenElementChanged += (s, e) => SetFullscreen(core.ContainsFullScreenElement);
            core.WebResourceRequested += (s, e) => { string h = HostOf(e.Request.Uri); if (h != null) AutoDpi.Helpers[h] = 0; };
            tab.DpiWatch = false;
            return true;
        }

        // A site that belongs in another session (tracking level or third-party cookies):
        // give the tab a new view in that private session.
        // (Back/forward history of the tab starts again.)
        async void SwitchSession(Tab tab, string url)
        {
            if (!Tabs.Contains(tab)) return;
            string oldSession = tab.Session;
            tab.SetSessionFor(HostOf(url));
            tab.Loading = false;
            var old = tab.View;
            tab.View = NewView(tab == Active);
            if (tab == Active) tab.View.BringToFront();
            // The old session forgets this tab's sites; the new session starts empty.
            var origins = new List<string>(tab.Origins);
            tab.Origins.Clear();
            DisposeAfterForgetting(old, oldSession, origins);
            if (await InitView(tab)) SafeNavigate(tab.Core, url);
        }

        // ---------- Closing a tab forgets its sites ----------

        static void AddOrigin(Tab tab, string url)
        {
            Uri u;
            if (Uri.TryCreate(url, UriKind.Absolute, out u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
                tab.Origins.Add(u.GetLeftPart(UriPartial.Authority));
        }

        // Main domain of a site: mail.google.com -> google.com, news.bbc.co.uk -> bbc.co.uk.
        static string SiteOf(string origin) { return SiteOfHost(new Uri(origin).Host); }

        public static string SiteOfHost(string host)
        {
            var parts = host.Split('.');
            System.Net.IPAddress ip;
            if (parts.Length <= 2 || System.Net.IPAddress.TryParse(host, out ip)) return host;
            int n = parts[parts.Length - 2].Length <= 3 && parts[parts.Length - 1].Length == 2 ? 3 : 2;
            return string.Join(".", parts, parts.Length - n, n);
        }

        // Deletes cookies and site storage of these sites in one private session,
        // except sites still used by another open tab in that session.
        static async Task ForgetSites(CoreWebView2 core, string session, List<string> origins)
        {
            if (core == null || origins.Count == 0) return;
            var inUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in Program.Windows)
                foreach (var t in w.Tabs)
                    if (t.Session == session)
                        foreach (var o in t.Origins) inUse.Add(SiteOf(o));
            foreach (var o in origins)
            {
                if (inUse.Contains(SiteOf(o))) continue;
                try
                {
                    await core.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin",
                        "{\"origin\":\"" + o + "\",\"storageTypes\":\"all\"}");
                    foreach (var ck in await core.CookieManager.GetCookiesAsync(o)) core.CookieManager.DeleteCookie(ck);
                }
                catch { }
            }
        }

        static bool SessionInUse(string session)
        {
            foreach (var w in Program.Windows)
                foreach (var t in w.Tabs)
                    if (t.Session == session) return true;
            return false;
        }

        // Hide the view at once, forget its sites, then free it.
        async void DisposeAfterForgetting(WebView2 view, string session, List<string> origins)
        {
            view.Visible = false;
            try
            {
                var core = view.IsDisposed ? null : view.CoreWebView2;
                await ForgetSites(core, session, origins);
                if (core != null && (!Program.PrivateMode || session.EndsWith("+3p")) && !SessionInUse(session))
                    await core.Profile.ClearBrowsingDataAsync();   // last tab of a normal session: wipe all of it
            }
            catch { }
            content.Controls.Remove(view);
            view.Dispose();
        }

        // Closing a window while others stay open: forget the sites of all its tabs first.
        bool forgotten;
        protected override async void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (e.Cancel || forgotten || Program.Exiting || Program.Windows.Count <= 1) return;   // last window: everything is wiped on exit
            e.Cancel = true;
            forgotten = true;
            Hide();
            var closing = Tabs.ToArray();
            Tabs.Clear();
            foreach (var t in closing)
            {
                try
                {
                    await ForgetSites(t.Core, t.Session, new List<string>(t.Origins));
                    if (t.Core != null && (!Program.PrivateMode || t.Session.EndsWith("+3p")) && !SessionInUse(t.Session)) await t.Core.Profile.ClearBrowsingDataAsync();
                }
                catch { }
            }
            Close();
        }

        // ---------- Fingerprinting protection ----------

        // Registers the script with the current settings (only when they changed).
        static Task RefreshScript(Tab t)
        {
            var c = t.Core;
            if (c == null) return Task.CompletedTask;
            string js = Fingerprint.Script(Program.FingerprintConfig());
            if (js != t.ScriptText)
            {
                t.ScriptText = js;
                t.ScriptTask = RegisterScript(t, c, js);
            }
            return t.ScriptTask ?? Task.CompletedTask;
        }

        static async Task RegisterScript(Tab t, CoreWebView2 c, string js)
        {
            try
            {
                if (t.ScriptId != null) { c.RemoveScriptToExecuteOnDocumentCreated(t.ScriptId); t.ScriptId = null; }
                string id = await c.AddScriptToExecuteOnDocumentCreatedAsync(js);
                if (t.ScriptText == js) t.ScriptId = id;
                else c.RemoveScriptToExecuteOnDocumentCreated(id);   // settings changed again meanwhile
            }
            catch { }
        }

        // A site's protection was switched: reload its tabs once the new script is in place.
        public async void ReloadSite(string host)
        {
            foreach (var t in Tabs.ToArray())
            {
                string h = HostOf(t.Core?.Source);
                if (h == null || SiteOfHost(h) != SiteOfHost(host)) continue;   // site choices cover the whole site
                await RefreshScript(t);
                try { t.Core?.Reload(); } catch { }   // the tab may have closed meanwhile
            }
        }

        // ---------- Extensions (see Extensions.cs) ----------

        ExtensionsMenu extMenu;
        int extMenuClosedAt = -10000;
        readonly List<GlyphButton> pinnedButtons = new List<GlyphButton>();

        // Puzzle button: the Edge-style extensions menu.
        void ShowExtensions()
        {
            if (extMenu != null && !extMenu.IsDisposed) { extMenu.Close(); return; }
            if (Environment.TickCount - extMenuClosedAt < 300) return;   // the click that just closed it
            extMenu = new ExtensionsMenu(this);
            var at = btnExt.PointToScreen(new Point(btnExt.Width, btnExt.Height + D(4)));
            extMenu.Location = new Point(at.X - extMenu.Width, at.Y);
            extMenu.FormClosed += (s, e) => { extMenuClosedAt = Environment.TickCount; extMenu = null; };
            extMenu.Show(this);
        }

        // Toolbar icons of the extensions you chose to show (eye switch), left of the puzzle button.
        void RefreshExtensionButtons()
        {
            foreach (var b in pinnedButtons) { toolbar.Controls.Remove(b); b.Dispose(); }
            pinnedButtons.Clear();
            if (!Program.PrivateMode)
                foreach (var info in Extensions.Loaded.Values)
                {
                    if (!info.Pinned || !info.Enabled || info.Error != null) continue;
                    var i = info;
                    GlyphButton b = null;
                    b = AddButton("", i.Name ?? "", () => OpenExtension(i, b));
                    b.CustomIcon = (g, r) =>
                    {
                        int sz = D(18);
                        if (i.Icon == null) { TextRenderer.DrawText(g, Glyph.Puzzle, Ui.GlyphFont, r, P.Text, Ui.Center); return; }
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawImage(i.Icon, new Rectangle(r.X + (r.Width - sz) / 2, r.Y + (r.Height - sz) / 2, sz, sz));
                    };
                    pinnedButtons.Add(b);
                }
            LayoutToolbar();
            foreach (var t in Tabs) if (t.IsExtensionsPage && t.Core != null) t.Core.NavigateToString(ExtensionsHtml());
            UpdateStoreButton();
            UpdateExtIcon();
        }

        // The extension's panel under its button, in the current tab's session.
        public void OpenExtension(Extensions.Info info, Control anchor)
        {
            anchor = anchor ?? btnExt;
            if (info.Id == null) { Notify(anchor, (info.Name ?? "The extension") + " is still starting. Try again in a moment."); return; }
            if (info.Popup == null) { Notify(anchor, (info.Name ?? "This extension") + " has no panel; it works by itself on pages."); return; }
            var tab = Active;
            if (tab == null) return;
            if (Array.IndexOf(tab.ExtOff.Split(','), System.IO.Path.GetFileName(info.Folder)) >= 0)
            { Notify(anchor, (info.Name ?? "This extension") + " is off on this site (lock icon)."); return; }
            var at = anchor.PointToScreen(new Point(anchor.Width, anchor.Height + D(4)));
            new ExtensionPanel(this, "chrome-extension://" + info.Id + "/" + info.Popup, tab.InPrivate, tab.ProfileName, at).Show(this);
        }

        // "Add to Privacy Browser" in the address bar on an extension's store page (Chrome Web Store, Edge Add-ons).
        void UpdateStoreButton()
        {
            string id = Program.PrivateMode ? null : Extensions.StoreIdOf(Page?.Source);
            address.SetStore(id == null ? null : storeBusy ? "Adding..." : Extensions.IsInstalled(id) ? "Added" : "Add to Privacy Browser");
        }

        bool storeBusy;

        public async void AddFromStorePage()
        {
            string link = Page?.Source, id = Extensions.StoreIdOf(link);
            if (id == null || storeBusy || Extensions.IsInstalled(id)) return;
            storeBusy = true;
            UpdateStoreButton();
            try
            {
                string name = await Extensions.AddFromStore(link);
                Notify(address, name + " was added. Reload open pages to use it.");
            }
            catch (Exception ex) { Notify(address, "Could not add the extension: " + ex.Message); }
            storeBusy = false;
            UpdateStoreButton();
        }

        // ---------- Manage extensions page ----------

        public async void ShowManageExtensions()
        {
            var open = Tabs.Find(t => t.IsExtensionsPage);
            if (open != null) { SelectTab(open); return; }
            var t = await AddTabAsync(null, false);
            if (t == null || t.Core == null) return;
            t.IsSettings = t.IsExtensionsPage = true;
            t.Core.NavigateToString(ExtensionsHtml());
        }

        string ExtensionsHtml()
        {
            string accent = Hex(P.Accent), onText = P.Dark ? "#000" : "#fff";
            var sb = new System.Text.StringBuilder();
            sb.Append("<!doctype html><html><head><meta charset='utf-8'><title>Extensions</title><style>").Append(PageStyle());
            sb.Append("section{background:" + Hex(P.Menu) + ";border:1px solid " + Hex(P.Border) + ";border-radius:8px;padding:16px 20px;margin:0 0 12px}");
            sb.Append(".row{display:flex;align-items:center;gap:16px}.row>div.t{flex:1;min-width:0}.row img{width:32px;height:32px}");
            sb.Append("button{height:30px;padding:0 14px;border-radius:6px;border:1px solid " + Hex(P.Border) + ";background:" + Hex(P.Strip) + ";color:inherit;font:inherit;cursor:pointer}");
            sb.Append(".sw{width:42px;height:22px;border-radius:11px;border:1px solid " + Hex(P.Dim) + ";background:none;position:relative;padding:0}");
            sb.Append(".sw:after{content:'';position:absolute;top:4px;left:5px;width:12px;height:12px;border-radius:6px;background:" + Hex(P.Dim) + "}");
            sb.Append(".sw.on{background:" + accent + ";border-color:" + accent + "}.sw.on:after{left:23px;background:" + onText + "}");
            sb.Append(".small{font-size:12px}input{flex:1;height:32px;padding:0 12px;border-radius:6px;border:1px solid " + Hex(P.Border) + ";background:" + Hex(P.Address) + ";color:inherit;font:inherit}");
            sb.Append("</style></head><body><main>");
            sb.Append("<h1>Extensions</h1><p class='dim' style='margin-bottom:20px'>Extensions run in normal mode only; private mode (spy button) runs without them. " +
                      "To switch an extension off on one site (for example uBlock on a site whose ads you allow, while your password manager stays on), click the puzzle icon inside the address bar (right of the lock): each extension has its own On / Off switch there. Those choices are forgotten on exit. They are kept in <code>" + Enc(Extensions.Dir) + "</code>, separate from the browser, with their own settings in its Data folder.</p>");
            int n = 0;
            foreach (var i in Extensions.Loaded.Values)
            {
                n++;
                string key = Enc(System.IO.Path.GetFileName(i.Folder).Replace("\\", "\\\\").Replace("'", "\\'"));   // inside a script string
                sb.Append("<section><div class='row'>");
                if (i.Icon != null)
                    using (var ms = new MemoryStream()) { i.Icon.Save(ms, System.Drawing.Imaging.ImageFormat.Png); sb.Append("<img alt='' src='data:image/png;base64," + Convert.ToBase64String(ms.ToArray()) + "'>"); }
                sb.Append("<div class='t'><h2>" + Enc(i.Name ?? key) + " <span class='dim small'>" + Enc(i.Version ?? "") + "</span></h2>");
                sb.Append("<p class='dim'>" + Enc(i.Description ?? "") + "</p>");
                if (i.Error != null) sb.Append("<p style='color:#e5484d'>Not loaded: " + Enc(i.Error) + "</p>");
                sb.Append("<p class='dim small'>ID " + Enc(i.Id ?? "-") + (i.StoreId != null ? " &nbsp;·&nbsp; store ID " + Enc(i.StoreId) : "") + "</p></div>");
                sb.Append("<button onclick=\"send('ext-pin','" + key + "')\">" + (i.Pinned ? "Hide from toolbar" : "Show in toolbar") + "</button>");
                sb.Append("<button onclick=\"if(confirmRemove(this))send('ext-remove','" + key + "')\">Remove</button>");
                sb.Append("<button class='sw" + (i.Enabled ? " on" : "") + "' aria-label='" + (i.Enabled ? "On" : "Off") + "' onclick=\"send('ext-" + (i.Enabled ? "off" : "on") + "','" + key + "')\"></button>");
                sb.Append("</div></section>");
            }
            if (n == 0) sb.Append("<section><p class='dim'>No extensions yet.</p></section>");
            sb.Append("<section><h2>Add an extension</h2><p class='dim' style='margin-bottom:10px'>Open an extension's page in the " +
                      "<a href='https://chromewebstore.google.com/category/extensions' target='_blank'>Chrome Web Store</a> or " +
                      "<a href='https://microsoftedge.microsoft.com/addons/Microsoft-Edge-Extensions-Home' target='_blank'>Edge Add-ons</a> " +
                      "and click <b>Add to Privacy Browser</b> in the address bar, or paste its link here:</p>" +
                      "<div class='row'><input id='l' placeholder='https://chromewebstore.google.com/detail/...'><button onclick=\"send('ext-add',document.getElementById('l').value)\">Add</button></div></section>");
            sb.Append("<script>function send(k,v){chrome.webview.postMessage(k+'='+v)}" +
                      "function confirmRemove(b){if(b.dataset.c)return true;b.dataset.c=1;b.textContent='Click again to remove';return false}</script></main></body></html>");
            return sb.ToString();
        }

        static string Enc(string s) { return System.Net.WebUtility.HtmlEncode(s ?? ""); }

        // Messages from the Manage extensions page.
        async void OnExtensionMessage(string key, string value)
        {
            if (key == "ext-add")
            {
                try { Notify(address, await Extensions.AddFromStore(value.Trim()) + " was added. Reload open pages to use it."); }
                catch (Exception ex) { Notify(address, "Could not add the extension: " + ex.Message); }
                return;
            }
            string folder = System.IO.Path.Combine(Extensions.Dir, value);
            // A plain folder name inside Extensions: dots are fine (uBlock-1.62.0), but no "..", slashes or drive letters.
            if (value.Length == 0 || value.Contains("..") || value.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 ||
                System.IO.Path.GetFileName(value) != value || !Extensions.Loaded.ContainsKey(folder)) return;
            var info = Extensions.Loaded[folder];
            try
            {
                if (key == "ext-pin") Extensions.SetPinned(folder, !info.Pinned);
                else if (key == "ext-on" || key == "ext-off") await Extensions.SetEnabled(folder, key == "ext-on");
                else if (key == "ext-remove") await Extensions.Remove(folder);
            }
            catch (Exception ex) { Notify(address, "That did not work: " + ex.Message); }
        }

        // ---------- AutoDPI (see AutoDpi.cs) ----------

        // While a tab shows an AutoDPI site, the servers its page loads from (images, video) are noted,
        // so only they also go through ByeDPI. Other tabs and sites connect directly.
        // Only these tabs are watched, so other pages load at full speed.
        static void WatchDpi(Tab tab, string host)
        {
            bool on = host != null && AutoDpi.Sites.ContainsKey(SiteOfHost(host));
            if (on == tab.DpiWatch || tab.Core == null) return;
            tab.DpiWatch = on;
            try
            {
                if (on) tab.Core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
                else tab.Core.RemoveWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            }
            catch { }
        }

        void UpdateDpiButton()
        {
            if (dpiTest != null) return;   // the test shows its own progress
            string host = HostOf(Page?.Source);
            bool on = host != null && AutoDpi.Sites.ContainsKey(SiteOfHost(host));
            dpiOn = on;
            tips.SetToolTip(btnDpi, !AutoDpi.Available ? "AutoDPI (needs ByeDPI)" :
                on ? "AutoDPI is on for " + SiteOfHost(host) : "AutoDPI: find a setting that opens this site");
            btnDpi.Invalidate();
        }

        // Spy button: a hat and glasses; in private mode a lit "InPrivate" pill (like Edge's InPrivate badge).
        void DrawSpy(Graphics g, Rectangle r)
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Color ink = P.Text;
            Rectangle icon = new Rectangle(r.X + (r.Width - D(20)) / 2, r.Y + (r.Height - D(20)) / 2, D(20), D(20));
            if (Program.PrivateMode)
            {
                int h = D(26);
                var pill = new Rectangle(r.X + D(2), r.Y + (r.Height - h) / 2, r.Width - D(5), h);
                using (var path = Ui.Rounded(pill, h / 2)) using (var b = new SolidBrush(P.Accent)) g.FillPath(b, path);
                ink = P.Dark ? Color.FromArgb(16, 16, 16) : Color.White;
                icon = new Rectangle(pill.X + D(7), pill.Y + (h - D(18)) / 2, D(18), D(18));
                var text = new Rectangle(icon.Right + D(3), pill.Y, pill.Right - icon.Right - D(6), h);
                TextRenderer.DrawText(g, "InPrivate", pillFont, text, ink, Ui.Center);
            }
            float s = icon.Width / 24f;
            Func<float, float, PointF> Pt = (x, y) => new PointF(icon.X + x * s, icon.Y + y * s);
            using (var pen = new Pen(ink, 1.7f * s) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round, LineJoin = System.Drawing.Drawing2D.LineJoin.Round })
            {
                g.DrawLine(pen, Pt(3, 11), Pt(21, 11));                                        // hat brim
                g.DrawLines(pen, new[] { Pt(5.5f, 11), Pt(7.5f, 5), Pt(12, 6.2f), Pt(16.5f, 5), Pt(18.5f, 11) });   // hat
                g.DrawEllipse(pen, icon.X + 4.9f * s, icon.Y + 13.4f * s, 5.2f * s, 5.2f * s);  // glasses
                g.DrawEllipse(pen, icon.X + 13.9f * s, icon.Y + 13.4f * s, 5.2f * s, 5.2f * s);
                g.DrawBezier(pen, Pt(10.1f, 16), Pt(11.3f, 15.2f), Pt(12.7f, 15.2f), Pt(13.9f, 16));
            }
        }

        // The "DPI" pill: outline when off, fills up with "n/50" while testing, solid green when on.
        void DrawVpnPill(Graphics g, Rectangle r)
        {
            int h = D(22);
            var pill = new Rectangle(r.X + D(5), r.Y + (r.Height - h) / 2, r.Width - D(11), h);
            bool testing = dpiDone >= 0;
            Color green = Color.FromArgb(16, 160, 80);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = Ui.Rounded(pill, h / 2))
            {
                if (dpiOn && !testing)
                    using (var b = new SolidBrush(green)) g.FillPath(b, path);
                else if (testing)
                {
                    var old = g.Clip;
                    g.SetClip(path);
                    using (var b = new SolidBrush(Ui.Blend(P.Toolbar, P.Accent, 0.35f)))
                        g.FillRectangle(b, pill.X, pill.Y, pill.Width * dpiDone / AutoDpi.Strategies.Length, pill.Height);
                    g.Clip = old;
                }
                using (var pen = new Pen(dpiOn && !testing ? green : testing ? P.Accent : P.Dim, S * 1.5f)) g.DrawPath(pen, path);
            }
            TextRenderer.DrawText(g, testing ? dpiDone + "/" + AutoDpi.Strategies.Length : "DPI", pillFont, pill,
                dpiOn && !testing ? Color.White : P.Text, Ui.Center);
        }

        void Notify(Control near, string text)
        {
            tips.Show(text, near, 0, near.Height + D(4), 5000);
        }

        void OnDpiClick()
        {
            if (dpiTest != null) { dpiTest.Cancel(); return; }   // click again = stop the test
            if (!AutoDpi.Available)
            {
                if (MessageBox.Show(this, "AutoDPI needs ByeDPI, a small free program.\n\n" +
                        "1. Download the Windows zip (x86_64) from the ByeDPI releases page.\n" +
                        "2. Put ciadpi.exe in:  " + System.IO.Path.GetDirectoryName(AutoDpi.Exe) + "\n" +
                        "3. Restart the browser.\n\nOpen the download page now?",
                        "AutoDPI", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    NewTabWith("https://github.com/hufrea/byedpi/releases");
                return;
            }
            string host = HostOf(Page?.Source);
            if (host == null) { Notify(btnDpi, "Open the blocked website first, then click AutoDPI."); return; }
            string site = SiteOfHost(host);
            if (!AutoDpi.Sites.ContainsKey(site)) { RunDpiTest(Active, host); return; }

            var m = new ContextMenuStrip { Font = Font };
            m.Items.Add(Item("Page not loading right? Try the next setting", null, () => RunDpiTest(Active, host, AutoDpi.Sites[site])));
            m.Items.Add(Item("Turn off for " + site, null, async () => { AutoDpi.AutoTried.Add(site); await AutoDpi.Set(site, null); Page?.Reload(); UpdateDpiButton(); }));
            m.Closed += (s, e) => BeginInvoke((Action)m.Dispose);
            m.Show(btnDpi, new Point(btnDpi.Width, btnDpi.Height), ToolStripDropDownDirection.BelowLeft);
        }

        void NewTabWith(string url) { var _ = AddTabAsync(url); }
        public void OpenUrlInNewTab(string url) { NewTabWith(url); }

        // A site that fails to load the way blocked sites do starts the AutoDPI test by itself,
        // once per site only. A site turned off by the user is never started by itself again.
        void AutoStartDpi(Tab tab, CoreWebView2WebErrorStatus error)
        {
            switch (error)
            {
                case CoreWebView2WebErrorStatus.ConnectionReset:
                case CoreWebView2WebErrorStatus.ConnectionAborted:
                case CoreWebView2WebErrorStatus.Disconnected:
                case CoreWebView2WebErrorStatus.Timeout:
                case CoreWebView2WebErrorStatus.CannotConnect:
                case CoreWebView2WebErrorStatus.ServerUnreachable:
                    break;
                default: return;
            }
            string host = HostOf(tab.Core?.Source);
            if (host == null || tab != Active || dpiTest != null || AutoDpi.Port == 0) return;
            string site = SiteOfHost(host);
            if (AutoDpi.Sites.ContainsKey(site) || !AutoDpi.AutoTried.Add(site)) return;
            RunDpiTest(tab, host);
        }

        // Tries ByeDPI settings on the current site until one opens it; that one is saved and used.
        // after: the current setting, when the user wants the next working one.
        async void RunDpiTest(Tab tab, string host, string after = null)
        {
            var uri = new Uri(tab.Core.Source);
            string site = SiteOfHost(host);
            int total = AutoDpi.Strategies.Length;
            dpiTest = new System.Threading.CancellationTokenSource();
            dpiDone = 0;
            tips.SetToolTip(btnDpi, "AutoDPI: testing " + site + " (click to stop)");
            btnDpi.Invalidate();
            var progress = new Progress<int>(n =>
            {
                dpiDone = n;
                tips.SetToolTip(btnDpi, "AutoDPI: testing " + site + ", " + n + " / " + total + " (click to stop)");
                btnDpi.Invalidate();
            });
            string message;
            try
            {
                // Runs in the background so the window never freezes while ByeDPI copies start and stop.
                var token = dpiTest.Token;
                string found = await Task.Run(() => AutoDpi.FindSetting(host, uri.Port, uri.Scheme == Uri.UriSchemeHttps, progress, token, after));
                if (found == "") message = site + " opens without AutoDPI. Nothing was changed.";
                else if (found == null) message = after != null ? "No other setting opens " + site + "; the current one is kept."
                                                                : "AutoDPI found no setting that opens " + site + ".";
                else
                {
                    await AutoDpi.Set(site, found);
                    message = "AutoDPI is on for " + site + ".";
                    tab.Core?.Reload();
                }
            }
            catch (OperationCanceledException) { message = "AutoDPI test stopped."; }
            catch (Exception ex) { message = "AutoDPI: " + ex.Message; }
            dpiTest = null;
            dpiDone = -1;
            UpdateDpiButton();
            Notify(btnDpi, message);
        }

        static void SafeNavigate(CoreWebView2 c, string url)
        {
            try { c?.Navigate(url); } catch (ArgumentException) { }
        }

        public void SelectTab(Tab tab)
        {
            if (tab == null) return;
            var prev = Active;
            Active = tab;
            if (prev != null && prev != tab && !prev.View.IsDisposed)
            {
                prev.View.Visible = false;
                SetMemoryLevel(prev, true);
            }
            tab.View.Visible = true;
            tab.View.BringToFront();
            SetMemoryLevel(tab, false);
            UpdateAddress(true);
            UpdateNav();
            UpdateTitle();
            strip.Invalidate();
        }

        public void CloseTab(Tab tab)
        {
            int i = Tabs.IndexOf(tab);
            if (i < 0) return;
            if (Tabs.Count == 1) { Close(); return; }   // last tab closed = window closed
            Tabs.RemoveAt(i);
            if (tab == Active)
            {
                Active = null;
                SelectTab(Tabs[Math.Min(i, Tabs.Count - 1)]);
            }
            DisposeAfterForgetting(tab.View, tab.Session, new List<string>(tab.Origins));
            if (tab.Icon != null) tab.Icon.Dispose();
            strip.Invalidate();
        }

        void NextTab(int dir)
        {
            if (Tabs.Count < 2 || Active == null) return;
            int i = (Tabs.IndexOf(Active) + dir + Tabs.Count) % Tabs.Count;
            SelectTab(Tabs[i]);
            FocusPage();
        }

        // Background tabs ask the engine to use less memory.
        static void SetMemoryLevel(Tab t, bool low)
        {
            var c = t.Core;
            if (c != null)
                c.MemoryUsageTargetLevel = low ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
        }

        static bool SameUrl(string a, string b)
        {
            Uri x, y;
            return Uri.TryCreate(a, UriKind.Absolute, out x) && Uri.TryCreate(b, UriKind.Absolute, out y) && x == y;
        }

        static void NavigateLater(Control owner, Tab tab, string url)
        {
            owner.BeginInvoke((Action)(() => tab.Core?.Navigate(url)));
        }

        // ---------- Engine events ----------

        // HTTPS first: try https:// for every http:// page; fall back only if https fails.
        void OnNavigationStarting(Tab tab, CoreWebView2NavigationStartingEventArgs e)
        {
            Uri u;
            bool http = e.Uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        Uri.TryCreate(e.Uri, UriKind.Absolute, out u) && !u.IsLoopback;
            // Something else is opening: an earlier https attempt no longer decides where to fall back to.
            if (!e.IsRedirected && tab.UpgradeTo != null && !SameUrl(e.Uri, tab.UpgradeTo)) tab.UpgradedFrom = tab.UpgradeTo = null;
            if (http && Uri.TryCreate(e.Uri, UriKind.Absolute, out u) && !Program.HttpAllowedHosts.Contains(u.Host))
            {
                // The site's https address sends us back to http: it only works over http (else this would loop).
                Uri tried;
                if (e.IsRedirected && tab.UpgradeTo != null && Uri.TryCreate(tab.UpgradeTo, UriKind.Absolute, out tried) &&
                    string.Equals(tried.Host, u.Host, StringComparison.OrdinalIgnoreCase))
                    Program.HttpAllowedHosts.Add(u.Host);
                else
                {
                    e.Cancel = true;
                    var b = new UriBuilder(u) { Scheme = "https", Port = u.IsDefaultPort ? -1 : u.Port };
                    tab.UpgradedFrom = e.Uri;
                    tab.UpgradeTo = b.Uri.AbsoluteUri;
                    NavigateLater(this, tab, tab.UpgradeTo);
                    return;
                }
            }
            string host = HostOf(e.Uri);
            // Not during a redirect: switching session there breaks sign-ins that pass through other addresses.
            if (host != null && !e.IsRedirected && Program.SessionFor(host) != tab.Session)
            {
                e.Cancel = true;
                string url = e.Uri;
                BeginInvoke((Action)(() => SwitchSession(tab, url)));
                return;
            }
            if (!e.Uri.StartsWith("about:") && !e.Uri.StartsWith("data:")) tab.IsSettings = tab.IsExtensionsPage = false;
            AddOrigin(tab, e.Uri);
            WatchDpi(tab, host);
            tab.Translated = false;
            tab.PageLang = null;
            tab.TranslateRun++;
            if (tab == Active) UpdateTranslateIcon();
            tab.Loading = true;
            strip.Invalidate();
            if (tab == Active) UpdateNav();
        }

        void OnNavigationCompleted(Tab tab, CoreWebView2NavigationCompletedEventArgs e)
        {
            bool canceled = e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled;
            if (!e.IsSuccess && !canceled && tab.UpgradedFrom != null)
            {
                Uri u;
                if (Uri.TryCreate(tab.UpgradedFrom, UriKind.Absolute, out u)) Program.HttpAllowedHosts.Add(u.Host);
                NavigateLater(this, tab, tab.UpgradedFrom);
                tab.UpgradedFrom = tab.UpgradeTo = null;
                return;
            }
            if (!canceled) tab.UpgradedFrom = tab.UpgradeTo = null;
            tab.Loading = false;
            strip.Invalidate();
            if (tab == Active) { UpdateNav(); UpdateAddress(false); }
            if (!e.IsSuccess && !canceled) AutoStartDpi(tab, e.WebErrorStatus);
            if (e.IsSuccess) DetectLanguage(tab);
        }

        // ---------- Translate (see Translate.cs) ----------

        // Right-click menu, like Edge: "Translate to <language>", or "Show original" on a translated page.
        void AddTranslateItem(Tab tab, CoreWebView2ContextMenuRequestedEventArgs e)
        {
            var c = tab.Core;
            if (c == null || tab.IsSettings || HostOf(c.Source) == null) return;
            var env = c.Environment;
            string to = Program.Settings.TranslateTo;
            var item = env.CreateContextMenuItem(tab.Translated ? "Show original" : "Translate to " + Translator.Name(to), null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (s, a) => BeginInvoke((Action)(() =>
            {
                if (tab.Translated) ShowOriginal(tab); else TranslatePage(tab, null, Program.Settings.TranslateTo);
            }));
            // On a link: right under "Open link in new window"; elsewhere: at the top, like Edge.
            int at = -1;
            for (int i = 0; i < e.MenuItems.Count; i++) if (e.MenuItems[i].Name == "openLinkInNewWindow") { at = i + 1; break; }
            if (at >= 0) e.MenuItems.Insert(at, item);
            else
            {
                e.MenuItems.Insert(0, item);
                e.MenuItems.Insert(1, env.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
            }
        }

        TranslatePanel translatePanel;
        int translateClosedAt = -10000;

        // The translate icon in the address bar opens the Edge-style panel.
        public void ShowTranslate()
        {
            if (translatePanel != null && !translatePanel.IsDisposed) { translatePanel.Close(); return; }
            if (Environment.TickCount - translateClosedAt < 300) return;   // the click that just closed it
            var tab = Active;
            if (tab == null || tab.Core == null) return;
            translatePanel = new TranslatePanel(this, tab.Translated, tab.PageLang,
                (from, to) => TranslatePage(tab, from, to), () => ShowOriginal(tab));
            var r = address.TranslateRect;
            var at = address.PointToScreen(new Point(r.Right, address.Height + D(6)));
            translatePanel.Location = new Point(at.X - translatePanel.Width + D(8), at.Y);
            translatePanel.FormClosed += (s, e) => { translateClosedAt = Environment.TickCount; translatePanel = null; };
            translatePanel.Show(this);
        }

        // Address bar icon: shown on pages in another language than the one you translate to, and on translated pages.
        void UpdateTranslateIcon()
        {
            var t = Active;
            int state = 0;
            if (t != null && !t.IsSettings && HostOf(t.Core?.Source) != null)
                state = t.Translated ? 2 : t.PageLang != null && t.PageLang != Program.Settings.TranslateTo ? 1 : 0;
            address.SetTranslate(state);
        }

        // After a page loads: its language from the page itself (no network); "Always translate" applies here.
        async void DetectLanguage(Tab tab)
        {
            var c = tab.Core;
            if (c == null || tab.IsSettings || HostOf(c.Source) == null) return;
            int run = tab.TranslateRun;
            string lang = null;
            try { lang = Translator.Normalize(new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<string>(
                        await c.ExecuteScriptAsync("document.documentElement.lang||''"))); } catch { }
            if (run != tab.TranslateRun || tab.Core != c) return;
            tab.PageLang = lang;
            if (lang != null && lang != Program.Settings.TranslateTo && Translator.AlwaysFrom.Contains(lang))
                TranslatePage(tab, lang, Program.Settings.TranslateTo);
            else if (tab == Active) UpdateTranslateIcon();
        }

        async void ShowOriginal(Tab tab)
        {
            var c = tab.Core;
            tab.TranslateRun++;
            tab.Translated = false;
            if (tab == Active) UpdateTranslateIcon();
            try { if (c != null) await Translator.Restore(c); } catch { }
        }

        // from: the page's language, or null to let Google detect it.
        async void TranslatePage(Tab tab, string from, string to)
        {
            var c = tab.Core;
            if (c == null) return;
            int run = ++tab.TranslateRun;
            if (tab.Translated) { try { await Translator.Restore(c); } catch { } }   // another language: start from the original
            tab.Translated = true;
            if (tab == Active) UpdateTranslateIcon();
            string message = null;
            try
            {
                string lang = await Translator.Run(c, () => tab.TranslateRun == run && tab.Core == c, from, to);
                if (lang == null) message = "No text to translate on this page.";
                else
                {
                    if (lang != "" && Translator.Normalize(lang) != null) tab.PageLang = Translator.Normalize(lang);
                    if (tab.PageLang == to && from == null) message = "This page is already in " + Translator.Name(to) + ".";
                }
            }
            catch (Exception ex)
            {
                if (tab.TranslateRun == run) { tab.Translated = false; message = "Could not translate this page: " + ex.Message; }
            }
            if (tab == Active && tab.TranslateRun == run)
            {
                UpdateTranslateIcon();
                if (message != null) Notify(address, message);
            }
        }

        // Links that open a new window open as a new tab instead.
        async void OnNewWindow(Tab opener, CoreWebView2NewWindowRequestedEventArgs e)
        {
            // A window an extension opens itself (Bitwarden's passkey window): a real small window, as in Edge.
            if (e.Uri != null && e.Uri.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
            {
                var d = e.GetDeferral();
                try
                {
                    var c = await ExtensionWindow.Open(this, e.WindowFeatures, opener.InPrivate, opener.ProfileName);
                    if (c != null) e.NewWindow = c; else e.Handled = true;
                }
                catch { e.Handled = true; }
                finally { d.Complete(); }
                return;
            }

            // Pop-ups are blocked unless you clicked something, or allowed them for this site.
            string host = HostOf(opener.Core?.Source);
            if (host != null && !e.IsUserInitiated && !Program.Prefs(host).Popups)
            {
                e.Handled = true;
                return;
            }
            var deferral = e.GetDeferral();
            try
            {
                var t = await AddTabAsync(null, false, opener);
                if (t != null && t.Core != null) e.NewWindow = t.Core;
                else e.Handled = true;
            }
            catch { }
            finally { deferral.Complete(); }
        }

        static string HostOf(string url)
        {
            Uri u;
            if (url != null && Uri.TryCreate(url, UriKind.Absolute, out u) &&
                (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) && u.Host.Length > 0)
                return u.Host;
            return null;
        }

        // Camera / microphone / location / notifications follow the site choice (Ask / Allow / Block).
        void OnPermission(CoreWebView2PermissionRequestedEventArgs e)
        {
            string host = HostOf(e.Uri);
            if (host == null) return;
            var sp = Program.Prefs(host);
            Perm choice;
            string what;
            switch (e.PermissionKind)
            {
                case CoreWebView2PermissionKind.Camera:
                case CoreWebView2PermissionKind.Microphone:
                    choice = sp.Media; what = "camera and microphone"; break;
                case CoreWebView2PermissionKind.Geolocation:
                    choice = sp.Location; what = "location"; break;
                case CoreWebView2PermissionKind.Notifications:
                    choice = sp.Notifications; what = "notifications"; break;
                default:
                    return;
            }
            e.SavesInProfile = false;
            if (choice == Perm.Allow) { e.State = CoreWebView2PermissionState.Allow; return; }
            if (choice == Perm.Block) { e.State = CoreWebView2PermissionState.Deny; return; }

            // Ask: one question per site and kind, even if the page asks for camera and microphone separately.
            var deferral = e.GetDeferral();
            Action<bool> answer = allow =>
            {
                try { e.State = allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny; } catch { }
                deferral.Complete();
            };
            string key = host + "|" + what;
            List<Action<bool>> waiting;
            if (pendingAsks.TryGetValue(key, out waiting)) { waiting.Add(answer); return; }
            waiting = new List<Action<bool>> { answer };
            pendingAsks[key] = waiting;
            BeginInvoke((Action)(() =>
            {
                bool allow = false;
                try
                {
                    allow = MessageBox.Show(this, host + " wants to use your " + what + ".\n\nAllow it?",
                        "Privacy Browser", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                }
                catch { }
                pendingAsks.Remove(key);
                foreach (var a in waiting) a(allow);
            }));
        }

        // Always ask where to save a download.
        void OnDownload(CoreWebView2DownloadStartingEventArgs e)
        {
            var deferral = e.GetDeferral();
            BeginInvoke((Action)(() =>
            {
                try
                {
                    using (var dlg = new SaveFileDialog())
                    {
                        string path = e.ResultFilePath;
                        string ext = Path.GetExtension(path) ?? "";
                        dlg.Title = "Save download";
                        dlg.FileName = Path.GetFileName(path);
                        try { dlg.InitialDirectory = Path.GetDirectoryName(path); } catch { }
                        dlg.Filter = (ext.Length > 1 ? ext.Substring(1).ToUpperInvariant() + " file (*" + ext + ")|*" + ext + "|" : "")
                                     + "All files (*.*)|*.*";
                        dlg.OverwritePrompt = true;
                        if (dlg.ShowDialog(this) == DialogResult.OK) e.ResultFilePath = dlg.FileName;
                        else e.Cancel = true;
                    }
                }
                catch { e.Cancel = true; }
                finally { deferral.Complete(); }
            }));
        }

        // Lock / info icon in the address bar.
        public void ShowSiteInfo()
        {
            if (siteInfo != null && !siteInfo.IsDisposed) { siteInfo.Close(); return; }
            if (Environment.TickCount - siteInfoClosedAt < 300) return;   // the click that just closed it
            var tab = Active;
            string src = Page?.Source;
            string host = HostOf(src);
            bool secure = src != null && src.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            siteInfo = new SiteInfoForm(this, host, secure, host == null ? null : Program.Prefs(host), () => ClearSiteCookies(tab));
            siteInfo.Location = address.PointToScreen(new Point(0, address.Height + D(6)));
            siteInfo.FormClosed += (s, e) => { siteInfoClosedAt = Environment.TickCount; siteInfo = null; };
            siteInfo.Show(this);
        }

        SiteInfoForm siteExt;
        int siteExtClosedAt = -10000;

        // Puzzle icon in the address bar: the extensions on this site, each with an On / Off switch.
        public void ShowSiteExtensions()
        {
            if (siteExt != null && !siteExt.IsDisposed) { siteExt.Close(); return; }
            if (Environment.TickCount - siteExtClosedAt < 300) return;
            string host = HostOf(Page?.Source);
            if (host == null) return;
            siteExt = new SiteInfoForm(this, host, true, Program.Prefs(host), null, true);
            var r = address.ExtRect;
            siteExt.Location = address.PointToScreen(new Point(r.X, address.Height + D(6)));
            siteExt.FormClosed += (s, e) => { siteExtClosedAt = Environment.TickCount; siteExt = null; };
            siteExt.Show(this);
        }

        void UpdateExtIcon()
        {
            bool any = false;
            if (!Program.PrivateMode && HostOf(Page?.Source) != null)
                foreach (var i in Extensions.Loaded.Values) if (i.Enabled && i.Error == null) { any = true; break; }
            address.SetExt(any);
        }

        async void ClearSiteCookies(Tab tab)
        {
            try
            {
                var c = tab?.Core;
                string host = HostOf(c?.Source);
                if (c == null || host == null) return;
                // The whole site: its cookies on every address (mail., accounts., ...) and all stored data
                // (local storage, databases, cache, service workers) of each of its addresses this tab opened.
                string site = SiteOfHost(host);
                foreach (var ck in await c.CookieManager.GetCookiesAsync(null))
                {
                    string d = ck.Domain.TrimStart('.');
                    if (d.Equals(site, StringComparison.OrdinalIgnoreCase) || d.EndsWith("." + site, StringComparison.OrdinalIgnoreCase))
                        c.CookieManager.DeleteCookie(ck);
                }
                var origins = new List<string>(tab.Origins) { new Uri(c.Source).GetLeftPart(UriPartial.Authority) };
                foreach (var o in origins)
                {
                    string oh = HostOf(o);
                    if (oh == null || SiteOfHost(oh) != site) continue;
                    try { await c.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin", "{\"origin\":\"" + o + "\",\"storageTypes\":\"all\"}"); } catch { }
                }
                c.Reload();
            }
            catch { }
        }

        // About page: opens in a new tab.
        async void ShowAbout()
        {
            var t = await AddTabAsync(null, false);
            if (t == null || t.Core == null) return;
            string engine = "";
            try { engine = t.Core.Environment.BrowserVersionString; } catch { }
            t.Core.NavigateToString(AboutHtml(engine));
        }

        string AboutHtml(string engineVersion)
        {
            var st = Program.Settings;
            string[] items =
            {
                Program.PrivateMode
                    ? "<b>Private mode (InPrivate) is on.</b> History, cookies, cache, logins and form data are kept in memory only, never written to disk. Extensions are off. The spy button restarts in normal mode."
                    : "<b>Normal mode</b> (the browser always starts in it). Extensions run. Browsing data is kept in the temporary engine folder while the browser is open, deleted when a tab closes (for its sites) and wiped on exit; only the extensions' own settings are kept, in <code>Extensions\\Data</code>. Third-party cookies cannot be blocked in this mode. The spy button (next to the fire button) restarts in private mode: memory only, no extensions.",
                "<b>Everything is deleted when you close the browser.</b> The temporary engine folder <code>App\\Data\\Session-&lt;number&gt;</code> is removed on exit. If the browser ever crashes, leftovers are removed on the next start.",
                "<b>Fire button</b> (right of the address bar): closes the browser, deletes everything and starts again fresh, in the same mode.",
                "<b>Tracking prevention: " + Settings.LevelName(st.Tracking) + "</b> for all sites (menu &gt; Settings). A site can use its own level from the lock icon; it then runs in a separate private session.",
                "<b>Third-party cookies: " + (st.ThirdParty == "allow" ? "allowed" : "blocked") + (Program.PrivateMode ? "" : " (private mode only)") + ".</b> Cookies from other sites embedded in a page (ads, trackers) cannot follow you between sites. A site can allow them from the lock icon; it then runs in a separate normal session, kept in the temporary Data folder and wiped when its last tab closes and on exit.",
                "<b>Fingerprinting protection: " + (st.Fingerprint == "on" ? "on" : "off") + ".</b> Canvas, WebGL and audio read-outs get tiny invisible noise (different per site and per session), the graphics card shows a common name (also different per site and per session), and CPU and memory show common values. It can be switched off per site.",
                "<b>Secure DNS: " + SecureDns.Name(st.DnsInUse) + ".</b> The browser looks up website names itself, encrypted (DNS over HTTPS) and with no fallback to the Windows DNS, so your internet provider cannot see or change them. Everything goes through it: web pages, Translate, the site panel's IP and server name, AutoDPI tests and the Fastest check. The provider itself is reached by its fixed IP address, so not even its name is looked up through Windows DNS. This works however Windows' DNS is set up.",
                "<b>AutoDPI</b> (the DPI button right of the address bar): turns on by itself the first time a site fails to load, and finds a ByeDPI setting that gets the current site past internet-provider blocking. ByeDPI runs only for this browser, needs no administrator rights, and is used only by sites with AutoDPI on and the servers their pages load from; all other sites connect directly. Name look-ups still use Secure DNS. Tested sites, and sites where you turned it off (it then never turns on by itself again), are kept in memory only and forgotten when the browser closes.",
                "<b>HTTPS first.</b> http:// pages are tried as secure https:// first. Plain http is used only if https does not work.",
                "<b>No password saving and no autofill.</b>",
                "<b>Pop-ups are blocked</b>, except ones you open by clicking. You can allow them per site.",
                "<b>Camera, microphone and location:</b> the browser asks first. <b>Notifications:</b> blocked. Change these per site with the lock icon, which also shows the site's IP address and server name.",
                "<b>Closing a tab forgets its sites:</b> cookies and site storage of every site the tab visited are deleted, unless another open tab still uses that site.",
                "<b>Site choices are forgotten</b> when the browser closes.",
                "<b>Nothing is left on the disk:</b> the temporary engine folder is overwritten with zeros, then deleted. Only settings.ini (your browser settings) stays. Note: SSD drives may internally keep old copies of overwritten data, and Windows itself can keep traces (for example its page file); full-disk encryption (BitLocker) protects against both.",
                "<b>Downloads always ask where to save</b>; nothing is saved automatically.",
                "<b>Translate</b> (translate icon in the address bar, or right-click a page): like Edge, choose the language to translate from and to. The page's text is sent to Google Translate only when you translate, and translated in place; Show original switches back. The page's language is read from the page itself, without sending anything. Your \"translate to\" language and \"Always translate pages from ...\" languages are saved in settings.ini (only language codes, no pages or history).",
                "<b>No background reporting:</b> link-tracking pings, sync and domain reliability reports are turned off.",
                "<b>Only browser settings are saved</b> (settings.ini next to the app): search engine, home page, tracking prevention, third-party cookies, fingerprinting protection, Secure DNS, text size, page zoom and theme, plus the day of the last update check. No browsing data.",
                "<b>Updates:</b> once a day the browser checks github.com/navidlukas/privacy-browser for a newer version (through Secure DNS). A newer version is downloaded silently, its SHA-256 checked, and installed when you close the browser. Your settings and extensions are kept.",
                "<b>Browser version:</b> " + Application.ProductVersion + " &nbsp;·&nbsp; <b>Engine:</b> Microsoft Edge WebView2 " + System.Net.WebUtility.HtmlEncode(engineVersion)
            };
            var sb = new System.Text.StringBuilder();
            sb.Append("<!doctype html><html><head><meta charset='utf-8'><title>About Privacy Browser</title><style>").Append(PageStyle());
            sb.Append("ul{padding-left:22px}li{margin:0 0 12px}</style></head><body><main>");
            sb.Append("<h1>Privacy Browser</h1><p class='dim' style='margin-bottom:24px'>How this browser works and how it is set up.</p><ul>");
            foreach (var it in items) sb.Append("<li>").Append(it).Append("</li>");
            sb.Append("</ul></main></body></html>");
            return sb.ToString();
        }

        static string Hex(Color c) { return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }

        // Page style shared by the About and Settings pages.
        string PageStyle()
        {
            return "body{margin:0;background:" + Hex(P.Content) + ";color:" + Hex(P.Text) + ";font:14px/1.5 'Segoe UI',sans-serif}" +
                   "main{max-width:760px;margin:40px auto;padding:0 24px}h1{font-size:26px;font-weight:600;margin:0 0 4px}" +
                   "h2{font-size:15px;font-weight:600;margin:0 0 2px}.dim{color:" + Hex(P.Dim) + "}p{margin:0}" +
                   "code{background:" + Hex(P.Strip) + ";padding:1px 5px;border-radius:4px}";
        }

        // ---------- Settings page (whole browser) ----------

        async void ShowSettings()
        {
            var open = Tabs.Find(t => t.IsSettings && !t.IsExtensionsPage);
            if (open != null) { SelectTab(open); return; }
            var t = await AddTabAsync(null, false);
            if (t == null || t.Core == null) return;
            t.IsSettings = true;
            t.Core.NavigateToString(SettingsHtml());
        }

        string SettingsHtml()
        {
            var st = Program.Settings;
            string accent = Hex(P.Accent), onText = P.Dark ? "#000" : "#fff";
            var sb = new System.Text.StringBuilder();
            sb.Append("<!doctype html><html><head><meta charset='utf-8'><title>Settings</title><style>").Append(PageStyle());
            sb.Append("section{background:" + Hex(P.Menu) + ";border:1px solid " + Hex(P.Border) + ";border-radius:8px;padding:16px 20px;margin:0 0 16px}");
            sb.Append(".row{display:flex;align-items:center;gap:16px}.row>div:first-child{flex:1}");
            sb.Append(".seg{display:flex;background:" + Hex(P.Strip) + ";border-radius:6px;padding:2px}");
            sb.Append(".seg button{min-width:96px;height:30px;padding:0 14px;border:0;border-radius:5px;background:none;color:inherit;font:inherit;cursor:pointer}");
            sb.Append(".seg button.on{background:" + accent + ";color:" + onText + "}");
            sb.Append(".cards{display:grid;grid-template-columns:repeat(3,1fr);gap:12px;margin-top:12px}");
            sb.Append(".cards button{text-align:left;padding:14px;border-radius:8px;border:2px solid " + Hex(P.Border) + ";background:" + Hex(P.Content) + ";color:inherit;font:inherit;cursor:pointer}");
            sb.Append(".cards button.on{border-color:" + accent + "}.cards b{display:block;margin-bottom:6px}");
            sb.Append("input{width:100%;box-sizing:border-box;margin-top:12px;height:32px;padding:0 12px;border-radius:6px;border:1px solid " + Hex(P.Border) + ";background:" + Hex(P.Address) + ";color:inherit;font:inherit}");
            sb.Append("input:disabled{opacity:.5}");
            sb.Append("select{height:32px;padding:0 8px;border-radius:6px;border:1px solid " + Hex(P.Border) + ";background:" + Hex(P.Address) + ";color:inherit;font:inherit}");
            sb.Append("</style></head><body><main>");
            sb.Append("<h1>Settings</h1><p class='dim' style='margin-bottom:24px'>These apply to every website. Settings for one site are in the lock icon in the address bar.</p>");

            sb.Append("<section><h2>Tracking prevention</h2><p class='dim'>Blocks trackers that follow you across websites. A site can use its own level (lock icon).</p><div class='cards'>");
            Card(sb, st.Tracking, "normal", "Normal", "Blocks harmful trackers and trackers from sites you have not visited. Most sites work as expected.");
            Card(sb, st.Tracking, "strict", "Strict (recommended)", "Blocks most trackers. A few sites may not work fully; give them their own level.");
            Card(sb, st.Tracking, "off", "Off", "No trackers are blocked.");
            sb.Append("</div></section>");

            if (Program.PrivateMode)
                Segment(sb, "Third-party cookies", "Cookies from sites other than the one in the address bar. Blocking them stops trackers following you between sites. A site can allow them (lock icon).",
                    "cookies3p", st.ThirdParty, "Block (recommended)", "block", "Allow", "allow");
            else   // the engine can block them only in private sessions
                sb.Append("<section><h2>Third-party cookies</h2><p class='dim'>Blocked only in private mode (spy button next to the fire button). " +
                          "In normal mode the browser engine cannot block them; tracking prevention still blocks known trackers, and everything is deleted when tabs close and on exit.</p></section>");

            Segment(sb, "Fingerprinting protection", "Adds tiny invisible noise to what sites can read about your graphics, drawing and audio, so they cannot recognise your device. If a site misbehaves, switch it off for that site (lock icon).",
                "fingerprint", st.Fingerprint, "On (recommended)", "on", "Off", "off");

            // Secure DNS: a drop-down, the list is long
            sb.Append("<section><div class='row'><div><h2>Secure DNS (DNS over HTTPS)</h2><p class='dim'>Encrypts website name look-ups, so your internet provider cannot see or change them. " +
                      "If the provider cannot be reached, pages do not load (no fallback). Changes apply straight away.</p>");
            sb.Append("</div><select onchange=\"send('dns',this.value)\">");
            Option(sb, st.Dns, "fastest", "Fastest" + (st.Dns == "fastest" ? " (now " + SecureDns.Name(st.DnsInUse) + ")" : ""));
            foreach (var p in SecureDns.Providers) Option(sb, st.Dns, p[0], p[1] + (p[0] == "cloudflare" ? " (recommended)" : ""));
            Option(sb, st.Dns, "off", "Off (use the Windows DNS)");
            sb.Append("</select></div></section>");

            Segment(sb, "Search engine", "Used in the address bar.", "engine", st.Engine, "DuckDuckGo", "duckduckgo", "Google", "google", "Google ENG", "googleeng");

            sb.Append("<section><div class='row'><div><h2>Home page</h2><p class='dim'>Opens in new tabs.</p></div><div class='seg'>");
            Button(sb, "home", st.Home, "Search engine", "search");
            Button(sb, "home", st.Home, "Empty page", "blank");
            Button(sb, "home", st.Home, "Custom", "custom");
            sb.Append("</div></div><input id='u' placeholder='Type a web address and press Enter' value='" + System.Net.WebUtility.HtmlEncode(st.HomeCustom) + "'" +
                      (st.Home == "custom" ? "" : " disabled") + " onchange=\"send('homeurl',this.value)\"></section>");

            Segment(sb, "Interface text size", "One text size for tabs, address bar, menu and site panel.", "textsize", st.TextSize,
                "Small", "small", "Medium", "medium", "Large", "large", "Extra large", "xlarge");

            Segment(sb, "Default page zoom", "Size of websites in every tab. Ctrl+Plus / Ctrl+Minus still zoom one tab; Ctrl+0 returns to this size.", "zoom", st.Zoom,
                "90%", "90", "100%", "100", "110%", "110", "125%", "125", "150%", "150");

            Segment(sb, "Theme", "Colors of the browser, and of websites that support it.", "theme", st.Theme, "System", "system", "Light", "light", "Dark", "dark");

            sb.Append("<p class='dim'>Changes are saved automatically. No browsing data is saved.</p>");
            sb.Append("<script>function send(k,v){chrome.webview.postMessage(k+'='+v)}</script></main></body></html>");
            return sb.ToString();
        }

        static void Button(System.Text.StringBuilder sb, string key, string current, string label, string value)
        {
            sb.Append("<button" + (current == value ? " class='on'" : "") + " onclick=\"send('" + key + "','" + value + "')\">" + label + "</button>");
        }

        static void Option(System.Text.StringBuilder sb, string current, string value, string label)
        {
            sb.Append("<option value='" + value + "'" + (current == value ? " selected" : "") + ">" + label + "</option>");
        }

        static void Card(System.Text.StringBuilder sb, string current, string value, string title, string text)
        {
            sb.Append("<button" + (current == value ? " class='on'" : "") + " onclick=\"send('tracking','" + value + "')\"><b>" + title + "</b><span class='dim'>" + text + "</span></button>");
        }

        // A section with a title, a line of help and a row of choices. pairs = label, value, ...
        static void Segment(System.Text.StringBuilder sb, string title, string help, string key, string current, params string[] pairs)
        {
            sb.Append("<section><div class='row'><div><h2>" + title + "</h2><p class='dim'>" + help + "</p></div><div class='seg'>");
            for (int i = 0; i < pairs.Length; i += 2) Button(sb, key, current, pairs[i], pairs[i + 1]);
            sb.Append("</div></div></section>");
        }

        // Only the Settings page may change settings: other pages' messages are ignored.
        void OnSettingsMessage(Tab tab, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (!tab.IsSettings || HostOf(e.Source) != null) return;   // never from a website
            string msg;
            try { msg = e.TryGetWebMessageAsString(); } catch { return; }
            int i = msg.IndexOf('=');
            if (i <= 0) return;
            string key = msg.Substring(0, i), value = msg.Substring(i + 1);
            if (key.StartsWith("ext-")) { if (tab.IsExtensionsPage) OnExtensionMessage(key, value); return; }
            if (!Program.Settings.Set(key, key == "homeurl" ? value : value.ToLowerInvariant())) return;
            if (key == "homeurl" && value.Trim().Length > 0) Program.Settings.Home = "custom";
            if (key == "dns" && Program.Settings.Dns == "fastest") Program.UpdateFastestDns(0);
            if (key == "dns") SecureDns.ClearCache();
            Program.ApplySettingsAll();
        }

        async void LoadFavicon(Tab tab)
        {
            try
            {
                var core = tab.Core;
                if (core == null) return;
                Image img = null;
                if (!string.IsNullOrEmpty(core.FaviconUri))
                {
                    using (var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png))
                    using (var ms = new MemoryStream())
                    {
                        if (stream != null) await stream.CopyToAsync(ms);
                        if (ms.Length > 0)
                        {
                            ms.Position = 0;
                            using (var src = Image.FromStream(ms)) img = new Bitmap(src, D(16), D(16));
                        }
                    }
                }
                var old = tab.Icon;
                tab.Icon = img;
                if (old != null) old.Dispose();
                strip.Invalidate();
            }
            catch { }
        }

        void SetFullscreen(bool on)
        {
            if (on == fullscreen) return;
            fullscreen = on;
            if (on)
            {
                savedState = WindowState;
                strip.Visible = toolbar.Visible = false;
                FormBorderStyle = FormBorderStyle.None;
                if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
                WindowState = FormWindowState.Maximized;
            }
            else
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                WindowState = savedState;
                strip.Visible = toolbar.Visible = true;
            }
        }

        // ---------- Menu ----------

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            m.Items.Add(Item("New tab", "Ctrl+T", NewTab));
            m.Items.Add(Item("New window", "Ctrl+N", () => Program.OpenWindow(null)));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Item("Zoom in", "Ctrl+Plus", () => Zoom(1.1)));
            m.Items.Add(Item("Zoom out", "Ctrl+Minus", () => Zoom(1 / 1.1)));
            m.Items.Add(miZoomReset = Item("Reset zoom", "Ctrl+0", () => Zoom(0)));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Item("Print...", "Ctrl+P", Print));
            m.Items.Add(Item("Find on page...", "Ctrl+F", Find));
            m.Items.Add(new ToolStripSeparator());

            m.Items.Add(Item("Settings", null, ShowSettings));

            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Item("About Privacy Browser", null, ShowAbout));
            m.Items.Add(Item("Exit", null, Program.ExitAll));

            m.Opening += (s, e) =>
            {
                double z = Page != null ? Active.View.ZoomFactor : Program.Settings.ZoomFactor;
                miZoomReset.Text = "Reset zoom (" + Math.Round(z * 100) + "%)";
            };
            return m;
        }

        static ToolStripMenuItem Item(string text, string keys, Action onClick)
        {
            var it = new ToolStripMenuItem(text);
            if (keys != null) it.ShortcutKeyDisplayString = keys;
            if (onClick != null) it.Click += (s, e) => onClick();
            return it;
        }

        // The ... button toggles the menu.
        void ShowMenu()
        {
            if (menu.Visible) { menu.Close(); return; }
            // The click that just closed the menu (on this button) must not reopen it.
            if (Environment.TickCount - menuClosedAt < 300) return;
            menu.Show(btnMenu, new Point(btnMenu.Width, btnMenu.Height), ToolStripDropDownDirection.BelowLeft);
        }

        // Clicks inside the web page are not seen by the menu, so watch the mouse while it is open.
        void CloseMenuOnOutsideClick()
        {
            if (!menu.Visible || Control.MouseButtons == MouseButtons.None) return;
            var pt = Cursor.Position;
            if (menu.Bounds.Contains(pt)) return;
            foreach (ToolStripItem it in menu.Items)
            {
                var mi = it as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems && mi.DropDown.Visible && mi.DropDown.Bounds.Contains(pt)) return;
            }
            if (btnMenu.RectangleToScreen(btnMenu.ClientRectangle).Contains(pt)) return;   // the button toggles it
            menu.Close();
        }

        void Zoom(double factor)
        {
            if (Page == null) return;
            var v = Active.View;
            v.ZoomFactor = factor <= 0 ? Program.Settings.ZoomFactor : Math.Max(0.25, Math.Min(5.0, v.ZoomFactor * factor));
        }

        void Print()
        {
            Page?.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
        }

        void Find()
        {
            if (Page == null) return;
            FocusPage();
            BeginInvoke((Action)(() => SendKeys.Send("^f")));
        }

        // ---------- Theme ----------

        // Theme and tracking prevention of a tab's private session.
        static void ApplyProfile(CoreWebView2 core, string level)
        {
            var theme = Program.Settings.Theme;
            core.Profile.PreferredColorScheme =
                theme == "light" ? CoreWebView2PreferredColorScheme.Light :
                theme == "dark" ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Auto;
            core.Profile.PreferredTrackingPreventionLevel =
                level == "off" ? CoreWebView2TrackingPreventionLevel.None :
                level == "normal" ? CoreWebView2TrackingPreventionLevel.Balanced : CoreWebView2TrackingPreventionLevel.Strict;
        }

        double appliedZoom;

        public void ApplySettings()
        {
            P = Palette.Get(Palette.IsDark(Program.Settings.Theme));
            ApplyTextSize();
            BackColor = P.Strip;
            toolbar.BackColor = P.Toolbar;
            content.BackColor = P.Content;
            address.ApplyTheme();
            foreach (Control c in toolbar.Controls) c.Invalidate();
            strip.Invalidate();
            ToolStripManager.Renderer = new MenuRenderer(P);
            bool zoomChanged = appliedZoom != Program.Settings.ZoomFactor;
            appliedZoom = Program.Settings.ZoomFactor;
            foreach (var t in Tabs.ToArray())
            {
                if (!t.View.IsDisposed)
                {
                    t.View.DefaultBackgroundColor = P.Content;
                    if (zoomChanged) t.View.ZoomFactor = Program.Settings.ZoomFactor;
                }
                var c = t.Core;
                if (c == null) continue;
                string host = HostOf(c.Source);
                if (host != null && Program.SessionFor(host) != t.Session) { SwitchSession(t, c.Source); continue; }   // its session changed
                ApplyProfile(c, t.Level);
                var _ = RefreshScript(t);
                if (t.IsSettings) c.NavigateToString(t.IsExtensionsPage ? ExtensionsHtml() : SettingsHtml());   // show new values
            }
            SetDarkTitleBar(P.Dark);
        }

        // Dark window frame/shadow to match the theme.
        void SetDarkTitleBar(bool dark)
        {
            if (IsHandleCreated) Native.SetDwm(Handle, 20, dark ? 1 : 0);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (P != null) SetDarkTitleBar(P.Dark);
            // Recalculate the frame so the Windows title bar is removed.
            Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
        }

        // ---------- No Windows title bar: tabs sit at the top ----------

        protected override void WndProc(ref Message m)
        {
            const int WM_NCCALCSIZE = 0x83, WM_NCHITTEST = 0x84;
            const int HTCLIENT = 1, HTCAPTION = 2, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;

            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero && FormBorderStyle != FormBorderStyle.None)
            {
                var before = (Native.NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(Native.NCCALCSIZE_PARAMS));
                base.WndProc(ref m);   // keeps the side and bottom borders (resize + shadow)
                var p = (Native.NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(Native.NCCALCSIZE_PARAMS));
                // Remove the title bar: the page area starts at the window's top edge.
                // A maximized window hangs over the screen edges by its frame size, so there
                // the top is the top of the screen's work area (decided from the size itself,
                // which is always correct, unlike the window state during a resize).
                var r = before.R0;
                var mi = new Native.MONITORINFO { Size = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
                bool maximized = Native.GetMonitorInfo(Native.MonitorFromRect(ref r, 2), ref mi) &&
                                 r.Left < mi.Work.Left && r.Right > mi.Work.Right && r.Top < mi.Work.Top;
                p.R0.Top = maximized ? mi.Work.Top : r.Top;
                Marshal.StructureToPtr(p, m.LParam, false);
                m.Result = IntPtr.Zero;
                return;
            }

            if (m.Msg == WM_NCHITTEST && FormBorderStyle != FormBorderStyle.None)
            {
                base.WndProc(ref m);
                if ((int)m.Result != HTCLIENT) return;
                var pt = PointToClient(Native.PointFromLParam(m.LParam));
                if (WindowState != FormWindowState.Maximized && pt.Y < D(5))
                    m.Result = (IntPtr)(pt.X < D(12) ? HTTOPLEFT : pt.X > ClientSize.Width - D(12) ? HTTOPRIGHT : HTTOP);
                else if (strip.Visible && pt.Y < strip.Height)
                    m.Result = (IntPtr)HTCAPTION;   // drag to move, double-click to maximize, snap
                return;
            }

            base.WndProc(ref m);
        }

        // ---------- Keyboard ----------

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Control | Keys.T:
                    NewTab(); return true;
                case Keys.Control | Keys.W:
                case Keys.Control | Keys.F4:
                    BeginInvoke((Action)(() => { if (Active != null) CloseTab(Active); })); return true;
                case Keys.Control | Keys.N:
                    BeginInvoke((Action)(() => Program.OpenWindow(null))); return true;
                case Keys.Control | Keys.L:
                case Keys.Alt | Keys.D:
                case Keys.F6:
                    FocusAddress(); return true;
                case Keys.F5:
                case Keys.Control | Keys.R:
                    Page?.Reload(); return true;
                case Keys.Alt | Keys.Left:
                    Page?.GoBack(); return true;
                case Keys.Alt | Keys.Right:
                    Page?.GoForward(); return true;
                case Keys.Control | Keys.Tab:
                    NextTab(1); return true;
                case Keys.Control | Keys.Shift | Keys.Tab:
                    NextTab(-1); return true;
                case Keys.Control | Keys.P:
                    Print(); return true;
                case Keys.Control | Keys.D0:
                case Keys.Control | Keys.NumPad0:
                    Zoom(0); return true;   // back to the default page zoom
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
