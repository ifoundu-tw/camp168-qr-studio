// Read-only lifetime gate for the standalone probe's recovery process.
// It never attaches, sends input, changes Shell state, or unloads a module.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Yue.DesktopCore
{
    public sealed class NativeGuardianScope
    {
        public int Protocol = 1;
        public uint ExplorerPid;
        public long ExplorerCreationUtcTicks;
        public string NativeDllFullPath, CapturedUtc;
    }

    public sealed class NativeGuardianGateResult
    {
        public bool SafeToRestore, OriginalExplorerExited, ModuleAbsent, TimedOut;
        public int Attempts;
        public long WaitMs;
        public string Outcome, LastError;
    }

    public static class NativeGuardianGate
    {
        internal enum ObservationKind { ModulePresent, ModuleAbsent, OriginalExited, ReadFailed }
        internal sealed class Observation
        {
            internal ObservationKind Kind;
            internal string Error;
            internal Observation(ObservationKind kind, string error = null) { Kind = kind; Error = error; }
        }

        // Capture and persist this before the guardian is started and before
        // native attachment. Process creation time prevents PID-reuse confusion.
        public static NativeGuardianScope CaptureScope(uint explorerPid, string exactDllPath)
        {
            if (explorerPid == 0 || explorerPid > Int32.MaxValue) throw new ArgumentOutOfRangeException("explorerPid");
            NativeGuardianScope scope = new NativeGuardianScope {
                ExplorerPid = explorerPid, NativeDllFullPath = CanonicalPath(exactDllPath),
                CapturedUtc = DateTime.UtcNow.ToString("o")
            };
            using (Process process = Process.GetProcessById((int)explorerPid))
            {
                if (!String.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("桌面復原範圍不是已識別的 Explorer。");
                try { scope.ExplorerCreationUtcTicks = process.StartTime.ToUniversalTime().Ticks; }
                catch (Win32Exception) { scope.ExplorerCreationUtcTicks = 0; }
                catch (NotSupportedException) { scope.ExplorerCreationUtcTicks = 0; }
            }
            return scope;
        }

        public static NativeGuardianGateResult WaitForStop(NativeGuardianScope scope, int timeoutMs = 15000)
        {
            Validate(scope);
            Stopwatch watch = Stopwatch.StartNew();
            return WaitForStopCore(delegate { return Observe(scope); }, delegate { return watch.ElapsedMilliseconds; },
                delegate(int delay) { Thread.Sleep(delay); }, timeoutMs);
        }

        // Injected only for offline contract tests: no real process enumeration,
        // no live Shell reads, and no wall-clock sleeps are needed by those tests.
        internal static NativeGuardianGateResult WaitForStopCore(Func<Observation> read,
            Func<long> milliseconds, Action<int> wait, int timeoutMs)
        {
            if (timeoutMs < 0 || timeoutMs > 60000) throw new ArgumentOutOfRangeException("timeoutMs");
            NativeGuardianGateResult result = new NativeGuardianGateResult();
            long started = milliseconds();
            for (;;)
            {
                Observation observation;
                try { observation = read(); }
                catch (Exception error) { observation = new Observation(ObservationKind.ReadFailed, error.Message); }
                if (observation == null) observation = new Observation(ObservationKind.ReadFailed, "未取得原生核心生命週期證據。");
                result.Attempts++;
                result.WaitMs = Math.Max(0, milliseconds() - started);
                if (observation.Kind == ObservationKind.ModuleAbsent || observation.Kind == ObservationKind.OriginalExited)
                {
                    result.SafeToRestore = true;
                    result.ModuleAbsent = observation.Kind == ObservationKind.ModuleAbsent;
                    result.OriginalExplorerExited = observation.Kind == ObservationKind.OriginalExited;
                    result.Outcome = result.ModuleAbsent ? "native-module-absent" : "original-explorer-exited";
                    return result;
                }
                if (observation.Kind == ObservationKind.ReadFailed) result.LastError = observation.Error;
                if (result.WaitMs >= timeoutMs)
                {
                    result.TimedOut = true;
                    result.Outcome = observation.Kind == ObservationKind.ReadFailed ? "recovery-pending-unverified" : "recovery-pending-native-loaded";
                    return result;
                }
                wait((int)Math.Min(100, timeoutMs - result.WaitMs));
            }
        }

        private static Observation Observe(NativeGuardianScope scope)
        {
            Process original;
            try { original = Process.GetProcessById((int)scope.ExplorerPid); }
            catch (ArgumentException) { return new Observation(ObservationKind.OriginalExited); }
            try
            {
                using (Process process = original)
                {
                    if (process.HasExited) return new Observation(ObservationKind.OriginalExited);
                    if (!String.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase))
                        return new Observation(ObservationKind.OriginalExited);
                    if (scope.ExplorerCreationUtcTicks != 0 && process.StartTime.ToUniversalTime().Ticks != scope.ExplorerCreationUtcTicks)
                        return new Observation(ObservationKind.OriginalExited);
                    foreach (ProcessModule module in process.Modules)
                        if (String.Equals(CanonicalPath(module.FileName), scope.NativeDllFullPath, StringComparison.OrdinalIgnoreCase))
                            return new Observation(ObservationKind.ModulePresent);
                    if (process.HasExited) return new Observation(ObservationKind.OriginalExited);
                    return new Observation(ObservationKind.ModuleAbsent);
                }
            }
            catch (ArgumentException error) { return new Observation(ObservationKind.ReadFailed, error.Message); }
            catch (Win32Exception error) { return new Observation(ObservationKind.ReadFailed, error.Message); }
            catch (InvalidOperationException error) { return new Observation(ObservationKind.ReadFailed, error.Message); }
            catch (NotSupportedException error) { return new Observation(ObservationKind.ReadFailed, error.Message); }
        }

        private static string CanonicalPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("缺少原生核心的完整路徑。", "path");
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path.Substring(8);
            else if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) path = path.Substring(4);
            return Path.GetFullPath(path);
        }
        private static void Validate(NativeGuardianScope scope)
        {
            if (scope == null || scope.Protocol != 1 || scope.ExplorerPid == 0 || scope.ExplorerPid > Int32.MaxValue ||
                scope.ExplorerCreationUtcTicks < 0 || !String.Equals(CanonicalPath(scope.NativeDllFullPath), scope.NativeDllFullPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("原生核心復原範圍資料不正確，未還原桌面。");
        }
    }
}
