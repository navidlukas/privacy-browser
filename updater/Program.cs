using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

// Installs a downloaded Privacy Browser update (no window, no logs):
//   updater.exe --pid N --app "App folder" --staged "new App folder" --update "Data\Update" [--relaunch]
// Waits for the browser to close, backs up each file it replaces, copies the new files over the App
// folder and puts the old ones back if anything fails. settings.ini and everything outside App are
// left alone. Data\Update is removed afterwards.
static class Program
{
    static void Main(string[] args)
    {
        var a = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
            if (args[i].StartsWith("--")) a[args[i].Substring(2)] = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "";

        string app, staged, update, pidText;
        if (!a.TryGetValue("app", out app) || !a.TryGetValue("staged", out staged) || !a.TryGetValue("update", out update)) return;
        int pid;
        if (a.TryGetValue("pid", out pidText) && int.TryParse(pidText, out pid))
            try { using (var p = Process.GetProcessById(pid)) p.WaitForExit(120000); } catch { }
        // Any other browser window still running from this folder (fire / spy restarts) must close too.
        for (int i = 0; i < 240 && Running(app); i++) Thread.Sleep(500);
        Thread.Sleep(1000);

        string backup = Path.Combine(update, "backup");
        var replaced = new List<string>();
        bool ok = !Running(app);
        if (ok)
        {
            try
            {
                foreach (var file in Directory.GetFiles(staged, "*", SearchOption.AllDirectories))
                {
                    string rel = file.Substring(staged.TrimEnd('\\').Length + 1);
                    if (string.Equals(rel, "settings.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    string target = Path.Combine(app, rel);
                    if (File.Exists(target))
                    {
                        string bak = Path.Combine(backup, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(bak));
                        Copy(target, bak);
                    }
                    replaced.Add(rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    Copy(file, target);
                }
                ok = File.Exists(Path.Combine(app, "PrivacyBrowser.exe"));
            }
            catch { ok = false; }
            if (!ok)
                foreach (var rel in replaced)
                    try { string bak = Path.Combine(backup, rel); if (File.Exists(bak)) Copy(bak, Path.Combine(app, rel)); } catch { }
        }

        try { Directory.Delete(update, true); } catch { }   // also deletes this updater's own copy once it exits (best effort)
        if (a.ContainsKey("relaunch"))
            try { Process.Start(new ProcessStartInfo(Path.Combine(app, "PrivacyBrowser.exe")) { UseShellExecute = false, WorkingDirectory = app }); } catch { }
        // This copy of updater.exe is still running inside Data\Update: remove it a moment after exiting.
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + update + "\"")
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch { }
    }

    // A browser from this App folder is still running.
    static bool Running(string app)
    {
        string exe = Path.Combine(app, "PrivacyBrowser.exe");
        foreach (var p in Process.GetProcessesByName("PrivacyBrowser"))
            try { using (p) if (string.Equals(p.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true; } catch { }
        return false;
    }

    static void Copy(string from, string to)
    {
        for (int i = 0; ; i++)
        {
            try { File.Copy(from, to, true); return; }
            catch { if (i >= 20) throw; Thread.Sleep(500); }
        }
    }
}
