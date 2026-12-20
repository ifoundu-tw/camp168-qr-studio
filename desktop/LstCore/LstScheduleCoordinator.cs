using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class LstScheduleCoordinator : IDisposable
{
    private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Regex Pair = new Regex("\\G\\s*\"(?<key>[a-z]+)\"\\s*:\\s*(?<value>\"[^\"\\\\\\r\\n]*\"|(?:0|[1-9][0-9]*)|\\[[0-9,\\s]*\\])\\s*(?<separator>,|$)");
    private static readonly Regex Time = new Regex("\\A\"([01][0-9]|2[0-3]):([0-5][0-9])\"\\z");
    private static readonly Regex Days = new Regex("\\A\\[\\s*(?:[0-6](?:\\s*,\\s*[0-6])*)?\\s*\\]\\z");
    private static readonly Regex Envelope = new Regex("\\A\\s*\\{\\s*\"schema\"\\s*:\\s*1\\s*,\\s*\"config\"\\s*:\\s*(?<config>null|\\{[^{}]*\\})\\s*\\}\\s*\\z");
    private static readonly HashSet<string> PermanentCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "login-not-configured", "login-rejected", "otp-unavailable", "interactive-required"
    };
    private static readonly HashSet<string> KnownCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ready", "renewed", "logged-in", "already-logged-in", "busy", "cooldown", "wait-next-code",
        "unknown", "failed", "unavailable", "expired", "sign-in-required", "not-enabled",
        "login-not-configured", "login-rejected", "otp-unavailable", "interactive-required",
        "schedule-disabled", "schedule-invalid", "waiting-state", "outside-window"
    };

    private sealed class Config
    {
        internal string Mode;
        internal string Start;
        internal string End;
        internal int StartMinutes;
        internal int EndMinutes;
        internal int Advance;
        internal readonly List<int> Weekdays = new List<int>();
        internal string Json;
    }

    private readonly object gate = new object();
    private readonly object persistenceGate = new object();
    private readonly string root;
    private readonly string directory;
    private readonly string path;
    private readonly Func<bool> isBusy;
    private readonly Func<string> dispatch;
    private readonly Func<long> now;
    private readonly Func<int, int> random;
    private readonly Timer timer;
    private Config config;
    private bool disposed;
    private bool running;
    private long generation;
    private string screen = "unknown";
    private long due;
    private long observedAt;
    private string window;
    private bool blocked;
    private int failures;
    private long retryAt;
    private long scheduledDue;
    private long scheduledAt;
    private long requiresStateAfter;
    private string lastCode = "schedule-disabled";

    internal LstScheduleCoordinator(string directory, Func<bool> isBusy, Func<string> dispatch)
        : this(directory, isBusy, dispatch, Now, CreateRandom(), true) { }

    // Clock and random are injectable so scheduling can be verified without sleeping or credentials.
    internal LstScheduleCoordinator(string directory, Func<bool> isBusy, Func<string> dispatch,
        Func<long> clock, Func<int, int> random, bool startTimer)
    {
        if (isBusy == null || dispatch == null || clock == null || random == null) throw new ArgumentNullException();
        root = Path.GetFullPath(directory);
        AssertDirectory(root);
        this.directory = Path.Combine(root, "執行資料");
        path = Path.Combine(this.directory, "schedule.json");
        this.isBusy = isBusy;
        this.dispatch = dispatch;
        now = clock;
        this.random = random;
        Load();
        if (startTimer) timer = new Timer(delegate { Tick(); }, null, 5000, 5000);
    }

    internal string Snapshot()
    {
        lock (gate) return config == null ? "null" : config.Json;
    }

    // JSON fields for the host's authenticated health response. Never contains account or secret data.
    internal string SnapshotFields()
    {
        long time = now();
        lock (gate)
        {
            long next = 0;
            if (config != null && !blocked)
            {
                string current = Window(config, time);
                if (current == null) next = NextOpening(config, time);
                else if (retryAt > time) next = retryAt;
                else if (scheduledAt > time) next = scheduledAt;
                else next = time;
            }
            return "\"scheduleEnabled\":" + (config != null ? "true" : "false") +
                ",\"scheduleRunning\":" + (running ? "true" : "false") +
                ",\"scheduleBlocked\":" + (blocked ? "true" : "false") +
                ",\"scheduleNextRunUnixMs\":" + next.ToString(CultureInfo.InvariantCulture) +
                ",\"scheduleLastCode\":\"" + lastCode + "\"";
        }
    }

    internal void Save(string json)
    {
        Config selected = Parse(json);
        string envelope = "{\"schema\":1,\"config\":" + (selected == null ? "null" : selected.Json) + "}";
        lock (persistenceGate)
        {
            lock (gate) if (disposed) throw new ObjectDisposedException("LstScheduleCoordinator");
            Persist(envelope);
            lock (gate)
            {
                if (disposed) return;
                config = selected;
                generation++;
                window = null;
                blocked = false;
                failures = 0;
                retryAt = 0;
                scheduledAt = scheduledDue = 0;
                requiresStateAfter = 0;
                lastCode = selected == null ? "schedule-disabled" : "waiting-state";
            }
        }
    }

    internal void UpdateState(string value, long dueUnixMs)
    {
        if (value != "login" && value != "pending" && value != "enroll" && value != "code" && value != "loggedin" && value != "unknown")
            throw new ArgumentException("Invalid schedule state.");
        if (dueUnixMs < 0 || dueUnixMs > 253402300799999L) throw new ArgumentException("Invalid schedule deadline.");
        long time = now();
        lock (gate)
        {
            if (disposed) return;
            if (value == "loggedin" && screen != "loggedin")
            {
                blocked = false;
                failures = 0;
                retryAt = 0;
            }
            screen = value;
            due = dueUnixMs;
            observedAt = time;
        }
    }

    internal void Tick()
    {
        long time;
        try { time = now(); } catch { return; }
        long selectedGeneration;
        string selectedWindow;
        long observed;
        lock (gate)
        {
            if (disposed || running || config == null) return;
            selectedWindow = Window(config, time);
            if (selectedWindow == null) { window = null; lastCode = "outside-window"; return; }
            if (selectedWindow != window)
            {
                window = selectedWindow;
                failures = 0;
                blocked = false;
                retryAt = 0;
            }
            if (blocked || time < retryAt) return;
            if (observedAt <= 0 || Math.Abs(time - observedAt) > 15000 || observedAt <= requiresStateAfter || screen == "unknown")
            {
                lastCode = "waiting-state";
                return;
            }
            if (screen == "pending" || screen == "enroll")
            {
                blocked = true;
                lastCode = "interactive-required";
                return;
            }
            if (screen == "loggedin")
            {
                if (due == 0) { lastCode = "waiting-state"; return; }
                if (due > time)
                {
                    if (scheduledDue != due)
                    {
                        int remaining = (int)Math.Min(60, Math.Max(1, (due - time) / 60000));
                        int upper = Math.Min(config.Advance, remaining);
                        int draw = random(upper);
                        if (draw < 0 || draw >= upper) draw = 0;
                        scheduledDue = due;
                        scheduledAt = due - (draw + 1) * 60000L;
                    }
                    if (time < scheduledAt) return;
                }
            }
            selectedGeneration = generation;
            observed = observedAt;
        }
        // Host status can take its own lock and can call SnapshotFields. Never call it under gate.
        bool busy;
        try { busy = isBusy(); } catch { return; }
        if (busy) return;
        lock (gate)
        {
            if (disposed || running || generation != selectedGeneration || window != selectedWindow ||
                observedAt != observed || time < retryAt) return;
            running = true;
        }
        string code;
        try { code = dispatch(); }
        catch { code = "unavailable"; }
        long completedAt;
        try { completedAt = now(); } catch { completedAt = time; }
        lock (gate)
        {
            running = false;
            if (disposed || generation != selectedGeneration || window != selectedWindow) return;
            if (!KnownCodes.Contains(code ?? "")) code = "unknown";
            lastCode = code;
            if (PermanentCodes.Contains(code)) { blocked = true; retryAt = 0; return; }
            if (code == "renewed" || code == "logged-in" || code == "already-logged-in" || code == "ready")
            {
                failures = 0;
                requiresStateAfter = observed;
                retryAt = completedAt + 15000;
            }
            else if (code == "busy") retryAt = completedAt + 5000;
            else if (code == "cooldown" || code == "wait-next-code") retryAt = completedAt + 60000;
            else
            {
                failures = Math.Min(failures + 1, 6);
                retryAt = completedAt + Math.Min(300000, 15000 * (1 << (failures - 1)));
            }
        }
    }

    private void Load()
    {
        try
        {
            if (!Directory.Exists(directory) || !File.Exists(path)) return;
            AssertDirectory(directory);
            AssertFile(path);
            string text = Read(path);
            Match match = Envelope.Match(text);
            if (!match.Success) throw new InvalidDataException("Invalid schedule file.");
            config = Parse(match.Groups["config"].Value);
            lastCode = config == null ? "schedule-disabled" : "waiting-state";
        }
        catch (IOException) { config = null; lastCode = "schedule-invalid"; }
        catch (InvalidDataException) { config = null; lastCode = "schedule-invalid"; }
        catch (UnauthorizedAccessException) { config = null; lastCode = "schedule-invalid"; }
        catch (ArgumentException) { config = null; lastCode = "schedule-invalid"; }
    }

    private void Persist(string text)
    {
        AssertDirectory(root);
        if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
        AssertDirectory(directory);
        string temporary = Path.Combine(directory, ".schedule-" + Guid.NewGuid().ToString("N") + ".tmp");
        string previous = Path.Combine(directory, ".schedule-" + Guid.NewGuid().ToString("N") + ".previous");
        bool replaced = false;
        bool created = false;
        bool keepPrevious = false;
        try
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(text);
            using (FileStream file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            if (Read(temporary) != text) throw new IOException("Schedule staging verification failed.");
            if (File.Exists(path))
            {
                AssertFile(path);
                File.Replace(temporary, path, previous);
                replaced = true;
            }
            else { File.Move(temporary, path); created = true; }
            AssertFile(path);
            if (Read(path) != text) throw new IOException("Schedule verification failed.");
        }
        catch
        {
            if (replaced && File.Exists(previous))
            {
                try { File.Replace(previous, path, null); }
                catch { keepPrevious = true; throw; }
            }
            else if (created && File.Exists(path)) File.Delete(path);
            throw;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (!keepPrevious && File.Exists(previous)) File.Delete(previous);
        }
    }

    private static Config Parse(string json)
    {
        if (json == null || json.Length > 2048) throw new InvalidDataException("Invalid schedule configuration.");
        string text = json.Trim();
        if (text == "null") return null;
        if (text.Length < 2 || text[0] != '{' || text[text.Length - 1] != '}') throw new InvalidDataException("Invalid schedule configuration.");
        string body = text.Substring(1, text.Length - 2);
        Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
        int offset = 0;
        while (offset < body.Length)
        {
            Match match = Pair.Match(body, offset);
            if (!match.Success || match.Index != offset || fields.ContainsKey(match.Groups["key"].Value))
                throw new InvalidDataException("Invalid schedule fields.");
            fields.Add(match.Groups["key"].Value, match.Groups["value"].Value);
            offset += match.Length;
            if (match.Groups["separator"].Value == "," && offset == body.Length) throw new InvalidDataException("Invalid schedule separator.");
        }
        if (fields.Count != 5 || !fields.ContainsKey("mode") || !fields.ContainsKey("start") || !fields.ContainsKey("end") ||
            !fields.ContainsKey("advance") || !fields.ContainsKey("weekdays")) throw new InvalidDataException("Invalid schedule fields.");
        Config value = new Config();
        if (fields["mode"] != "\"always\"" && fields["mode"] != "\"daily\"") throw new InvalidDataException("Invalid schedule mode.");
        value.Mode = fields["mode"].Trim('"');
        Match start = Time.Match(fields["start"]), end = Time.Match(fields["end"]);
        if (!start.Success || !end.Success) throw new InvalidDataException("Invalid schedule time.");
        value.Start = fields["start"].Trim('"'); value.End = fields["end"].Trim('"');
        value.StartMinutes = Int32.Parse(start.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + Int32.Parse(start.Groups[2].Value, CultureInfo.InvariantCulture);
        value.EndMinutes = Int32.Parse(end.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + Int32.Parse(end.Groups[2].Value, CultureInfo.InvariantCulture);
        if (value.Mode == "daily" && value.StartMinutes == value.EndMinutes) throw new InvalidDataException("Invalid schedule window.");
        if (!Int32.TryParse(fields["advance"], NumberStyles.None, CultureInfo.InvariantCulture, out value.Advance) || value.Advance < 1 || value.Advance > 60)
            throw new InvalidDataException("Invalid schedule advance.");
        if (!Days.IsMatch(fields["weekdays"])) throw new InvalidDataException("Invalid schedule weekdays.");
        foreach (Match day in Regex.Matches(fields["weekdays"], "[0-6]"))
        {
            int number = Int32.Parse(day.Value, CultureInfo.InvariantCulture);
            if (value.Weekdays.Contains(number)) throw new InvalidDataException("Duplicate schedule weekday.");
            value.Weekdays.Add(number);
        }
        value.Weekdays.Sort();
        List<string> dayValues = new List<string>();
        foreach (int day in value.Weekdays) dayValues.Add(day.ToString(CultureInfo.InvariantCulture));
        value.Json = "{\"mode\":\"" + value.Mode + "\",\"start\":\"" + value.Start + "\",\"end\":\"" + value.End +
            "\",\"advance\":" + value.Advance.ToString(CultureInfo.InvariantCulture) + ",\"weekdays\":[" + String.Join(",", dayValues.ToArray()) + "]}";
        return value;
    }

    private static string Window(Config config, long time)
    {
        if (config.Mode == "always") return "always";
        DateTime local = Epoch.AddMilliseconds(time).ToLocalTime();
        int minute = local.Hour * 60 + local.Minute;
        bool overnight = config.StartMinutes > config.EndMinutes;
        if (overnight ? minute >= config.EndMinutes && minute < config.StartMinutes : minute < config.StartMinutes || minute >= config.EndMinutes) return null;
        DateTime opening = local.Date;
        if (overnight && minute < config.EndMinutes) opening = opening.AddDays(-1);
        return config.Weekdays.Contains((int)opening.DayOfWeek) ? opening.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : null;
    }

    private static long NextOpening(Config config, long time)
    {
        DateTime local = Epoch.AddMilliseconds(time).ToLocalTime();
        for (int days = 0; days <= 7; days++)
        {
            DateTime date = local.Date.AddDays(days).AddMinutes(config.StartMinutes);
            if (date > local && config.Weekdays.Contains((int)date.DayOfWeek)) return (long)(date.ToUniversalTime() - Epoch).TotalMilliseconds;
        }
        return 0;
    }

    private static string Read(string file)
    {
        using (FileStream stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length < 1 || stream.Length > 4096) throw new InvalidDataException("Invalid schedule file size.");
            using (StreamReader reader = new StreamReader(stream, new UTF8Encoding(false, true), false)) return reader.ReadToEnd();
        }
    }

    private static void AssertDirectory(string directory)
    {
        FileAttributes attributes = File.GetAttributes(directory);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Invalid schedule directory.");
    }

    private static void AssertFile(string file)
    {
        FileAttributes attributes = File.GetAttributes(file);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("Invalid schedule file.");
    }

    private static Func<int, int> CreateRandom()
    {
        Random source = new Random();
        return delegate(int maximum) { return source.Next(maximum); };
    }
    private static long Now() { return (long)(DateTime.UtcNow - Epoch).TotalMilliseconds; }

    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; generation++; }
        if (timer != null) timer.Dispose();
    }
}
