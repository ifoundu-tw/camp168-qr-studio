using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

// Retaining the process handle permits an observed exit code without confusing a reused PID.
internal sealed class LstNativeLifetime : IDisposable
{
    internal sealed class Snapshot
    {
        internal readonly string State;
        internal readonly int? Pid;
        internal readonly bool ExitObserved;
        internal readonly int? ExitCode;
        internal Snapshot(string state, int? pid, bool observed, int? code)
        { State = state; Pid = pid; ExitObserved = observed; ExitCode = code; }
    }

    private readonly string path;
    private readonly int session;
    private readonly SecurityIdentifier owner;
    private Process tracked;
    private bool disposed;

    internal LstNativeLifetime(string directory)
    {
        path = Path.Combine(Path.GetFullPath(directory), "lst-desktop.exe");
        using (Process current = Process.GetCurrentProcess()) session = current.SessionId;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) owner = identity.User;
    }

    internal Snapshot Observe()
    {
        if (disposed) return new Snapshot("unavailable", null, false, null);
        if (tracked != null)
        {
            try
            {
                if (!tracked.HasExited) return new Snapshot("running", tracked.Id, false, null);
                return new Snapshot("exited", tracked.Id, true, tracked.ExitCode);
            }
            catch (InvalidOperationException) { return new Snapshot("observation-unavailable", null, false, null); }
            catch (Win32Exception) { return new Snapshot("observation-unavailable", null, false, null); }
        }
        foreach (Process candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            bool keep = false;
            try
            {
                if (candidate.SessionId != session || candidate.HasExited || owner == null ||
                    !LstDesktopStartup.MatchesProcess(candidate.Id, path, owner)) continue;
                // Open and retain the handle before publishing this PID as the observed engine.
                IntPtr handle = candidate.Handle;
                if (candidate.HasExited) continue;
                tracked = candidate;
                keep = true;
                return new Snapshot("running", candidate.Id, false, null);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally { if (!keep) candidate.Dispose(); }
        }
        return new Snapshot("not-observed", null, false, null);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (tracked != null) tracked.Dispose();
        tracked = null;
    }
}
