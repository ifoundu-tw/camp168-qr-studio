using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

// Only typed structural metadata belongs here. Never serialize exceptions, messages or arbitrary objects.
internal sealed class LstLifecycleJournal : IDisposable
{
    private static readonly Regex ManagedLog = new Regex(@"\A(?<day>[0-9]{4}-[0-9]{2}-[0-9]{2})(?:-(?<part>[0-9]{3,9}))?\.jsonl\z", RegexOptions.CultureInvariant);
    private static readonly Regex Session = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    private readonly object gate = new object();
    private readonly string installation;
    private readonly string directory;
    private readonly string marker;
    private readonly string build;
    private readonly string launchMode;
    private readonly int hostPid;
    private readonly Func<DateTime> utcNow;
    private readonly Func<long> uptime;
    private readonly int maxBytes;
    private readonly int retentionDays;
    private readonly int maxSegments;
    private readonly string startedUtc;
    private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
    private string hostState = "starting";
    private string nativeState = "unknown";
    private int? nativePid;
    private bool nativeExitObserved;
    private int? nativeExitCode;
    private int? explorerPid;
    private bool ended;
    private bool disposed;
    private bool lastWriteSucceeded;

    internal string SessionId { get; private set; }
    internal bool LastWriteSucceeded { get { lock (gate) return lastWriteSucceeded; } }

    internal LstLifecycleJournal(string installation, string build, string launchMode, int hostPid)
        : this(installation, build, launchMode, hostPid, () => DateTime.UtcNow, 1024 * 1024, 30, 8) { }

    internal LstLifecycleJournal(string installation, string build, string launchMode, int hostPid,
        Func<DateTime> utcNow, int maxBytes, int retentionDays, int maxSegments)
        : this(installation, build, launchMode, hostPid, utcNow, maxBytes, retentionDays, maxSegments, ReadUptime) { }

    internal LstLifecycleJournal(string installation, string build, string launchMode, int hostPid,
        Func<DateTime> utcNow, int maxBytes, int retentionDays, int maxSegments, Func<long> uptime)
    {
        if (String.IsNullOrWhiteSpace(installation) || hostPid <= 0 || utcNow == null || uptime == null ||
            maxBytes < 2048 || retentionDays < 1 || retentionDays > 365 || maxSegments < 1 || maxSegments > 64)
            throw new ArgumentException("Invalid lifecycle journal configuration.");
        this.installation = Path.GetFullPath(installation).TrimEnd(Path.DirectorySeparatorChar);
        this.build = Token(build, 64);
        this.launchMode = Token(launchMode, 32);
        this.hostPid = hostPid;
        this.utcNow = utcNow;
        this.uptime = uptime;
        this.maxBytes = maxBytes;
        this.retentionDays = retentionDays;
        this.maxSegments = maxSegments;
        AssertAncestors(this.installation);
        if (!Directory.Exists(this.installation)) throw new DirectoryNotFoundException();
        directory = Path.Combine(this.installation, "執行資料", "lifecycle");
        EnsureDirectory(directory);
        marker = Path.Combine(directory, "session-state.json");
        AssertFile(marker, false);
        AssertFile(Path.Combine(directory, "update-intent.json"), false);
        SessionId = Guid.NewGuid().ToString("N");
        DateTime time = Now();
        startedUtc = Stamp(time);
        Safe(delegate
        {
            RecordPrevious(time);
            Append(Event("host.start", "starting", time));
            WriteState(time, false, null, null);
        });
    }

    internal void Record(string phase, string state, Exception error)
    {
        Safe(delegate
        {
            Dictionary<string, object> entry = Event(phase, state, Now());
            AddError(entry, error);
            Append(entry);
        });
    }

    internal void RecordNative(string state, int? pid, bool exitObserved, int? exitCode)
    {
        Safe(delegate
        {
            DateTime time = Now();
            nativeState = Token(state, 96);
            nativePid = pid.HasValue && pid.Value > 0 ? pid : null;
            nativeExitObserved = exitObserved;
            nativeExitCode = exitObserved ? exitCode : null;
            Dictionary<string, object> entry = Event("native.state", nativeState, time);
            entry["nativePid"] = nativePid;
            entry["exitObserved"] = nativeExitObserved;
            entry["exitCode"] = nativeExitCode;
            Append(entry);
            WriteState(time, false, null, null);
        });
    }

