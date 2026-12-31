using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace PrivacyBrowser
{
    // A small HTTPS client that connects to addresses we give it, so the browser's own requests
    // (Secure DNS, Translate) never ask Windows DNS for a name. Connections are kept open briefly and reused.
    static class SecureHttp
    {
        class Conn
        {
            public TcpClient Tcp;
            public Stream S;
            public readonly byte[] Buf = new byte[16384];
            public int Pos, Len;
            public DateTime Used;
        }

        static readonly Dictionary<string, Stack<Conn>> idle = new Dictionary<string, Stack<Conn>>();

        // Sends one request to url, connecting to the first of ips that answers. Returns the response body.
        public static async Task<byte[]> Send(Uri url, IList<IPAddress> ips, string method = "GET", byte[] body = null,
                                              string contentType = null, string accept = "*/*", int timeoutMs = 10000)
        {
            if (ips == null || ips.Count == 0) throw new HttpRequestException("Could not look up " + url.Host + ".");
            string key = url.Host + ":" + url.Port;
            for (int attempt = 0; ; attempt++)
            {
                var c = Take(key);
                bool reused = c != null;
                try
                {
                    if (c == null) c = await Open(url, ips, timeoutMs);
                    var work = Exchange(c, url, method, body, contentType, accept);
                    // A kept connection that has silently died is noticed after 2 s and replaced (below), not after the full timeout.
                    if (await Task.WhenAny(work, Task.Delay(reused && attempt == 0 ? Math.Min(timeoutMs, 2000) : timeoutMs)) != work) { Close(c); throw new TimeoutException(url.Host + " did not answer."); }
                    var r = await work;
                    if (r.Item3) Put(key, c); else Close(c);
                    if (r.Item1 / 100 != 2) throw new HttpRequestException(url.Host + " answered " + r.Item1 + ".") { Data = { { "status", r.Item1 }, { "location", r.Item4 ?? "" } } };
                    return r.Item2;
                }
                catch (Exception ex) when (reused && attempt == 0 && !(ex is HttpRequestException))
                {
                    Close(c);   // the server had closed the kept connection: once more on a new one
                }
            }
        }

        // GET that follows redirects, every address looked up through Secure DNS (used for downloads).
        // allowHttp: only for files the caller verifies by signature (Edge Add-ons serves extensions over http).
        public static async Task<byte[]> Download(Uri url, int timeoutMs = 120000, bool allowHttp = false)
        {
            for (int hops = 0; ; hops++)
            {
                var ip = await SecureDns.Resolve(url.Host);
                try { return await Send(url, ip == null ? null : new[] { ip }, timeoutMs: timeoutMs); }
                catch (HttpRequestException ex) when (hops < 5 && ex.Data["status"] is int && (int)ex.Data["status"] / 100 == 3 && (ex.Data["location"] as string ?? "") != "")
                {
                    url = new Uri(url, (string)ex.Data["location"]);
                    if (url.Scheme != Uri.UriSchemeHttps && !(allowHttp && url.Scheme == Uri.UriSchemeHttp))
                        throw new HttpRequestException("Refused a download that is not HTTPS.");
                }
            }
        }

        static Conn Take(string key)
        {
            lock (idle)
            {
                Stack<Conn> st;
                if (!idle.TryGetValue(key, out st)) return null;
                while (st.Count > 0)
                {
                    var c = st.Pop();
                    if ((DateTime.UtcNow - c.Used).TotalSeconds < 120) return c;   // kept 2 minutes: no new secure handshake after a short pause
                    Close(c);
                }
                return null;
            }
        }

        static void Put(string key, Conn c)
        {
            c.Used = DateTime.UtcNow;
            lock (idle)
            {
                Stack<Conn> st;
                if (!idle.TryGetValue(key, out st)) idle[key] = st = new Stack<Conn>();
                if (st.Count < 6) st.Push(c); else Close(c);
            }
        }

        static void Close(Conn c)
        {
            try { c?.S?.Dispose(); } catch { }
            try { c?.Tcp?.Close(); } catch { }
        }

        static async Task<Conn> Open(Uri url, IList<IPAddress> ips, int timeoutMs)
        {
            Exception last = null;
            foreach (var ip in ips)
            {
                var tcp = new TcpClient(ip.AddressFamily) { NoDelay = true };
                try
                {
                    var connect = tcp.ConnectAsync(ip, url.Port);
                    if (await Task.WhenAny(connect, Task.Delay(Math.Min(timeoutMs, 5000))) != connect) throw new TimeoutException();
                    await connect;
                    // Plain http only for signed downloads (extensions), which are checked afterwards.
                    if (url.Scheme == Uri.UriSchemeHttp) return new Conn { Tcp = tcp, S = tcp.GetStream() };
                    // The certificate must match the name: a wrong or spoofed server is refused.
                    var ssl = new SslStream(tcp.GetStream(), false);
                    await ssl.AuthenticateAsClientAsync(url.Host);
                    return new Conn { Tcp = tcp, S = ssl };
                }
                catch (Exception ex) { last = ex; tcp.Close(); }
            }
            throw new HttpRequestException("Could not connect to " + url.Host + ".", last);
        }

        // One request and its response: (status, body, connection can be reused).
        static async Task<Tuple<int, byte[], bool, string>> Exchange(Conn c, Uri url, string method, byte[] body, string contentType, string accept)
        {
            var head = new StringBuilder();
            head.Append(method).Append(' ').Append(url.PathAndQuery).Append(" HTTP/1.1\r\nHost: ").Append(url.Host)
                .Append("\r\nAccept: ").Append(accept).Append("\r\n");
            if (body != null) head.Append("Content-Type: ").Append(contentType).Append("\r\nContent-Length: ").Append(body.Length).Append("\r\n");
            head.Append("\r\n");
            var h = Encoding.ASCII.GetBytes(head.ToString());
            await c.S.WriteAsync(h, 0, h.Length);
            if (body != null) await c.S.WriteAsync(body, 0, body.Length);
            await c.S.FlushAsync();

            string status = await ReadLine(c);
            var parts = status.Split(' ');
            int code;
            if (parts.Length < 2 || !status.StartsWith("HTTP/1.") || !int.TryParse(parts[1], out code)) throw new IOException("Bad answer.");
            long length = -1;
            bool chunked = false, keep = true;
            string location = null;
            for (string line; (line = await ReadLine(c)) != "";)
            {
                int i = line.IndexOf(':');
                if (i < 0) continue;
                string name = line.Substring(0, i).Trim().ToLowerInvariant(), value = line.Substring(i + 1).Trim().ToLowerInvariant();
                if (name == "content-length") long.TryParse(value, out length);
                else if (name == "transfer-encoding") chunked = value.Contains("chunked");
                else if (name == "connection") keep = !value.Contains("close");
                else if (name == "location") location = line.Substring(i + 1).Trim();
            }
            var data = new MemoryStream();
            if (code == 204 || code == 304 || code / 100 == 1) { }
            else if (chunked)
            {
                while (true)
                {
                    string sz = (await ReadLine(c)).Split(';')[0].Trim();
                    int n = Convert.ToInt32(sz, 16);
                    if (n == 0) { while (await ReadLine(c) != "") { } break; }
                    await ReadExact(c, data, n);
                    await ReadLine(c);
                }
            }
            else if (length >= 0) await ReadExact(c, data, length);
            else
            {
                keep = false;   // body ends when the server closes
                while (await Fill(c)) { data.Write(c.Buf, c.Pos, c.Len - c.Pos); c.Pos = c.Len; }
            }
            return Tuple.Create(code, data.ToArray(), keep, location);
        }

        static async Task<bool> Fill(Conn c)
        {
            if (c.Pos < c.Len) return true;
            c.Pos = 0;
            c.Len = await c.S.ReadAsync(c.Buf, 0, c.Buf.Length);
            return c.Len > 0;
        }

        static async Task<string> ReadLine(Conn c)
        {
            var sb = new StringBuilder();
            while (true)
            {
                if (!await Fill(c)) throw new IOException("Connection closed.");
                char ch = (char)c.Buf[c.Pos++];
                if (ch == '\n') return sb.ToString().TrimEnd('\r');
                if (sb.Length > 16384) throw new IOException("Bad answer.");
                sb.Append(ch);
            }
        }

        static async Task ReadExact(Conn c, MemoryStream to, long n)
        {
            while (n > 0)
            {
                if (!await Fill(c)) throw new IOException("Connection closed.");
                int take = (int)Math.Min(n, c.Len - c.Pos);
                to.Write(c.Buf, c.Pos, take);
                c.Pos += take;
                n -= take;
            }
        }
    }
}
