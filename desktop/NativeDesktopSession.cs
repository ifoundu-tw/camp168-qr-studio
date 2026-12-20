using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// The verified R2 helper and its DLL travel inside the replaceable module, so
// an already running shell can deploy this feature without loading a new EXE.
internal static class NativeDesktopAssets
{
    internal sealed class Bundle
    {
        internal string Root, HostPath, LibraryPath, ManifestHash, HostVersion;
        internal int Abi;
    }

    internal sealed class Asset
    {
        public string name { get; set; }
        public long length { get; set; }
        public string sha256 { get; set; }
    }

    internal sealed class Manifest
    {
        public int schema { get; set; }
        public int abi { get; set; }
        public string hostVersion { get; set; }
        public Asset[] files { get; set; }
    }

    private static readonly object Gate = new object();
    private static readonly Regex HashPattern = new Regex(@"\A[0-9a-f]{64}\z");
    private static readonly string[] FileNames = { "YueDesktopCore.Host.exe", "YueNativeDesktopCore.dll" };
    private const int MaximumManifest = 16384, MaximumAsset = 4 * 1024 * 1024;

    internal static Bundle Prepare(string appData)
    {
        lock (Gate)
        {
            byte[] manifestBytes = ReadResource("nativecore.bundle.json", MaximumManifest);
            byte[] host = ReadResource("nativecore.host.exe", MaximumAsset);
            byte[] library = ReadResource("nativecore.core.dll", MaximumAsset);
            return PreparePackage(appData, manifestBytes, host, library);
        }
    }

    // Kept separate for tests against an isolated data root. This never starts
    // the helper or connects to Explorer.
    internal static Bundle PreparePackage(string appData, byte[] manifestBytes, byte[] host, byte[] library)
    {
        if (manifestBytes == null || manifestBytes.Length < 2 || manifestBytes.Length > MaximumManifest)
            throw new InvalidDataException("原生桌面核心的安裝資訊遺失或過大。");
        var manifest = new JavaScriptSerializer { MaxJsonLength = MaximumManifest }
            .Deserialize<Manifest>(new UTF8Encoding(false, true).GetString(manifestBytes));
        ValidateManifest(manifest);
        ValidateContents(manifest.files.Single(a => a.name == FileNames[0]), host);
        ValidateContents(manifest.files.Single(a => a.name == FileNames[1]), library);

        string data = CanonicalLocalPath(appData);
        string hash = Hash(manifestBytes);
        string root = Path.Combine(data, "DesktopOrganizer", "Native", "Bundles", hash);
        CheckDirectory(root);
        string hostPath = Path.Combine(root, FileNames[0]);
        string libraryPath = Path.Combine(root, FileNames[1]);
        WriteVerified(hostPath, manifest.files.Single(a => a.name == FileNames[0]), host);
        WriteVerified(libraryPath, manifest.files.Single(a => a.name == FileNames[1]), library);
        // A ready marker is published only after both executable resources are
        // present and reverified. The marker is metadata, never an authority.
        WriteVerified(Path.Combine(root, "bundle.json"), new Asset {
            name = "bundle.json", length = manifestBytes.Length, sha256 = hash
        }, manifestBytes);
        return new Bundle { Root = root, HostPath = hostPath, LibraryPath = libraryPath,
            ManifestHash = hash, HostVersion = manifest.hostVersion, Abi = manifest.abi };
    }

    internal static void ValidateManifest(Manifest manifest)
    {
        Version version;
        if (manifest == null || manifest.schema != 1 || manifest.abi != 4 ||
            !Version.TryParse(manifest.hostVersion, out version) || version.Major != 2 ||
            version.Build < 0 || version.Revision < 0 || manifest.hostVersion != version.ToString(4) ||
            manifest.files == null || manifest.files.Length != 2)
            throw new InvalidDataException("原生桌面核心的版本或通訊格式不符。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in manifest.files)
        {
            if (asset == null || !FileNames.Contains(asset.name, StringComparer.Ordinal) ||
                !names.Add(asset.name) || asset.length < 1 || asset.length > MaximumAsset ||
                !HashPattern.IsMatch(asset.sha256 ?? ""))
                throw new InvalidDataException("原生桌面核心的檔案清單檢查失敗。");
        }
    }

    private static byte[] ReadResource(string name, int maximum)
    {
        using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        {
            if (resource == null || resource.Length < 1 || resource.Length > maximum)
                throw new InvalidDataException("這個版本未包含完整的原生桌面核心。");
            var bytes = new byte[(int)resource.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = resource.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) throw new EndOfStreamException("原生桌面核心的安裝資源不完整。");
                offset += count;
            }
            return bytes;
        }
    }

