using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace PrivacyBrowser
{
    // A tiny connection helper inside the browser (a local SOCKS5 proxy only this browser uses).
    // The engine hands it website names; it looks them up itself through Secure DNS (or Windows DNS
    // when Secure DNS is off), then connects directly, or through ByeDPI for sites with AutoDPI on.
    // This makes Secure DNS work no matter how Windows' DNS is set up.
    static class LocalProxy
    {
        public static int Port;
        static TcpListener listener;

        public static void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            AcceptLoop();
        }

        public static void Stop()
        {
            try { listener?.Stop(); } catch { }
        }

        // Engine start options: every web connection goes through this helper (local names stay direct),
        // and WebRTC may not bypass it (it would otherwise reveal your real IP and use Windows DNS).
        public static string EngineArgs()
        {
            string pac = "function FindProxyForURL(url, host) { if (isPlainHostName(host)) return 'DIRECT'; " +
                         "return 'SOCKS5 127.0.0.1:" + Port + "'; }";
            return " --proxy-pac-url=data:application/x-ns-proxy-autoconfig;base64," + Convert.ToBase64String(Encoding.ASCII.GetBytes(pac)) +
                   " --force-webrtc-ip-handling-policy=disable_non_proxied_udp";
        }

        static async void AcceptLoop()
        {
            while (true)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(); }
                catch { return; }   // stopped
                Handle(c);
            }
        }

        // SOCKS5: greeting, CONNECT request (name or address), then pass data both ways.
        static async void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var s = client.GetStream();
                    var b = new byte[256];
                    if (await ReadN(s, b, 2) < 2 || b[0] != 5) return;
                    await ReadN(s, b, b[1]);                                     // offered login methods
                    await s.WriteAsync(new byte[] { 5, 0 }, 0, 2);               // "no login"
                    if (await ReadN(s, b, 4) < 4 || b[1] != 1) { await Reply(s, 7); return; }   // CONNECT only
                    string host;
                    if (b[3] == 1) { await ReadN(s, b, 4); host = new IPAddress(Sub(b, 4)).ToString(); }
                    else if (b[3] == 4) { await ReadN(s, b, 16); host = new IPAddress(Sub(b, 16)).ToString(); }
                    else if (b[3] == 3) { await ReadN(s, b, 1); int n = b[0]; await ReadN(s, b, n); host = Encoding.ASCII.GetString(b, 0, n); }
                    else { await Reply(s, 8); return; }
                    await ReadN(s, b, 2);
                    int port = b[0] << 8 | b[1];

                    using (var remote = await Connect(host, port))
                    {
                        if (remote == null) { await Reply(s, 4); return; }      // host unreachable
                        await Reply(s, 0);
                        var r = remote.GetStream();
                        await Task.WhenAny(s.CopyToAsync(r), r.CopyToAsync(s)); // until either side closes
                    }
                }
                catch { }
            }
        }

        // Look up the name, then connect directly or through ByeDPI (AutoDPI sites, IPv4 only).
        static async Task<TcpClient> Connect(string host, int port)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(host, out ip)) ip = await SecureDns.Resolve(host);
            if (ip == null) return null;
            // Only AutoDPI sites and their helper servers go through ByeDPI (IPv4 only); everything else is direct.
            bool viaDpi = ip.AddressFamily == AddressFamily.InterNetwork && AutoDpi.Uses(host);
            var tcp = new TcpClient(ip.AddressFamily == AddressFamily.InterNetworkV6 && !viaDpi ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
            try
            {
                tcp.NoDelay = true;
                var connect = viaDpi ? tcp.ConnectAsync(IPAddress.Loopback, AutoDpi.Port) : tcp.ConnectAsync(ip, port);
                if (await Task.WhenAny(connect, Task.Delay(10000)) != connect) throw new TimeoutException();
                await connect;
                if (viaDpi && !await AutoDpi.Socks4Connect(tcp.GetStream(), ip, port)) throw new IOException();
                return tcp;
            }
            catch { tcp.Close(); return null; }
        }

        static Task Reply(Stream s, byte code)
        {
            var r = new byte[] { 5, code, 0, 1, 0, 0, 0, 0, 0, 0 };
            return s.WriteAsync(r, 0, r.Length);
        }

        static byte[] Sub(byte[] b, int n)
        {
            var r = new byte[n];
            Array.Copy(b, r, n);
            return r;
        }

        public static async Task<int> ReadN(Stream s, byte[] buf, int n)
        {
            int total = 0;
            while (total < n)
            {
                int got = await s.ReadAsync(buf, total, n - total);
                if (got == 0) break;
                total += got;
            }
            return total;
        }
    }
}