    internal void Heartbeat(string state, string native, int? pid)
    {
        Safe(delegate
        {
            hostState = Token(state, 96);
            nativeState = Token(native, 96);
            nativePid = pid.HasValue && pid.Value > 0 ? pid : null;
            WriteState(Now(), false, null, null);
        });
    }

    internal void RecordShell(string state, int? pid)
    {
        Safe(delegate
        {
            DateTime time = Now();
            explorerPid = pid.HasValue && pid.Value > 0 ? pid : null;
            Dictionary<string, object> entry = Event("shell.state", state, time);
            entry["explorerPid"] = explorerPid;
            Append(entry);
            WriteState(time, false, null, null);
        });
    }

    internal void End(string reason, int exitCode)
    {
        Safe(delegate
        {
            DateTime time = Now();
            string safeReason = Token(reason, 96);
            Dictionary<string, object> entry = Event("host.exit", safeReason, time);
            entry["exitCode"] = exitCode;
            entry["nativePid"] = nativePid;
            entry["nativeExitObserved"] = nativeExitObserved;
            entry["nativeExitCode"] = nativeExitCode;
            Append(entry);
            hostState = "ended";
            WriteState(time, true, safeReason, exitCode);
            ended = true;
        });
    }

    private void Safe(Action operation)
    {
        lock (gate)
        {
            if (disposed || ended) return;
            try { operation(); lastWriteSucceeded = true; }
            catch { lastWriteSucceeded = false; }
        }
    }

    private DateTime Now() { return utcNow().ToUniversalTime(); }
    private long Uptime() { try { return Math.Max(0, uptime()); } catch { return 0; } }
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    private static long ReadUptime() { return checked((long)GetTickCount64()); }
    private static string BootEstimate(DateTime time, long milliseconds)
    { try { return Stamp(time.AddMilliseconds(-milliseconds)); } catch { return null; } }
    private static string Stamp(DateTime value) { return value.ToString("o", CultureInfo.InvariantCulture); }
    private Dictionary<string, object> Event(string phase, string state, DateTime time)
    {
        string name = Token(phase, 96);
        long tick = Uptime();
        return new Dictionary<string, object> {
            { "schema", 1 }, { "utc", Stamp(time) }, { "event", name }, { "phase", name },
            { "state", Token(state, 96) }, { "sessionId", SessionId }, { "hostPid", hostPid },
            { "build", build }, { "launchMode", launchMode }, { "osUptimeMs", tick },
            { "osBootUtcEstimate", BootEstimate(time, tick) }, { "explorerPid", explorerPid },
            { "nativeState", nativeState }, { "nativePid", nativePid },
            { "nativeExitObserved", nativeExitObserved }, { "nativeExitCode", nativeExitCode }
        };
    }

