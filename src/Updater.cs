using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PrivacyBrowser
{
    // Silent update, once a day (normal mode only). The browser reads a small version file from
    // github.com/navidlukas/privacy-browser through Secure DNS, downloads a newer zip in the background,
    // checks its SHA-256 and keeps it ready in Data\Update. updater.exe swaps it in after the browser
    // closes (or before it opens, if one is still waiting). No logs; only the date of the last check
    // is saved (settings.ini). Settings, extensions and their data are never touched.
    static class Updater
    {
        const string Base = "https://raw.githubusercontent.com/navidlukas/privacy-browser/main/download/";
        const string VersionUrl = Base + "latest.txt";                 // "1.2.0 <sha256 of the zip>"
        const string ZipUrl = Base + "PrivacyBrowser-Windows.zip";
        const string Exe = "PrivacyBrowser.exe";

        static readonly string Dir = Path.Combine(Program.DataRoot, "Update");
        static readonly string ReadyFile = Path.Combine(Dir, "ready.txt");   // version, then the staged App folder
        static int running;

        public static Version Current
        {
            get { var v = Assembly.GetExecutingAssembly().GetName().Version; return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }
        }

        // Started once at launch; checks now if a day has passed, then again every hour while the browser is open.
        public static void Start()
        {
            if (Program.PrivateMode) return;
            var t = new System.Windows.Forms.Timer { Interval = 60 * 60 * 1000 };
            t.Tick += (s, e) => CheckIfDue();
            t.Start();
            Task.Delay(30000).ContinueWith(_ => CheckIfDue());
        }

        static void CheckIfDue()
        {
            string today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            if (Program.Settings.LastUpdateCheck == today || Ready() != null) return;
            if (System.Threading.Interlocked.Exchange(ref running, 1) == 1) return;
            Program.Settings.LastUpdateCheck = today;
            Program.Settings.Save();
            Task.Run(async () => { try { await Check(); } catch { Clean(false); } finally { running = 0; } });
        }

        static async Task Check()
        {
            var parts = Encoding.UTF8.GetString(await SecureHttp.Download(new Uri(VersionUrl), 20000)).Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            Version latest;
            if (parts.Length < 2 || !Version.TryParse(parts[0], out latest) || latest <= Current) return;
            string sum = parts[1].ToLowerInvariant();
            if (!Regex.IsMatch(sum, "^[0-9a-f]{64}$")) return;

            byte[] zip = await SecureHttp.Download(new Uri(ZipUrl), 300000);
            using (var sha = SHA256.Create())
                if (BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", "").ToLowerInvariant() != sum) return;   // damaged or changed: ignored

            Clean(false);
            string staged = Path.Combine(Dir, "staged");
            Directory.CreateDirectory(staged);
            using (var z = new ZipArchive(new MemoryStream(zip)))
                foreach (var e in z.Entries)
                {
                    string target = Path.GetFullPath(Path.Combine(staged, e.FullName));
                    if (!target.StartsWith(staged + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;   // unsafe path
                    if (e.Name.Length == 0) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    e.ExtractToFile(target, true);
                }
            var found = Directory.GetFiles(staged, Exe, SearchOption.AllDirectories);
            if (found.Length == 0 || !File.Exists(Path.Combine(Path.GetDirectoryName(found[0]), "updater.exe"))) { Clean(false); return; }
            File.WriteAllLines(ReadyFile, new[] { latest.ToString(), Path.GetDirectoryName(found[0]) });
        }

        // The staged App folder of a newer version that is ready to install, or null.
        static string Ready()
        {
            try
            {
                var l = File.ReadAllLines(ReadyFile);
                Version v;
                if (l.Length >= 2 && Version.TryParse(l[0], out v) && v > Current && File.Exists(Path.Combine(l[1], Exe))) return l[1];
            }
            catch { }
            return null;
        }

        // Hands a waiting update to updater.exe, which installs it once this browser has closed.
        // relaunch: open the browser again afterwards (used when an update is still waiting at start).
        public static bool Install(bool relaunch)
        {
            if (Program.PrivateMode) return false;
            string staged = Ready();
            if (staged == null) { if (Directory.Exists(Dir)) Clean(true); return false; }
            try
            {
                // updater.exe runs from a copy outside the App folder, so it can replace the App's own copy too.
                string runner = Path.Combine(Dir, "updater.exe");
                File.Copy(Path.Combine(staged, "updater.exe"), runner, true);
                Process.Start(new ProcessStartInfo(runner,
                    "--pid " + Process.GetCurrentProcess().Id + " --app \"" + Program.AppDir.TrimEnd('\\') + "\" --staged \"" + staged +
                    "\" --update \"" + Dir + "\"" + (relaunch ? " --relaunch" : "")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir })?.Dispose();
                return true;
            }
            catch { Clean(true); return false; }
        }

        static void Clean(bool all)
        {
            try
            {
                if (all) { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); return; }
                if (File.Exists(ReadyFile)) File.Delete(ReadyFile);
                string staged = Path.Combine(Dir, "staged");
                if (Directory.Exists(staged)) Directory.Delete(staged, true);
            }
            catch { }
        }
    }
}
