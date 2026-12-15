using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

// A local developer must opt in explicitly, either by switch or by pinning the
// exact installed executable in the current user's private application data.
internal static class StudioHotReload
{
    internal static readonly string Executable = Assembly.GetExecutingAssembly().Location;
    internal static readonly string Source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"開發原始碼","camp168-qr-studio");
    internal static readonly string Modules = Path.Combine(Source,"desktop","draw");
    private static readonly string Dist = Path.Combine(Source,"dist");
    private static readonly string Ready = Path.Combine(Source,".openai","studio-ready.sha256");
    private static readonly string Settings = Path.Combine(Program.AppData,"HotReload");
    private static readonly string[] Files = Assembly.GetExecutingAssembly().GetManifestResourceNames()
        .Where(s => s.StartsWith("ui/",StringComparison.Ordinal) && !s.EndsWith(".txt",StringComparison.Ordinal))
        .Select(s => s.Substring(3)).ToArray();
    private static readonly string[] Backend = {"host.mjs","meta-login.mjs","bridge.mjs","worker.mjs","diagnostics.mjs","receiver.mjs"};
    internal static readonly bool Enabled = IsEnabled();
    internal static readonly string[] Tabs = {"codes","images","rename","draw"};
    private static readonly string[] Args = Environment.GetCommandLineArgs();
    private static readonly string[] TabFlags = {"--codes","--images","--rename","--draw"};
    private static readonly object sync = new object();
    private static string nativeStamp, observing, buildState="idle", lastStatus;
    private static DateTime updated;

    private static bool IsEnabled()
    {
        try {
            string[] args = Environment.GetCommandLineArgs();
            if (args.Contains("--embedded") || Executable.Length==0 || Executable.StartsWith(@"\\",StringComparison.Ordinal)) return false;
            if (!args.Contains("--hot-reload") && !args.Contains("--draw-dev")) {
                string pinned = Path.Combine(Program.AppData,"HotReload","studio.path");
                if (!File.Exists(pinned) || new FileInfo(pinned).Length > 4096 ||
                    !String.Equals(File.ReadAllText(pinned).Trim(),Executable,StringComparison.OrdinalIgnoreCase)) return false;
            }
            return Files.Contains("studio-hot.js") && Files.All(f => Present(Dist,f)) &&
                Backend.All(f => Present(Modules,f)) &&
                new[]{"index.html","app.js","draw.css","hot.js"}.All(f => Present(Path.Combine(Modules,"public"),f));
        } catch { return false; }
    }

    private static bool Present(string root,string file)
    {
        var info = new FileInfo(Path.Combine(root,file));
        return info.Exists && info.Length>0 && (info.Attributes & FileAttributes.ReparsePoint)==0;
    }

    // All paths come from the embedded manifest. No directory URL is exposed.
    private static string Stamp(string root,string[] files)
    {
        var stamps = new StringBuilder();
        foreach (string file in files) {
            var info = new FileInfo(Path.Combine(root,file));
            if (!info.Exists || info.Length==0 || (info.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException();
            stamps.Append(info.LastWriteTimeUtc.Ticks).Append('/').Append(info.Length).Append(',');
        }
        using (var hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(stamps.ToString()))).Replace("-","");
    }
    internal static string BackendStamp() { return Enabled ? Stamp(Modules,Backend) : ""; }
    private static string ScriptStamp() { return Stamp(Dist,Files.Where(f => !f.EndsWith(".css")).ToArray()); }
    private static string CssStamp() { return Stamp(Dist,Files.Where(f => f.EndsWith(".css")).ToArray()); }
    internal static MemoryStream Text(string content) { return new MemoryStream(Encoding.UTF8.GetBytes(content)); }

    internal static Stream Open(string path)
    {
        if (!Enabled || !path.StartsWith("/",StringComparison.Ordinal) || !Files.Contains(path.Substring(1)))
            return Program.OpenResource("ui"+path);
        string name = path.Substring(1);
        try {
            if (!Present(Dist,name)) throw new IOException();
            byte[] bytes = File.ReadAllBytes(Path.Combine(Dist,name));
            if (name!="index.html") return new MemoryStream(bytes);
            string html=Encoding.UTF8.GetString(bytes);
            string tag="<script src=\"/studio-hot.js\" data-script=\""+ScriptStamp()+"\" data-css=\""+CssStamp()+"\"></script>";
            return Text(html.Replace("<head>","<head>"+tag));
        } catch (IOException) { return Program.OpenResource("ui"+path); }
        catch (UnauthorizedAccessException) { return Program.OpenResource("ui"+path); }
    }

    private static string Pending()
    {
        if (!Enabled || !File.Exists(Ready) || new FileInfo(Ready).Length > 100) return "";
        string value=File.ReadAllText(Ready).Trim();
        if (!Regex.IsMatch(value,@"\A[A-F0-9]{64}\z")) return "";
        var info=FileVersionInfo.GetVersionInfo(Executable);
        var version=new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart,info.FilePrivatePart);
        return info.ProductName==Program.UpdateProductName && version>Program.CurrentVersion ? value : "";
    }

    // A local developer can pin the SDK, PowerShell and Node installation.
    // Nothing is started on login and the deployed EXE never builds itself
    // on a machine without this explicit, per-user local configuration.
    private static void CheckBuild()
    {
        string config=Path.Combine(Settings,"build.paths");
        if (!File.Exists(config) || !File.Exists(Path.Combine(Settings,"studio.path")) ||
            !String.Equals(Executable,File.ReadAllText(Path.Combine(Settings,"studio.path")).Trim(),StringComparison.OrdinalIgnoreCase)) return;
        var folder=Path.Combine(Source,"desktop");
        var files=Directory.GetFiles(folder,"*.cs").Select(s=>Path.GetFileName(s)).OrderBy(f=>f).Concat(new[]{"build.ps1"}).ToArray();
        string stamp=Stamp(folder,files);
        lock(sync) {
            if (nativeStamp==null) nativeStamp=stamp;
            if (observing!=stamp) { observing=stamp; return; }
            if (nativeStamp==stamp || buildState=="building") return;
            nativeStamp=stamp;
            buildState="building";
        }
        Task.Run(delegate {
            bool success=false;
            try {
                string[] paths=File.ReadAllLines(config);
                if (paths.Length!=3 || !String.Equals(Path.GetFileName(paths[0]),"pwsh.exe",StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(Path.GetFileName(paths[1]),"node.exe",StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(paths[0]) || !File.Exists(paths[1])) return;
                string sdk=Path.Combine(Settings,"WebView2.nupkg");
                using (var file=File.OpenRead(sdk))
                using (var sha=SHA256.Create()) {
                    if (BitConverter.ToString(sha.ComputeHash(file)).Replace("-","")!=paths[2]) return;
                    string script=Path.Combine(folder,"publish-local.ps1");
                    var info=new ProcessStartInfo(paths[0],"-NoProfile -NonInteractive -File \""+script+"\" -WebView2Package \""+sdk+"\"") {
                        UseShellExecute=false,WorkingDirectory=folder,CreateNoWindow=true
                    };
                    info.EnvironmentVariables["PATH"]=Path.GetDirectoryName(paths[1])+";"+info.EnvironmentVariables["PATH"];
                    using (var build=Process.Start(info)) {
                        if (build!=null) { build.WaitForExit(); success=build.ExitCode==0; }
                    }
                }
            } catch { }
            finally { lock(sync) buildState=success ? "installed" : "failed"; }
        });
    }

    private static void Status(string script,string css,bool current,bool ready)
    {
        try {
            string status;
            lock(sync) {
                status=String.Format(CultureInfo.InvariantCulture,
                    "\"pid\":{0},\"version\":\"{1}\",\"ready\":{2},\"current\":{3},\"build\":\"{4}\",\"script\":\"{5}\",\"css\":\"{6}\"",
                    ProcessId,UpdateService.FormatVersion(Program.CurrentVersion),ready ? "true":"false",
                    current ? "true":"false",buildState,script,css);
                if (lastStatus==status && (DateTime.UtcNow-updated).TotalSeconds<30) return;
            }
            Directory.CreateDirectory(Settings);
            string path=Path.Combine(Settings,"status-"+ProcessId+".json");
            string temp=path+".tmp";
            File.WriteAllText(temp,"{\"updatedAt\":\""+DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture)+"\","+status+"}",new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
            lock(sync) { lastStatus=status; updated=DateTime.UtcNow; }
        } catch { }
    }
    private static readonly int ProcessId=System.Diagnostics.Process.GetCurrentProcess().Id;

    internal static Stream Revision(string activeScript,string activeCss,bool ready)
    {
        string script=ScriptStamp(), css=CssStamp(), native=Pending();
        if (native.Length==0 && ready) {
            try { CheckBuild(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Status(script,css,activeScript==script && activeCss==css && native.Length==0,ready);
        return Text("{\"script\":\""+script+"\",\"css\":\""+css+"\",\"native\":\""+native+"\"}");
    }

    internal static string InitialTab()
    {
        if (Args.Contains("--draw-dev")) return "draw";
        for (int i=0; i<TabFlags.Length; i++) if (Args.Contains(TabFlags[i])) return Tabs[i];
        return "";
    }

    private const string EventPrefix = @"Local\Camp168HotReload-";
    internal static void Acknowledge()
    {
        string flag=Args.FirstOrDefault(s => s.StartsWith("--hot-ack=",StringComparison.Ordinal));
        Guid id;
        if (!Enabled || flag==null || !Guid.TryParseExact(flag.Substring(10),"N",out id)) return;
        try { using (var ready=EventWaitHandle.OpenExisting(EventPrefix+id.ToString("N"))) ready.Set(); }
        catch (WaitHandleCannotBeOpenedException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static bool SwitchVersion(string expected,string tab)
    {
        if (!Enabled || String.IsNullOrEmpty(expected) || !Tabs.Contains(tab) || expected!=Pending()) return false;
        // Keep the verified file locked against replacement up to CreateProcess.
        string key=Guid.NewGuid().ToString("N");
        using (var ready=new EventWaitHandle(false,EventResetMode.ManualReset,EventPrefix+key)) {
            Process next;
            using (var file=File.OpenRead(Executable))
            using (var sha=SHA256.Create()) {
                if (BitConverter.ToString(sha.ComputeHash(file)).Replace("-","")!=expected) return false;
                next=Process.Start(new ProcessStartInfo(Executable,"--hot-reload --"+tab+" --hot-ack="+key) {
                    WorkingDirectory=Path.GetDirectoryName(Executable),UseShellExecute=false
                });
            }
            if (next==null) return false;
            using (next) return ready.WaitOne(12000) && !next.HasExited;
        }
    }
}

internal sealed partial class StudioForm
{
    private bool switchingStudio;
    private string attemptedVersion;
    private DateTime lastAttempt;
    private bool NativeBusy()
    {
        return converting || conversionUpload!=null || renaming || renameStaged.Count>0 ||
            momoCancellation!=null || splitCancellation!=null || !Enabled || UseWaitCursor;
    }

    private async void HandleStudioHot(CoreWebView2Environment env,CoreWebView2WebResourceRequestedEventArgs args,string path)
    {
        var hold=args.GetDeferral();
        const string headers="Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff";
        bool replaced=false;
        try {
            var request=args.Request;
            if (path=="/_studio-revision.json" && request.Method=="GET") {
                var h=request.Headers;
                string activeScript=h.Contains("X-Studio-Script") ? h.GetHeader("X-Studio-Script") : "";
                string activeCss=h.Contains("X-Studio-Css") ? h.GetHeader("X-Studio-Css") : "";
                bool ready=h.Contains("X-Studio-Ready") && h.GetHeader("X-Studio-Ready")=="1";
                var revision=await Task.Run<Stream>(()=>StudioHotReload.Revision(activeScript,activeCss,ready));
                args.Response=env.CreateWebResourceResponse(revision,200,"OK",headers);
                return;
            }
            if (path!="/_studio-activate" || request.Method!="POST" || !request.Headers.Contains("Origin") ||
                request.Headers.GetHeader("Origin")!=Origin.TrimEnd('/') ||
                !request.Headers.Contains("X-Studio-Update") || !request.Headers.Contains("X-Studio-Tab")) {
                args.Response=env.CreateWebResourceResponse(StudioHotReload.Text("{\"ok\":false}"),403,"Forbidden",headers);
                return;
            }
            string hash=request.Headers.GetHeader("X-Studio-Update");
            string tab=request.Headers.GetHeader("X-Studio-Tab");
            if (!switchingStudio && !NativeBusy() && StudioHotReload.Tabs.Contains(tab) &&
                (hash!=attemptedVersion || (DateTime.UtcNow-lastAttempt).TotalSeconds>60)) {
                switchingStudio=true;
                attemptedVersion=hash;
                lastAttempt=DateTime.UtcNow;
                view.Enabled=false;
                try { replaced=await Task.Run(()=>StudioHotReload.SwitchVersion(hash,tab)); }
                finally {
                    if (!replaced && !IsDisposed) view.Enabled=true;
                    switchingStudio=false;
                }
            }
            args.Response=env.CreateWebResourceResponse(StudioHotReload.Text(replaced ? "{\"ok\":true}" : "{\"ok\":false}"),
                replaced ? 200 : 409,replaced ? "OK" : "Conflict",headers);
        } catch {
            if (!IsDisposed) args.Response=env.CreateWebResourceResponse(StudioHotReload.Text("{\"ok\":false}"),503,"Unavailable",headers);
        }
        finally { hold.Complete(); }
        if (replaced && !IsDisposed) Close();
    }
}
