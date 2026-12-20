using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

// The only top-level window in both portable and local HR modes. Its HWND, STA message loop,
// WebView2 SDK and process mutex live for the entire session. All four tools,
// the WinForms content, WebView event handlers and draw service are replaceable.
internal sealed class StudioShell : Form
{
    private static readonly Assembly Host = Assembly.GetExecutingAssembly();
    private static readonly string ControlDir = Path.Combine(StudioHotReload.Source,".openai");
    private static readonly string Installed = Path.Combine(ControlDir,"studio-installed.sha256");
    private static readonly string Receipt = Path.Combine(ControlDir,"studio-runtime.txt");
    private readonly Timer poll = new Timer { Interval = 900 };
    private readonly Label loading = new Label {
        Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleCenter, Text="正在啟動美工必備小工具…"
    };
    private Form active, staging;
    private Version version = Program.CurrentVersion;
    private int swaps;
    private bool checking, started;
    private string rejected, accepted;
    private Assembly candidate;
    private string candidateHash;
    private DateTime retry;
    private Size preferred;
    private UpdateService.Release release;
    private string download;
    private string updateState="idle", updateMessage="";
    private bool updating, pluginReady=true, updateHandoff, retryInstall;
    private long downloaded, downloadTotal;
    private string updateMode="";

    internal StudioShell()
    {
        Text = Program.DisplayName;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(370,410);
        ClientSize = new Size(1000,860);
        AutoScaleMode = AutoScaleMode.Dpi;
        using (var stream=Program.OpenResource("ui/app-icon.ico")) Icon=new Icon(stream);
        Controls.Add(loading);
        poll.Tick += async delegate { await CheckInstalled(); };
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == Program.ReopenMessage) {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }
        base.WndProc(ref message);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area=Screen.FromHandle(Handle).WorkingArea;
        using (var g=CreateGraphics())
            Bounds=Program.StartupBounds(area,Size-ClientSize,(int)g.DpiY);
        preferred=Size;
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        await Initialize();
    }

    internal async Task Initialize()
    {
        if (started) return;
        started=true;
        try {
            await Install(Host,null);
            if (!IsDisposed && active!=null && !StudioHotReload.Enabled) {
                ShellUpdate.NotifyReady(Host.Location);
                await Task.Run(()=>NativeUpdate.CleanRetired(Host.Location));
            }
        }
        catch (Exception error) {
            if (IsDisposed) return;
            // A verified update worker owns recovery for this exact launch.
            // Exit a failed new surface so it can restore the usable version.
            if (!StudioHotReload.Enabled && ShellUpdate.IsRestart(Host.Location)) {
                Close();
                return;
            }
            loading.Text="無法載入小工具。\n"+error.GetBaseException().Message;
            Report("startup-failed");
        }
        if (!IsDisposed && StudioHotReload.Enabled) poll.Start();
    }

    private string UpdateStatus()
    {
        return new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new {
            state=updateState, current=UpdateService.FormatVersion(version),
            latest=release==null ? "" : UpdateService.FormatVersion(release.Version), message=updateMessage,
            downloaded, total=downloadTotal,
            percent=downloadTotal>0 ? (int)Math.Min(100,downloaded*100/downloadTotal) : 0,
            mode=updateMode, retryInstall
        });
    }

    private void SetStatus(string state,string message)
    {
        updateState=state;
        updateMessage=message;
    }

    // The WebView can choose an operation only. The shell owns the release,
    // download path, expected hash and verified state across page replacements.
    private async Task<string> UpdateAsync(string action)
    {
        if (StudioHotReload.Enabled) {
            SetStatus("disabled","目前使用本機熱更新。請在攜帶版檢查更新。");
            return UpdateStatus();
        }
        if (updating || updateState=="pending" || action=="status" || IsDisposed) return UpdateStatus();
        updating=true;
        bool lockSurface=action=="download" || action=="install";
        if (lockSurface) SetUpdateSurfaceEnabled(false);
        try {
            if (action=="check") {
                SetStatus("checking","正在檢查最新版本…");
                NativeUpdate.TryDelete(download);
                download=null;
                release=null;
                downloaded=downloadTotal=0;
                updateMode="";
                retryInstall=false;
                release=await UpdateService.CheckAsync(version);
                if (release==null) SetStatus("current","目前已是最新版本。");
                else if (!release.CanInstall) SetStatus("error","新版本尚未提供可驗證的更新檔。請稍後再試。");
                else SetStatus("available","發現新版本，可下載更新檔。");
            } else if (action=="download" && updateState=="available" && release!=null) {
                SetStatus("downloading","正在下載更新檔…");
                downloaded=0;
                downloadTotal=release.Size;
                download=NativeUpdate.StagePath(Host.Location);
                var progress=new Progress<UpdateService.DownloadProgress>(value=>{
                    if (IsDisposed || (updateState!="downloading" && updateState!="verifying")) return;
                    downloaded=Math.Max(downloaded,Math.Min(value.Received,release.Size));
                    downloadTotal=release.Size;
                    if (value.Verifying) SetStatus("verifying","正在驗證更新檔…");
                });
                await UpdateService.DownloadAsync(release,download,progress);
                downloaded=downloadTotal=release.Size;
                SetStatus("verifying","正在驗證更新檔…");
                bool compatible=await Task.Run(()=>NativeUpdate.Verify(Host.Location,download,release)!=null);
                updateMode=compatible ? "hot" : "restart";
                SetStatus("verified",compatible ? "驗證完成，準備在原視窗套用更新。"
                    : "驗證完成，準備重新啟動並完成更新。");
            } else if (action=="install" && (updateState=="verified" || (updateState=="error" && retryInstall)) && download!=null && release!=null) {
                retryInstall=false;
                SetStatus("installing","正在套用更新…");
                if (updateMode=="restart") {
                    SetStatus("restarting","正在準備重新啟動，更新視窗會持續顯示進度…");
                    await ShellUpdate.StartAsync(Host.Location,download,release);
                    download=null;
                    updateHandoff=true;
                    BeginInvoke(new Action(Close));
                    return UpdateStatus();
                }
                bool live=await NativeUpdate.ApplyAsync(Host.Location,download,release,async (module,hash)=>{
                    if (IsDisposed || Disposing) throw new OperationCanceledException();
                    await Install(module,hash);
                    if (accepted!=hash) throw new InvalidOperationException();
                });
                download=null;
                if (!live) throw new InvalidOperationException("更新執行環境已變動。");
                else SetStatus("active",pluginReady ? "已在原視窗套用新版。"
                    : "小工具已更新。請在留言抽獎重新開啟擴充功能資料夾，完成插件更新。");
            }
        } catch (Exception error) {
            bool keep=updateMode=="restart" && updateState=="restarting" && download!=null && File.Exists(download);
            retryInstall=keep;
            if (!keep) {
                NativeUpdate.TryDelete(download);
                download=null;
            }
            if (updateState=="checking") SetStatus("error",error is IOException ? error.Message :
                "無法檢查更新。請確認網路連線後再試。");
            else if (updateState=="downloading" || updateState=="verifying") SetStatus("error","下載或驗證失敗。請確認網路與小工具資料夾寫入權限，再重新檢查。");
            else if (keep) SetStatus("error","無法啟動更新視窗。目前版本仍可使用，請確認資料夾寫入權限後重試更新。");
            else SetStatus("error","無法套用更新。請先使用目前版本，稍後再重新檢查。");
        } finally {
            updating=false;
            if (lockSurface && !updateHandoff) SetUpdateSurfaceEnabled(true);
        }
        return UpdateStatus();
    }

    private void SetUpdateSurfaceEnabled(bool enabled)
    {
        if (IsDisposed || active==null || active.IsDisposed) return;
        var surface=InvokeTool(active,"ExistingView") as Control;
        if (surface!=null && !surface.IsDisposed) surface.Enabled=enabled;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (updating && !updateHandoff && e.CloseReason==CloseReason.UserClosing) {
            e.Cancel=true;
            return;
        }
        base.OnFormClosing(e);
    }

    private static object InvokeTool(Form form, string method, params object[] args)
    {
        return form.GetType().GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic).Invoke(form,args);
    }

    private static string ReadMarker(string path)
    {
        var file=new FileInfo(path);
        if (!file.Exists || file.Length<1 || file.Length>256 ||
            (file.Attributes & FileAttributes.ReparsePoint)!=0) return "";
        return File.ReadAllText(path,Encoding.ASCII).Trim();
    }

    private static string Hex(byte[] hash) { return BitConverter.ToString(hash).Replace("-",""); }

    // The receipt describes a resource inside the fixed, just-published EXE.
    // Read and verify both byte ranges under one read-only handle. No external
    // path, process argument, URL or message from the UI can select an assembly.
    private static byte[] ReadModule(string hash,string receipt,Version expected)
    {
        var parts=receipt.Split(':');
        int offset,length;
        if (parts.Length!=4 || parts[0]!=hash || !Regex.IsMatch(parts[3],@"\A[A-F0-9]{64}\z") ||
            !Int32.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out offset) ||
            !Int32.TryParse(parts[2],NumberStyles.None,CultureInfo.InvariantCulture,out length) ||
            offset<4 || length<1024 || length>8*1024*1024) throw new InvalidDataException();
        string path=StudioHotReload.Executable;
        if ((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException();
        using (var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        using (var sha=SHA256.Create())
        using (var reader=new BinaryReader(file)) {
            var info=FileVersionInfo.GetVersionInfo(path);
            if (info.ProductName!=Program.UpdateProductName || info.CompanyName!="yue" ||
                AssemblyName.GetAssemblyName(path).Version!=expected || (long)offset+length>file.Length ||
                Hex(sha.ComputeHash(file))!=hash) throw new InvalidDataException();
            file.Position=offset-4;
            if (reader.ReadInt32()!=length) throw new InvalidDataException();
            byte[] bytes=reader.ReadBytes(length);
            if (bytes.Length!=length || Hex(sha.ComputeHash(bytes))!=parts[3]) throw new InvalidDataException();
            return bytes;
        }
    }

    internal async Task CheckInstalled()
    {
        if (!StudioHotReload.Enabled || checking || IsDisposed || Disposing) return;
        checking=true;
        string stamp="";
        try {
            string hash=ReadMarker(Installed);
            if (hash==accepted || !Regex.IsMatch(hash,@"\A[A-F0-9]{64}\z")) return;
            string receipt=ReadMarker(Receipt);
            stamp=hash+":"+receipt;
            if (stamp==rejected && DateTime.UtcNow<retry) return;
            // GetFileVersionInfo may return the mapped process image even after
            // File.Replace. Read the assembly manifest of the current file on disk.
            var next=AssemblyName.GetAssemblyName(StudioHotReload.Executable).Version;
            if (next<=version) return;
            Report("verifying");
            byte[] bytes=await Task.Run(()=>ReadModule(hash,receipt,next));
            if (IsDisposed || ReadMarker(Installed)!=hash) return;
            // .NET Framework retains loaded assemblies until process exit.
            // Retrying the same verified candidate must not load it twice.
            if (candidateHash!=hash) {
                candidate=Assembly.Load(bytes);
                candidateHash=hash;
            }
            var module=candidate;
            if (module.GetName().Name!="Studio.Runtime" || module.GetName().Version!=next)
                throw new InvalidDataException();
            await Install(module,hash);
            rejected=null;
        }
        catch (Exception error) {
            rejected=stamp;
            retry=DateTime.UtcNow.AddSeconds(30);
            var cause=error.GetBaseException();
            Report("rejected-"+cause.GetType().Name+"-"+cause.HResult.ToString("X"));
        }
        finally { checking=false; }
    }

    private async Task Install(Assembly module,string hash)
    {
        var create=module.GetType("StudioModule",true).GetMethod("Create",BindingFlags.Static|BindingFlags.NonPublic);
        Form next=(Form)create.Invoke(null,new object[]{Host,Program.AppData});
        staging=next;
        try {
            if (next.TopLevel) throw new InvalidDataException();
            var request=next.GetType().GetField("UpdateRequest",BindingFlags.Instance|BindingFlags.NonPublic);
            if (request!=null) request.SetValue(next,new Func<string,Task<string>>(UpdateAsync));
            Controls.Add(next);
            next.SendToBack();
            next.Show();
            object view=active==null ? null : InvokeTool(active,"ExistingView");
            var task=(Task<bool>)InvokeTool(next,"InitializeSurface",view);
            if (await Task.WhenAny(task,Task.Delay(20000))!=task || !await task)
                throw new InvalidOperationException("新版介面未就緒");
            if (IsDisposed || Disposing) return;
            Form previous=active;
            string tabs=null;
            if (previous!=null) {
                try {
                    var capture=(Task<string>)InvokeTool(previous,"CaptureTabs");
                    if (await Task.WhenAny(capture,Task.Delay(500))==capture) tabs=await capture;
                } catch { /* A busy or unavailable page must not block activation. */ }
            }
            if (IsDisposed || Disposing || (StudioHotReload.Enabled && hash!=null && ReadMarker(Installed)!=hash)) return;
            var bounds=module.GetType("Program",true).GetMethod("StartupBounds",BindingFlags.NonPublic|BindingFlags.Static);
            var area=Screen.FromHandle(Handle).WorkingArea;
            Rectangle target;
            using (var g=CreateGraphics())
                target=(Rectangle)bounds.Invoke(null,new object[]{area,Size-ClientSize,(int)g.DpiY});
            if (target.Width<1 || target.Height<1 || !area.Contains(target) ||
                next.GetType().GetMethod("ActivateSurface",BindingFlags.Instance|BindingFlags.NonPublic)==null)
                throw new InvalidDataException();
            // Switch event ownership on the STA. Keep the old controller available
            // until the new module has served its own page and the UI confirms it.
            Exception failed=null;
            try {
                if (previous!=null) {
                    InvokeTool(previous,"PauseSurface");
                    var load=(Task<bool>)InvokeTool(next,"LoadUpdatedPage");
                    if (await Task.WhenAny(load,Task.Delay(15000))!=load || !await load)
                        throw new InvalidOperationException("新版頁面未完成初始化");
                }
                if (IsDisposed) return;
                ((Control)InvokeTool(next,"ExistingView")).BringToFront();
                await (Task)InvokeTool(next,"ActivateSurface",tabs);
            } catch (Exception error) { failed=error; }
            if (failed!=null) {
                if (previous!=null && !IsDisposed) {
                    next.Dispose();
                    staging=null;
                    try { await (Task)InvokeTool(previous,"ResumeSurface"); }
                    catch { Report("recovery-failed"); }
                }
                throw new InvalidOperationException("無法啟用新版介面",failed);
            }
            if (IsDisposed) return;
            active=next;
            staging=null;
            if (previous!=null) {
                swaps++;
                try { previous.Dispose(); } catch { }
            }
            loading.Visible=false;
            if (previous!=null && preferred!=target.Size && WindowState==FormWindowState.Normal)
                Bounds=target;
            preferred=target.Size;
            version=module.GetName().Version;
            accepted=hash;
            Text=next.Text;
            if (previous!=null && request!=null) {
                try { pluginReady=await (Task<bool>)InvokeTool(next,"PreparePlugin"); }
                catch { pluginReady=false; }
            }
            Report("active");
        }
        finally {
            if (staging==next) {
                staging=null;
                next.Dispose();
            }
        }
    }

    private void Report(string state)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try {
            string dir=Path.Combine(Program.AppData,"HotReload");
            Directory.CreateDirectory(dir);
            int pid=Process.GetCurrentProcess().Id;
            string path=Path.Combine(dir,"runtime-"+pid+".json");
            string temp=path+".tmp";
            var text=new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new {
                updatedAt=DateTime.UtcNow.ToString("o"), pid, hwnd=Handle.ToInt64(),
                shell=Program.CurrentVersion.ToString(), version=version.ToString(),
                state, swaps, hash=accepted ?? ""
            });
            File.WriteAllText(temp,text,new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
        } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) {
            poll.Dispose();
            NativeUpdate.TryDelete(download);
            if (staging!=null) staging.Dispose();
            if (active!=null) active.Dispose();
        }
        base.Dispose(disposing);
    }
}
