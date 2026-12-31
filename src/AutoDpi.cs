using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PrivacyBrowser
{
    // AutoDPI: gets past internet-provider blocking (DPI) with ByeDPI (App\ByeDPI\ciadpi.exe).
    // ByeDPI runs as a local SOCKS4 proxy used only by this browser. With SOCKS4 the browser looks up
    // names itself through Secure DNS and gives ByeDPI only IP addresses, so no look-up leaks.
    // ByeDPI changes traffic only for AutoDPI sites and the servers their pages load from; all other sites connect directly.
    static class AutoDpi
    {
        public static readonly string Exe = Path.Combine(Program.AppDir, "ByeDPI", "ciadpi.exe");
        public static bool Available { get { return File.Exists(Exe); } }

        // Site -> working ByeDPI setting. In memory only: forgotten when the browser closes.
        // Read by page connections on other threads while the window changes it, so a thread-safe dictionary.
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Sites =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Sites where AutoDPI already started by itself, or that the user turned off: it never starts by itself again. Memory only.
        public static readonly HashSet<string> AutoTried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Helper servers (images, video) that pages of AutoDPI sites loaded from. Also memory only.
        public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Helpers =
            new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        // True when a connection to this host goes through ByeDPI.
        public static bool Uses(string host)
        {
            return Port != 0 && (Sites.ContainsKey(BrowserForm.SiteOfHost(host)) || Helpers.ContainsKey(host));
        }

        // Settings to try, most often working first (from ByeDPI and ByeByeDPI). Groups:
        // split/disorder (cut the request), tlsrec (split the TLS record), oob (out-of-band byte),
        // fake (decoy packet that expires before the server); +s = relative to the site name.
        public static readonly string[] Strategies =
        {
            "--disorder 1", "--disorder 3+s", "--split 1 --disorder 3+s", "--tlsrec 1+s", "--disorder 1 --tlsrec 1+s",
            "--split 1+s", "--split 2 --disorder 1+s", "--split 1+s --tlsrec 3+s", "--oob 1", "--disoob 1",
            "--fake -1 --ttl 5", "--fake -1 --ttl 8", "--disorder 1 --fake -1 --ttl 8", "--fake -1 --ttl 6 --tlsrec 1+s",
            "--oob 3+s --tlsrec 1+s", "--split 1+sm --disorder 3+sm", "--disorder 2", "--disorder 1+s", "--disorder 1+sm",
            "--split 1", "--split 2", "--split 1+sm", "--disorder 1 --disorder 3+s", "--split 1:3:5",
            "--tlsrec 3+s", "--tlsrec 1+sm", "--split 2 --tlsrec 1+s", "--disorder 3+s --tlsrec 1+s", "--split 1+sm --tlsrec 1+sm",
            "--oob 2", "--oob 1+s", "--disoob 1+s", "--disoob 1 --tlsrec 1+s", "--oob 1 --disorder 3+s",
            "--fake -1 --ttl 3", "--fake -1 --ttl 10", "--fake 1 --ttl 5", "--disorder 1 --fake -1 --ttl 5",
            "--split 1 --fake -1 --ttl 6", "--fake -1 --ttl 8 --tlsrec 1+s", "--disorder 1 --fake -1 --ttl 8 --tlsrec 1+s",
            "--fake 1+s --ttl 5", "--fake -1 --ttl 8 --tlsminor 1", "--fake -1 --ttl 5 --fake-sni www.google.com",
            "--disorder 1 --fake -1 --ttl 6 --fake-sni www.google.com", "--split 1+s --fake 1+s --ttl 6",
            "--tlsminor 1 --disorder 1", "--split 1+s --oob 3+s", "--disorder 1 --oob 3+s", "--tlsrec 1+s --disoob 3+s",
        };

        const int Parallel = 4;   // settings tested at the same time

        public static int Port;          // port of the running ByeDPI the browser uses
        static Process main;
        static bool stopping;
        static readonly object gate = new object();

        // Started before the browser engine, so the engine can be told to use it.
        public static void Start()
        {
            Program.Wipe(Path.Combine(Program.AppDir, "autodpi.ini"));   // left by an older version
            if (!Available) return;
            Port = FreePort();
            Run();
            // If ByeDPI cannot start (for example blocked by antivirus), browse directly instead.
            // Checked in the background, so the window does not wait for it.
            Task.Run(() =>
            {
                Thread.Sleep(300);
                lock (gate) if (main == null || main.HasExited) { stopping = true; Kill(main); main = null; Port = 0; }
            });
        }

        public static void Stop()
        {
            lock (gate) { stopping = true; Kill(main); main = null; }
        }

        public static Task Set(string site, string strategy)
        {
            // Turning a site off forgets all helper servers; tabs of other AutoDPI sites note theirs again.
            string removed;
            if (strategy == null) { Sites.TryRemove(site, out removed); Helpers.Clear(); } else { Sites[site] = strategy; fallback = strategy; }
            var values = new List<string>(Sites.Values);
            if (fallback != null && !values.Contains(fallback)) fallback = values.Count > 0 ? values[0] : null;
            // Restart ByeDPI in the background: waiting for the old copy to close must not freeze the window.
            return Task.Run(() => { lock (gate) { var old = main; main = null; Kill(old); Run(); } });
        }

        // Starts ByeDPI with the current site list; restarts it if it ever stops.
        static void Run()
        {
            lock (gate)
            {
                if (stopping) return;
                var list = new List<KeyValuePair<string, string>>(Sites);
                var p = Launch(Port, list, list.Count > 0 ? fallback : null);
                main = p;
                if (p == null) return;
                p.EnableRaisingEvents = true;
                // Never blocks the thread that noticed the exit (it can be the window's own thread).
                p.Exited += (s, e) => Task.Delay(300).ContinueWith(_ =>
                {
                    lock (gate) if (s != main || stopping) return;
                    Run();
                });
            }
        }

        // The setting used for blocked helper servers (images, video) of AutoDPI sites: the last one found.
        static string fallback;

        static Process Launch(int port, IEnumerable<KeyValuePair<string, string>> sites, string onBlocked = null)
        {
            // One group per site: "--hosts :site <setting> --auto=none"; then an empty group (changes nothing).
            // onBlocked: a last group ByeDPI switches to by itself when a connection is cut or reset,
            // so blocked helper servers (for example a site's video server) also get through.
            var args = new StringBuilder("-i 127.0.0.1 -p " + port + " --timeout 3");
            foreach (var kv in sites) args.Append(" --hosts :").Append(kv.Key).Append(' ').Append(kv.Value).Append(" --auto=none");
            if (onBlocked != null) args.Append(" --auto=torst,ssl_err ").Append(onBlocked);
            try
            {
                var p = Process.Start(new ProcessStartInfo(Exe, args.ToString())
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(Exe)
                });
                Native.KillWithBrowser(p);   // closes automatically if the browser ends, even after a crash
                return p;
            }
            catch { return null; }
        }

        static void Kill(Process p)
        {
            try { if (p != null && !p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch { }
        }

        static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        // ---------- Testing the current site ----------

        // Returns "" if the site opens without help, a working setting, or null if none works.
        // after: the setting that did not load the site well; the test continues with the ones after it.
        public static async Task<string> FindSetting(string host, int port, bool tls, IProgress<int> progress, CancellationToken cancel, string after = null)
        {
            var ip = await SecureDns.Resolve(host);
            if (ip == null) throw new Exception("Could not look up " + host + ".");
            if (ip.AddressFamily != AddressFamily.InterNetwork) throw new Exception(host + " has only an IPv6 address; AutoDPI needs IPv4.");
            if (after == null && await Probe(0, ip, host, port, tls)) return "";
            string site = BrowserForm.SiteOfHost(host);
            // Test order: from the setting after "after", wrapping round, without "after" itself.
            int first = Array.IndexOf(Strategies, after) + 1;
            var order = new List<string>();
            for (int i = 0; i < Strategies.Length; i++)
            {
                string st = Strategies[(first + i) % Strategies.Length];
                if (st != after) order.Add(st);
            }
            int done = 0;
            // A few at a time, each in its own short-lived ByeDPI; the first working one in list order wins.
            for (int start = 0; start < order.Count; start += Parallel)
            {
                cancel.ThrowIfCancellationRequested();
                int n = Math.Min(Parallel, order.Count - start);
                var procs = new Process[n];
                var ports = new int[n];
                var tests = new Task<bool>[n];
                try
                {
                    for (int k = 0; k < n; k++)
                    {
                        ports[k] = FreePort();
                        procs[k] = Launch(ports[k], new[] { new KeyValuePair<string, string>(site, order[start + k]) });
                    }
                    await Task.Delay(300);
                    for (int k = 0; k < n; k++)
                        tests[k] = Counted(procs[k] == null ? Task.FromResult(false) : Probe(ports[k], ip, host, port, tls),
                                           () => progress.Report(Interlocked.Increment(ref done)));
                    await Task.WhenAll(tests);
                    for (int k = 0; k < n; k++) if (tests[k].Result) return order[start + k];
                }
                finally { foreach (var p in procs) Kill(p); }
            }
            return null;
        }

        // Reports each finished test straight away, so the counter moves smoothly.
        static async Task<bool> Counted(Task<bool> test, Action finished)
        {
            bool ok = await test;
            finished();
            return ok;
        }

        // Opens the site (directly, or through ByeDPI on socksPort) and checks that a web server answers.
        static async Task<bool> Probe(int socksPort, IPAddress ip, string host, int port, bool tls)
        {
            using (var tcp = new TcpClient())
            {
                var work = ProbeOn(tcp, socksPort, ip, host, port, tls);
                if (await Task.WhenAny(work, Task.Delay(5000)) != work) return false;   // no answer = blocked
                try { return await work; } catch { return false; }
            }
        }

        static async Task<bool> ProbeOn(TcpClient tcp, int socksPort, IPAddress ip, string host, int port, bool tls)
        {
            Stream s;
            if (socksPort == 0)
            {
                await tcp.ConnectAsync(ip, port);
                s = tcp.GetStream();
            }
            else
            {
                await tcp.ConnectAsync(IPAddress.Loopback, socksPort);
                s = tcp.GetStream();
                if (!await Socks4Connect(s, ip, port)) return false;
            }
            if (tls)
            {
                var ssl = new SslStream(s, false, (o, c, ch, e) => true);
                await ssl.AuthenticateAsClientAsync(host);
                s = ssl;
            }
            var head = Encoding.ASCII.GetBytes("HEAD / HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n");
            await s.WriteAsync(head, 0, head.Length);
            var buf = new byte[16];
            int n = await LocalProxy.ReadN(s, buf, 5);
            return n >= 5 && Encoding.ASCII.GetString(buf, 0, 5) == "HTTP/";
        }

        // Asks ByeDPI (SOCKS4) to connect to an IPv4 address; true when it accepted.
        public static async Task<bool> Socks4Connect(Stream s, IPAddress ip, int port)
        {
            var a = ip.GetAddressBytes();
            var req = new byte[] { 4, 1, (byte)(port >> 8), (byte)port, a[0], a[1], a[2], a[3], 0 };
            await s.WriteAsync(req, 0, req.Length);
            var resp = new byte[8];
            return await LocalProxy.ReadN(s, resp, 8) == 8 && resp[1] == 0x5A;
        }
    }
}
