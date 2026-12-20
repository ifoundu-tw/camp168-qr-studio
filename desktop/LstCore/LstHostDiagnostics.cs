using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.ComponentModel;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static class LstHostDiagnostics
{
    private static readonly object Gate = new object();
    private static LstLifecycleJournal journal;

    internal static void BeginSession(string installation, string build, string launchMode, int pid)
    {
        try { lock (Gate) journal = new LstLifecycleJournal(installation, build, launchMode, pid); }
        catch (Exception error) { Record(installation, "host.journal", "unavailable", error); }
    }

    internal static void Heartbeat(string hostState, string nativeState, int? nativePid)
    {
        try { lock (Gate) if (journal != null) journal.Heartbeat(hostState, nativeState, nativePid); } catch { }
    }

    internal static void RecordNative(string state, int? pid, bool exitObserved, int? exitCode)
    {
        try { lock (Gate) if (journal != null) journal.RecordNative(state, pid, exitObserved, exitCode); } catch { }
    }

    internal static void RecordShell(string state, int? explorerPid)
    {
        try { lock (Gate) if (journal != null) journal.RecordShell(state, explorerPid); } catch { }
    }

    internal static void EndSession(string reason, int exitCode)
    {
        try
        {
            lock (Gate)
            {
                if (journal == null) return;
                journal.End(reason, exitCode);
                journal.Dispose(); journal = null;
            }
        }
        catch { }
    }

    internal static void Record(string installation, string phase, string state, Exception error)
    {
        try
        {
            lock (Gate)
            {
                if (journal != null) journal.Record(phase, state, error);
                string directory = Path.Combine(installation, "執行資料");
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
                string path = Path.Combine(directory, "host-diagnostics.json");
                var serializer = new JavaScriptSerializer();
                List<Dictionary<string, object>> events = null;
                if (File.Exists(path))
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 65536) return;
                    try { events = serializer.Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(path, Encoding.UTF8)); }
                    catch { }
                }
                if (events == null) events = new List<Dictionary<string, object>>();
                while (events.Count >= 48) events.RemoveAt(0);
                var entry = new Dictionary<string, object> {
                    { "utc", DateTime.UtcNow.ToString("o") }, { "phase", Token(phase) }, { "state", Token(state) }
                };
                if (error != null)
                {
                    entry["exceptionType"] = error.GetType().FullName;
                    entry["hresult"] = error.HResult.ToString("X8");
                    SocketException socket = error as SocketException;
                    if (socket != null) { entry["socketErrorCode"] = socket.SocketErrorCode.ToString(); entry["nativeErrorCode"] = socket.NativeErrorCode; }
                    else if (error is Win32Exception) entry["nativeErrorCode"] = ((Win32Exception)error).NativeErrorCode;
                    if (error.InnerException != null)
                    {
                        entry["innerType"] = error.InnerException.GetType().FullName;
                        entry["innerHresult"] = error.InnerException.HResult.ToString("X8");
                    }
                    string file = error is FileNotFoundException ? ((FileNotFoundException)error).FileName :
                        error is FileLoadException ? ((FileLoadException)error).FileName : null;
                    if (!String.IsNullOrEmpty(file))
                    {
                        try { entry["assemblyName"] = Token(new AssemblyName(file).Name); }
                        catch { entry["assemblyName"] = Token(Path.GetFileNameWithoutExtension(file)); }
                    }
                }
                events.Add(entry);
                string temporary = Path.Combine(directory, ".host-diagnostics-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllText(temporary, serializer.Serialize(events), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }
        catch { /* Structural diagnostics must never replace the original failure. */ }
    }

    private static string Token(string input)
    {
        if (String.IsNullOrEmpty(input)) return "unknown";
        string text = Regex.Replace(input, "[^A-Za-z0-9._-]", "-");
        return text.Length > 128 ? text.Substring(0, 128) : text;
    }
}
