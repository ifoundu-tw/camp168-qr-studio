using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

// A local developer must opt in explicitly, either by switch or by pinning the
// exact installed executable in the current user's private application data.
internal static class StudioHotReload
{
    // Do not allow beforefieldinit to evaluate the pinned path until the
    // module factory has supplied this process's host assembly and profile.
    static StudioHotReload() { }
    internal static readonly string Executable = Program.Host.Location;
    internal static readonly string Source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"開發原始碼","camp168-qr-studio");
    internal static readonly string Modules = Path.Combine(Source,"desktop","draw");
    private static readonly string Dist = Path.Combine(Source,"dist");
    private static readonly string Ready = Path.Combine(Source,".openai","studio-installed.sha256");
    private static readonly string Settings = Path.Combine(Program.AppData,"HotReload");
    private static readonly string[] Files = DrawBuild.UiFiles;
    private static readonly string[] Backend = {"host.mjs","meta-login.mjs","bridge.mjs","worker.mjs","diagnostics.mjs","receiver.mjs","private-store.mjs","private-tasks.mjs","private-graph.mjs"};
    internal static readonly bool Enabled = IsEnabled();
    internal static readonly string[] Tabs = {"codes","images","draw","private","desktop","lst"};
    private static readonly string[] Args = Environment.GetCommandLineArgs();
    private static readonly string[] TabFlags = {"--codes","--images","--draw","--private","--desktop","--lst"};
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
                new[]{"index.html","app.js","draw.css","hot.js","private.html","private.js","private.css","private-hot.js"}.All(f => Present(Path.Combine(Modules,"public"),f));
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
            return Embedded(path);
        string name = path.Substring(1);
        try {
            if (!Present(Dist,name)) throw new IOException();
            byte[] bytes = File.ReadAllBytes(Path.Combine(Dist,name));
            if (name!="index.html") return new MemoryStream(bytes);
            string html=Encoding.UTF8.GetString(bytes);
            string tag="<script src=\"/studio-hot.js\" data-script=\""+ScriptStamp()+"\" data-css=\""+CssStamp()+"\"></script>";
            return Text(html.Replace("<head>","<head>"+tag));
        } catch (IOException) { return Embedded(path); }
        catch (UnauthorizedAccessException) { return Embedded(path); }
    }

    // Portable pages use the same surface handshake. Omitting both developer
    // stamps keeps source polling and the HR badge out of the portable UI.
    private static Stream Embedded(string path)
    {
        var resource = Program.OpenResource("ui"+path);
        if (path != "/index.html" || resource == null) return resource;
        using (var reader = new StreamReader(resource, Encoding.UTF8))
            return Text(reader.ReadToEnd().Replace("<head>", "<head><script src=\"/studio-hot.js\"></script>"));
    }

    private static string Pending()
    {
        if (!Enabled || !File.Exists(Ready) || new FileInfo(Ready).Length > 100) return "";
        string value=File.ReadAllText(Ready).Trim();
        if (!Regex.IsMatch(value,@"\A[A-F0-9]{64}\z")) return "";
        // The native version resource may still refer to the running process's
        // original image. The shell verifies the receipt and module separately.
        var version=AssemblyName.GetAssemblyName(Executable).Version;
        return version>Program.CurrentVersion ? value : "";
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
        var files=Directory.GetFiles(folder,"*.cs",SearchOption.AllDirectories).Select(s=>s.Substring(folder.Length+1)).OrderBy(f=>f)
            .Concat(Directory.GetFiles(Path.Combine(folder,"LstAssets")).Select(s=>s.Substring(folder.Length+1)).OrderBy(f=>f))
            .Concat(Directory.GetFiles(Path.Combine(folder,"NativeCoreAssets")).Select(s=>s.Substring(folder.Length+1)).OrderBy(f=>f))
            .Concat(new[]{"build.ps1","app.manifest","NativeCoreSource/build-host.ps1","NativeCoreSource/shell-smoke.manifest"}).ToArray();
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
                    var info=new ProcessStartInfo(paths[0],"-NoProfile -NonInteractive -File \""+script+"\" -WebView2Package \""+sdk+"\" -NodePath \""+paths[1]+"\"") {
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
        if (ready && Program.Active) {
            try { CheckBuild(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        if (Program.Active) Status(script,css,activeScript==script && activeCss==css && native.Length==0,ready);
        return Text("{\"script\":\""+script+"\",\"css\":\""+css+"\",\"native\":\""+native+"\"}");
    }

    internal static string InitialTab()
    {
        if (Args.Contains("--draw-dev")) return "draw";
        for (int i=0; i<TabFlags.Length; i++) if (Args.Contains(TabFlags[i])) return Tabs[i];
        return "";
    }

}

internal sealed partial class StudioForm
{
    private async void HandleStudioHot(CoreWebView2Environment env,CoreWebView2WebResourceRequestedEventArgs args,string path)
    {
        var hold=args.GetDeferral();
        const string headers="Content-Type: application/json; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff";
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
            args.Response=env.CreateWebResourceResponse(StudioHotReload.Text("{}"),405,"Method Not Allowed",headers);
        } catch {
            if (!IsDisposed) args.Response=env.CreateWebResourceResponse(StudioHotReload.Text("{\"ok\":false}"),503,"Unavailable",headers);
        }
        finally {
            try { hold.Complete(); }
            catch (InvalidOperationException) { }
            catch (System.Runtime.InteropServices.COMException) { }
        }
    }
}
