using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace PrivacyBrowser
{
    static class Program
    {
        public static readonly string AppDir = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string DataRoot = Path.Combine(AppDir, "Data");
        public static string SessionDir;
        public static Settings Settings;
        public static readonly List<BrowserForm> Windows = new List<BrowserForm>();
        public static readonly HashSet<string> HttpAllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static readonly Dictionary<string, SitePrefs> sitePrefs = new Dictionary<string, SitePrefs>(StringComparer.OrdinalIgnoreCase);
        static Task<CoreWebView2Environment> envTask;
        static readonly HashSet<int> browserPids = new HashSet<int>();

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // An unexpected error shows a message instead of closing the browser.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ShowError(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ShowError(e.ExceptionObject as Exception);

            // Started by the fire button: the old browser may still be saving extension settings.
            // Always starts in normal mode; "--private" only comes from the spy button.
            int old = 0;
            string startUrl = null;
            foreach (var a in args)
            {
                if (a.StartsWith("--after=")) int.TryParse(a.Substring(8), out old);
                else if (a == "--private") PrivateMode = true;
                else if (startUrl == null) startUrl = a;
            }

            Settings = Settings.Load(Path.Combine(AppDir, "settings.ini"));

            // A downloaded update still waiting (the last close could not install it): install it, then reopen.
            if (old == 0 && !PrivateMode && Updater.Install(true)) return;

            // Remove leftovers from a previous run that crashed, then create this run's folder.
            CleanStaleSessions();
            SessionDir = Path.Combine(DataRoot, "Session-" + Process.GetCurrentProcess().Id);
            try
            {
                Directory.CreateDirectory(SessionDir);
                new DirectoryInfo(DataRoot).Attributes |= FileAttributes.Hidden;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Cannot create the Data folder next to the app.\n\n" + ex.Message,
                    "Privacy Browser", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            // The window opens straight away; the engine starts once saved extension settings are in place.
            // After the fire / spy button it waits only until the old browser has saved them (not for its whole clean-up);
            // private mode has none to wait for.
            engineReady = Task.Run(() =>
            {
                if (old > 0 && !PrivateMode) WaitForSaved(old);
                if (!PrivateMode) Extensions.Restore();
            });
            // Extensions act on sessions through any tab of them that is still open.
            Extensions.LiveProfile = name =>
            {
                foreach (var w in Windows) foreach (var t in w.Tabs)
                    if (t.ProfileName == name && t.Core != null) return t.Core.Profile;
                return null;
            };
            AutoDpi.Start();
            LocalProxy.Start();
            // While the engine starts: open the Secure DNS connection and look up the search engine, so the first page does not wait.
            Task.Run(async () => { try { await SecureDns.Resolve(new Uri(Settings.EngineHome).Host); } catch { } });
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
            OpenWindow(startUrl);
            if (Settings.Dns == "fastest" && Settings.DnsFastestDay != DateTime.UtcNow.ToString("yyyy-MM-dd")) UpdateFastestDns(20000);   // once a day
            Updater.Start();
            Application.Run();
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            LocalProxy.Stop();
            AutoDpi.Stop();

            DeleteSession();
            if (!restarting) Updater.Install(false);   // a downloaded update goes in now that the browser has closed
        }

        static bool restarting;

        static string SavedEvent(int pid) { return "Local\\PrivacyBrowser-saved-" + pid; }

        // Waits (at most 15 s) until the old browser has saved extension settings, or has closed.
        static void WaitForSaved(int pid)
        {
            try
            {
                using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, SavedEvent(pid)))
                using (var p = Process.GetProcessById(pid))
                {
                    var sw = Stopwatch.StartNew();
                    while (!ev.WaitOne(100) && !p.HasExited && sw.ElapsedMilliseconds < 15000) { }
                }
            }
            catch { }
        }

        static void ShowError(Exception ex)
        {
            try
            {
                MessageBox.Show("Something went wrong:\n\n" + (ex == null ? "unknown error" : ex.GetType().Name + ": " + ex.Message) +
                    "\n\nThe browser keeps running. Please tell the developer what you were doing.", "Privacy Browser",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch { }
        }

        // Fire button: start a fresh copy (new, empty session), then close this one.
        // This copy still deletes its own data on exit, as always.
        // Normal mode (default, extensions on) or private mode (InPrivate, memory only, no extensions).
        public static bool PrivateMode;

        // Fire button: restart in the same mode; spy button: restart in the other mode.
        public static void Restart(bool privateMode)
        {
            try
            {
                Native.AllowSetForegroundWindow(-1);   // let the new window come to the front
                // The new browser waits until this one has saved extension settings and closed.
                Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                    "--after=" + Process.GetCurrentProcess().Id + (privateMode ? " --private" : "")) { UseShellExecute = false })?.Dispose();
            }
            catch { }
            restarting = true;
            ExitAll();
        }

        // Site choices belong to the whole site (mail.google.com and accounts.google.com share google.com's),
        // so a sign-in that moves between a site's addresses stays in one session.
        static string SiteKey(string host) { return BrowserForm.SiteOfHost(host); }

        static bool TryPrefs(string host, out SitePrefs p)
        {
            p = null;
            return host != null && sitePrefs.TryGetValue(SiteKey(host), out p);
        }

        // Tracking prevention level for a site: its own choice, else the browser default.
        public static string TrackingFor(string host)
        {
            SitePrefs p;
            return TryPrefs(host, out p) && p.Tracking != null ? p.Tracking : Settings.Tracking;
        }

        // Third-party cookies allowed for a site: its own choice, else the browser default.
        // Only private mode can block them, so in normal mode this never splits a site into its own session.
        public static bool Allow3pFor(string host)
        {
            if (!PrivateMode) return false;
            SitePrefs p;
            return TryPrefs(host, out p) && p.ThirdParty != null ? p.ThirdParty == "allow" : Settings.ThirdParty == "allow";
        }

        // Random per browser run: fingerprint noise changes after every restart.
        static readonly string sessionSecret = Guid.NewGuid().ToString("N");

        // Settings for the fingerprinting script: browser default plus sites with their own choice.
        public static string FingerprintConfig()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"def\":").Append(Settings.Fingerprint == "on" ? "true" : "false");
            sb.Append(",\"secret\":\"").Append(sessionSecret).Append("\",\"sites\":{");
            bool first = true;
            foreach (var kv in sitePrefs)
            {
                if (kv.Value.Fingerprint == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key.ToLowerInvariant()).Append("\":").Append(kv.Value.Fingerprint == "on" ? "true" : "false");
            }
            return sb.Append("}}").ToString();
        }

        // Extensions switched off for a site (lock icon; normal mode only, forgotten on exit): their folder names, sorted.
        public static string ExtOffFor(string host)
        {
            SitePrefs p;
            if (PrivateMode || !TryPrefs(host, out p) || p.ExtOff.Count == 0) return "";
            var list = new List<string>(p.ExtOff);
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join(",", list);
        }

        // Sites with the same extensions off share one session: named by a short code of that list.
        public static string ExtOffSuffix(string extOff, string prefix)
        {
            if (string.IsNullOrEmpty(extOff)) return "";
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var h = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(extOff.ToLowerInvariant()));
                return prefix + BitConverter.ToString(h, 0, 4).Replace("-", "").ToLowerInvariant();
            }
        }

        // The session a site belongs in, e.g. "strict", "normal+3p" or "strict+nx" (no extensions).
        public static string SessionFor(string host)
        {
            return TrackingFor(host) + ExtOffSuffix(ExtOffFor(host), "+x") + (Allow3pFor(host) ? "+3p" : "");
        }

        public static SitePrefs Prefs(string host)
        {
            SitePrefs p;
            string key = SiteKey(host);
            if (!sitePrefs.TryGetValue(key, out p)) { p = new SitePrefs(); sitePrefs[key] = p; }
            return p;
        }

        public static void OpenWindow(string url)
        {
            var f = new BrowserForm(url);
            Windows.Add(f);
            f.FormClosed += (s, e) =>
            {
                Windows.Remove(f);
                if (Windows.Count == 0) Application.ExitThread();
            };
            f.Show();
        }

        public static bool Exiting;   // closing everything: all data is wiped on exit anyway

        public static void ExitAll()
        {
            Exiting = true;
            foreach (var w in Windows.ToArray()) w.Close();
        }

        // One shared engine for all tabs and windows = lowest memory use.
        public static Task<CoreWebView2Environment> GetEnvironment()
        {
            return envTask ?? (envTask = CreateEnvironment());
        }

        static Task engineReady = Task.CompletedTask;

        static async Task<CoreWebView2Environment> CreateEnvironment()
        {
            await engineReady;
            return await CoreWebView2Environment.CreateAsync(null, SessionDir, new CoreWebView2EnvironmentOptions(
                "--no-pings --disable-domain-reliability --disable-sync" + LocalProxy.EngineArgs()) { AreBrowserExtensionsEnabled = !PrivateMode });
        }

        // "Fastest" Secure DNS: measure the providers in the background; used from the next start.
        public static async void UpdateFastestDns(int delayMs)
        {
            try
            {
                await Task.Delay(delayMs);
                string key = await SecureDns.FindFastest();
                if (key != null) { Settings.DnsFastest = key; Settings.DnsFastestDay = DateTime.UtcNow.ToString("yyyy-MM-dd"); Settings.Save(); }
            }
            catch { }
        }

        public static void NoteBrowserPid(int pid)
        {
            if (pid > 0) browserPids.Add(pid);
        }

        public static void ApplySettingsAll()
        {
            Settings.Save();
            foreach (var w in Windows.ToArray()) w.ApplySettings();
        }

        static void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.General || Settings.Theme != "system") return;
            foreach (var w in Windows.ToArray())
                if (w.IsHandleCreated) w.BeginInvoke((Action)w.ApplySettings);
        }

        // Wait for the engine to shut down, then wipe everything it wrote.
        static void DeleteSession()
        {
            foreach (var pid in browserPids)
            {
                try { using (var p = Process.GetProcessById(pid)) p.WaitForExit(5000); } catch { }
            }
            if (!PrivateMode) Extensions.Save();   // only the extensions' own settings, before everything else is wiped
            try { using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, SavedEvent(Process.GetCurrentProcess().Id))) ev.Set(); } catch { }
            for (int i = 0; i < 20 && Directory.Exists(SessionDir); i++)
            {
                try
                {
                    foreach (var f in Directory.GetFiles(SessionDir, "*", SearchOption.AllDirectories)) Wipe(f);
                    Directory.Delete(SessionDir, true);
                }
                catch { Thread.Sleep(250); }
            }
            try
            {
                if (Directory.Exists(DataRoot) && Directory.GetFileSystemEntries(DataRoot).Length == 0)
                    Directory.Delete(DataRoot);
            }
            catch { }
        }

        // Overwrites a file with zeros before deleting it, so its old content is not left on the disk.
        // (Best effort: on SSDs the drive itself may keep old copies; see About.)
        public static void Wipe(string file)
        {
            try
            {
                if (!File.Exists(file)) return;
                File.SetAttributes(file, FileAttributes.Normal);
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    var zeros = new byte[65536];
                    for (long left = fs.Length; left > 0; left -= zeros.Length)
                        fs.Write(zeros, 0, (int)Math.Min(zeros.Length, left));
                    fs.Flush(true);
                }
                File.Delete(file);
            }
            catch { }
        }

        static void CleanStaleSessions()
        {
            if (!Directory.Exists(DataRoot)) return;
            string me = Process.GetCurrentProcess().ProcessName;
            foreach (var dir in Directory.GetDirectories(DataRoot, "Session-*"))
            {
                int pid;
                if (int.TryParse(Path.GetFileName(dir).Substring(8), out pid) && IsRunning(pid, me)) continue;
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) Wipe(f);
                    Directory.Delete(dir, true);
                }
                catch { }
            }
        }

        static bool IsRunning(int pid, string name)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    return string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    // Only browser preferences are stored (settings.ini next to the exe). No browsing data.
    class Settings
    {
        public string Engine = "duckduckgo";   // duckduckgo | google | googleeng (Google in English, US results)
        public string Theme = "system";        // system | light | dark
        public string Tracking = "strict";     // strict | normal | off
        public string ThirdParty = "block";    // block | allow   (third-party cookies)
        public string Fingerprint = "on";      // on | off        (fingerprinting protection)
        public string TextSize = "large";      // small | medium | large | xlarge   (browser interface)
        public string Zoom = "100";            // 90 | 100 | 110 | 125 | 150      (web pages, percent)
        public string Dns = "cloudflare";      // off | fastest | a SecureDns provider key
        public string DnsFastest = "";         // last measured fastest provider
        public string Home = "search";         // search | blank | custom
        public string HomeCustom = "";
        public string TranslateTo = "en";     // Translate: the language pages are translated to
        public string LastUpdateCheck = "";
        public string DnsFastestDay = "";      // day the Fastest DNS check last ran (yyyy-MM-dd, UTC)    // day of the last update check (yyyy-MM-dd, UTC)
        string path;

        public static Settings Load(string path)
        {
            var s = new Settings { path = path };
            try
            {
                if (File.Exists(path))
                {
                    foreach (var line in File.ReadAllLines(path))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim().ToLowerInvariant();
                        string raw = line.Substring(i + 1).Trim(), v = raw.ToLowerInvariant();
                        s.Set(k, k == "homeurl" || k.StartsWith("translate") ? raw : v);
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            lock (this)
            try { File.WriteAllLines(path, new[] { "engine=" + Engine, "theme=" + Theme, "tracking=" + Tracking, "cookies3p=" + ThirdParty, "fingerprint=" + Fingerprint, "textsize=" + TextSize, "zoom=" + Zoom, "dns=" + Dns, "dnsfastest=" + DnsFastest, "home=" + Home, "homeurl=" + HomeCustom, "translateto=" + TranslateTo, "translatealways=" + string.Join(",", Translator.AlwaysFrom), "lastupdatecheck=" + LastUpdateCheck, "dnsfastestday=" + DnsFastestDay }); } catch { }
        }

        // Sets one value if it is valid (used by settings.ini and the Settings page). Returns false if not.
        public bool Set(string key, string value)
        {
            switch (key)
            {
                case "engine": if (value != "duckduckgo" && value != "google" && value != "googleeng") return false; Engine = value; return true;
                case "theme": if (value != "system" && value != "light" && value != "dark") return false; Theme = value; return true;
                case "tracking": if (value != "strict" && value != "normal" && value != "off") return false; Tracking = value; return true;
                case "cookies3p": if (value != "block" && value != "allow") return false; ThirdParty = value; return true;
                case "fingerprint": if (value != "on" && value != "off") return false; Fingerprint = value; return true;
                case "textsize": if (Array.IndexOf(TextSizes, value) < 0) return false; TextSize = value; return true;
                case "zoom": if (Array.IndexOf(Zooms, value) < 0) return false; Zoom = value; return true;
                case "dns": if (value != "off" && value != "fastest" && !SecureDns.IsProvider(value)) return false; Dns = value; return true;
                case "dnsfastest": if (!SecureDns.IsProvider(value)) return false; DnsFastest = value; return true;
                case "home": if (value != "search" && value != "blank" && value != "custom") return false; Home = value; return true;
                case "lastupdatecheck": LastUpdateCheck = value ?? ""; return true;
                case "dnsfastestday": DnsFastestDay = value ?? ""; return true;
                case "homeurl": HomeCustom = (value ?? "").Trim(); return true;
                case "translateto": if (!Translator.IsLanguage(value)) return false; TranslateTo = value; return true;
                case "translatealways":
                    Translator.AlwaysFrom.Clear();
                    foreach (var l in value.Split(',')) if (Translator.IsLanguage(l.Trim())) Translator.AlwaysFrom.Add(l.Trim());
                    return true;
            }
            return false;
        }

        public static readonly string[] TextSizes = { "small", "medium", "large", "xlarge" };
        public static readonly string[] Zooms = { "90", "100", "110", "125", "150" };

        // One text size for the whole interface: 9, 10, 11 or 12 pt.
        public float TextPt { get { return 9 + Array.IndexOf(TextSizes, TextSize); } }
        public double ZoomFactor { get { return int.Parse(Zoom) / 100.0; } }

        // The provider to use: the chosen one, or the measured fastest (Cloudflare until measured).
        public string DnsInUse
        {
            get { return Dns != "fastest" ? Dns : SecureDns.IsProvider(DnsFastest) ? DnsFastest : "cloudflare"; }
        }

        public static string LevelName(string level)
        {
            return level == "off" ? "Off" : level == "normal" ? "Normal" : "Strict";
        }

        public string EngineHome
        {
            get { return Engine == "google" ? "https://www.google.com/" : Engine == "googleeng" ? "https://www.google.com/?hl=en&gl=US" : "https://duckduckgo.com/"; }
        }

        // Home button and new tabs.
        public string HomeUrl
        {
            get
            {
                if (Home == "blank") return "about:blank";
                if (Home == "custom" && HomeCustom.Length > 0) return BrowserForm.ToUrl(HomeCustom);
                return EngineHome;
            }
        }

        public string SearchUrl(string query)
        {
            return (Engine == "google" ? "https://www.google.com/search?q=" :
                    Engine == "googleeng" ? "https://www.google.com/search?hl=en&gl=US&ie=UTF-8&q=" : "https://duckduckgo.com/?q=")
                   + Uri.EscapeDataString(query);
        }
    }
}
