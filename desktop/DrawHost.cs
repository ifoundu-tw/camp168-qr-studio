using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

internal sealed partial class StudioForm
{
    private const string DrawOrigin = "https://draw.camp168-qr.local";
    private readonly DrawConnection draw = new DrawConnection();
    private void CloseDraw() { draw.Dispose(); }

    // The isolated child frame never receives the desktop file-operation bridge.
    // Only the named resources and JSON actions below exist on this virtual host.
    private async void HandleDrawRequest(CoreWebView2Environment env,
        CoreWebView2WebResourceRequestedEventArgs args, Uri url)
    {
        var hold = args.GetDeferral();
        const string common = "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer";
        try
        {
            var request = args.Request;
            var path = url.AbsolutePath;
            if (request.Method == "POST" && DrawHotReload.Enabled && path == "/_draw-restart" &&
                request.Headers.Contains("Origin") && request.Headers.GetHeader("Origin")==DrawOrigin &&
                request.Headers.Contains("X-Draw-Backend"))
            {
                string expected=request.Headers.GetHeader("X-Draw-Backend");
                bool ok=await Task.Run(()=>draw.RefreshDevelopmentHost(expected));
                args.Response=env.CreateWebResourceResponse(StudioHotReload.Text(ok ? "{\"ok\":true}" : "{\"ok\":false}"),
                    ok ? 200 : 409,ok ? "OK" : "Conflict","Content-Type: application/json; charset=utf-8\r\n"+common);
                return;
            }
            if (request.Method == "GET" && DrawHotReload.Enabled && path == "/_draw-revision.json")
            {
                if (request.Headers.Contains("X-Draw-View")) {
                    string counts = request.Headers.GetHeader("X-Draw-View");
                    if (counts.Length <= 11) await Task.Run(() => DrawHotReload.RecordView(counts));
                }
                args.Response = env.CreateWebResourceResponse(DrawHotReload.Revision(),200,"OK",
                    "Content-Type: application/json; charset=utf-8\r\n" + common);
                return;
            }
            if (request.Method == "GET" && (path == "/" || path == "/app.js" || path == "/draw.css" ||
                (path == "/hot.js" && DrawHotReload.Enabled)))
            {
                var asset = path == "/" ? "index.html" : path.Substring(1);
                var headers = "Content-Type: " + ContentType(asset) + "\r\n" + common +
                    "\r\nContent-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                    "connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors https://camp168-qr.local";
                var resource = DrawHotReload.Enabled ? DrawHotReload.Open(asset) : Program.OpenResource("draw." + asset);
                args.Response = env.CreateWebResourceResponse(resource,200,"OK",headers);
                return;
            }
            var headersIn = request.Headers;
            if (request.Method != "POST" || !IsDrawPath(path) ||
                (headersIn.Contains("Origin") && headersIn.GetHeader("Origin") != DrawOrigin) ||
                !headersIn.Contains("Content-Type") || !headersIn.GetHeader("Content-Type").StartsWith("application/json",StringComparison.OrdinalIgnoreCase))
            {
                args.Response = env.CreateWebResourceResponse(null,403,"Forbidden",common);
                return;
            }
            var auth = headersIn.Contains("Authorization") ? headersIn.GetHeader("Authorization") : "";
            var token = auth.StartsWith("Bearer ",StringComparison.Ordinal) ? auth.Substring(7) : "";
            if (token.Length > 4096 || (token.Length == 0 && (!headersIn.Contains("X-Draw-Meta") || headersIn.GetHeader("X-Draw-Meta") != "1")))
            {
                args.Response = env.CreateWebResourceResponse(null,403,"Forbidden",common);
                return;
            }
            string payload;
            using (var input = new StreamReader(request.Content,Encoding.UTF8))
            {
                var buffer = new char[8193];
                int n = input.ReadBlock(buffer,0,buffer.Length);
                if (n == buffer.Length) throw new InvalidDataException();
                payload = new string(buffer,0,n);
            }
            if (path.StartsWith("/chrome/",StringComparison.Ordinal) &&
                (!headersIn.Contains("Origin") || headersIn.GetHeader("Origin") != DrawOrigin || token.Length != 0))
            {
                args.Response = env.CreateWebResourceResponse(null,403,"Forbidden",common);
                return;
            }
            if (path == "/chrome/folder" || path == "/chrome/setup")
            {
                var folder = await Task.Run(() => DrawConnection.ExtensionFolder());
                bool copied=false, opened=false;
                if (path == "/chrome/setup")
                {
                    // User explicitly asked to copy this path and open the manager.
                    try { System.Windows.Forms.Clipboard.SetText(folder); copied=true; }
                    catch (System.Runtime.InteropServices.ExternalException) { }
                    opened=OpenChromeManager();
                }
                if (path == "/chrome/folder" || !copied) {
                    using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { }
                }
                args.Response = env.CreateWebResourceResponse(StudioHotReload.Text(json.Serialize(new {ok=true,copied,opened})),200,"OK",
                    "Content-Type: application/json; charset=utf-8\r\n" + common);
                return;
            }
            var command = json.Serialize(new { path, token, body = json.DeserializeObject(payload) });
            var result = await draw.RequestAsync(command);
            var status = Int32.Parse(result.Substring(0,3));
            if (!IsDisposed)
                args.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(result.Substring(4))),
                    status,status == 200 ? "OK" : "Request failed","Content-Type: application/json; charset=utf-8\r\n" + common);
        }
        catch
        {
            if (!IsDisposed)
                args.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(
                    "{\"error\":\"無法啟動本機抽獎服務，請重試或重新開啟小工具。\"}")),503,"Unavailable",
                    "Content-Type: application/json; charset=utf-8\r\n" + common);
        }
        finally { hold.Complete(); }
    }

    private static bool OpenChromeManager()
    {
        foreach (var root in new[]{Environment.SpecialFolder.ProgramFiles,Environment.SpecialFolder.ProgramFilesX86,
                                  Environment.SpecialFolder.LocalApplicationData}) {
            try {
                string home=Environment.GetFolderPath(root);
                if (String.IsNullOrEmpty(home)) continue;
                string file=Path.Combine(home,"Google","Chrome","Application","chrome.exe");
                if (!File.Exists(file) || (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0 ||
                    FileVersionInfo.GetVersionInfo(file).ProductName!="Google Chrome") continue;
                using (Process.Start(new ProcessStartInfo(file,"chrome://extensions/") {UseShellExecute=false})) { }
                return true;
            } catch (System.ComponentModel.Win32Exception) { }
              catch (IOException) { }
              catch (UnauthorizedAccessException) { }
        }
        return false;
    }

    private static bool IsDrawPath(string path)
    {
        switch (path)
        {
            case "/chrome/start": case "/chrome/poll": case "/chrome/close": case "/chrome/folder": case "/chrome/setup":
            case "/api/meta": case "/meta-login/state": case "/meta-login/save":
            case "/meta-login/clear": case "/meta-login/begin": case "/meta-login/cancel": return true;
            default: return false;
        }
    }
}

