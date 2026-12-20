using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

internal static class LstDesktopStartup
{
    private const string MainExecutable = "lst-desktop.exe";
    private const string Running = "running";
    private const string NotRunning = "not-running";
    private const string AlreadyRunning = "already-running";
    private const string OtherVersion = "other-version-running";
    private const string Unavailable = "unavailable";

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;

    internal static string Probe(string directory)
    {
        return WithStartupLock(directory, delegate(string install, int session, SecurityIdentifier owner)
        {
            string path = Path.Combine(install, MainExecutable);
            return File.Exists(path) ? ProbeProcess(path, session, owner) : Unavailable;
        });
    }

    internal static string StartHidden(string directory)
    {
        return StartDesktop(directory, true, false);
    }

    internal static string StartFromShortcut(string directory, bool hidden)
    {
        return StartDesktop(directory, hidden, true);
    }

    private static string StartDesktop(string directory, bool hidden, bool includeTray)
    {
        return WithStartupLock(directory, delegate(string install, int session, SecurityIdentifier owner)
        {
            string mainPath = Path.Combine(install, MainExecutable);
            if (!File.Exists(mainPath)) return Unavailable;

            string main = ProbeProcess(mainPath, session, owner);
            if (main == OtherVersion) return OtherVersion;

            if (main == Running && hidden) return AlreadyRunning;

            // Starting the native program normally also activates its existing instance.
            Launch(mainPath, hidden ? "--hidden" : "", hidden, true);
            return main == Running ? AlreadyRunning : "started";
        });
    }

    private static string WithStartupLock(
        string directory, Func<string, int, SecurityIdentifier, string> operation)
    {
        try
        {
            string install = Path.GetFullPath(directory);
            using (Process current = Process.GetCurrentProcess())
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            using (Mutex startup = new Mutex(false, @"LocalLeiShenTowerDesktopStartup-v1"))
            {
                if (identity.User == null) return Unavailable;

                bool acquired;
                try { acquired = startup.WaitOne(TimeSpan.FromSeconds(4)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) return Unavailable;
                try { return operation(install, current.SessionId, identity.User); }
                finally { startup.ReleaseMutex(); }
            }
        }
        catch (Exception)
        {
            return Unavailable;
        }
    }

    private static string ProbeProcess(string path, int session, SecurityIdentifier owner)
    {
        bool running = false;
        bool conflict = false;
        foreach (Process candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            using (candidate)
            {
                try
                {
                    if (candidate.SessionId != session || candidate.HasExited) continue;
                    if (MatchesProcess(candidate.Id, path, owner))
                        running = true;
                    else
                        conflict |= MayBeRunning(candidate);
                }
                catch (InvalidOperationException) { conflict |= MayBeRunning(candidate); }
                catch (Win32Exception) { conflict |= MayBeRunning(candidate); }
            }
        }
        return conflict ? OtherVersion : running ? Running : NotRunning;
    }

    internal static bool MatchesProcess(int pid, string path, SecurityIdentifier owner)
    {
        IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return false;
        try
        {
            StringBuilder imagePath = new StringBuilder(32768);
            uint size = (uint)imagePath.Capacity;
            if (!QueryFullProcessImageName(process, 0, imagePath, ref size)
                || !string.Equals(imagePath.ToString(), path, StringComparison.OrdinalIgnoreCase))
                return false;

            IntPtr token;
            if (!OpenProcessToken(process, TokenQuery, out token)) return false;
            try
            {
                using (WindowsIdentity identity = new WindowsIdentity(token))
                    return owner.Equals(identity.User);
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private static bool MayBeRunning(Process process)
    {
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return true; }
        catch (Win32Exception) { return true; }
    }

    internal static string StartEmbedded(string engineRoot, string dataRoot)
    {
        string profileRoot = Path.GetFullPath(dataRoot);
        return WithStartupLock(engineRoot, delegate(string install, int session, SecurityIdentifier owner)
        {
            string path = Path.Combine(install, MainExecutable);
            if (!File.Exists(path)) return Unavailable;
            string state = ProbeProcess(path, session, owner);
            if (state == Running) return AlreadyRunning;
            if (state == OtherVersion) return OtherVersion;
            Launch(path, "--hidden", true, true, profileRoot);
            return "started";
        });
    }

    internal static void Launch(string path, string args, bool hidden, bool main, string profileRoot = null)
    {
        string directory = Path.GetDirectoryName(path);
        ProcessStartInfo info = new ProcessStartInfo(path, args)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = hidden,
            WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
        };

        if (main)
        {
            string profile = Path.Combine(profileRoot ?? directory, "執行資料", "WebView2-v2-local");
            Directory.CreateDirectory(profile);
            info.EnvironmentVariables["WEBVIEW2_USER_DATA_FOLDER"] = profile;
            info.EnvironmentVariables.Remove("LST_DIAGNOSTIC_PROFILE");
            info.EnvironmentVariables.Remove("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS");
            info.EnvironmentVariables.Remove("WEBVIEW2_PIPE_FOR_SCRIPT_DEBUGGER");
            info.EnvironmentVariables.Remove("WEBVIEW2_WAIT_FOR_SCRIPT_DEBUGGER");
        }

        StartWithoutInheritedHandles(info);
    }

    private static void StartWithoutInheritedHandles(ProcessStartInfo info)
    {
        // Framework Process.Start can inherit unrelated inheritable SOCKET handles.
        // Explicitly disable handle inheritance for the native engine and activation children.
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in info.EnvironmentVariables.Keys) values[name] = info.EnvironmentVariables[name];
        var block = new StringBuilder();
        foreach (KeyValuePair<string, string> entry in values) block.Append(entry.Key).Append('=').Append(entry.Value).Append('\0');
        block.Append('\0');
        IntPtr environment = Marshal.StringToHGlobalUni(block.ToString());
        try
        {
            StartupInfo startup = new StartupInfo();
            startup.Size = Marshal.SizeOf(typeof(StartupInfo));
            startup.Flags = 1;
            startup.ShowWindow = (short)(info.WindowStyle == ProcessWindowStyle.Hidden ? 0 : 1);
            ProcessInformation process;
            uint flags = 0x400U | (info.CreateNoWindow ? 0x08000000U : 0U);
            var command = new StringBuilder("\"" + info.FileName + "\"" + (info.Arguments.Length == 0 ? "" : " " + info.Arguments));
            if (!CreateProcess(info.FileName, command, IntPtr.Zero, IntPtr.Zero, false, flags, environment,
                info.WorkingDirectory, ref startup, out process)) throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(process.Thread);
            CloseHandle(process.Process);
        }
        finally { Marshal.FreeHGlobal(environment); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string Reserved, Desktop, Title;
        internal int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        internal short ShowWindow, ReservedSize;
        internal IntPtr ReservedPointer, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
        IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        IntPtr process, uint flags, StringBuilder fileName, ref uint size);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

// Same-process consumer API. The caller verifies/adopts ownership and the bundle
// digest, while this helper preserves the original profile and handle boundary.
public static class LstEmbeddedNative
{
    public static string Start(string engineRoot, string dataRoot)
    { return LstDesktopStartup.StartEmbedded(engineRoot, dataRoot); }
}
