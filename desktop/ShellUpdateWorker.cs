using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

// Separate .NET Framework executable. Only a live, verified parent may hand
// off a single same-directory shell replacement through its private pipe.
internal sealed class ShellUpdateWorker : Form
{
    public sealed class Request
    {
        public string nonce { get; set; }
        public string product { get; set; }
        public int pid { get; set; }
        public long started { get; set; }
        public string target { get; set; }
        public string previous { get; set; }
        public string image { get; set; }
        public string imageHash { get; set; }
        public string payload { get; set; }
        public string version { get; set; }
        public string hash { get; set; }
        public long size { get; set; }
    }

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint pid);

    private static readonly string Image=Assembly.GetExecutingAssembly().Location;
    private static readonly string Work=Path.GetDirectoryName(Image);
    private static readonly string Root=Path.GetDirectoryName(Work);
    private static readonly string Backup=Path.Combine(Work,"previous.tmp");
    private readonly Label message=new Label {Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft};
    private readonly ProgressBar progress=new ProgressBar {
        Dock=DockStyle.Bottom,Height=16,Style=ProgressBarStyle.Marquee,MarqueeAnimationSpeed=30
    };
    private Request job;
    private Version version;
    private string nonce;

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length!=0 || Path.GetFileName(Image)!="studio.updater.exe") return;
        var match=Regex.Match(Path.GetFileName(Work),@"\A\.camp168-shell-([0-9a-f]{32})\z");
        if (!match.Success) return;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new ShellUpdateWorker(match.Groups[1].Value));
    }

    private ShellUpdateWorker(string id)
    {
        nonce=id;
        Text="美工必備小工具更新";
        Font=SystemFonts.MessageBoxFont;
        StartPosition=FormStartPosition.CenterScreen;
        FormBorderStyle=FormBorderStyle.FixedDialog;
        ControlBox=false;
        ShowInTaskbar = true;
        ClientSize=new Size(428,118);
        Padding=new Padding(22,10,22,24);
        Controls.Add(message);
        Controls.Add(progress);
        Step("正在確認更新檔和原程式…");
        Shown+=async delegate {
            try { await Task.Run((Action)RunUpdate); }
            finally { Close(); }
        };
    }

    private void Step(string text,bool finished=false)
    {
        if (InvokeRequired) { Invoke(new Action(()=>Step(text,finished))); return; }
        message.Text=text;
        if (finished) {
            progress.Style=ProgressBarStyle.Continuous;
            progress.Value=100;
        }
    }

    private bool Retry(Exception error)
    {
        return (bool)Invoke(new Func<bool>(()=>MessageBox.Show(this,error.Message,Text,
            MessageBoxButtons.RetryCancel,MessageBoxIcon.Warning)==DialogResult.Retry));
    }

    private static bool Regular(string path)
    {
        return (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0;
    }

    private static string Digest(string path)
    {
        using (var file=File.OpenRead(path))
        using (var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(file)).Replace("-","");
    }

    private static bool LocalFile(string path)
    {
        return !String.IsNullOrEmpty(path) && Regex.IsMatch(path,@"\A[A-Za-z]:\\") &&
            path==Path.GetFullPath(path) && path.IndexOf(':',2)<0 &&
            String.Equals(Path.GetDirectoryName(path),Root,StringComparison.OrdinalIgnoreCase) &&
            String.Equals(Path.GetExtension(path),".exe",StringComparison.OrdinalIgnoreCase);
    }

    private void Verify(string path,bool updated)
    {
        if (!Regular(Root) || !Regular(Work) || !Regular(path)) throw new InvalidDataException();
        using (var held=File.OpenRead(path)) {
            if ((updated && held.Length!=job.size) || Digest(path)!=(updated ? job.hash : job.previous))
                throw new InvalidDataException();
            var info=FileVersionInfo.GetVersionInfo(path);
            var actual=AssemblyName.GetAssemblyName(path).Version;
            if (info.ProductName!=job.product || info.CompanyName!="yue" ||
                (updated ? actual!=version : actual>=version) ||
                (updated && new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart,info.FilePrivatePart)!=version))
                throw new InvalidDataException();
        }
    }

    private void VerifyParent(Process parent)
    {
        if (parent.Handle==IntPtr.Zero || parent.StartTime.ToUniversalTime().Ticks!=job.started ||
            !String.Equals(parent.MainModule.FileName,job.image,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        if (String.Equals(job.image,job.target,StringComparison.OrdinalIgnoreCase)) {
            if (job.imageHash!=job.previous) throw new InvalidDataException();
            return;
        }
        // ReplaceFile may have renamed the original, still mapped image when
        // the user installed a live update earlier in this same session.
        string retired=Path.Combine(Root,".camp168-ota");
        if (!Regex.IsMatch(job.imageHash,@"\A[A-F0-9]{64}\z") ||
            !String.Equals(job.image,Path.Combine(retired,job.imageHash+".tmp"),StringComparison.OrdinalIgnoreCase) ||
            !Regular(retired) || !Regular(job.image) || Digest(job.image)!=job.imageHash ||
            FileVersionInfo.GetVersionInfo(job.image).ProductName!=job.product ||
            AssemblyName.GetAssemblyName(job.image).Version>=AssemblyName.GetAssemblyName(job.target).Version)
            throw new InvalidDataException();
    }

    private Process Accept()
    {
        using (var pipe=new NamedPipeClientStream(".","Camp168.Shell."+nonce,PipeDirection.InOut)) {
            pipe.Connect(5000);
            uint server;
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out server)) throw new IOException();
            var reader=new StreamReader(pipe,Encoding.UTF8);
            job=new JavaScriptSerializer {MaxJsonLength=8192}.Deserialize<Request>(reader.ReadLine());
            if (job==null || job.nonce!=nonce || job.pid!=server || job.product!="CAMP168 QR 工作台" ||
                !LocalFile(job.target) || !LocalFile(job.payload) ||
                String.Equals(job.target,job.payload,StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(Path.GetFileName(job.payload),@"\A\.camp168-update-[0-9a-f]{32}\.exe\z") ||
                !Regex.IsMatch(job.hash,@"\A[A-F0-9]{64}\z") || !Regex.IsMatch(job.previous,@"\A[A-F0-9]{64}\z") ||
                !Version.TryParse(job.version,out version) || job.size<=0 || job.size>128L*1024*1024 ||
                !Regular(Image) || File.Exists(Backup)) throw new InvalidDataException();
            var parent=Process.GetProcessById(job.pid);
            try {
                // Hold this process handle through WaitForExit; a recycled PID
                // must never become the process the installer is waiting for.
                Verify(job.target,false);
                VerifyParent(parent);
                Verify(job.payload,true);
                var writer=new StreamWriter(pipe,new UTF8Encoding(false)){AutoFlush=true};
                writer.WriteLine("ready");
                if (reader.ReadLine()!="commit") throw new InvalidDataException();
                writer.WriteLine("committed");
                return parent;
            } catch { parent.Dispose(); throw; }
        }
    }

    // A pre-updater shell cannot acknowledge startup or remove the mapped
    // worker. Only after a successful legacy rollback, delegate that one file
    // to a fixed local script. Paths are data, never part of the command.
    private void CleanAfterLegacyRollback(Process self)
    {
        const string cleanup=@"
$ErrorActionPreference='Stop'
$root=$env:CAMP168_CLEAN_ROOT
$nonce=$env:CAMP168_CLEAN_NONCE
$hash=$env:CAMP168_CLEAN_HASH
if ($nonce -cnotmatch '\A[0-9a-f]{32}\z' -or $hash -cnotmatch '\A[A-F0-9]{64}\z' -or
    $root -notmatch '\A[A-Za-z]:\\' -or [IO.Path]::GetFullPath($root) -ine $root) {exit 1}
$folder=[IO.Path]::Combine($root,'.camp168-shell-'+$nonce)
$file=[IO.Path]::Combine($folder,'studio.updater.exe')
$owner=[Diagnostics.Process]::GetProcessById([int]$env:CAMP168_CLEAN_PID)
if ($owner.Handle -eq [IntPtr]::Zero -or $owner.StartTime.ToUniversalTime().Ticks -ne [long]$env:CAMP168_CLEAN_TIME -or
    $owner.MainModule.FileName -ine $file) {exit 1}
$ack=[Threading.EventWaitHandle]::OpenExisting('Local\Camp168.Cleanup.'+$nonce)
[void]$ack.Set()
if (!$owner.WaitForExit(30000)) {exit 1}
foreach ($item in @($root,$folder,$file)) {
    if ([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint) {exit 1}
}
$stream=[IO.File]::OpenRead($file)
$sha=[Security.Cryptography.SHA256]::Create()
try { $actual=[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') }
finally { $stream.Dispose(); $sha.Dispose() }
if ($actual -cne $hash) {exit 1}
[IO.File]::Delete($file)
[IO.Directory]::Delete($folder,$false)
";
        try {
            bool created;
            using (var ack=new EventWaitHandle(false,EventResetMode.ManualReset,
                @"Local\Camp168.Cleanup."+nonce,out created)) {
                if (!created) return;
                var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe")) {
                    Arguments="-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -Command \""+cleanup+"\"",
                    WorkingDirectory=Root,UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden
                };
                start.EnvironmentVariables["CAMP168_CLEAN_ROOT"]=Root;
                start.EnvironmentVariables["CAMP168_CLEAN_NONCE"]=nonce;
                start.EnvironmentVariables["CAMP168_CLEAN_HASH"]=Digest(Image);
                start.EnvironmentVariables["CAMP168_CLEAN_PID"]=self.Id.ToString();
                start.EnvironmentVariables["CAMP168_CLEAN_TIME"]=self.StartTime.ToUniversalTime().Ticks.ToString();
                using (var cleaner=Process.Start(start))
                    if (cleaner!=null) ack.WaitOne(10000);
            }
        } catch { /* Failure to clean up must not restart a working old shell. */ }
    }

    private void Launch(bool updated)
    {
        Step(updated ? "正在啟動新版，等待主畫面載入…" : "正在重新開啟原本的版本…");
        using (var held=File.OpenRead(job.target))
        using (var self=Process.GetCurrentProcess()) {
            Verify(job.target,updated);
            bool legacy=!updated && Assembly.ReflectionOnlyLoadFrom(job.target).GetManifestResourceInfo("studio.updater.exe")==null;
            bool created;
            using (var ready=new EventWaitHandle(false,EventResetMode.ManualReset,
                @"Local\Camp168.Started."+nonce,out created)) {
                if (!created) throw new InvalidDataException();
                var start=new ProcessStartInfo(job.target){UseShellExecute=false,WorkingDirectory=Root};
                start.EnvironmentVariables["CAMP168_SHELL_SESSION"]=nonce+":"+self.Id+":"+Digest(Image);
                using (var child=Process.Start(start)) {
                    if (child==null) throw new IOException();
                    var timer=Stopwatch.StartNew();
                    long visibleSince=0;
                    while (!ready.WaitOne(150)) {
                        if (child.HasExited) throw new IOException();
                        if (legacy) {
                            // Older shells have no ready signal. A stable,
                            // responsive main window is enough for a rollback.
                            child.Refresh();
                            if (child.MainWindowHandle==IntPtr.Zero || !child.Responding) visibleSince=0;
                            else if (visibleSince==0) visibleSince=timer.ElapsedMilliseconds;
                            else if (timer.ElapsedMilliseconds-visibleSince>=4000) {
                                if (!ready.WaitOne(0)) CleanAfterLegacyRollback(self);
                                return;
                            }
                        }
                        if (timer.Elapsed.TotalSeconds>=75 && !ready.WaitOne(0)) {
                            if (!updated) throw new TimeoutException();
                            // Only this exact, newly launched process is ours.
                            // Never terminate the original owner or search by name.
                            Step("新版啟動逾時，正在關閉未完成啟動的視窗…");
                            child.CloseMainWindow();
                            if (!child.WaitForExit(5000)) {
                                if (ready.WaitOne(0)) return;
                                child.Kill();
                                if (!child.WaitForExit(5000)) throw new IOException();
                            }
                            throw new TimeoutException();
                        }
                    }
                }
            }
        }
    }

    private void Restore()
    {
        if (File.Exists(Backup)) {
            Verify(Backup,false);
            if (!File.Exists(job.target)) File.Move(Backup,job.target);
            else {
                Verify(job.target,true);
                if (File.Exists(job.payload)) throw new IOException();
                File.Replace(Backup,job.target,job.payload);
            }
        }
        Verify(job.target,false);
    }

    private void RunUpdate()
    {
        // Before commit the owner still has the original UI and the staged
        // download. It reports any handshake failure without leaving the app.
        Process parent;
        try { parent=Accept(); }
        catch { return; }
        using (parent) {
            Step("正在等候原本的小工具關閉…");
            if (!parent.WaitForExit(15000)) {
                Step("請關閉原本的小工具視窗，更新會自動繼續。");
                parent.WaitForExit();
            }
        }
        while (true) {
            try {
                Step("正在重新驗證並替換主程式…");
                Verify(job.target,false);
                Verify(job.payload,true);
                if (File.Exists(Backup)) throw new IOException();
                File.Replace(job.payload,job.target,Backup);
                Step("正在核對已安裝的版本…");
                Verify(Backup,false);
                Launch(true);
                break;
            } catch {
                Step("正在復原原本的版本…");
                bool restored=false;
                while (!restored) {
                    try { Restore(); restored=true; }
                    catch {
                        var error=new IOException("無法自動復原。請關閉其他正在使用程式檔案的視窗後重試。取消後將保留更新資料夾。\n"+Work);
                        if (Retry(error)) continue;
                        return;
                    }
                }
                {
                    var error=new IOException("新版未能完成安裝或啟動，原程式已保留。請確認資料夾可寫入後重試，或取消以開啟原版。");
                    if (Retry(error)) continue;
                }
                while (true) {
                    try { Launch(false); break; }
                    catch {
                        var error=new IOException("已復原原版，無法自動啟動。請重試，或取消後自行開啟。\n"+job.target);
                        if (Retry(error)) continue;
                        return;
                    }
                }
                try { Verify(job.payload,true); File.Delete(job.payload); } catch { }
                return;
            }
        }
        // A cleanup failure never rolls back a successfully activated shell.
        Step("已完成更新。",true);
        try { Verify(Backup,false); File.Delete(Backup); } catch { }
    }
}
