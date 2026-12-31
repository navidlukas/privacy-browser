using System;
using System.Diagnostics;
using System.Net;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace PrivacyBrowser
{
    // Secure DNS (DNS over HTTPS): website name look-ups are encrypted and sent to the chosen provider.
    static class SecureDns
    {
        // key, name shown in Settings, DoH address (from adguard-dns.io/kb/general/dns-providers),
        // and the provider's fixed IP addresses: the browser connects to them directly,
        // so even the provider's own name is never looked up through Windows DNS.
        public static readonly string[][] Providers =
        {
            new[] { "cloudflare", "Cloudflare", "https://cloudflare-dns.com/dns-query", "1.1.1.1,1.0.0.1" },
            new[] { "quad9", "Quad9 (blocks malware)", "https://dns.quad9.net/dns-query", "9.9.9.9,149.112.112.112" },
            new[] { "dns4eu", "DNS4EU (EU, blocks malware)", "https://protective.joindns4.eu/dns-query", "86.54.11.1,86.54.11.201" },
            new[] { "adguard", "AdGuard (blocks ads and trackers)", "https://dns.adguard-dns.com/dns-query", "94.140.14.14,94.140.15.15" },
            new[] { "controld", "Control D", "https://freedns.controld.com/p0", "76.76.2.0,76.76.10.0" },
            new[] { "nextdns", "NextDNS", "https://dns.nextdns.io", "45.90.28.0,45.90.30.0" },
            new[] { "google", "Google", "https://dns.google/dns-query", "8.8.8.8,8.8.4.4" },
            new[] { "alidns", "Ali DNS", "https://dns.alidns.com/dns-query", "223.5.5.5,223.6.6.6" },
        };

        static IPAddress[] Bootstrap(string[] p)
        {
            return Array.ConvertAll(p[3].Split(','), IPAddress.Parse);
        }

        static string[] Find(string key)
        {
            foreach (var p in Providers) if (p[0] == key) return p;
            return null;
        }

        public static bool IsProvider(string key) { return Find(key) != null; }
        public static string Name(string key) { var p = Find(key); return p == null ? "Off" : p[1]; }

        // Recent answers (5 minutes); a name looked up by many connections at once is asked once.
        static readonly System.Collections.Generic.Dictionary<string, Tuple<Task<IPAddress>, DateTime>> cache =
            new System.Collections.Generic.Dictionary<string, Tuple<Task<IPAddress>, DateTime>>(StringComparer.OrdinalIgnoreCase);

        static readonly HashSet<string> refreshing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void ClearCache() { lock (cache) cache.Clear(); }

        // Keeps the list of looked-up names from growing all session: answers too old to reuse are dropped.
        static void Prune(DateTime now)
        {
            var old = new List<string>();
            foreach (var kv in cache) if (kv.Value.Item2.AddHours(1) < now || kv.Value.Item1.IsFaulted) old.Add(kv.Key);
            foreach (var k in old) cache.Remove(k);
            if (cache.Count > 3000) cache.Clear();
        }

        // A website name's address through the Secure DNS provider in use (Windows DNS if Off).
        // IPv4 first, IPv6 if the site has no IPv4. No fallback to Windows DNS when the provider fails.
        public static Task<IPAddress> Resolve(string host)
        {
            string key = Program.Settings.DnsInUse + "|" + host;
            lock (cache)
            {
                Tuple<Task<IPAddress>, DateTime> hit;
                var now = DateTime.UtcNow;
                bool good = cache.TryGetValue(key, out hit) && !hit.Item1.IsFaulted && !(hit.Item1.IsCompleted && hit.Item1.Result == null);
                if (good && hit.Item2 > now) return hit.Item1;
                // An answer up to an hour old is used straight away while a fresh one is fetched for next time.
                if (good && hit.Item1.IsCompleted && hit.Item2.AddHours(1) > now)
                {
                    if (refreshing.Add(key))
                        Lookup(Find(Program.Settings.DnsInUse), host).ContinueWith(r =>
                        {
                            lock (cache)
                            {
                                refreshing.Remove(key);
                                if (r.Status == TaskStatus.RanToCompletion && r.Result != null) cache[key] = Tuple.Create(r, DateTime.UtcNow.AddMinutes(5));
                            }
                        });
                    return hit.Item1;
                }
                var t = Lookup(Find(Program.Settings.DnsInUse), host);
                if (cache.Count > 3000) Prune(now);
                cache[key] = Tuple.Create(t, now.AddMinutes(5));
                return t;
            }
        }

        static async Task<IPAddress> Lookup(string[] p, string host)
        {
            var all = await ResolveAll(p, host, true);
            return all.Count > 0 ? all[0] : null;
        }

        // All addresses of a name, IPv4 first (for the site panel).
        public static Task<List<IPAddress>> ResolveAll(string host)
        {
            return ResolveAll(Find(Program.Settings.DnsInUse), host, false);
        }

        static async Task<List<IPAddress>> ResolveAll(string[] p, string host, bool firstOnly)
        {
            var list = new List<IPAddress>();
            if (p == null)
            {
                var all = await Dns.GetHostAddressesAsync(host);
                foreach (var a in all) if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) list.Add(a);
                foreach (var a in all) if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) list.Add(a);
                return list;
            }
            list.AddRange(Addresses(await Ask(p, host, 1), 1));                       // A
            if (list.Count == 0 || !firstOnly) list.AddRange(Addresses(await Ask(p, host, 28), 28));   // AAAA
            return list;
        }

        // The server name of an IP address (reverse look-up), or null.
        public static async Task<string> Reverse(IPAddress ip)
        {
            var p = Find(Program.Settings.DnsInUse);
            if (p == null)
            {
                var e = await Dns.GetHostEntryAsync(ip);
                return e.HostName == ip.ToString() ? null : e.HostName;
            }
            var b = ip.GetAddressBytes();
            var name = new System.Text.StringBuilder();
            if (b.Length == 4) { for (int i = 3; i >= 0; i--) name.Append(b[i]).Append('.'); name.Append("in-addr.arpa"); }
            else { for (int i = 15; i >= 0; i--) name.Append((b[i] & 15).ToString("x")).Append('.').Append((b[i] >> 4).ToString("x")).Append('.'); name.Append("ip6.arpa"); }
            var m = await Ask(p, name.ToString(), 12);   // PTR
            int at = Answer(m, 12);
            return at < 0 ? null : ReadName(m, at).TrimEnd('.');
        }

        // One DoH question (RFC 8484, GET): header with recursion desired, the name as labels, type, class IN.
        static Task<byte[]> Ask(string[] p, string host, byte type)
        {
            var q = new System.Collections.Generic.List<byte> { 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
            foreach (var label in host.TrimEnd('.').Split('.'))
            {
                q.Add((byte)label.Length);
                q.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
            }
            q.AddRange(new byte[] { 0, 0, type, 0, 1 });
            string b64 = Convert.ToBase64String(q.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string url = p[2];
            return SecureHttp.Send(new Uri(url + (url.Contains("?") ? "&" : "?") + "dns=" + b64), Bootstrap(p),
                                   accept: "application/dns-message", timeoutMs: 5000);
        }

        // Addresses of the asked type (A = 1, AAAA = 28) in a DNS answer.
        static List<IPAddress> Addresses(byte[] m, int want)
        {
            var list = new List<IPAddress>();
            int size = want == 1 ? 4 : 16;
            for (int i = Answer(m, want); i >= 0; i = Answer(m, want, i))
            {
                int len = m[i - 2] << 8 | m[i - 1];
                if (len == size && i + size <= m.Length)
                {
                    var ip = new byte[size];
                    Array.Copy(m, i, ip, 0, size);
                    list.Add(new IPAddress(ip));
                }
            }
            return list;
        }

        // Start of the data of the next answer of this type after position "after" (-1 = none).
        static int Answer(byte[] m, int want, int after = 0)
        {
            if (m.Length < 12) return -1;
            int qd = m[4] << 8 | m[5], an = m[6] << 8 | m[7], i = 12;
            for (int k = 0; k < qd; k++) i = SkipName(m, i) + 4;
            for (int k = 0; k < an && i + 10 <= m.Length; k++)
            {
                i = SkipName(m, i);
                int type = m[i] << 8 | m[i + 1], len = m[i + 8] << 8 | m[i + 9];
                i += 10;
                if (type == want && i > after) return i;
                i += len;
            }
            return -1;
        }

        // A (possibly compressed) name in a DNS message.
        static string ReadName(byte[] m, int i)
        {
            var sb = new System.Text.StringBuilder();
            for (int jumps = 0; i < m.Length && jumps < 20;)
            {
                int n = m[i];
                if (n == 0) break;
                if ((n & 0xC0) == 0xC0) { if (i + 1 >= m.Length) break; i = (n & 0x3F) << 8 | m[i + 1]; jumps++; continue; }
                if (i + 1 + n > m.Length) break;
                sb.Append(System.Text.Encoding.ASCII.GetString(m, i + 1, n)).Append('.');
                i += n + 1;
            }
            return sb.ToString();
        }

        static int SkipName(byte[] m, int i)
        {
            while (i < m.Length)
            {
                if (m[i] == 0) return i + 1;
                if ((m[i] & 0xC0) == 0xC0) return i + 2;   // compressed: pointer to an earlier name
                i += m[i] + 1;
            }
            return i;
        }

        // A DNS question for example.com (type A), base64url-encoded as DoH expects.
        const string Question = "AAABAAABAAAAAAAAB2V4YW1wbGUDY29tAAABAAE";

        // Asks every provider the same question and returns the quickest one (null if none answered).
        public static async Task<string> FindFastest()
        {
            var tasks = new Task<long>[Providers.Length];
            for (int i = 0; i < Providers.Length; i++) tasks[i] = Measure(Providers[i]);
            await Task.WhenAll(tasks);
            string best = null;
            long bestMs = long.MaxValue;
            for (int i = 0; i < Providers.Length; i++)
                if (tasks[i].Result >= 0 && tasks[i].Result < bestMs) { bestMs = tasks[i].Result; best = Providers[i][0]; }
            return best;
        }

        // Fastest of 3 answers, after the first one (which also sets up the connection). -1 = failed.
        static async Task<long> Measure(string[] p)
        {
            try
            {
                var url = new Uri(p[2] + (p[2].Contains("?") ? "&" : "?") + "dns=" + Question);
                long best = -1;
                for (int i = 0; i < 3; i++)
                {
                    var sw = Stopwatch.StartNew();
                    await SecureHttp.Send(url, Bootstrap(p), accept: "application/dns-message", timeoutMs: 3000);
                    if (i > 0 && (best < 0 || sw.ElapsedMilliseconds < best)) best = sw.ElapsedMilliseconds;
                }
                return best;
            }
            catch { return -1; }
        }
    }
}
