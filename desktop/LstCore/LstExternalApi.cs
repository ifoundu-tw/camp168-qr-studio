using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class LstExternalApi : IDisposable
{
    internal const int DefaultPort = 17844;
    private const int HeaderLimit = 4096;
    private const int BodyLimit = 32;
    private const int RequestTimeoutMs = 3000;
    private const int CommandTimeoutMs = 110000;
    private const int ClientLimit = 8;
    private static readonly Regex HeaderName = new Regex(@"\A[A-Za-z0-9-]+\z");
    private static readonly Regex Diagnostic = new Regex(
        @"\Adiag--(unknown|[0-9]{1,6}(?:p[0-9]{1,6}){1,2})--" +
        @"(login|pending|enroll|code|loggedin|unknown)--" +
        @"(ready|sign-in-required|not-enabled|expired|busy|cooldown|unknown)--" +
        @"(frontend-initialized|frontend-loading|unknown)--([01])([01])([01])\z");
    private static readonly Regex MethodToken = new Regex(@"\A[A-Z]+\z");
    private static readonly Dictionary<string, string> Routes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "/v1/status", "status" },
        { "/v1/diagnostics", "diagnostics" },
        { "/v1/layout", "layout" },
        { "/v1/login", "login" },
        { "/v1/renew-once", "renew-once" },
        { "/v1/refresh-ui", "refresh-ui" }
        ,{ "/v1/ensure-access", "ensure-access" }
        ,{ "/v1/health", "health" }
        ,{ "/v1/reload-runtime", "reload-runtime" }
    };

    private readonly TcpListener listener;
    private readonly Thread worker;
    private readonly Func<string, bool> authorize;
    private readonly Func<string, WaitHandle, int, string> dispatch;
    private readonly Func<string> health;
    private readonly Action reload;
    private readonly Func<string, string> snapshot;
    private readonly Func<string> refreshFrontend;
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
    private readonly object stateLock = new object();
    private readonly string host;
    private bool disposed;
    private bool accepting = true;

    internal int Port { get; private set; }

    internal LstExternalApi(Func<string, bool> authorize, Func<string, WaitHandle, int, string> dispatch,
        int port = DefaultPort, Func<string> health = null, Action reload = null, Func<string, string> snapshot = null,
        Func<string> refreshFrontend = null)
    {
        if (authorize == null) throw new ArgumentNullException("authorize");
        if (dispatch == null) throw new ArgumentNullException("dispatch");
        this.authorize = authorize;
        this.dispatch = dispatch;
        this.health = health;
        this.reload = reload;
        this.snapshot = snapshot;
        this.refreshFrontend = refreshFrontend;
        listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            LstLoopbackBroker.PreventInheritance(listener.Server.Handle);
            listener.ExclusiveAddressUse = true;
            listener.Start(ClientLimit);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            host = "127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture);
            worker = new Thread(Serve) { IsBackground = true, Name = "Lei Shen Tower external API" };
            worker.Start();
        }
        catch
        {
            listener.Stop();
            stopping.Dispose();
            throw;
        }
    }

    private void Serve()
    {
        try
        {
            while (true)
            {
                TcpClient client = listener.AcceptTcpClient();
                LstLoopbackBroker.PreventInheritance(client.Client.Handle);
                lock (stateLock)
                {
                    if (!disposed && clients.Count < ClientLimit)
                    {
                        clients.Add(client);
                        if (ThreadPool.QueueUserWorkItem(HandleClient, client)) continue;
                        clients.Remove(client);
                    }
                }
                client.Close();
            }
        }
        catch (SocketException) { }
        catch (InvalidOperationException) { }
        finally
        {
            Dispose();
            lock (stateLock)
            {
                accepting = false;
                if (clients.Count == 0) stopping.Dispose();
            }
        }
    }

    private void HandleClient(object connection)
    {
        TcpClient client = (TcpClient)connection;
        try
        {
            using (NetworkStream stream = client.GetStream())
            {
                try { Handle(stream); }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }
        catch (SocketException) { }
        catch (InvalidOperationException) { }
        finally
        {
            client.Close();
            lock (stateLock)
            {
                clients.Remove(client);
                if (!accepting && clients.Count == 0) stopping.Dispose();
            }
        }
    }

    private void Handle(NetworkStream stream)
    {
        byte[] buffer = new byte[HeaderLimit + BodyLimit];
        Stopwatch elapsed = Stopwatch.StartNew();
        int length = 0;
        int headerEnd = ReadHeaders(stream, buffer, elapsed, ref length);
        string method;
        string path;
        Dictionary<string, string> headers;
        if (headerEnd < 0 || !ParseHeaders(buffer, headerEnd, out method, out path, out headers) ||
            GetHeader(headers, "Host") != host || headers.ContainsKey("Transfer-Encoding"))
        {
            ReplyCode(stream, 400, "invalid-request");
            return;
        }
        if (headers.ContainsKey("Origin") || headers.ContainsKey("Sec-Fetch-Site") ||
            headers.ContainsKey("Sec-Fetch-Dest"))
        {
            ReplyCode(stream, 403, "browser-request");
            return;
        }
        if (!Authorized(GetHeader(headers, "Authorization")))
        {
            ReplyCode(stream, 401, "unauthorized", "WWW-Authenticate: Bearer\r\n");
            return;
        }

        string action;
        if (!Routes.TryGetValue(path, out action))
        {
            ReplyCode(stream, 404, "unknown-route");
            return;
        }
        string expectedMethod = action == "status" || action == "diagnostics" || action == "layout" || action == "health" ? "GET" : "POST";
        if (method != expectedMethod)
        {
            ReplyCode(stream, 405, "method-not-allowed", "Allow: " + expectedMethod + "\r\n");
            return;
        }

        int bodyLength = 0;
        string lengthHeader = GetHeader(headers, "Content-Length");
        if ((lengthHeader != null && (!Int32.TryParse(lengthHeader, NumberStyles.None, CultureInfo.InvariantCulture,
                out bodyLength) || bodyLength > BodyLimit)) ||
            (method == "GET" && bodyLength != 0) || length > headerEnd + bodyLength)
        {
            ReplyCode(stream, 400, "invalid-request");
            return;
        }
        string expect = GetHeader(headers, "Expect");
        if (expect != null && !String.Equals(expect, "100-continue", StringComparison.OrdinalIgnoreCase))
        {
            ReplyCode(stream, 417, "unsupported-expectation");
            return;
        }
        if (expect != null && length < headerEnd + bodyLength) WriteAscii(stream, "HTTP/1.1 100 Continue\r\n\r\n");

        while (length < headerEnd + bodyLength)
        {
            int count = Read(stream, buffer, length, headerEnd + bodyLength - length, elapsed);
            if (count <= 0)
            {
                ReplyCode(stream, 400, "invalid-request");
                return;
            }
            length += count;
        }
        if (bodyLength > 0 && Encoding.ASCII.GetString(buffer, headerEnd, bodyLength)
                .Trim(' ', '\r', '\n', '\t') != "{}")
        {
            ReplyCode(stream, 400, "invalid-request");
            return;
        }

        // Check again after reading the body so a disable or key rotation takes effect while a request is arriving.
        if (stopping.WaitOne(0) || !Authorized(GetHeader(headers, "Authorization")))
        {
            ReplyCode(stream, 401, "unauthorized", "WWW-Authenticate: Bearer\r\n");
            return;
        }
        string result;
        if (action == "health")
        {
            if (health == null) ReplyCode(stream, 503, "unavailable");
            else Reply(stream, 200, health());
            return;
        }
        if (action == "reload-runtime")
        {
            if (reload == null) { ReplyCode(stream, 503, "unavailable"); return; }
            ReplyCode(stream, 202, "accepted");
            reload();
            return;
        }
        if (action == "refresh-ui" && refreshFrontend != null)
        {
            // Acknowledge the outer host's asynchronous visible UI refresh first.
            // Internal native refresh commands continue through dispatch unchanged.
            ReplyCode(stream, 202, "accepted");
            try { refreshFrontend(); } catch { }
            return;
        }
        try { result = dispatch(action, stopping, action == "layout" ? 6000 : CommandTimeoutMs); }
        catch (Exception) { result = "unavailable"; }
        if (!stopping.WaitOne(0)) ReplyResult(stream, action, result);
    }

    private bool Authorized(string header)
    {
        const string prefix = "Bearer ";
        if (header == null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        try { return authorize(header.Substring(prefix.Length)); }
        catch (Exception) { return false; }
    }

    private static int ReadHeaders(NetworkStream stream, byte[] buffer, Stopwatch elapsed, ref int length)
    {
        while (length < HeaderLimit)
        {
            int previous = length;
            int count = Read(stream, buffer, length, HeaderLimit - length, elapsed);
            if (count <= 0) break;
            length += count;
            for (int i = Math.Max(0, previous - 3); i + 3 < length; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                    return i + 4;
            }
        }
        return -1;
    }

    private static int Read(NetworkStream stream, byte[] buffer, int offset, int length, Stopwatch elapsed)
    {
        int remaining = RequestTimeoutMs - (int)elapsed.ElapsedMilliseconds;
        if (remaining <= 0) return 0;
        stream.ReadTimeout = remaining;
        return stream.Read(buffer, offset, length);
    }

    private static bool ParseHeaders(byte[] buffer, int headerEnd, out string method, out string path,
        out Dictionary<string, string> headers)
    {
        method = null;
        path = null;
        headers = null;
        for (int i = 0; i < headerEnd; i++)
        {
            byte value = buffer[i];
            if (value > 126 || (value < 32 && value != '\r' && value != '\n' && value != '\t')) return false;
        }
        string[] lines = Encoding.ASCII.GetString(buffer, 0, headerEnd - 4)
            .Split(new[] { "\r\n" }, StringSplitOptions.None);
        string[] requestLine = lines[0].Split(' ');
        if (lines.Length < 2 || requestLine.Length != 3 || requestLine[2] != "HTTP/1.1" ||
            !MethodToken.IsMatch(requestLine[0]) || !requestLine[1].StartsWith("/", StringComparison.Ordinal) ||
            requestLine[1].IndexOfAny(new[] { '\r', '\n', '\t' }) >= 0) return false;

        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int split = lines[i].IndexOf(':');
            if (split < 1) return false;
            string name = lines[i].Substring(0, split);
            string value = lines[i].Substring(split + 1).Trim(' ', '\t');
            if (!HeaderName.IsMatch(name) || headers.ContainsKey(name) || value.IndexOfAny(new[] { '\r', '\n' }) >= 0)
                return false;
            headers.Add(name, value);
        }
        method = requestLine[0];
        path = requestLine[1];
        return true;
    }

    private static string GetHeader(Dictionary<string, string> headers, string name)
    {
        string value;
        return headers.TryGetValue(name, out value) ? value : null;
    }

    private void ReplyResult(NetworkStream stream, string action, string code)
    {
        string extra = snapshot == null ? "" : snapshot(action);
        if (code == "busy") { ReplyCode(stream, 409, code); return; }
        if (code == "not-running")
        {
            ReplyCode(stream, action == "status" ? 200 : 503, code);
            return;
        }
        if (code == "unknown" && action != "status")
        {
            ReplyCode(stream, 504, code);
            return;
        }
        if (action == "diagnostics" && !String.IsNullOrEmpty(code))
        {
            Match match = Diagnostic.Match(code);
            if (match.Success)
            {
                string version = match.Groups[1].Value;
                string pageVersion = version == "unknown" ? "null" : "\"v" + version.Replace('p', '.') + "\"";
                Reply(stream, 200, "{\"code\":\"diagnostics\",\"pageVersion\":" + pageVersion +
                    ",\"screen\":\"" + match.Groups[2].Value + "\",\"renewal\":\"" + match.Groups[3].Value +
                    "\",\"boot\":\"" + match.Groups[4].Value + "\",\"updateAvailable\":" + JsonBoolean(match, 5) +
                    ",\"oneClickAvailable\":" + JsonBoolean(match, 6) + ",\"vaultAvailable\":" +
                    JsonBoolean(match, 7) + extra + "}");
                return;
            }
        }
        if (action == "layout")
        {
            string layout = LstLoopbackBroker.LayoutJson(code);
            if (layout != null)
            {
                Reply(stream, 200, layout.Substring(0, layout.Length - 1) + extra + "}");
                return;
            }
        }
        if (action == "refresh-ui")
        {
            switch (code)
            {
                case "frontend-updated":
                case "frontend-current":
                    ReplyCode(stream, 200, code);
                    return;
                case "frontend-rejected":
                    ReplyCode(stream, 409, code);
                    return;
                default:
                    ReplyCode(stream, 503, "frontend-unavailable");
                    return;
            }
        }
        if ((action == "login" || action == "ensure-access" || action == "renew-once") && LstLoopbackBroker.LoginCodes.Contains(code) && code != "unavailable")
        {
            bool authenticated = code == "logged-in" || code == "already-logged-in";
            ReplyCode(stream, authenticated ? 200 : 409, code);
            return;
        }
        if (action == "status" || action == "renew-once" || action == "ensure-access")
        {
            if (LstLoopbackBroker.Codes.Contains(code) && code != "unavailable")
            {
                bool conflict = action != "status" && (code == "busy" || code == "cooldown");
                Reply(stream, conflict ? 409 : 200, "{\"code\":\"" + code + "\"" + extra + "}");
                return;
            }
        }
        ReplyCode(stream, 503, "unavailable");
    }

    private static string JsonBoolean(Match match, int index)
    {
        return match.Groups[index].Value == "1" ? "true" : "false";
    }

    private static void ReplyCode(NetworkStream stream, int status, string code, string extraHeader = "")
    {
        Reply(stream, status, "{\"code\":\"" + code + "\"}", extraHeader);
    }

    private static void Reply(NetworkStream stream, int status, string body, string extraHeader = "")
    {
        string reason;
        switch (status)
        {
            case 200: reason = "OK"; break;
            case 202: reason = "Accepted"; break;
            case 400: reason = "Bad Request"; break;
            case 401: reason = "Unauthorized"; break;
            case 403: reason = "Forbidden"; break;
            case 404: reason = "Not Found"; break;
            case 405: reason = "Method Not Allowed"; break;
            case 409: reason = "Conflict"; break;
            case 417: reason = "Expectation Failed"; break;
            case 504: reason = "Gateway Timeout"; break;
            default: reason = "Service Unavailable"; break;
        }
        WriteAscii(stream, "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + reason +
            "\r\nContent-Type: application/json\r\nCache-Control: no-store\r\nConnection: close\r\n" +
            "X-Content-Type-Options: nosniff\r\n" + extraHeader + "Content-Length: " +
            body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n" + body);
    }

    private static void WriteAscii(NetworkStream stream, string message)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(message);
        stream.WriteTimeout = 1000;
        stream.Write(bytes, 0, bytes.Length);
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (disposed) return;
            disposed = true;
            stopping.Set();
            listener.Stop();
            foreach (TcpClient client in clients) client.Close();
        }
    }
}