    private static void ValidateContents(Asset asset, byte[] bytes)
    {
        if (bytes == null || bytes.LongLength != asset.length || Hash(bytes) != asset.sha256)
            throw new InvalidDataException("原生桌面核心的檔案大小或 SHA-256 不符。");
    }

    private static string CanonicalLocalPath(string path)
    {
        if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            throw new InvalidDataException("原生桌面核心需要本機的完整資料路徑。");
        string full = Path.GetFullPath(path);
        if (!Regex.IsMatch(full, @"\A[A-Za-z]:\\") || full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("原生桌面核心不支援網路或裝置資料路徑。");
        CheckAncestors(full);
        return full;
    }

    private static void CheckDirectory(string path)
    {
        CheckAncestors(path);
        Directory.CreateDirectory(path);
        CheckAncestors(path);
        if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
            throw new InvalidDataException("原生桌面核心的資料路徑被檔案佔用。");
    }

    private static void CheckAncestors(string path)
    {
        for (string part = Path.GetFullPath(path); !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
        {
            if ((File.Exists(part) || Directory.Exists(part)) &&
                (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("原生桌面核心不支援連結或重新導向的資料路徑。");
        }
    }

    private static bool Existing(string path, Asset asset)
    {
        CheckAncestors(path);
        if (Directory.Exists(path)) throw new InvalidDataException("原生桌面核心的檔案位置被資料夾佔用。");
        if (!File.Exists(path)) return false;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var sha = SHA256.Create())
        {
            if (stream.Length != asset.length || Hex(sha.ComputeHash(stream)) != asset.sha256)
                throw new InvalidDataException("已部署的原生桌面核心檔案已變更，已停止載入。");
        }
        return true;
    }

    private static void WriteVerified(string path, Asset asset, byte[] bytes)
    {
        if (Existing(path, asset)) return;
        string temporary = Path.Combine(Path.GetDirectoryName(path), ".native-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            CheckAncestors(temporary);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            // Another prepared module may race to deploy the identical bundle.
            // Never replace an executable which could already be mapped.
            try { File.Move(temporary, path); }
            catch (IOException) { if (!Existing(path, asset)) throw; }
            if (!Existing(path, asset)) throw new InvalidDataException("原生桌面核心的檔案部署未完成。");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string Hash(byte[] bytes)
    { using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes)); }
    private static string Hex(byte[] bytes)
    { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }
}

internal sealed class NativeDesktopSnapshot
{
    public object[] Groups = new object[0];
    public string State = "stopped", Notice = "";
    public bool Running, Pending, LayoutLocked;
    public int Pid;
}

// The helper owns Shell COM, native attachment and its independent guardian.
// The main application's replaceable module only deploys verified resources,
// serializes commands and observes the helper's restoration receipts.
internal sealed class NativeDesktopSession : IDisposable
{
    private sealed class Lease
    {
        public int schema { get; set; }
        public string session { get; set; }
        public int pid { get; set; }
        public long startUtcTicks { get; set; }
        public string bundleHash { get; set; }
    }

    private readonly Form owner;
    private readonly string appData, profile, leasePath;
    private readonly Action changed;
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
    private Lease lease;
    private Process process;
    private NativeDesktopSnapshot snapshot = new NativeDesktopSnapshot();
    private string output, pendingRequest, pendingAction, notificationStamp, lastCommandError;
    private bool disposed, stopping, commandActive;

    internal NativeDesktopSession(Form owner, string appData, Action changed)
    {
        this.owner = owner;
        this.appData = Path.GetFullPath(appData);
        this.changed = changed ?? delegate { };
        profile = Path.Combine(this.appData, "DesktopOrganizer", "Native");
        leasePath = Path.Combine(profile, "active-session.json");
        TryLoadLease();
    }

    internal NativeDesktopSnapshot Snapshot()
    {
        return new NativeDesktopSnapshot { Groups = snapshot.Groups.ToArray(), State = snapshot.State,
            Notice = snapshot.Notice, Running = snapshot.Running, Pending = snapshot.Pending, Pid = snapshot.Pid,LayoutLocked=snapshot.LayoutLocked };
    }

    internal void Start()
    {
        if (disposed) throw new MomoError("原生桌面核心已經結束，請重新開啟桌面分類。");
        Poll();
        if (snapshot.Running && !snapshot.Pending) return;
        if (lease != null || snapshot.Pending)
            throw new MomoError("上一次桌面核心仍在停止或還原，完成後才能重新啟用。");
        bool childStarted = false;
        try
        {
            var bundle = NativeDesktopAssets.Prepare(appData);
            lastCommandError = null;
            EnsureDirectory(profile);
            lease = new Lease { schema = 1, session = Guid.NewGuid().ToString("N"), bundleHash = bundle.ManifestHash };
            output = Path.Combine(profile, "runs", lease.session);
            EnsureDirectory(output);
            WriteAtomic(leasePath, lease);
            var current = Process.GetCurrentProcess();
            long ownerStart = current.StartTime.ToUniversalTime().Ticks;
            current.Dispose();
            var info = new ProcessStartInfo(bundle.HostPath,
                "--service --profile " + Quote(profile) + " --session " + lease.session +
                " --owner " + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) +
                " --owner-start " + ownerStart.ToString(CultureInfo.InvariantCulture) + " --output " + Quote(output))
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = bundle.Root };
            process = Process.Start(info);
            if (process == null) throw new InvalidOperationException();
            childStarted = true;
            lease.pid = process.Id;
            lease.startUtcTicks = process.StartTime.ToUniversalTime().Ticks;
            WriteAtomic(leasePath, lease);
            snapshot = new NativeDesktopSnapshot { State = "starting", Pid = lease.pid,
                Notice = "正在準備原生桌面核心…" };
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 8000)
            {
                ReadStatus();
                if (snapshot.Running) { Notify(); return; }
                if (ProcessExited()) break;
                Thread.Sleep(50);
            }
            snapshot.Pending = true;
            snapshot.State = "pending";
            snapshot.Notice = "桌面核心尚未完成啟動，已保留這次狀態，請稍後關閉桌面分類再試。";
            Notify();
            throw new MomoError(snapshot.Notice);
        }
        catch (MomoError) { throw; }
        catch
        {
            // Once a child may have started, only its stop/guardian receipts
            // can release the durable lease. Do not guess from a timeout.
            if (lease != null && !childStarted && process == null)
            {
                CheckPath(leasePath);
                if (File.Exists(leasePath) && Word(ReadJson(leasePath, 4096), "session") == lease.session) File.Delete(leasePath);
                lease = null; output = null;
            }
            if (lease != null)
            {
                snapshot.Pending = true; snapshot.State = "pending";
                snapshot.Notice = "無法確認桌面核心的啟動結果，已保留狀態並停止重新附掛。";
            }
            else { snapshot.State = "error"; snapshot.Notice = "無法準備原生桌面核心，請檢查程式檔案及本機權限。"; }
            Notify();
            throw new MomoError(snapshot.Notice);
        }
    }