    private void RecordPrevious(DateTime time)
    {
        if (!File.Exists(marker)) return;
        Dictionary<string, object> previous;
        Guid parsedSession;
        DateTime heartbeat;
        try
        {
            previous = serializer.Deserialize<Dictionary<string, object>>(ReadBounded(marker, 65536));
            if (previous == null || !HasInt(previous, "schema", 1) || !previous.ContainsKey("sessionId") ||
                !(previous["sessionId"] is string) || !Session.IsMatch((string)previous["sessionId"]) ||
                !Guid.TryParseExact((string)previous["sessionId"], "N", out parsedSession) ||
                !previous.ContainsKey("hostPid") || !(previous["hostPid"] is int) || (int)previous["hostPid"] <= 0 ||
                !previous.ContainsKey("cleanExit") || !(previous["cleanExit"] is bool) ||
                !previous.ContainsKey("heartbeatUtc") || !(previous["heartbeatUtc"] is string) ||
                !DateTime.TryParse((string)previous["heartbeatUtc"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out heartbeat))
                throw new InvalidDataException();
        }
        catch
        {
            Append(Event("host.previous-session", "previous-state-invalid", time));
            return;
        }
        bool update = ConsumeUpdateIntent((int)previous["hostPid"], time);
        if ((bool)previous["cleanExit"]) return;
        Dictionary<string, object> entry = Event("host.previous-session", update ? "unclean-after-update-request" : "unexpected-previous-end", time);
        entry["previousSessionId"] = previous["sessionId"];
        entry["previousHostPid"] = previous["hostPid"];
        entry["previousHeartbeatUtc"] = Stamp(heartbeat.ToUniversalTime());
        long previousUptime;
        if (TryLong(previous, "osUptimeMs", out previousUptime) && previousUptime >= 0)
        {
            entry["previousOsUptimeMs"] = previousUptime;
            entry["uptimeResetObserved"] = Uptime() < previousUptime;
        }
        object previousBoot;
        DateTime previousBootTime;
        if (previous.TryGetValue("osBootUtcEstimate", out previousBoot) && previousBoot is string &&
            DateTime.TryParse((string)previousBoot, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out previousBootTime))
            entry["previousOsBootUtcEstimate"] = Stamp(previousBootTime.ToUniversalTime());
        Append(entry);
    }

    private bool ConsumeUpdateIntent(int previousPid, DateTime time)
    {
        string path = Path.Combine(directory, "update-intent.json");
        if (!File.Exists(path)) return false;
        DateTime when;
        Dictionary<string, object> intent;
        try
        {
            intent = serializer.Deserialize<Dictionary<string, object>>(ReadBounded(path, 8192));
            if (intent == null || intent.Count != 4 || !HasInt(intent, "schema", 1) || !HasInt(intent, "hostPid", previousPid) ||
                !intent.ContainsKey("reason") || !(intent["reason"] is string) || (string)intent["reason"] != "installer-update" ||
                !intent.ContainsKey("utc") || !(intent["utc"] is string) ||
                !DateTime.TryParse((string)intent["utc"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when)) return false;
            double age = (time - when.ToUniversalTime()).TotalSeconds;
            if (age < 0) return false;
            File.Delete(path);
            return age <= 300;
        }
        catch { return false; }
    }

    private static bool HasInt(Dictionary<string, object> data, string name, int expected)
    { return data.ContainsKey(name) && data[name] is int && (int)data[name] == expected; }
    private static bool TryLong(Dictionary<string, object> data, string name, out long value)
    {
        value = 0;
        object field;
        if (!data.TryGetValue(name, out field)) return false;
        if (field is int) { value = (int)field; return true; }
        if (field is long) { value = (long)field; return true; }
        return false;
    }

    private void WriteState(DateTime time, bool clean, string reason, int? exitCode)
    {
        Prune(time);
        long tick = Uptime();
        var state = new Dictionary<string, object> {
            { "schema", 1 }, { "sessionId", SessionId }, { "hostPid", hostPid }, { "build", build }, { "launchMode", launchMode },
            { "startedUtc", startedUtc }, { "heartbeatUtc", Stamp(time) }, { "cleanExit", clean },
            { "hostState", hostState }, { "nativeState", nativeState }, { "nativePid", nativePid },
            { "nativeExitObserved", nativeExitObserved }, { "nativeExitCode", nativeExitCode },
            { "endReason", reason }, { "exitCode", exitCode }, { "explorerPid", explorerPid },
            { "osUptimeMs", tick }, { "osBootUtcEstimate", BootEstimate(time, tick) }
        };
        AtomicWrite(marker, Utf8.GetBytes(serializer.Serialize(state)));
    }

    private void Append(Dictionary<string, object> entry)
    {
        DateTime time = Now();
        EnsureDirectory(directory);
        Prune(time);
        byte[] bytes = Utf8.GetBytes(serializer.Serialize(entry) + "\n");
        if (bytes.Length > maxBytes) throw new InvalidDataException("Lifecycle event exceeds limit.");
        string day = time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int part = 0;
        foreach (string file in Directory.GetFiles(directory, day + "*.jsonl"))
        {
            Match match = ManagedLog.Match(Path.GetFileName(file));
            if (!match.Success || match.Groups["day"].Value != day) continue;
            AssertFile(file, true);
            int number = match.Groups["part"].Success ? Int32.Parse(match.Groups["part"].Value, CultureInfo.InvariantCulture) : 0;
            part = Math.Max(part, number);
        }
        string path = LogPath(day, part);
        if (File.Exists(path) && new FileInfo(path).Length + bytes.Length > maxBytes)
        {
            if (part >= 999999999) throw new InvalidDataException("Lifecycle segment range exhausted.");
            part++;
            path = LogPath(day, part);
        }
        AssertFile(path, false);
        using (FileStream file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
        { file.Write(bytes, 0, bytes.Length); file.Flush(true); }
        var today = new List<string>();
        foreach (string file in Directory.GetFiles(directory, day + "*.jsonl"))
        {
            Match match = ManagedLog.Match(Path.GetFileName(file));
            if (match.Success && match.Groups["day"].Value == day) today.Add(file);
        }
        // The first segment has no suffix, so order by its numeric index.
        today.Sort(delegate(string left, string right) { return Segment(left).CompareTo(Segment(right)); });
        while (today.Count > maxSegments) { AssertFile(today[0], true); File.Delete(today[0]); today.RemoveAt(0); }
    }

    private string LogPath(string day, int part)
    { return Path.Combine(directory, day + (part == 0 ? "" : "-" + part.ToString("D3", CultureInfo.InvariantCulture)) + ".jsonl"); }
    private static int Segment(string path)
    {
        Match match = ManagedLog.Match(Path.GetFileName(path));
        return match.Groups["part"].Success ? Int32.Parse(match.Groups["part"].Value, CultureInfo.InvariantCulture) : 0;
    }

    private void Prune(DateTime time)
    {
        EnsureDirectory(directory);
        DateTime earliest = time.Date.AddDays(-(retentionDays - 1));
        foreach (string path in Directory.GetFiles(directory, "*.jsonl"))
        {
            Match match = ManagedLog.Match(Path.GetFileName(path));
            DateTime day;
            if (!match.Success || !DateTime.TryParseExact(match.Groups["day"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out day) || day >= earliest) continue;
            AssertFile(path, true);
            File.Delete(path);
        }
    }

    private void AtomicWrite(string path, byte[] bytes)
    {
        EnsureDirectory(directory);
        AssertFile(path, false);
        string temporary = Path.Combine(directory, ".state-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (FileStream file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { file.Write(bytes, 0, bytes.Length); file.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private string ReadBounded(string path, int maximum)
    {
        AssertFile(path, true);
        using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (file.Length < 1 || file.Length > maximum) throw new InvalidDataException();
            byte[] bytes = new byte[(int)file.Length];
            int offset = 0;
            while (offset < bytes.Length) { int read = file.Read(bytes, offset, bytes.Length - offset); if (read == 0) throw new EndOfStreamException(); offset += read; }
            return new UTF8Encoding(false, true).GetString(bytes);
        }
    }

    private void EnsureDirectory(string path)
    {
        string full = Path.GetFullPath(path);
        if (full != installation && !full.StartsWith(installation + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        AssertAncestors(full);
        Directory.CreateDirectory(full);
        AssertAncestors(full);
    }
    private static void AssertAncestors(string path)
    {
        for (string current = Path.GetFullPath(path); !String.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Lifecycle paths cannot contain links.");
    }
    private void AssertFile(string path, bool required)
    {
        string full = Path.GetFullPath(path);
        if (!String.Equals(Path.GetDirectoryName(full), directory, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        AssertAncestors(full);
        if (Directory.Exists(full)) throw new InvalidDataException();
        if (required && !File.Exists(full)) throw new FileNotFoundException();
    }
    private static string Token(string input, int maximum)
    {
        if (String.IsNullOrEmpty(input)) return "unknown";
        string value = Regex.Replace(input, "[^A-Za-z0-9._-]", "-");
        return value.Length > maximum ? value.Substring(0, maximum) : value;
    }
    private static void AddError(Dictionary<string, object> entry, Exception error)
    {
        if (error == null) return;
        entry["exceptionType"] = Token(error.GetType().FullName, 128);
        entry["hresult"] = error.HResult.ToString("X8", CultureInfo.InvariantCulture);
        SocketException socket = error as SocketException;
        if (socket != null) { entry["socketErrorCode"] = socket.SocketErrorCode.ToString(); entry["nativeErrorCode"] = socket.NativeErrorCode; }
        else if (error is Win32Exception) entry["nativeErrorCode"] = ((Win32Exception)error).NativeErrorCode;
        if (error.InnerException != null)
        { entry["innerType"] = Token(error.InnerException.GetType().FullName, 128); entry["innerHresult"] = error.InnerException.HResult.ToString("X8", CultureInfo.InvariantCulture); }
        string name = error is FileNotFoundException ? ((FileNotFoundException)error).FileName : error is FileLoadException ? ((FileLoadException)error).FileName : null;
        if (!String.IsNullOrEmpty(name) && name.IndexOfAny(new[] { '/', '\\', ':' }) < 0)
        { try { entry["assemblyName"] = Token(new AssemblyName(name).Name, 96); } catch { } }
    }
    public void Dispose() { lock (gate) disposed = true; }
}
