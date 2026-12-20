using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ClaudeCity.Core
{
    /// <summary>
    /// Minimal localhost HTTP/1.1 server (TcpListener; no URL ACL needed on Windows).
    /// One request per connection. Requests are handed to the main thread and the
    /// listener thread blocks until the main thread completes them (or times out).
    /// </summary>
    public sealed class HttpServer
    {
        const int MaxHeaderBytes = 32 * 1024;
        const int MaxBodyBytes = 4 * 1024 * 1024;

        readonly int m_Port;
        readonly Action<ApiRequest> m_Enqueue;
        TcpListener m_Listener;
        Thread m_Thread;
        volatile bool m_Running;

        public HttpServer(int port, Action<ApiRequest> enqueue) { m_Port = port; m_Enqueue = enqueue; }

        public void Start()
        {
            m_Listener = new TcpListener(IPAddress.Loopback, m_Port);
            m_Listener.Start();
            m_Running = true;
            m_Thread = new Thread(Loop) { IsBackground = true, Name = "ClaudeCity.Http" };
            m_Thread.Start();
        }

        public void Stop()
        {
            m_Running = false;
            try { m_Listener?.Stop(); } catch { }
            m_Listener = null;
        }

        void Loop()
        {
            while (m_Running)
            {
                TcpClient c;
                try { c = m_Listener.AcceptTcpClient(); } catch { break; }
                ThreadPool.QueueUserWorkItem(_ => Handle(c));
            }
        }

        void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 15000;
                    var stream = client.GetStream();
                    var req = Parse(stream, out bool foreign);
                    if (foreign) { Write(stream, ApiResponse.Fail(403, "requests from web pages are refused")); return; }
                    if (req == null) { Write(stream, ApiResponse.Fail(400, "bad request")); return; }
                    if (req.Method == "OPTIONS") { Write(stream, ApiResponse.Ok(new { ok = true })); return; }
                    // job polling is answered here on the HTTP thread (it may wait; never block the game's main thread)
                    if (req.Path.Equals("/job", StringComparison.OrdinalIgnoreCase)) { Write(stream, ApiResponse.Ok(AsyncJobs.Status(req.Str("id"), req.Int("waitMs", 20000)))); return; }
                    m_Enqueue(req);
                    // async: answer at once with a job id; poll GET /job?id=... (keeps every HTTP call short)
                    if (req.Bool("async", false))
                    {
                        // wait briefly so quick calls still return their real result directly
                        if (req.Wait(req.Args.TryGetValue("waitMs", out var wm) ? Math.Max(0, Math.Min(50000, (int)wm)) : 1500)) { Write(stream, req.Response); return; }
                        Write(stream, ApiResponse.Ok(new { status = "running", job = AsyncJobs.Register(req), path = req.Path }));
                        return;
                    }
                    int timeout = req.TimeoutMs;
                    ApiResponse resp = req.Wait(timeout) ? req.Response : ApiResponse.Fail(504, $"timed out after {timeout} ms waiting for the game (is the game frozen or still loading?). The action may still complete; check state.");
                    Write(stream, resp);
                }
                catch (Exception e)
                {
                    try { Write(client.GetStream(), ApiResponse.Fail(500, e.Message)); } catch { }
                }
            }
        }

        static ApiRequest Parse(NetworkStream s, out bool foreign)
        {
            foreign = false;
            var header = new List<byte>(1024);
            int matched = 0;
            while (header.Count < MaxHeaderBytes)
            {
                int b = s.ReadByte();
                if (b < 0) return null;
                header.Add((byte)b);
                matched = (b == (matched % 2 == 0 ? '\r' : '\n')) ? matched + 1 : (b == '\r' ? 1 : 0);
                if (matched == 4) break;
            }
            var text = Encoding.ASCII.GetString(header.ToArray());
            var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            int len = 0;
            foreach (var l in lines)
            {
                int i = l.IndexOf(':');
                if (i <= 0) continue;
                string name = l.Substring(0, i).Trim(), value = l.Substring(i + 1).Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(value, out len);
                // browsers send Origin with cross-site requests: no web page may drive the game
                else if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) foreign = true;
                // a Host other than this machine means DNS rebinding
                else if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) && !IsLocalHost(value)) foreign = true;
            }
            if (len > MaxBodyBytes) return null;
            var body = new byte[len];
            int read = 0;
            while (read < len) { int n = s.Read(body, read, len - read); if (n <= 0) break; read += n; }
            string target = first[1];
            string path = target, query = "";
            int q = target.IndexOf('?');
            if (q >= 0) { path = target.Substring(0, q); query = target.Substring(q + 1); }
            return new ApiRequest(first[0].ToUpperInvariant(), Uri.UnescapeDataString(path), query, Encoding.UTF8.GetString(body, 0, read));
        }

        static bool IsLocalHost(string host)
        {
            int c = host.LastIndexOf(':');
            if (c > 0 && host.IndexOf(']') < c) host = host.Substring(0, c);
            return host == "127.0.0.1" || host == "[::1]" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        }

        static void Write(Stream s, ApiResponse r)
        {
            var body = Encoding.UTF8.GetBytes(r.Body ?? "");
            var head = $"HTTP/1.1 {r.Status} {(r.Status < 400 ? "OK" : "Error")}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            s.Write(hb, 0, hb.Length);
            s.Write(body, 0, body.Length);
            s.Flush();
        }
    }
}
