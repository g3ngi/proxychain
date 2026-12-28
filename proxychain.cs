using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ProxyChain
{
    static class Log
    {
        public const int DEBUG = 0, INFO = 1, WARNING = 2, ERROR = 3;
        public static int Level = INFO;
        private static TextWriter _file;
        private static readonly object _lock = new object();

        public static void AddFile(string path)
        {
            lock (_lock)
            {
                _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
                ((StreamWriter)_file).AutoFlush = true;
            }
            Warning("logging to " + path);
        }

        private static void Emit(int level, string tag, string msg)
        {
            if (level < Level) return;
            lock (_lock)
            {
                string con = string.Format("{0} {1,-7} {2}", DateTime.Now.ToString("HH:mm:ss"), tag, msg);
                Console.Out.WriteLine(con);
                if (_file != null)
                    _file.WriteLine(string.Format("{0} {1,-7} {2}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), tag, msg));
            }
        }

        public static void Debug(string m) { Emit(DEBUG, "DEBUG", m); }
        public static void Info(string m) { Emit(INFO, "INFO", m); }
        public static void Warning(string m) { Emit(WARNING, "WARNING", m); }
        public static void Error(string m) { Emit(ERROR, "ERROR", m); }
    }

    class Endpoint
    {
        public string Host;
        public int Port;
        public Endpoint(string h, int p) { Host = h; Port = p; }
        public override string ToString() { return Host + ":" + Port; }
    }

    static class Program
    {
        const int BUFSIZE = 65536;
        const int MAX_HEAD = 128 * 1024;
        const int CONNECT_TIMEOUT = 15;
        const int IDLE_TIMEOUT = 300;

        static readonly byte[] DELIM = new byte[] { 0x0d, 0x0a, 0x0d, 0x0a };

        static readonly string[] HOP_BY_HOP =
            { "proxy-connection", "proxy-authorization", "proxy-authenticate" };

        static readonly Regex NEXT_REQUEST =
            new Regex(@"\A(?:CONNECT \S+ HTTP/|[!-~]+ https?://)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly ManualResetEvent Stop = new ManualResetEvent(false);
        static volatile bool BindFailed = false;

        static bool RecvHead(Socket sock, byte[] initial, out byte[] head, out byte[] leftover)
        {
            head = new byte[0];
            leftover = new byte[0];
            List<byte> buf = new List<byte>(initial);
            byte[] tmp = new byte[BUFSIZE];
            while (true)
            {
                int idx = IndexOfDelim(buf);
                if (idx != -1)
                {
                    head = buf.GetRange(0, idx + 4).ToArray();
                    leftover = buf.GetRange(idx + 4, buf.Count - (idx + 4)).ToArray();
                    return true;
                }
                if (buf.Count > MAX_HEAD)
                    throw new FormatException(string.Format("request head exceeds {0} bytes", MAX_HEAD));
                int n;
                try { n = sock.Receive(tmp); }
                catch (SocketException) { return false; }
                catch (ObjectDisposedException) { return false; }
                if (n == 0) return false;
                for (int i = 0; i < n; i++) buf.Add(tmp[i]);
            }
        }

        static int IndexOfDelim(List<byte> buf)
        {
            int start = buf.Count - BUFSIZE - 4;
            if (start < 0) start = 0;
            for (int i = start; i + 3 < buf.Count; i++)
            {
                if (buf[i] == DELIM[0] && buf[i + 1] == DELIM[1] &&
                    buf[i + 2] == DELIM[2] && buf[i + 3] == DELIM[3])
                    return i;
            }
            return -1;
        }

        static void ParseRequestLine(byte[] head, out string method, out string target, out string version)
        {
            string text = Encoding.GetEncoding("ISO-8859-1").GetString(head);
            int nl = text.IndexOf("\r\n");
            string first = nl >= 0 ? text.Substring(0, nl) : text;
            string[] parts = first.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
            {
                string snip = first.Length > 120 ? first.Substring(0, 120) : first;
                throw new FormatException("malformed request line: " + snip);
            }
            method = parts[0];
            target = parts[1];
            version = parts[2];
        }

        static void SplitHostPort(string authority, int defaultPort, out string host, out int port)
        {
            authority = authority.Trim();
            if (authority.StartsWith("["))
            {
                int close = authority.IndexOf(']');
                host = authority.Substring(1, close - 1);
                string rest = authority.Substring(close + 1);
                port = rest.StartsWith(":") ? int.Parse(rest.Substring(1)) : defaultPort;
                return;
            }
            int colon = authority.LastIndexOf(':');
            if (colon >= 0)
            {
                host = authority.Substring(0, colon);
                port = int.Parse(authority.Substring(colon + 1));
                return;
            }
            host = authority;
            port = defaultPort;
        }

        static void SplitAbsolute(string target, out string host, out int port, out string path)
        {
            int sep = target.IndexOf("://", StringComparison.Ordinal);
            string rest = sep >= 0 ? target.Substring(sep + 3) : "";
            int end = rest.IndexOfAny(new char[] { '/', '?', '#' });
            if (end < 0) end = rest.Length;
            string authority = rest.Substring(0, end);
            authority = authority.Substring(authority.LastIndexOf('@') + 1).TrimEnd(':');
            if (authority.Length == 0)
                throw new FormatException("cannot determine target host from " + target);
            bool https = target.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
            SplitHostPort(authority, https ? 443 : 80, out host, out port);
            path = rest.Substring(end);
            if (!path.StartsWith("/")) path = "/" + path;
        }

        static string HeaderValue(byte[] head, string name)
        {
            string text = Encoding.GetEncoding("ISO-8859-1").GetString(head);
            string[] lines = text.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string want = name.ToLowerInvariant();
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) break;
                int c = line.IndexOf(':');
                if (c < 0) continue;
                string key = line.Substring(0, c).Trim().ToLowerInvariant();
                if (key == want) return line.Substring(c + 1).Trim();
            }
            return null;
        }

        static byte[] RebuildHead(byte[] head, string method, string target, string version, bool dropHopByHop)
        {
            string text = Encoding.GetEncoding("ISO-8859-1").GetString(head);
            string[] lines = text.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            StringBuilder sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(target).Append(' ').Append(version).Append("\r\n");
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                if (dropHopByHop)
                {
                    int c = line.IndexOf(':');
                    string key = (c >= 0 ? line.Substring(0, c) : line).Trim().ToLowerInvariant();
                    if (Array.IndexOf(HOP_BY_HOP, key) >= 0) continue;
                }
                sb.Append(line).Append("\r\n");
            }
            sb.Append("\r\n");
            return Encoding.GetEncoding("ISO-8859-1").GetBytes(sb.ToString());
        }

        static Socket Dial(string host, int port)
        {
            IPAddress[] addrs = Dns.GetHostAddresses(host);
            Array.Sort(addrs, delegate(IPAddress x, IPAddress y)
            {
                return (x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                     - (y.AddressFamily == AddressFamily.InterNetwork ? 0 : 1);
            });
            SocketException last = new SocketException((int)SocketError.HostNotFound);
            foreach (IPAddress addr in addrs)
            {
                Socket s = null;
                try
                {
                    s = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    IAsyncResult ar = s.BeginConnect(addr, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(CONNECT_TIMEOUT)))
                        throw new SocketException((int)SocketError.TimedOut);
                    s.EndConnect(ar);
                    s.NoDelay = true;
                    return s;
                }
                catch (SocketException exc)
                {
                    last = exc;
                    CloseQuietly(s);
                }
            }
            throw last;
        }

        static Socket DialOr502(Socket client, string method, string host, int port)
        {
            try { return Dial(host, port); }
            catch (Exception exc)
            {
                Log.Error(string.Format("back: {0} {1}:{2} failed: {3}", method, host, port, exc.Message));
                SendError(client, 502, "Bad Gateway",
                    string.Format("proxychain could not connect to {0}:{1}\n{2}", host, port, exc.Message));
                return null;
            }
        }

        static void SendAll(Socket s, byte[] data)
        {
            SendAll(s, data, data.Length);
        }

        static void SendAll(Socket s, byte[] data, int len)
        {
            int sent = 0;
            while (sent < len)
            {
                int n = s.Send(data, sent, len - sent, SocketFlags.None);
                if (n <= 0) throw new SocketException((int)SocketError.SocketError);
                sent += n;
            }
        }

        static void SendError(Socket sock, int status, string reason, string detail)
        {
            byte[] body = Encoding.UTF8.GetBytes(string.Format("{0} {1}\n{2}\n", status, reason, detail));
            string headStr =
                string.Format("HTTP/1.1 {0} {1}\r\n", status, reason) +
                "Content-Type: text/plain; charset=utf-8\r\n" +
                string.Format("Content-Length: {0}\r\n", body.Length) +
                "Connection: close\r\n" +
                "Proxy-Agent: proxychain\r\n\r\n";
            try
            {
                SendAll(sock, Encoding.ASCII.GetBytes(headStr));
                SendAll(sock, body);
            }
            catch { }
        }

        static void CloseQuietly(Socket s)
        {
            if (s == null) return;
            try { s.Shutdown(SocketShutdown.Both); } catch { }
            try { s.Close(); } catch { }
        }

        static bool IsInterim(string text)
        {
            return (text.StartsWith("HTTP/1.1 1", StringComparison.Ordinal) ||
                    text.StartsWith("HTTP/1.0 1", StringComparison.Ordinal))
                && text.IndexOf("\r\n\r\n", StringComparison.Ordinal) == text.Length - 4;
        }

        static byte[] Pump(Socket a, Socket b, string label, bool splitRequests)
        {
            byte[] none = new byte[0];
            Encoding latin1 = Encoding.GetEncoding("ISO-8859-1");
            long sent = 0, recvd = 0;
            bool responded = false;
            byte[] buf = new byte[BUFSIZE];
            try
            {
                while (true)
                {
                    ArrayList readable = new ArrayList { b, a };
                    ArrayList errored = new ArrayList { b, a };
                    Socket.Select(readable, null, errored, IDLE_TIMEOUT * 1000000);
                    if (errored.Count > 0) return none;
                    if (readable.Count == 0)
                    {
                        Log.Debug(string.Format("{0} idle for {1}s, closing", label, IDLE_TIMEOUT));
                        return none;
                    }
                    foreach (Socket src in readable)
                    {
                        Socket dst = (src == a) ? b : a;
                        int n = src.Receive(buf);
                        if (n == 0) return none;
                        if (src == a)
                        {
                            if (splitRequests && responded && NEXT_REQUEST.IsMatch(latin1.GetString(buf, 0, n)))
                            {
                                byte[] next = new byte[n];
                                Buffer.BlockCopy(buf, 0, next, 0, n);
                                return next;
                            }
                            sent += n;
                        }
                        else
                        {
                            if (splitRequests && !responded)
                                responded = !IsInterim(latin1.GetString(buf, 0, n));
                            recvd += n;
                        }
                        SendAll(dst, buf, n);
                    }
                }
            }
            catch (SocketException) { return none; }
            catch (ObjectDisposedException) { return none; }
            finally
            {
                Log.Debug(string.Format("{0} closed  up={1}B down={2}B", label, sent, recvd));
            }
        }

        static void HandleFront(Socket client, EndPoint peer, string burpHost, int burpPort)
        {
            Socket upstream = null;
            IPEndPoint p = peer as IPEndPoint;
            string pa = p != null ? p.Address.ToString() : "?";
            int pp = p != null ? p.Port : 0;
            try
            {
                byte[] head, leftover;
                if (!RecvHead(client, new byte[0], out head, out leftover) || head.Length == 0) return;
                string method, target, version;
                ParseRequestLine(head, out method, out target, out version);
                Log.Info(string.Format("front {0}:{1}  {2} {3} -> burp {4}:{5}",
                    pa, pp, method, target, burpHost, burpPort));

                try { upstream = Dial(burpHost, burpPort); }
                catch (Exception exc)
                {
                    Log.Error(string.Format("front: cannot reach Burp at {0}:{1} ({2})", burpHost, burpPort, exc.Message));
                    SendError(client, 502, "Bad Gateway",
                        string.Format("proxychain could not reach Burp at {0}:{1} - is the Burp proxy listener running?\n{2}",
                            burpHost, burpPort, exc.Message));
                    return;
                }

                SendAll(upstream, Concat(head, leftover));
                Pump(client, upstream, "front " + target, false);
            }
            catch (FormatException exc)
            {
                Log.Warning(string.Format("front {0}:{1} bad request: {2}", pa, pp, exc.Message));
                SendError(client, 400, "Bad Request", exc.Message);
            }
            catch (SocketException exc)
            {
                Log.Debug(string.Format("front {0}:{1} socket error: {2}", pa, pp, exc.Message));
            }
            finally
            {
                CloseQuietly(client);
                CloseQuietly(upstream);
            }
        }

        static void HandleBack(Socket client, EndPoint peer, Endpoint upstreamAddr)
        {
            Socket remote = null;
            string connectedTo = null;
            byte[] pending = new byte[0];
            IPEndPoint p = peer as IPEndPoint;
            string pa = p != null ? p.Address.ToString() : "?";
            int pp = p != null ? p.Port : 0;
            try
            {
                while (true)
                {
                    byte[] head, leftover;
                    if (!RecvHead(client, pending, out head, out leftover) || head.Length == 0) return;
                    string method, target, version;
                    ParseRequestLine(head, out method, out target, out version);

                    if (upstreamAddr != null)
                    {
                        Log.Info(string.Format("back  {0} {1} -> upstream {2}:{3}",
                            method, target, upstreamAddr.Host, upstreamAddr.Port));
                        remote = DialOr502(client, method, upstreamAddr.Host, upstreamAddr.Port);
                        if (remote == null) return;
                        SendAll(remote, Concat(head, leftover));
                        Pump(client, remote, "back " + target, false);
                        return;
                    }

                    if (method.ToUpperInvariant() == "CONNECT")
                    {
                        string host; int port;
                        SplitHostPort(target, 443, out host, out port);
                        Log.Info(string.Format("back  CONNECT {0}:{1}", host, port));
                        CloseQuietly(remote);
                        remote = DialOr502(client, method, host, port);
                        if (remote == null) return;
                        SendAll(client, Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 Connection established\r\nProxy-Agent: proxychain\r\n\r\n"));
                        if (leftover.Length > 0) SendAll(remote, leftover);
                        Pump(client, remote, string.Format("back {0}:{1}", host, port), false);
                        return;
                    }

                    string thost; int tport; string path;
                    if (target.StartsWith("/"))
                    {
                        string hostHdr = HeaderValue(head, "Host");
                        if (hostHdr == null)
                            throw new FormatException("origin-form request with no Host header");
                        SplitHostPort(hostHdr, 80, out thost, out tport);
                        path = target;
                    }
                    else
                    {
                        SplitAbsolute(target, out thost, out tport, out path);
                    }

                    Log.Info(string.Format("back  {0} http://{1}:{2}{3}", method, thost, tport, path));
                    byte[] newHead = RebuildHead(head, method, path, version, true);
                    string destination = thost + ":" + tport;
                    if (destination != connectedTo)
                    {
                        CloseQuietly(remote);
                        remote = DialOr502(client, method, thost, tport);
                        if (remote == null) return;
                        connectedTo = destination;
                    }
                    SendAll(remote, Concat(newHead, leftover));
                    pending = Pump(client, remote, "back " + destination, true);
                    if (pending.Length == 0) return;
                }
            }
            catch (FormatException exc)
            {
                Log.Warning(string.Format("back  {0}:{1} bad request: {2}", pa, pp, exc.Message));
                SendError(client, 400, "Bad Request", exc.Message);
            }
            catch (SocketException exc)
            {
                Log.Debug(string.Format("back  {0}:{1} socket error: {2}", pa, pp, exc.Message));
            }
            finally
            {
                CloseQuietly(client);
                CloseQuietly(remote);
            }
        }

        static byte[] Concat(byte[] a, byte[] b)
        {
            if (b == null || b.Length == 0) return a;
            byte[] r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        static void Serve(string name, Endpoint bind, WaitCallback handler)
        {
            Socket srv = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            srv.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            try
            {
                srv.Bind(new IPEndPoint(ParseBindAddress(bind.Host), bind.Port));
            }
            catch (Exception exc)
            {
                Log.Error(string.Format("{0}: cannot bind {1}:{2} - {3}", name, bind.Host, bind.Port, exc.Message));
                BindFailed = true;
                Stop.Set();
                CloseQuietly(srv);
                return;
            }
            srv.Listen(128);
            Log.Warning(string.Format("{0} listening on {1}:{2}", name, bind.Host, bind.Port));

            while (!Stop.WaitOne(0))
            {
                try
                {
                    if (!srv.Poll(1000000, SelectMode.SelectRead)) continue;
                    Socket client = srv.Accept();
                    client.NoDelay = true;
                    client.ReceiveTimeout = CONNECT_TIMEOUT * 1000;
                    EndPoint peer = client.RemoteEndPoint;
                    Thread worker = new Thread(delegate()
                    {
                        try { handler(new object[] { client, peer }); }
                        catch (Exception e) { Log.Debug("handler crashed: " + e.Message); }
                    });
                    worker.IsBackground = true;
                    worker.Start();
                }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }
            }
            CloseQuietly(srv);
            Log.Warning(string.Format("{0} stopped", name));
        }

        static IPAddress ParseBindAddress(string host)
        {
            if (host == "0.0.0.0" || host == "*") return IPAddress.Any;
            if (host == "localhost") return IPAddress.Loopback;
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip)) return ip;
            IPAddress[] addrs = Dns.GetHostAddresses(host);
            foreach (IPAddress a in addrs)
                if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            return addrs.Length > 0 ? addrs[0] : IPAddress.Loopback;
        }

        static Endpoint ParseEndpoint(string text, string defaultHost, int defaultPort)
        {
            if (string.IsNullOrEmpty(text)) return new Endpoint(defaultHost, defaultPort);
            if (text.IndexOf(':') < 0) return new Endpoint(text, defaultPort);
            string host; int port;
            SplitHostPort(text, defaultPort, out host, out port);
            return new Endpoint(string.IsNullOrEmpty(host) ? defaultHost : host, port);
        }

        static bool SameEndpoint(Endpoint a, Endpoint b)
        {
            HashSet<string> loop = new HashSet<string> { "127.0.0.1", "localhost", "0.0.0.0", "::1", "*" };
            string ha = loop.Contains(a.Host) ? "*local*" : a.Host;
            string hb = loop.Contains(b.Host) ? "*local*" : b.Host;
            return a.Port == b.Port && ha == hb;
        }

        static string GetOpt(string[] argv, ref int i)
        {
            if (i + 1 >= argv.Length) throw new ArgumentException("missing value for " + argv[i]);
            return argv[++i];
        }

        static void Usage()
        {
            Console.WriteLine(
@"Chained HTTP/HTTPS proxy for Windows + Burp Suite.

usage: proxychain.exe {front|back|both} [options]

  front   feed Burp            back    Burp's upstream/egress
  both    run each in one process

options:
  --listen HOST:PORT       front listener        (default 127.0.0.1:8081)
  --back-listen HOST:PORT  back listener         (default 127.0.0.1:8082)
  --burp HOST:PORT         Burp proxy listener   (default 127.0.0.1:8080)
  --upstream HOST:PORT     optional further proxy the back hop forwards to
  --log FILE               also append logs to FILE
  -v, --verbose            debug logging
  -h, --help               this help

chain:  client -> front(8081) -> Burp(8080) -> back(8082) -> internet");
        }

        static int Main(string[] argv)
        {
            if (argv.Length == 0)
            {
                Usage();
                return 2;
            }

            string mode = null, listen = null, backListen = null;
            string burp = "127.0.0.1:8080", upstreamOpt = null, logfile = null;
            bool verbose = false;

            for (int i = 0; i < argv.Length; i++)
            {
                string a = argv[i];
                switch (a)
                {
                    case "front": case "back": case "both":
                        if (mode != null) { Console.Error.WriteLine("mode already set to '" + mode + "'"); return 2; }
                        mode = a; break;
                    case "--listen": listen = GetOpt(argv, ref i); break;
                    case "--back-listen": backListen = GetOpt(argv, ref i); break;
                    case "--burp": burp = GetOpt(argv, ref i); break;
                    case "--upstream": upstreamOpt = GetOpt(argv, ref i); break;
                    case "--log": logfile = GetOpt(argv, ref i); break;
                    case "-v": case "--verbose": verbose = true; break;
                    case "-h": case "--help": Usage(); return 0;
                    default:
                        Console.Error.WriteLine("unknown argument: " + a);
                        Usage();
                        return 2;
                }
            }

            if (mode == null)
            {
                Console.Error.WriteLine("error: mode (front|back|both) is required\n");
                Usage();
                return 2;
            }

            Log.Level = verbose ? Log.DEBUG : Log.INFO;
            if (!string.IsNullOrEmpty(logfile))
            {
                try { Log.AddFile(logfile); }
                catch (Exception e) { Console.Error.WriteLine("cannot open log file: " + e.Message); return 2; }
            }

            Endpoint frontBind = ParseEndpoint(listen, "127.0.0.1", 8081);
            Endpoint backBind = ParseEndpoint(backListen, "127.0.0.1", 8082);
            Endpoint burpEp = ParseEndpoint(burp, "127.0.0.1", 8080);
            Endpoint upstream = string.IsNullOrEmpty(upstreamOpt) ? null : ParseEndpoint(upstreamOpt, null, 3128);

            if ((mode == "front" || mode == "both") && SameEndpoint(frontBind, burpEp))
            {
                Log.Error(string.Format("refusing to start: front listener and --burp are the same endpoint ({0}:{1}) - traffic would loop back into itself", burpEp.Host, burpEp.Port));
                return 2;
            }
            if (mode == "both" && SameEndpoint(frontBind, backBind))
            {
                Log.Error(string.Format("refusing to start: front and back listeners are both {0}:{1}", frontBind.Host, frontBind.Port));
                return 2;
            }
            if (upstream != null && (mode == "back" || mode == "both") && SameEndpoint(backBind, upstream))
            {
                Log.Error(string.Format("refusing to start: --upstream points at the back listener itself ({0}:{1})", upstream.Host, upstream.Port));
                return 2;
            }

            List<Thread> threads = new List<Thread>();

            if (mode == "front" || mode == "both")
            {
                string bh = burpEp.Host; int bp = burpEp.Port;
                Thread t = new Thread(delegate()
                {
                    Serve("front", frontBind, delegate(object state)
                    {
                        object[] o = (object[])state;
                        HandleFront((Socket)o[0], (EndPoint)o[1], bh, bp);
                    });
                });
                t.IsBackground = true;
                threads.Add(t);
            }
            if (mode == "back" || mode == "both")
            {
                Endpoint up = upstream;
                Thread t = new Thread(delegate()
                {
                    Serve("back ", backBind, delegate(object state)
                    {
                        object[] o = (object[])state;
                        HandleBack((Socket)o[0], (EndPoint)o[1], up);
                    });
                });
                t.IsBackground = true;
                threads.Add(t);
            }

            foreach (Thread t in threads) t.Start();

            if (mode == "front" || mode == "both")
            {
                Log.Warning(string.Format("point your client / Windows system proxy at {0}:{1}", frontBind.Host, frontBind.Port));
                Log.Warning(string.Format("Burp proxy listener expected at {0}:{1}", burpEp.Host, burpEp.Port));
            }
            if (mode == "back" || mode == "both")
            {
                Log.Warning(string.Format("set Burp -> Settings -> Network -> Connections -> Upstream Proxy Servers: destination '*' -> {0}:{1}", backBind.Host, backBind.Port));
                if (upstream != null)
                    Log.Warning(string.Format("back hop forwards on to {0}:{1}", upstream.Host, upstream.Port));
            }
            Log.Warning("Ctrl-C to stop");

            Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                Log.Warning("interrupted, shutting down");
                Stop.Set();
            };

            while (!Stop.WaitOne(500))
            {
                bool anyAlive = false;
                foreach (Thread t in threads) if (t.IsAlive) { anyAlive = true; break; }
                if (!anyAlive) break;
            }
            Stop.Set();
            foreach (Thread t in threads) t.Join(2000);
            return BindFailed ? 1 : 0;
        }
    }
}
