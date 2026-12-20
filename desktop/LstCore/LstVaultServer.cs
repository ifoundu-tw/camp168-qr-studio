using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class LstVaultServer : IDisposable
{
    private const int FreshnessMs = 30000;
    private const int ReplayLimit = 256;
    private const string FrontendPath = "/v3/frontend";
    private const string ExternalApiPath = "/v4/external-api";
    private const string DeviceIdentityPath = "/v5/device-id";
    private const int FrontendLimit = 1024 * 1024;
    private static readonly char[] JsonWhitespace = { ' ', '\t', '\r', '\n' };
    private static readonly Regex FrontendFormat = new Regex("\\A\"format\"[\\t\\r\\n ]*:[\\t\\r\\n ]*1\\z");
    private static readonly Regex FrontendPayload = new Regex("\\A\"payload\"[\\t\\r\\n ]*:[\\t\\r\\n ]*\"[A-Za-z0-9_-]{2,1048000}\"\\z");
    private static readonly Regex FrontendSignature = new Regex("\\A\"signature\"[\\t\\r\\n ]*:[\\t\\r\\n ]*\"[A-Za-z0-9_-]{86}\"\\z");
    private static readonly Regex DeviceField = new Regex(
        "\\A[\\t\\r\\n ]*\"([a-z]+)\"[\\t\\r\\n ]*:[\\t\\r\\n ]*\"([A-Za-z0-9-]*)\"[\\t\\r\\n ]*\\z");
    private static readonly Regex DiagnosticResult = new Regex(
        @"\Adiag--(?:unknown|[0-9]{1,6}(?:p[0-9]{1,6}){1,2})--" +
        @"(?:login|pending|enroll|code|loggedin|unknown)--" +
        @"(?:ready|sign-in-required|not-enabled|expired|busy|cooldown|unknown)--" +
        @"(?:frontend-initialized|frontend-loading|unknown)--[01]{3}\z");
    private static readonly HashSet<string> ExternalApiCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ready", "disabled", "missing", "generated", "copied", "revoked", "unavailable", "failed"
    };
    private readonly byte[] key;
    private readonly int port;
    private readonly TcpListener listener;
    private readonly Thread worker;
    private readonly Func<string, string> resolveDevice;
    private readonly string frontendDirectory;
    private readonly Func<TcpClient, bool> bootstrapPeer;
    private readonly Func<int> embeddedProcessId;
    private readonly object commandLock = new object();
    private readonly Dictionary<string, long> seen = new Dictionary<string, long>(StringComparer.Ordinal);
    private volatile Func<string, string> externalApiHandler;
    private PendingCommand pending;
    private bool disposed;
    private bool quiescing;
    private long lastPoll;
    private string lastStatus;
    private long statusAt;
    private string lastDiagnostic;
    private long diagnosticAt;
    private string lastLayout;
    private long layoutAt;
    private string lastAction;
    private string lastResult;
    private long lastCompleted;
    private Func<string> loadSchedule;
    private Action<string> saveSchedule;
    private Action<string, long> updateState;
    private Func<string> scheduleHealth;

    private sealed class PendingCommand : IDisposable
    {
        internal readonly string Action;
        internal readonly Stopwatch Clock = Stopwatch.StartNew();
        internal readonly ManualResetEvent Changed = new ManualResetEvent(false);
        internal readonly int Budget;
        internal readonly WaitHandle Stopping;
        internal string ManagementPayload;
        internal bool IsManagement { get { return ManagementPayload != null; } }
        internal long Deadline;
        internal LstLoopbackBroker.Ticket Ticket;
        internal string Result;

        internal PendingCommand(string action, int budget, WaitHandle stopping)
        {
            Action = action;
            Budget = budget;
            Stopping = stopping;
            Deadline = Math.Min((action == "status" || action == "diagnostics" || action == "layout") ? 8000 : 12000, budget);
        }

        internal string LostResult { get { return Ticket == null ? "unavailable" : "unknown"; } }

        internal bool AcceptsResult(string result)
        {
            if (IsManagement) return ManagementResult.IsMatch(result);
            if (Action == "diagnostics") return DiagnosticResult.IsMatch(result);
            if (Action == "layout") return LstLoopbackBroker.LayoutJson(result) != null;
            if (Action == "login") return LstLoopbackBroker.LoginCodes.Contains(result);
            if (Action == "ensure-access" || Action == "renew-once" || Action == "scheduled-access")
                return LstLoopbackBroker.LoginCodes.Contains(result) || LstLoopbackBroker.Codes.Contains(result);
            if (Action == "refresh-ui")
                return result == "frontend-updated" || result == "frontend-current" ||
                    result == "frontend-rejected" || result == "frontend-unavailable";
            return LstLoopbackBroker.Codes.Contains(result);
        }

        public void Dispose() { Changed.Dispose(); }
    }

    private static readonly Regex ManagementResult = new Regex(@"\Asettings--(?:ready|saved|busy|failed|unavailable)--(?:[a-f0-9]{2}){0,1024}--(?:[a-f0-9]{32})?--(?:[a-f0-9]{32})?--[01]--[01]\z");

    private LstVaultServer(byte[] pairingKey, int listenPort, Func<string, string> deviceIdentity, string frontendRoot,
        Func<TcpClient, bool> bootstrapPeer, Func<int> embeddedProcessId)
    {
        key = (byte[])pairingKey.Clone();
        port = listenPort;
        resolveDevice = deviceIdentity;
        frontendDirectory = frontendRoot ?? AppDomain.CurrentDomain.BaseDirectory;
        this.bootstrapPeer = bootstrapPeer;
        this.embeddedProcessId = embeddedProcessId;
        listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            LstLoopbackBroker.PreventInheritance(listener.Server.Handle);
            listener.ExclusiveAddressUse = true;
            listener.Start(8);
            worker = new Thread(Serve) { IsBackground = true, Name = "Lei Shen Tower local WebView channel" };
            worker.Start();
        }
        catch (Exception)
        {
            listener.Stop();
            Array.Clear(key, 0, key.Length);
            throw;
        }
    }

    internal static LstVaultServer Start(byte[] key, int port = LstLoopbackBroker.Port,
        Func<string, string> deviceIdentity = null, string frontendDirectory = null, Func<TcpClient, bool> bootstrapPeer = null,
        Func<int> embeddedProcessId = null)
    {
        if (key == null || key.Length != 32) throw new ArgumentException("A pairing key is required.", "key");
        return new LstVaultServer(key, port, deviceIdentity ?? new Func<string, string>(LstDeviceIdentity.Resolve), frontendDirectory, bootstrapPeer, embeddedProcessId);
    }

    internal void SetExternalApiHandler(Func<string, string> handler)
    {
        externalApiHandler = handler;
    }

    internal void SetScheduleHandlers(Func<string> load, Action<string> save, Action<string, long> state, Func<string> health)
    {
        loadSchedule = load; saveSchedule = save; updateState = state; scheduleHealth = health;
    }

    internal bool IsBusy { get { lock (commandLock) return pending != null || quiescing; } }
    internal bool TryQuiesce() { lock (commandLock) { quiescing = true; return pending == null; } }
    internal void Resume() { lock (commandLock) quiescing = false; }

    internal string RunCommand(string action, WaitHandle stopping, int budgetMs)
    {
        if ((action != "status" && action != "renew-once" && action != "refresh-ui" &&
                action != "diagnostics" && action != "layout" && action != "login" && action != "ensure-access" && action != "scheduled-access") || budgetMs <= 0)
            return "unavailable";
        if (action == "layout") budgetMs = Math.Min(6000, budgetMs);
        return RunPending(action, null, stopping, budgetMs);
    }

    internal string RunManagement(string action, string payload, WaitHandle stopping, int budgetMs)
    {
        if ((action != "settings-get" && action != "login-save") || payload == null || payload.Length > 20000 || budgetMs <= 0)
            return "unavailable";
        return RunPending(action, payload, stopping, Math.Min(budgetMs, 30000));
    }

    private string RunPending(string action, string managementPayload, WaitHandle stopping, int budgetMs)
    {
        using (PendingCommand command = new PendingCommand(action, budgetMs, stopping))
        {
            command.ManagementPayload = managementPayload;
            lock (commandLock)
            {
                if (disposed) return "unavailable";
                bool reading = action == "status" || action == "diagnostics" || action == "layout";
                string cached = action == "status" ? lastStatus : action == "layout" ? lastLayout : lastDiagnostic;
                if (reading && cached != null && (pending != null || quiescing)) return cached;
                if (pending != null || quiescing) return "busy";
                pending = command;
            }
            try
            {
                WaitHandle[] events = { stopping, command.Changed };
                while (true)
                {
                    int remaining;
                    lock (commandLock)
                    {
                        if (command.Result != null) return command.Result;
                        remaining = (int)(command.Deadline - command.Clock.ElapsedMilliseconds);
                        if (disposed || remaining <= 0 || stopping.WaitOne(0)) return command.LostResult;
                        command.Changed.Reset();
                    }
                    WaitHandle.WaitAny(events, remaining);
                }
            }
            finally
            {
                lock (commandLock)
                {
                    if (!command.IsManagement && action != "status" && action != "diagnostics" && action != "layout")
                    {
                        lastAction = action;
                        lastResult = command.Result ?? command.LostResult;
                        lastCompleted = LstLoopbackBroker.Now();
                        if (command.Result != null && command.Result != "busy") { statusAt = 0; diagnosticAt = 0; }
                    }
                    pending = null;
                    command.ManagementPayload = null;
                }
            }
        }
    }

    internal string HealthFields()
    {
        lock (commandLock)
        {
            long now = LstLoopbackBroker.Now();
            long age = lastPoll == 0 ? -1 : Math.Max(0, now - lastPoll);
            string frontend = age < 0 ? "not-connected" : age <= 15000 ? "ready" : "stale";
            return "\"frontendState\":\"" + frontend + "\",\"pollAgeMs\":" + age.ToString(CultureInfo.InvariantCulture) +
                ",\"operation\":" + JsonWord(pending == null ? null : pending.IsManagement ? "management" : pending.Action) +
                ",\"lastOperation\":" + JsonWord(lastAction) + ",\"lastResult\":" + JsonWord(lastResult) +
                ",\"lastCompletedMs\":" + lastCompleted.ToString(CultureInfo.InvariantCulture) +
                (scheduleHealth == null ? "" : "," + scheduleHealth());
        }
    }

    internal string SnapshotFields(string action)
    {
        lock (commandLock)
        {
            if (action != "status" && action != "diagnostics" && action != "layout") return "";
            long at = action == "status" ? statusAt : action == "layout" ? layoutAt : diagnosticAt;
            bool hasSnapshot = action == "status" ? lastStatus != null : action == "layout" ? lastLayout != null : lastDiagnostic != null;
            long age = at == 0 ? -1 : Math.Max(0, LstLoopbackBroker.Now() - at);
            return ",\"snapshotAgeMs\":" + age.ToString(CultureInfo.InvariantCulture) + ",\"snapshotStale\":" +
                (!hasSnapshot || age < 0 || age > 15000 ? "true" : "false");
        }
    }

    private static string JsonWord(string text)
    {
        return text == null ? "null" : "\"" + text + "\"";
    }

    private void Serve()
    {
        try
        {
            while (true)
            {
                using (TcpClient client = listener.AcceptTcpClient())
                {
                    LstLoopbackBroker.PreventInheritance(client.Client.Handle);
                    try
                    {
                        NetworkStream stream = client.GetStream();
                        LstLoopbackBroker.Request request = LstLoopbackBroker.ReadRequest(
                            stream, port, LstLoopbackBroker.RequestTimeoutMs);
                        if (request == null) LstLoopbackBroker.Reply(stream, 400, null, null);
                        else Handle(stream, request, client);
                    }
                    catch (IOException) { }
                    catch (SocketException) { }
                }
            }
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        finally
        {
            listener.Stop();
            Array.Clear(key, 0, key.Length);
            lock (commandLock)
            {
                disposed = true;
                if (pending != null) pending.Changed.Set();
            }
        }
    }

    private void Handle(NetworkStream stream, LstLoopbackBroker.Request request, TcpClient client)
    {
        if (request.Path != "/v1/poll" && request.Path != "/v1/result" && request.Path != "/v2/vault" &&
            request.Path != FrontendPath && request.Path != ExternalApiPath && request.Path != DeviceIdentityPath &&
            request.Path != "/v6/schedule" && request.Path != "/v6/state" && request.Path != "/v7/poll" && request.Path != "/v7/result" && request.Path != "/v7/bootstrap" && request.Path != "/v7/mode")
        {
            LstLoopbackBroker.Reply(stream, 404, request.Origin, null);
            return;
        }
        if (request.Method == "OPTIONS" && request.PreflightMethod == "POST")
        {
            LstLoopbackBroker.Reply(stream, 204, request.Origin, null, true);
            return;
        }
        if (request.Method != "POST")
        {
            LstLoopbackBroker.Reply(stream, 405, request.Origin, null);
            return;
        }

        if (request.Path == "/v7/bootstrap")
        {
            bool accepted = false;
            try { accepted = request.Body.Trim(JsonWhitespace) == "{}" && bootstrapPeer != null && bootstrapPeer(client); }
            catch (Exception) { accepted = false; }
            string body = accepted ? "{\"mode\":\"embedded\",\"key\":\"" + BitConverter.ToString(key).Replace("-", "").ToLowerInvariant() + "\"}" : null;
            LstLoopbackBroker.Reply(stream, accepted ? 200 : 403, request.Origin, body);
        }
        else if (request.Path == "/v7/mode")
        {
            var fields = LstLoopbackBroker.ParseFields(request.Body, 2);
            string nonce = fields == null ? "" : LstLoopbackBroker.Get(fields, "nonce");
            string proof = fields == null ? "" : LstLoopbackBroker.Get(fields, "proof");
            if (!LstLoopbackBroker.Nonce.IsMatch(nonce) || !LstLoopbackBroker.Verify(key, "v7|mode|" + nonce, proof))
            { LstLoopbackBroker.Reply(stream, 403, request.Origin, null); return; }
            int pid = 0;
            try { if (bootstrapPeer != null && embeddedProcessId != null) pid = Math.Max(0, embeddedProcessId()); } catch { }
            string mode = bootstrapPeer == null ? "standalone" : "embedded";
            string text = pid.ToString(CultureInfo.InvariantCulture);
            string body = "{\"mode\":\"" + mode + "\",\"pid\":" + text + ",\"proof\":\"" +
                LstLoopbackBroker.Sign(key, "v7|mode|response|" + nonce + "|" + mode + "|" + text) + "\"}";
            LstLoopbackBroker.Reply(stream, 200, request.Origin, body);
        }
        else if (request.Path == "/v6/schedule" || request.Path == "/v6/state") HandleSchedule(stream, request);
        else if (request.Path == FrontendPath) HandleFrontend(stream, request);
        else if (request.Path == "/v2/vault") HandleVault(stream, request);
        else if (request.Path == ExternalApiPath) HandleExternalApi(stream, request);
        else if (request.Path == DeviceIdentityPath) HandleDeviceIdentity(stream, request);
        else HandleCommand(stream, request);
    }

    private void HandleSchedule(NetworkStream stream, LstLoopbackBroker.Request request)
    {
        Dictionary<string, string> fields = LstLoopbackBroker.ParseFields(request.Body, 5);
        bool state = request.Path == "/v6/state";
        string nonce = fields == null ? "" : LstLoopbackBroker.Get(fields, "nonce");
        string time = fields == null ? "" : LstLoopbackBroker.Get(fields, "time");
        string proof = fields == null ? "" : LstLoopbackBroker.Get(fields, "proof");
        string action = fields == null ? "" : LstLoopbackBroker.Get(fields, state ? "screen" : "action");
        string input = fields == null ? "" : LstLoopbackBroker.Get(fields, state ? "due" : "config");
        long now = LstLoopbackBroker.Now(), timestamp, due = 0;
        string protocol = state ? "state" : "schedule";
        bool valid = fields != null && LstLoopbackBroker.Nonce.IsMatch(nonce) &&
            Int64.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp) &&
            timestamp.ToString(CultureInfo.InvariantCulture) == time && timestamp >= now - FreshnessMs && timestamp <= now + FreshnessMs &&
            LstLoopbackBroker.Verify(key, "v6|" + protocol + "|request|" + action + "|" + input + "|" + nonce + "|" + time, proof);
        if (state)
            valid &= (action == "login" || action == "pending" || action == "enroll" || action == "code" || action == "loggedin" || action == "unknown") &&
                Int64.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out due) && due >= 0 && due <= 253402300799999L;
        else valid &= action == "load" ? input.Length == 0 : action == "save" && IsHex(input, 8, 1024);
        if (!valid || !AcceptNonce(nonce, now, now + FreshnessMs))
        {
            LstLoopbackBroker.Reply(stream, 403, request.Origin, null);
            return;
        }
        string code = "failed", config = "";
        try
        {
            if (state)
            {
                if (updateState != null) { updateState(action, due); code = "ready"; }
            }
            else if (loadSchedule != null && saveSchedule != null)
            {
                if (action == "save")
                {
                    byte[] bytes = new byte[input.Length / 2];
                    for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(input.Substring(i * 2, 2), 16);
                    saveSchedule(new UTF8Encoding(false, true).GetString(bytes));
                }
                config = BitConverter.ToString(Encoding.UTF8.GetBytes(loadSchedule() ?? "null")).Replace("-", "").ToLowerInvariant();
                code = action == "save" ? "saved" : "loaded";
            }
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is InvalidDataException || error is ArgumentException || error is UnauthorizedAccessException || error is System.Security.SecurityException)) throw;
        }
        string message = "v6|" + protocol + "|response|" + (state ? "" : action + "|") + nonce + "|" + code + (state ? "" : "|" + config);
        string reply = "{\"code\":\"" + code + "\"" + (state ? "" : ",\"config\":\"" + config + "\"") +
            ",\"proof\":\"" + LstLoopbackBroker.Sign(key, message) + "\"}";
        LstLoopbackBroker.Reply(stream, 200, request.Origin, reply);
    }

    private void HandleDeviceIdentity(NetworkStream stream, LstLoopbackBroker.Request request)
    {
        Dictionary<string, string> fields = ParseDeviceFields(request.Body);
        if (fields == null)
        {
            LstLoopbackBroker.Reply(stream, 403, request.Origin, null);
            return;
        }

        string device = fields["device"];
        string nonce = fields["nonce"];
        string time = fields["time"];
        long now = LstLoopbackBroker.Now();
        long timestamp;
        if ((device.Length != 0 && !LstDeviceIdentity.IsDevice(device)) ||
            !LstLoopbackBroker.Nonce.IsMatch(nonce) ||
            !Int64.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp) ||
            timestamp.ToString(CultureInfo.InvariantCulture) != time ||
            timestamp < now - FreshnessMs || timestamp > now + FreshnessMs ||
            !LstLoopbackBroker.Verify(key, "v5|device-id|request|" + device + "|" + nonce + "|" + time, fields["proof"]) ||
            !AcceptNonce(nonce, now, timestamp + FreshnessMs))
        {
            LstLoopbackBroker.Reply(stream, 403, request.Origin, null);
            return;
        }

        string result = "failed";
        string effective = "";
        try
        {
            string resolved = resolveDevice(device);
            if (resolved != null && (resolved.Length == 0 || LstDeviceIdentity.IsDevice(resolved)) &&
                (device.Length == 0 || device == resolved))
            {
                effective = resolved;
                result = "ready";
            }
        }
        catch (Win32Exception) { }
        catch (InvalidDataException) { }
        catch (IOException) { }
        catch (ArgumentException) { }

        string signature = LstLoopbackBroker.Sign(key,
            "v5|device-id|response|" + nonce + "|" + result + "|" + effective);
        string reply = "{\"code\":\"" + result + "\",\"device\":\"" + effective +
            "\",\"proof\":\"" + signature + "\"}";
        LstLoopbackBroker.Reply(stream, 200, request.Origin, reply);
    }

    private static Dictionary<string, string> ParseDeviceFields(string body)
    {
        string text = body.Trim(JsonWhitespace);
        if (text.Length < 2 || text[0] != '{' || text[text.Length - 1] != '}') return null;
        string[] parts = text.Substring(1, text.Length - 2).Split(',');
        if (parts.Length != 4) return null;
        Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in parts)
        {
            Match match = DeviceField.Match(part);
            if (!match.Success || fields.ContainsKey(match.Groups[1].Value)) return null;
            fields.Add(match.Groups[1].Value, match.Groups[2].Value);
        }
        return fields.ContainsKey("device") && fields.ContainsKey("nonce") && fields.ContainsKey("time") &&
            fields.ContainsKey("proof") ? fields : null;
    }

    private void HandleExternalApi(NetworkStream stream, LstLoopbackBroker.Request request)
    {
        Dictionary<string, string> fields = LstLoopbackBroker.ParseFields(request.Body, 4);
        if (fields == null)
        {
            LstLoopbackBroker.Reply(stream, 403, request.Origin, null);
            return;
        }

        string action = LstLoopbackBroker.Get(fields, "action");
        string nonce = LstLoopbackBroker.Get(fields, "nonce");
        string time = LstLoopbackBroker.Get(fields, "time");
        string proof = LstLoopbackBroker.Get(fields, "proof");
        long now = LstLoopbackBroker.Now();
        long timestamp;
        if ((action != "status" && action != "generate" && action != "copy" && action != "revoke") ||
            !LstLoopbackBroker.Nonce.IsMatch(nonce) ||
            !Int64.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp) ||
            timestamp.ToString(CultureInfo.InvariantCulture) != time ||
            timestamp < now - FreshnessMs || timestamp > now + FreshnessMs ||
            !LstLoopbackBroker.Verify(key, "v4|external-api|request|" + action + "|" + nonce + "|" + time, proof) ||
            !AcceptNonce(nonce, now, timestamp + FreshnessMs))
        {
            LstLoopbackBroker.Reply(stream, 403, request.Origin, null);
            return;
        }

        string result = "unavailable";
        Func<string, string> handler = externalApiHandler;
        if (handler != null)
        {
            try
            {
                string code = handler(action);
                result = ExternalApiCodes.Contains(code) ? code : "failed";
            }
            catch (Exception) { result = "failed"; }
        }
        string signature = LstLoopbackBroker.Sign(key,
            "v4|external-api|response|" + action + "|" + nonce + "|" + result);
        string reply = "{\"code\":\"" + result + "\",\"proof\":\"" + signature + "\"}";
        LstLoopbackBroker.Reply(stream, 200, request.Origin, reply);
    }

    private void HandleFrontend(NetworkStream stream, LstLoopbackBroker.Request request)
    {
        if (request.Body.Trim(JsonWhitespace) != "{}")
        {
            LstLoopbackBroker.Reply(stream, 400, request.Origin, null);
            return;
        }
        string manifest = ReadFrontendManifest();
        LstLoopbackBroker.Reply(stream, manifest == null ? 404 : 200, request.Origin, manifest);
    }

    private string ReadFrontendManifest()
    {
        string path = Path.Combine(frontendDirectory, "frontend-update.json");
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
            // Hold one file handle throughout the read so atomic replacement cannot mix releases.
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                long length = file.Length;
                if (length < 2 || length > FrontendLimit) return null;
                byte[] bytes = new byte[(int)length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int count = file.Read(bytes, offset, bytes.Length - offset);
                    if (count == 0) return null;
                    offset += count;
                }
                foreach (byte value in bytes)
                    if (value > 0x7f) return null;
                string envelope = Encoding.ASCII.GetString(bytes);
                return HasFrontendEnvelopeShape(envelope) ? envelope : null;
            }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (System.Security.SecurityException) { return null; }
    }

    private static bool HasFrontendEnvelopeShape(string envelope)
    {
        string text = envelope.Trim(JsonWhitespace);
        if (text.Length < 2 || text[0] != '{' || text[text.Length - 1] != '}') return false;
        string[] parts = text.Substring(1, text.Length - 2).Split(',');
        if (parts.Length != 3) return false;

        bool format = false;
        bool payload = false;
        bool signature = false;
        foreach (string part in parts)
        {
            string field = part.Trim(JsonWhitespace);
            if (FrontendFormat.IsMatch(field) && !format) format = true;
            else if (FrontendPayload.IsMatch(field) && !payload) payload = true;
            else if (FrontendSignature.IsMatch(field) && !signature) signature = true;
            else return false;
        }
        return format && payload && signature;
    }

    private void HandleCommand(NetworkStream stream, LstLoopbackBroker.Request request)
    {
        bool management = request.Path == "/v7/poll" || request.Path == "/v7/result";
        string protocol = management ? "v7" : "v1";
        bool isPoll = request.Path == "/v1/poll" || request.Path == "/v7/poll";
        Dictionary<string, string> fields = LstLoopbackBroker.ParseFields(request.Body, isPoll ? 2 : 4);
        string nonce = fields == null ? "" : LstLoopbackBroker.Get(fields, "nonce");
        string proof = fields == null ? "" : LstLoopbackBroker.Get(fields, "proof");
        int status = 403;
        string reply = null;
        if (LstLoopbackBroker.Nonce.IsMatch(nonce))
        {
            lock (commandLock)
            {
                PendingCommand command = pending;
                bool alive = !disposed && command != null && command.IsManagement == management && !command.Stopping.WaitOne(0) && command.Result == null &&
                    command.Clock.ElapsedMilliseconds < command.Deadline;
                if (isPoll && LstLoopbackBroker.Verify(key, protocol + "|poll|" + nonce, proof))
                {
                    status = 204;
                    lastPoll = LstLoopbackBroker.Now();
                    if (alive)
                    {
                        if (command.Ticket == null)
                        {
                            command.Ticket = new LstLoopbackBroker.Ticket(key, nonce, command.Action, command.ManagementPayload);
                            command.Deadline = Math.Min(command.Budget, command.Clock.ElapsedMilliseconds +
                                ((command.Action == "ensure-access" || command.Action == "renew-once" || command.Action == "scheduled-access") ? 95000 : 30000));
                            command.Changed.Set();
                        }
                        if (command.Ticket.Nonce == nonce && LstLoopbackBroker.Now() <= command.Ticket.Expires)
                        {
                            status = 200;
                            reply = command.Ticket.Body;
                        }
                    }
                }
                else if (!isPoll && alive && command.Ticket != null)
                {
                    string id = LstLoopbackBroker.Get(fields, "id");
                    string result = LstLoopbackBroker.Get(fields, "code");
                    if (id == command.Ticket.Id && nonce == command.Ticket.Nonce && command.AcceptsResult(result) &&
                        LstLoopbackBroker.Verify(key, protocol + "|result|" + nonce + "|" + id + "|" + result, proof))
                    {
                        command.Result = result;
                        long now = LstLoopbackBroker.Now();
                        if (command.Action == "status") { lastStatus = result; statusAt = now; }
                        if (command.Action == "diagnostics") { lastDiagnostic = result; diagnosticAt = now; }
                        if (command.Action == "layout") { lastLayout = result; layoutAt = now; }
                        command.Changed.Set();
                        status = 204;
                    }
                }
            }
        }
        LstLoopbackBroker.Reply(stream, status, request.Origin, reply);
    }

    private void HandleVault(NetworkStream stream, LstLoopbackBroker.Request request)
    {
        Dictionary<string, string> fields = LstLoopbackBroker.ParseFields(request.Body, 7);
        if (fields == null || !fields.ContainsKey("iv") || !fields.ContainsKey("data"))
        {
            LstLoopbackBroker.Reply(stream, 403, request.Origin, null);
            return;
        }

        string action = LstLoopbackBroker.Get(fields, "action");
        string nonce = LstLoopbackBroker.Get(fields, "nonce");
        string binding = LstLoopbackBroker.Get(fields, "binding");
        string time = LstLoopbackBroker.Get(fields, "time");
        string iv = fields["iv"];
        string data = fields["data"];
        string proof = LstLoopbackBroker.Get(fields, "proof");
        long now = LstLoopbackBroker.Now();
        long timestamp = 0;
        bool save = action == "save";
        bool valid = (save || action == "load" || action == "remove") && LstLoopbackBroker.Nonce.IsMatch(nonce) &&
            IsHex(binding, 64, 64) && Int64.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp) &&
            timestamp.ToString(CultureInfo.InvariantCulture) == time &&
            timestamp >= now - FreshnessMs && timestamp <= now + FreshnessMs &&
            (save ? IsHex(iv, 24, 24) && IsHex(data, 34, 4940) : iv.Length == 0 && data.Length == 0) &&
            LstLoopbackBroker.Verify(key, "v2|vault|request|" + action + "|" + nonce + "|" + binding + "|" + time +
                "|" + iv + "|" + data, proof);
        if (!valid || !AcceptNonce(nonce, now, timestamp + FreshnessMs))
        {
            LstLoopbackBroker.Reply(stream, 403, request.Origin, null);
            return;
        }

        string result = "failed";
        string replyIv = "";
        string replyData = "";
        try
        {
            if (save)
            {
                LstTotpVault.Save(binding, iv, data);
                result = "saved";
            }
            else if (action == "remove")
            {
                LstTotpVault.Remove(binding);
                result = "removed";
            }
            else
            {
                string[] envelope = LstTotpVault.Load(binding);
                if (envelope == null) result = "missing";
                else if (envelope.Length == 2 && IsHex(envelope[0], 24, 24) && IsHex(envelope[1], 34, 4940))
                {
                    replyIv = envelope[0];
                    replyData = envelope[1];
                    result = "loaded";
                }
            }
        }
        catch (Win32Exception) { }
        catch (InvalidDataException) { }
        catch (ArgumentException) { }

        string signature = LstLoopbackBroker.Sign(key, "v2|vault|response|" + nonce + "|" + binding + "|" +
            result + "|" + replyIv + "|" + replyData);
        string reply = "{\"code\":\"" + result + "\",\"iv\":\"" + replyIv + "\",\"data\":\"" + replyData +
            "\",\"proof\":\"" + signature + "\"}";
        LstLoopbackBroker.Reply(stream, 200, request.Origin, reply);
    }

    private bool AcceptNonce(string nonce, long now, long expires)
    {
        // Only the listener thread uses this state. Live nonces are never evicted.
        List<string> expired = new List<string>();
        foreach (KeyValuePair<string, long> entry in seen)
            if (entry.Value < now) expired.Add(entry.Key);
        foreach (string previous in expired) seen.Remove(previous);
        if (seen.Count >= ReplayLimit || seen.ContainsKey(nonce)) return false;
        seen.Add(nonce, expires);
        return true;
    }

    private static bool IsHex(string value, int min, int max)
    {
        if (value == null || value.Length < min || value.Length > max || value.Length % 2 != 0) return false;
        foreach (char ch in value)
            if ((ch < '0' || ch > '9') && (ch < 'a' || ch > 'f')) return false;
        return true;
    }

    public void Dispose()
    {
        lock (commandLock)
        {
            if (disposed) return;
            disposed = true;
            if (pending != null) pending.Changed.Set();
        }
        listener.Stop();
        worker.Join(4000);
    }
}
