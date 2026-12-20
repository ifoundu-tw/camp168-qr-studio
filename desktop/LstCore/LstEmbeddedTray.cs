using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

// Uses the existing tray-icon 0.25.1 window protocol. It does not create an
// icon, close the native engine, or alter authentication or its profile.
public static class LstEmbeddedTray
{
    private const string TrayClass = "tray_icon_app";
    private const uint ShowTrayIcon = 6005;
    private const uint AbortIfHung = 2;
    private const uint TimeoutMilliseconds = 500;
    private static readonly IntPtr MessageOnlyParent = new IntPtr(-3);

    internal sealed class Identity
    {
        internal int Pid, Session;
        internal long StartUtcTicks;
        internal string Path, Sid;
    }

    internal sealed class Candidate
    {
        internal IntPtr Handle;
        internal int Pid;
        internal string ClassName;
    }

    // True means the SDK hide message was delivered to exactly one verified
    // window. The SDK does not report Shell_NotifyIcon's result to this caller.
    public static bool Hide(int verifiedNativePid, string expectedImagePath,
        string expectedSha256, long expectedStartUtcTicks)
    {
        try
        {
            if (verifiedNativePid <= 0 || expectedStartUtcTicks <= 0 || !IsHash(expectedSha256)) return false;
            string imagePath = SafeImagePath(expectedImagePath);
            if (imagePath == null) return false;
            using (Process own = Process.GetCurrentProcess())
            using (WindowsIdentity user = WindowsIdentity.GetCurrent())
            {
                if (user.User == null) return false;
                var expected = new Identity { Pid = verifiedNativePid, Path = imagePath,
                    StartUtcTicks = expectedStartUtcTicks, Session = own.SessionId, Sid = user.User.Value };
                IntPtr native = OpenProcess(0x1000, false, verifiedNativePid);
                if (native == IntPtr.Zero) return false;
                try
                {
                    using (var image = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var sha = SHA256.Create())
                    {
                        if (!String.Equals(Hex(sha.ComputeHash(image)), expectedSha256, StringComparison.OrdinalIgnoreCase)) return false;
                        if (!Matches(expected, Snapshot(verifiedNativePid, native))) return false;
                        var candidates = new List<Candidate>();
                        bool bounded = true;
                        EnumWindowsCallback collect = delegate(IntPtr handle, IntPtr ignored)
                        {
                            if (candidates.Count >= 4096) { bounded = false; return false; }
                            Candidate candidate = ReadCandidate(handle);
                            if (candidate != null && candidate.Pid == verifiedNativePid) candidates.Add(candidate);
                            return true;
                        };
                        if (!EnumWindows(collect, IntPtr.Zero)) return false;
                        // The exact SDK uses parent=NULL, hence a top-level window.
                        // Include message-only windows as a fail-closed uniqueness
                        // check as well. They are omitted by EnumWindows.
                        IntPtr previous = IntPtr.Zero;
                        int messageCount = 0;
                        while (true)
                        {
                            IntPtr next = FindWindowEx(MessageOnlyParent, previous, null, null);
                            if (next == IntPtr.Zero) break;
                            if (++messageCount > 4096 || next == previous) return false;
                            if (!collect(next, IntPtr.Zero)) return false;
                            previous = next;
                        }
                        if (!bounded) return false;
                        IntPtr selected = SelectSingle(candidates, verifiedNativePid);
                        if (selected == IntPtr.Zero || !Matches(expected, Snapshot(verifiedNativePid, native))) return false;
                        Candidate final = ReadCandidate(selected);
                        if (final == null || final.Pid != verifiedNativePid || final.ClassName != TrayClass) return false;
                        UIntPtr result;
                        return SendMessageTimeout(selected, ShowTrayIcon, UIntPtr.Zero, IntPtr.Zero,
                            AbortIfHung, TimeoutMilliseconds, out result) != IntPtr.Zero;
                    }
                }
                finally { CloseHandle(native); }
            }
        }
        catch { return false; }
    }

    internal static bool Matches(Identity expected, Identity actual)
    {
        return expected != null && actual != null && expected.Pid > 0 &&
            expected.Pid == actual.Pid && expected.StartUtcTicks > 0 &&
            expected.StartUtcTicks == actual.StartUtcTicks && expected.Session == actual.Session &&
            !String.IsNullOrEmpty(expected.Sid) && String.Equals(expected.Sid, actual.Sid, StringComparison.Ordinal) &&
            !String.IsNullOrEmpty(expected.Path) && String.Equals(expected.Path, actual.Path, StringComparison.OrdinalIgnoreCase);
    }

    internal static IntPtr SelectSingle(IEnumerable<Candidate> candidates, int pid)
    {
        if (pid <= 0 || candidates == null) return IntPtr.Zero;
        var handles = new HashSet<IntPtr>();
        foreach (Candidate candidate in candidates)
        {
            if (candidate == null || candidate.Pid != pid || candidate.ClassName != TrayClass || candidate.Handle == IntPtr.Zero) continue;
            handles.Add(candidate.Handle);
            if (handles.Count > 1) return IntPtr.Zero;
        }
        foreach (IntPtr handle in handles) return handle;
        return IntPtr.Zero;
    }

    private static Identity Snapshot(int pid, IntPtr handle)
    {
        using (Process process = Process.GetProcessById(pid))
        {
            if (process.HasExited) return null;
            var path = new StringBuilder(32768);
            uint size = (uint)path.Capacity;
            if (!QueryFullProcessImageName(handle, 0, path, ref size) || size == 0) return null;
            string sid = ProcessSid(handle);
            if (sid == null) return null;
            return new Identity { Pid = process.Id, StartUtcTicks = process.StartTime.ToUniversalTime().Ticks,
                Session = process.SessionId, Sid = sid, Path = SafeImagePath(path.ToString()) };
        }
    }

    private static string ProcessSid(IntPtr process)
    {
        IntPtr token;
        if (!OpenProcessToken(process, 8, out token)) return null;
        try
        {
            int needed;
            GetTokenInformation(token, 1, IntPtr.Zero, 0, out needed);
            if (needed <= 0 || needed > 65536) return null;
            IntPtr data = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(token, 1, data, needed, out needed)) return null;
                IntPtr sid = Marshal.ReadIntPtr(data);
                if (sid == IntPtr.Zero) return null;
                return new SecurityIdentifier(sid).Value;
            }
            finally { Marshal.FreeHGlobal(data); }
        }
        finally { CloseHandle(token); }
    }

    private static Candidate ReadCandidate(IntPtr handle)
    {
        uint pid;
        if (GetWindowThreadProcessId(handle, out pid) == 0 || pid > Int32.MaxValue) return null;
        var name = new StringBuilder(64);
        if (GetClassName(handle, name, name.Capacity) <= 0) return null;
        return new Candidate { Handle = handle, Pid = (int)pid, ClassName = name.ToString() };
    }

    private static string SafeImagePath(string input)
    {
        if (String.IsNullOrEmpty(input) || !Path.IsPathRooted(input) || input.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        string full = Path.GetFullPath(input);
        string current = full;
        while (!String.IsNullOrEmpty(current))
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            current = Path.GetDirectoryName(current);
        }
        return File.Exists(full) ? full : null;
    }

    private static bool IsHash(string value)
    {
        if (value == null || value.Length != 64) return false;
        foreach (char c in value) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
        return true;
    }

    private static string Hex(byte[] bytes)
    {
        return BitConverter.ToString(bytes).Replace("-", "");
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int maximum);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wparam, IntPtr lparam,
        uint flags, uint timeout, out UIntPtr result);
    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int type, IntPtr data, int length, out int returned);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