// The helper listens on loopback only while the user is receiving a Chrome post.
internal sealed class DrawConnection : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    private readonly SemaphoreSlim gate = new SemaphoreSlim(1,1);
    private readonly object sync = new object();
    private Process process;
    private StreamWriter requests;
    private bool closed;

    private static string Hash(Stream input)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(input)).Replace("-","");
    }

    internal static bool PrepareChromeSetup()
    {
        // Failure is nonfatal for all four tools. The setup button will retry.
        try { ExtensionFolder(); return true; }
        catch (IOException) { return false; }
        catch (InvalidDataException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static string ExtensionFolder()
    {
        // Keep the browser package separate from the Node process and its modules.
        string last = null;
        foreach (var name in new[]{"manifest.json","reader.js","popup.html","popup.css","popup.js","background.js"})
            last = PrepareAsset(name,false,true);
        return Path.GetDirectoryName(last);
    }

    private static string PrepareAsset(string name, bool compressed, bool extension=false)
    {
        string digest;
        using (var reader = new StreamReader(Program.OpenResource("draw.hash." + name)))
            digest = reader.ReadToEnd().Trim();
        var folder = Path.Combine(Program.AppData,"Draw",compressed ? digest : DrawBuild.Bundle);
        if (extension) folder = Path.Combine(folder,"Chrome");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder,name);
        if (!File.Exists(target))
        {
            string temp = Path.Combine(folder,Guid.NewGuid().ToString("N") + ".tmp");
            try {
                using (var source = Program.OpenResource("draw." + name))
                using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    if (compressed) {
                        using (var zip = new GZipStream(source,CompressionMode.Decompress)) zip.CopyTo(output);
                    } else source.CopyTo(output);
                }
                try { File.Move(temp,target); }
                catch (IOException) { if (!File.Exists(target)) throw; }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        using (var input = File.OpenRead(target))
            if (!String.Equals(Hash(input),digest,StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        return target;
    }

    private void Start()
    {
        var node = PrepareAsset("node.exe",true);
        string host;
        if (StudioHotReload.Enabled) {
            StudioHotReload.BackendStamp();
            host = Path.Combine(StudioHotReload.Modules,"host.mjs");
        } else {
            host = PrepareAsset("host.mjs",false);
            foreach (var module in new[]{"bridge.mjs","worker.mjs","meta-login.mjs","diagnostics.mjs","receiver.mjs"}) PrepareAsset(module,false);
        }
        var info = new ProcessStartInfo(node, "--no-warnings \"" + host + "\"") {
            WorkingDirectory = Path.GetDirectoryName(host), UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Utf8,
            RedirectStandardError = true
        };
        foreach (var key in new[]{"NODE_OPTIONS","NODE_PATH","NODE_DEBUG","NODE_DEBUG_NATIVE","NODE_TLS_REJECT_UNAUTHORIZED","SSLKEYLOGFILE","NODE_V8_COVERAGE"})
            info.EnvironmentVariables.Remove(key);
        info.EnvironmentVariables["CAMP168_DRAW_VERSION"] = UpdateService.FormatVersion(Program.CurrentVersion);
        lock (sync) {
            if (closed) throw new ObjectDisposedException("Draw");
            process = Process.Start(info);
            process.BeginErrorReadLine();
            requests = new StreamWriter(process.StandardInput.BaseStream,Utf8) { AutoFlush = true };
        }
    }

    internal bool RefreshDevelopmentHost(string expected)
    {
        if (!StudioHotReload.Enabled || !gate.Wait(0)) return false;
        try {
            if (closed || expected!=StudioHotReload.BackendStamp()) return false;
            Stop();
            Start();
            return true;
        }
        finally { gate.Release(); }
    }

    public async Task<string> RequestAsync(string command)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (closed) throw new ObjectDisposedException("Draw");
            if (process == null || process.HasExited) {
                Stop();
                await Task.Run((Action)Start).ConfigureAwait(false);
            }
            await requests.WriteLineAsync(command).ConfigureAwait(false);
            var response = process.StandardOutput.ReadLineAsync();
            using (var timeout = new CancellationTokenSource()) {
                if (await Task.WhenAny(response,Task.Delay(115000,timeout.Token)).ConfigureAwait(false) != response)
                    throw new TimeoutException();
                timeout.Cancel();
            }
            string result = await response.ConfigureAwait(false);
            if (result == null || result.Length < 6 || result[3] != ' ') throw new IOException();
            return result;
        }
        catch { Stop(); throw; }
        finally { gate.Release(); }
    }
    private void Stop()
    {
        lock (sync) {
            if (process == null) return;
            try { requests.Dispose(); } catch {}
            try { if (!process.HasExited && !process.WaitForExit(350)) process.Kill(); } catch {}
            process.Dispose();
            process = null;
            requests = null;
        }
    }
    public void Dispose() { lock(sync) closed = true; Stop(); }
}
