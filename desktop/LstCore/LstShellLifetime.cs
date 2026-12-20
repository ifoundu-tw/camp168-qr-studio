using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class LstShellLifetime
{
    private readonly Func<int?> probe;
    private bool initialized;
    private int? lastPid;
    private int? lastKnownPid;
    internal LstShellLifetime() : this(Probe) { }
    internal LstShellLifetime(Func<int?> probe) { this.probe = probe; }

    internal string Observe(out int? pid)
    {
        pid = probe();
        if (!initialized)
        {
            initialized = true; lastPid = pid; lastKnownPid = pid;
            return pid.HasValue ? "initial" : "missing";
        }
        if (pid == lastPid) return null;
        string state = !pid.HasValue ? "missing" : lastKnownPid.HasValue && lastKnownPid != pid ? "restarted" : "available";
        lastPid = pid;
        if (pid.HasValue) lastKnownPid = pid;
        return state;
    }

    private static int? Probe()
    {
        IntPtr window = GetShellWindow();
        if (window == IntPtr.Zero) return null;
        int pid;
        GetWindowThreadProcessId(window, out pid);
        return pid > 0 ? (int?)pid : null;
    }
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
}

internal sealed class LstTaskbarObserver : NativeWindow, IDisposable
{
    private readonly uint taskbarCreated;
    private readonly Action changed;
    private bool disposed;
    internal LstTaskbarObserver(Action changed)
    {
        this.changed = changed;
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        if (taskbarCreated == 0) throw new InvalidOperationException("Taskbar event registration failed.");
        // Broadcast messages do not reach message-only windows. This top-level window stays hidden.
        CreateHandle(new CreateParams { Caption = "LeiShenTowerLifecycleEvents" });
    }
    protected override void WndProc(ref Message message)
    {
        if (!disposed && (uint)message.Msg == taskbarCreated) changed();
        base.WndProc(ref message);
    }
    public void Dispose() { if (disposed) return; disposed = true; DestroyHandle(); }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string name);
}