    internal void Create(string title) { Command("create", 0, title); }
    internal void Rename(string nativeId, string title) { Command("rename", ParseId(nativeId), title); }
    internal void Remove(string nativeId) { Command("remove", ParseId(nativeId), null); }
    internal void Auto() { Command("auto", 0, null); }
    internal void SetLayoutLocked(bool locked) { Command("lock",0,null,null,null,locked); }
    internal void SetColor(string nativeId,string color)
    {
        if(color==null||!Regex.IsMatch(color,@"\A#[0-9a-fA-F]{6}\z"))throw new MomoError("分類框顏色請使用 #RRGGBB 格式。");
        Command("color",ParseId(nativeId),null,color.ToLowerInvariant());
    }
    internal void SetOpacity(string nativeId,double opacity)
    {
        if(Double.IsNaN(opacity)||Double.IsInfinity(opacity)||opacity<.1||opacity>1)
            throw new MomoError("分類框不透明度請設定為 10% 到 100%。");
        Command("opacity",ParseId(nativeId),null,null,opacity);
    }

    private void Command(string action, int id, string title, string color=null,double? opacity=null,bool? locked=null)
    {
        if (disposed) throw new MomoError("原生桌面核心已經結束。");
        if (action == "create" || action == "rename")
        {
            title = (title ?? "").Trim();
            if (title.Length < 1 || title.Length > 80) throw new MomoError("分類名稱請填寫 1 到 80 個字。");
        }
        Poll();
        if (!snapshot.Running || snapshot.Pending || lease == null)
            throw new MomoError("原生桌面核心尚未就緒，請先顯示桌面分類。");
        if (commandActive || pendingRequest != null) throw new MomoError("上一個桌面操作仍在處理中，請稍後再試。");
        commandActive = true;
        try
        {
            lastCommandError = null;
            snapshot.Notice="";
            SendRequest(action, id, title, color, opacity,locked);
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < 8000)
            {
                string error;
                if (ReadResponse(out error))
                {
                    lastCommandError = error;
                    ReadStatus(); Notify();
                    if (error != null) throw new MomoError(error);
                    return;
                }
                if (ProcessExited()) break;
                Thread.Sleep(40);
            }
            snapshot.Pending = true; snapshot.State = "pending";
            snapshot.Notice = "桌面操作尚未收到完成回覆，請稍候；程式不會重複送出新增指令。";
            Notify();
            throw new MomoError(snapshot.Notice);
        }
        catch (MomoError) { throw; }
        catch (Exception error)
        {
            try { if (output != null) WriteAtomic(Path.Combine(output, "client-error.json"), new { action, error = error.ToString() }); } catch { }
            snapshot.Pending = true; snapshot.State = "pending";
            snapshot.Notice = "無法確認桌面操作結果，已保留狀態，請先關閉桌面分類。";
            Notify(); throw new MomoError(snapshot.Notice);
        }
        finally { commandActive = false; }
    }

    internal void Stop()
    {
        if (stopping) return;
        stopping = true;
        try
        {
            // This controller may already have relinquished its session during
            // PauseSurface. A replacement controller can now own the global
            // lease. Repeated Stop/Dispose must never adopt and stop that one.
            if (lease == null) return;
            var watch = Stopwatch.StartNew();
            snapshot.State = "stopping"; snapshot.Pending = true;
            snapshot.Notice = "正在解除桌面核心並還原圖示設定…"; Notify();
            bool stopSent = pendingAction == "stop";
            while (watch.ElapsedMilliseconds < 20000)
            {
                ReadStatus();
                if (ProcessExited())
                {
                    if (TryCompleteStopped()) { Notify(); return; }
                }
                else
                {
                    string ignored;
                    if (pendingRequest != null) ReadResponse(out ignored);
                    if (!stopSent && pendingRequest == null)
                    {
                        SendRequest("stop", 0, null); stopSent = true;
                    }
                }
                Thread.Sleep(50);
            }
            snapshot.Pending = true; snapshot.State = "pending";
            snapshot.Running = !ProcessExited();
            snapshot.Notice = "桌面核心尚未確認完成停止與還原，已保留復原資料並禁止再次附掛。";
        }
        catch
        {
            snapshot.Pending = lease != null; snapshot.State = "pending";
            snapshot.Notice = "無法確認桌面核心已安全停止，已保留復原資料。";
        }
        finally { stopping = false; Notify(); }
    }

    internal void Poll()
    {
        if (disposed || commandActive || stopping) return;
        try
        {
            if (lease == null) { TryLoadLease(); if (lease == null) return; }
            ReadStatus();
            string error;
            if (pendingRequest != null && ReadResponse(out error))
            {
                snapshot.Pending = false;
                lastCommandError = error;
                ReadStatus();
            }
            if (ProcessExited() && !TryCompleteStopped())
            {
                snapshot.Running = false; snapshot.Pending = true; snapshot.State = "pending";
                snapshot.Notice = "桌面核心已結束，正在等待獨立守護程式確認還原。";
            }
            Notify();
        }
        catch
        {
            snapshot.Pending = lease != null; snapshot.State = "pending";
            snapshot.Notice = "桌面核心的狀態暫時無法讀取，已暫停新操作。"; Notify();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        Stop(); disposed = true;
        if (process != null) { process.Dispose(); process = null; }
    }

    private void TryLoadLease()
    {
        try
        {
            if (!File.Exists(leasePath)) return;
            var data = ReadJson(leasePath, 4096);
            var candidate = json.Deserialize<Lease>(json.Serialize(data));
            Guid parsed;
            if (candidate == null || candidate.schema != 1 || !Guid.TryParseExact(candidate.session, "N", out parsed) ||
                candidate.pid < 0 || candidate.startUtcTicks < 0 ||
                !Regex.IsMatch(candidate.bundleHash ?? "", @"\A[0-9a-f]{64}\z")) throw new InvalidDataException();
            lease = candidate;
            output = Path.Combine(profile, "runs", lease.session);
            snapshot = new NativeDesktopSnapshot { State = "pending", Pending = true, Pid = lease.pid,
                Notice = "偵測到前一次桌面核心，正在核對停止與還原狀態。" };
            ReadStatus();
            if (ProcessExited()) TryCompleteStopped();
            else { snapshot.Pending = true; snapshot.State = "pending";
                snapshot.Notice = "前一次桌面核心仍在執行，請先關閉桌面分類完成還原。"; }
        }
        catch
        {
            snapshot = new NativeDesktopSnapshot { Pending = true, State = "pending",
                Notice = "前一次桌面核心的復原資料無法確認，已禁止重新附掛。" };
        }
    }

    private void SendRequest(string action, int group, string title, string color=null,double? opacity=null,bool? locked=null)
    {
        if (lease == null || pendingRequest != null) throw new InvalidOperationException();
        string path = Path.Combine(output, "request.json");
        CheckPath(path);
        if (File.Exists(path)) throw new MomoError("上一個桌面操作仍在等待處理，已保留原指令。");
        string request = Guid.NewGuid().ToString("N");
        WriteAtomic(path, new { session = lease.session, requestId = request, action, groupId = group, title, color, opacity,locked }, false);
        pendingRequest = request; pendingAction = action;
    }

    private bool ReadResponse(out string error)
    {
        error = null;
        if (lease == null || pendingRequest == null) return false;
        string path = Path.Combine(output, "response.json");
        Dictionary<string, object> data;
        if (!TryReadLiveJson(path, 16384, out data)) return false;
        if (Word(data, "session") != lease.session || Word(data, "requestId") != pendingRequest) return false;
        if (!Flag(data, "ok")) error = SafeError(Word(data, "error"));
        else { string notice=Word(data,"notice");if(!String.IsNullOrWhiteSpace(notice))snapshot.Notice=SafeError(notice); }
        pendingRequest = null; pendingAction = null;
        return true;
    }

    private void ReadStatus()
    {
        if (lease == null || output == null) return;
        string path = Path.Combine(output, "status.json");
        Dictionary<string, object> data;
        if (!TryReadLiveJson(path, 4 * 1024 * 1024, out data)) return;
        if (Word(data, "session") != lease.session || !Flag(data, "service")) throw new InvalidDataException();
        int pid = Integer(data, "pid");
        if (pid < 1 || (lease.pid > 0 && pid != lease.pid)) throw new InvalidDataException();
        if (lease.pid == 0)
        {
            lease.pid = pid;
            using (var candidate = Process.GetProcessById(pid)) lease.startUtcTicks = candidate.StartTime.ToUniversalTime().Ticks;
            ValidateProcess(); WriteAtomic(leasePath, lease);
        }
        bool ready = Flag(data, "ready"), closing = Flag(data, "stopping");
        snapshot.Pid = pid;
        snapshot.LayoutLocked=Flag(data,"layoutLocked");
        snapshot.Running = ready && !closing && !ProcessExited();
        if (closing) { snapshot.State = "stopping"; snapshot.Pending = true; }
        else if (snapshot.Running && !snapshot.Pending)
        {
            snapshot.State = lastCommandError == null ? "running" : "error";
            string notice=Word(data,"notice");
            snapshot.Notice = lastCommandError ?? (String.IsNullOrWhiteSpace(notice)?"":SafeError(notice));
        }
        else if (snapshot.State == "starting" && ready) { snapshot.Pending = false; snapshot.State = "running"; }
        string failure = Word(data, "error");
        if (!String.IsNullOrWhiteSpace(failure)) { snapshot.Notice = SafeError(failure); snapshot.State = "error"; }
        object raw;
        var groups = data.TryGetValue("groups", out raw) ? raw as System.Collections.IEnumerable : null;
        var projected = new List<object>();
        if (groups != null)
        foreach (var value in groups)
        {
            var group = value as Dictionary<string, object>;
            if (group == null || projected.Count >= 32) throw new InvalidDataException();
            int id = Integer(group, "id");
            string title = Word(group, "title");
            if (id < 1 || title == null || title.Length > 80) throw new InvalidDataException();
            var items = new List<object>();
            var rawItems = group.TryGetValue("items", out raw) ? raw as System.Collections.IEnumerable : null;
            if (rawItems != null)
            foreach (var itemValue in rawItems)
            {
                var item = itemValue as Dictionary<string, object>;
                if (item == null || items.Count >= 20000) throw new InvalidDataException();
                string name = Word(item, "name"), itemId = Word(item, "id");
                if (name == null || name.Length > 1024 || itemId == null || itemId.Length > 512) throw new InvalidDataException();
                // IDs are opaque, and the UI receives no filesystem path/PIDL.
                items.Add(new { id = itemId, name, exists = true });
            }
            string color=Word(group,"color")??"#253b63";
            if(!Regex.IsMatch(color,@"\A#[0-9a-fA-F]{6}\z"))throw new InvalidDataException("原生分類框顏色資料不正確。");
            double opacity=group.TryGetValue("opacity",out raw)?Convert.ToDouble(raw,CultureInfo.InvariantCulture):.8;
            if(Double.IsNaN(opacity)||Double.IsInfinity(opacity)||opacity<.1||opacity>1)
                throw new InvalidDataException("原生分類框不透明度資料不正確。");
            projected.Add(new { id = "native:" + id.ToString(CultureInfo.InvariantCulture), kind = "native", title,
                x = Integer(group, "x"), y = Integer(group, "y"), width = Integer(group, "width"), height = Integer(group, "height"),
                color = color.ToLowerInvariant(), opacity, collapsed = false, text = "", attached = ready && !closing,
                items = items.ToArray() });
        }
        snapshot.Groups = projected.ToArray();
    }

    private bool ProcessExited()
    {
        if (lease == null) return true;
        if (lease.pid < 1) return false;
        try
        {
            ValidateProcess();
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
    }

    private void ValidateProcess()
    {
        if (process == null) process = Process.GetProcessById(lease.pid);
        if (process.HasExited) return;
        if (process.StartTime.ToUniversalTime().Ticks != lease.startUtcTicks) throw new ArgumentException("Process identity changed.");
        string expected = Path.Combine(profile, "Bundles", lease.bundleHash, "YueDesktopCore.Host.exe");
        if (!String.Equals(Path.GetFullPath(process.MainModule.FileName), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    private bool TryCompleteStopped()
    {
        if (lease == null) return true;
        bool restored = false;
        bool preservedManual = false;
        bool failedSafely = false;
        string recovery = Path.Combine(output, "recovery-complete.json");
        if (File.Exists(recovery))
        {
            var report = ReadJson(recovery, 16384);
            restored = Flag(report, "safe") && Flag(report, "nativeStopped") &&
                (Flag(report, "positionsRestored") || Flag(report, "noMutation"));
            failedSafely = restored;
        }
        string clean = Path.Combine(output, "clean-exit.json");
        if (File.Exists(clean))
        {
            var report = ReadJson(clean, 16384);
            string nativeGate = Path.Combine(output, "native-stop-gate.json");
            bool safe = File.Exists(nativeGate) && Flag(ReadJson(nativeGate, 16384), "SafeToRestore");
            bool complete = Flag(report, "restoreComplete");
            string restoredPath = Path.Combine(output, "restored.json");
            preservedManual = !complete && Flag(report, "preservedLaterUserChanges") &&
                File.Exists(restoredPath) && OnlyManualSkips(ReadJson(restoredPath, 4 * 1024 * 1024));
            bool verifiedSkips = !complete && restored && File.Exists(restoredPath) &&
                OnlyManualSkips(ReadJson(restoredPath, 4 * 1024 * 1024));
            bool cleanSuccess = Flag(report, "ok") && Flag(report, "detached") && safe && (complete || preservedManual || verifiedSkips);
            restored = restored || cleanSuccess;
            if (cleanSuccess) failedSafely = false;
        }
        string guardian = Path.Combine(output, "guardian-result.json"), gate = Path.Combine(output, "guardian-native-stop.json");
        if (!restored && File.Exists(guardian) && File.Exists(gate))
        {
            var report = ReadJson(guardian, 4 * 1024 * 1024);
            restored = Flag(report, "ok") && Flag(ReadJson(gate, 16384), "SafeToRestore") &&
                (Flag(report, "flags") || Flag(report, "flagsVerified")) && OnlyManualSkips(report);
            object skipped;
            preservedManual = restored && report.TryGetValue("skipped", out skipped) &&
                ((Dictionary<string, object>)skipped).Count > 0;
        }
        if (!restored) return false;
        CheckPath(leasePath);
        if (File.Exists(leasePath))
        {
            var onDisk = ReadJson(leasePath, 4096);
            if (Word(onDisk, "session") != lease.session) throw new InvalidDataException();
            File.Delete(leasePath);
        }
        if (process != null) { process.Dispose(); process = null; }
        lease = null; output = null; pendingRequest = null; pendingAction = null; lastCommandError = null;
        snapshot = new NativeDesktopSnapshot { State = failedSafely ? "error" : "stopped", Notice = failedSafely ?
            "桌面核心啟動未完成，已安全解除；你可以重新啟用。" : preservedManual ?
            "原生桌面核心已解除，已保留你另外手動調整的圖示位置與排列。" : "原生桌面核心已解除，圖示設定已還原。" };
        return true;
    }

    private static bool OnlyManualSkips(Dictionary<string, object> data)
    {
        object value;
        var skipped = data.TryGetValue("skipped", out value) ? value as Dictionary<string, object> : null;
        return skipped != null && skipped.Values.All(v => v is string &&
            ((string)v == "使用者已另外調整位置" || (string)v == "已確認檔案不存在"));
    }

    private void Notify()
    {
        string stamp = json.Serialize(snapshot);
        if (notificationStamp == stamp) return;
        notificationStamp = stamp;
        try { if (owner == null || !owner.IsDisposed) changed(); } catch { }
    }

    private Dictionary<string, object> ReadJson(string path, int maximum)
    {
        CheckPath(path);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length < 2 || stream.Length > maximum) throw new InvalidDataException();
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), false))
            {
                var data = json.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                if (data == null) throw new InvalidDataException(); return data;
            }
        }
    }

    private bool TryReadLiveJson(string path, int maximum, out Dictionary<string, object> data)
    {
        // ReplaceFile can briefly make the name unavailable to a new open on
        // Windows. That is neither an invalid receipt nor proof of a failed
        // mutation. Keep waiting for the same session/request, never resend.
        data = null;
        try { data = ReadJson(path, maximum); return true; }
        catch (IOException error)
        {
            int code = error.HResult & 0xffff;
            if (code == 2 || code == 3 || code == 32 || code == 33) return false;
            throw;
        }
    }

    private void WriteAtomic(string path, object value, bool replace = true)
    {
        CheckPath(path); EnsureDirectory(Path.GetDirectoryName(path));
        string temporary = Path.Combine(Path.GetDirectoryName(path), ".command-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(json.Serialize(value));
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
            CheckPath(path);
            if (replace && File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void EnsureDirectory(string path)
    { CheckPath(path); Directory.CreateDirectory(path); CheckPath(path); }
    private static void CheckPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (!Regex.IsMatch(full, @"\A[A-Za-z]:\\")) throw new InvalidDataException();
        for (string part = full; !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
            if ((File.Exists(part) || Directory.Exists(part)) &&
                (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }
    private static string Quote(string value)
    {
        if (String.IsNullOrEmpty(value) || value.IndexOf('"') >= 0 || value.IndexOf('\0') >= 0) throw new InvalidDataException();
        return "\"" + value.TrimEnd('\\') + "\"";
    }
    private static int ParseId(string id)
    {
        int number;
        if (id == null || !id.StartsWith("native:", StringComparison.Ordinal) ||
            !Int32.TryParse(id.Substring(7), NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 1)
            throw new MomoError("找不到這個原生分類框。");
        return number;
    }
    private static string Word(Dictionary<string, object> data, string key)
    { object value; return data.TryGetValue(key, out value) ? value as string : null; }
    private static bool Flag(Dictionary<string, object> data, string key)
    { object value; return data.TryGetValue(key, out value) && value is bool && (bool)value; }
    private static int Integer(Dictionary<string, object> data, string key)
    {
        object value;
        if (!data.TryGetValue(key, out value) || !(value is int)) throw new InvalidDataException();
        return (int)value;
    }
    private static string SafeError(string error)
    {
        if (String.IsNullOrWhiteSpace(error) || error.Length > 700 ||
            Regex.IsMatch(error, @"[A-Za-z]:[\\/]|\\\\|PIDL", RegexOptions.IgnoreCase))
            return "原生桌面核心未完成操作，請稍後重試或先關閉桌面分類。";
        return error;
    }
}
