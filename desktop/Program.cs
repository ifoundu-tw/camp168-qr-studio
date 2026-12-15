using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

[assembly: AssemblyTitle(Program.DisplayName)]
[assembly: AssemblyProduct(Program.UpdateProductName)]
[assembly: AssemblyCompany("yue")]
[assembly: AssemblyCopyright("by yue")]
// build.ps1 generates the Taiwan calendar date and daily revision.

internal static class Program
{
    internal const string DisplayName = "美工必備小工具 by yue";
    // Older installers require this exact product name when validating a new binary.
    internal const string UpdateProductName = "CAMP168 QR 工作台";
    private static readonly Assembly Executable = Assembly.GetExecutingAssembly();
    internal static Assembly Host = Executable;
    internal static bool Active = true;
    internal static readonly Version CurrentVersion = Executable.GetName().Version;
    internal static string AppData = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Camp168QrStudio");

#if !STUDIO_MODULE
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string filename);

    [STAThread]
    private static void Main()
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // All ordinary launches share one session mutex, including launches
        // from different shortcuts.
        using (var single = new System.Threading.Mutex(false, @"Local\Camp168QrStudio.Main"))
        {
            bool owned;
            try { owned = single.WaitOne(0); }
            catch (System.Threading.AbandonedMutexException) { owned = true; }
            if (!owned) return;
            try
            {
                if (!ExistingLegacyWindow()) StartStudio();
            }
            finally { single.ReleaseMutex(); }
        }
    }

    private static bool ExistingLegacyWindow()
    {
        // Versions predating the mutex may still own the original window.
        using (var self = Process.GetCurrentProcess())
        foreach (var other in Process.GetProcessesByName(self.ProcessName))
        using (other)
        {
            try
            {
                if (other.Id != self.Id && other.SessionId == self.SessionId &&
                    other.MainWindowTitle.StartsWith(DisplayName + "  v", StringComparison.Ordinal))
                    return true;
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return false;
    }

    private static readonly Dictionary<string, Assembly> Sdk = new Dictionary<string, Assembly>();
    internal static void InitializeSdk()
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs assemblyArgs)
        {
            var name = new AssemblyName(assemblyArgs.Name).Name;
            if (name != "Microsoft.Web.WebView2.Core" && name != "Microsoft.Web.WebView2.WinForms") return null;
            lock (Sdk) {
                Assembly loaded;
                if (!Sdk.TryGetValue(name,out loaded))
                    Sdk[name] = loaded = Assembly.Load(ReadResource("sdk." + name + ".dll"));
                return loaded;
            }
        };
        LoadEmbeddedNativeLibrary();
    }

    private static void StartStudio()
    {
        try
        {
            InitializeSdk();
            Run();
        }
        catch (Exception error)
        {
            MessageBox.Show("無法啟動程式。\n\n" + error.GetBaseException().Message,
                DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

#endif
    internal static Rectangle StartupBounds(Rectangle work, Size frame, int dpi)
    {
        int margin = 12 * dpi / 96;
        int width = Math.Min(1000 * dpi / 96 + frame.Width, work.Width - 2 * margin);
        int height = Math.Min(860 * dpi / 96 + frame.Height, work.Height - 2 * margin);
        return new Rectangle(work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2,
                             width, height);
    }

#if !STUDIO_MODULE
    private static void LoadEmbeddedNativeLibrary()
    {
        byte[] bytes = ReadResource("sdk.WebView2Loader.dll");
        string signature;
        using (var sha = SHA256.Create())
            signature = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        string directory = Path.Combine(AppData, "Runtime", signature);
        Directory.CreateDirectory(directory);
        string filename = Path.Combine(directory, "WebView2Loader.dll");
        if (!File.Exists(filename))
        {
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                try { File.Move(temporary, filename); }
                catch (IOException) { if (!File.Exists(filename)) throw; }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        if (!File.ReadAllBytes(filename).SequenceEqual(bytes))
            throw new IOException("WebView2 啟動元件與 EXE 不相符。");
        if (LoadLibrary(filename) == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        using (var form = new StudioShell())
            Application.Run(form);
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
#endif

    internal static Stream OpenResource(string name)
    {
        return Executable.GetManifestResourceStream(name) ??
            (Host == Executable ? null : Host.GetManifestResourceStream(name));
    }

    private static byte[] ReadResource(string name)
    {
        using (var source = OpenResource(name))
        using (var target = new MemoryStream())
        {
            if (source == null) throw new IOException("缺少啟動元件 " + name);
            source.CopyTo(target);
            return target.ToArray();
        }
    }
}

// A narrow contract consisting solely of framework types lets the shell use
// successive builds without binding to a particular version of the tool code.
internal static class StudioModule
{
    internal static Form Create(Assembly host, string profile)
    {
        Program.Host = host;
        Program.AppData = profile;
        Program.Active = false;
        using (var current = new StreamReader(Program.OpenResource("draw.hash.node.exe")))
        using (var pinned = new StreamReader(host.GetManifestResourceStream("draw.hash.node.exe")))
            if (current.ReadToEnd() != pinned.ReadToEnd())
                throw new InvalidOperationException("Node 執行環境版本不同");
        return new StudioForm { TopLevel=false, FormBorderStyle=FormBorderStyle.None,
            MinimumSize=Size.Empty, Dock=DockStyle.Fill, ShowInTaskbar=false };
    }
}

internal sealed partial class StudioForm : Form
{
    private const string Origin = "https://camp168-qr.local/";
    private WebView2 view = new WebView2 { Dock = DockStyle.Fill };
    private readonly Label loading = new Label {
        Dock = DockStyle.Fill, Text = "正在啟動美工必備小工具…", TextAlign = ContentAlignment.MiddleCenter
    };
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
    private string exportFolder;
    // The host supplies this delegate before initialization. Older live hosts
    // lack the field and can continue using the tools without restarting.
    internal Func<string, Task<string>> UpdateRequest = null;
    private bool initialized;
    private bool pluginChecked;
    private bool pluginReady;
    private Icon shellIcon;
    private readonly TaskCompletionSource<bool> loaded = new TaskCompletionSource<bool>();

    public StudioForm()
    {
        Text = Program.DisplayName;
        using (var iconFile = Program.OpenResource("ui/app-icon.ico"))
            Icon = new Icon(iconFile);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(370, 410);
        ClientSize = new Size(1000, 860);
        AutoScaleMode = AutoScaleMode.Dpi;
        Controls.Add(view);
        Controls.Add(loading);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!TopLevel) return;
        // Size only at startup, after Windows has measured the frame on this monitor.
        using (var graphics = CreateGraphics())
            Bounds = Program.StartupBounds(Screen.FromHandle(Handle).WorkingArea, Size - ClientSize, (int)graphics.DpiY);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (TopLevel) await InitializeSurface(null);
    }

    private bool serving;
    private Action disconnect;
    private string initScript;
    private string scriptId;
    internal object ExistingView() { return view; }

    internal void PauseSurface()
    {
        serving=false;
        if (scriptId!=null) {
            view.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(scriptId);
            scriptId=null;
        }
    }

    internal async Task ResumeSurface()
    {
        var web=view.CoreWebView2;
        serving=true;
        if (scriptId==null) scriptId=await web.AddScriptToExecuteOnDocumentCreatedAsync(initScript);
        web.Navigate(Origin+"index.html");
    }

    internal async Task<bool> PreparePlugin()
    {
        pluginChecked = true;
        pluginReady = await Task.Run(() => DrawConnection.PrepareChromeSetup());
        return pluginReady;
    }

    internal async Task<bool> InitializeSurface(object existingView)
    {
        // Never stage files from an unconfirmed replacement module. The new
        // shell calls PreparePlugin after the replacement is active.
        if (existingView == null) await PreparePlugin();
        if (IsDisposed) return false;
        try
        {
            // Keep a single controller, browser profile and WebView HWND. The
            // persistent outer window owns it independently of each C# module.
            bool initial=existingView==null;
            if (!initial) {
                Controls.Remove(view);
                view.Dispose();
                view=(WebView2)existingView;
            } else {
                if (!TopLevel) Parent.Controls.Add(view);
                CoreWebView2Environment environmentForView;
                try {
                    environmentForView=await CoreWebView2Environment.CreateAsync(null,Path.Combine(Program.AppData,"WebView"));
                } catch (WebView2RuntimeNotFoundException) {
                    throw new InvalidOperationException("這台電腦缺少 Microsoft Edge WebView2 Runtime。請先安裝後再開啟。");
                }
                if (IsDisposed || view.Handle==IntPtr.Zero) return false;
                await view.EnsureCoreWebView2Async(environmentForView);
                if (IsDisposed) return false;
            }
            var web = view.CoreWebView2;
            var environment=web.Environment;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsStatusBarEnabled = false;

            if (initial) web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            EventHandler<CoreWebView2WebResourceRequestedEventArgs> request = delegate(object sender, CoreWebView2WebResourceRequestedEventArgs eventArgs)
            {
                if (!serving) return;
                var url = new Uri(eventArgs.Request.Uri);
                if (url.GetLeftPart(UriPartial.Authority) == DrawOrigin)
                {
                    HandleDrawRequest(environment, eventArgs, url);
                    return;
                }
                if (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) return;
                var path = url.AbsolutePath;
                if (StudioHotReload.Enabled && IsAppUri(url) && path=="/_studio-revision.json") {
                    HandleStudioHot(environment,eventArgs,path);
                    return;
                }
                string mime = ContentType(path);
                Stream stream = null;
                bool conversionSource = path.StartsWith("/convert-image/",StringComparison.Ordinal);
                if (IsAppUri(url) && conversionSource)
                {
                    mime = "application/octet-stream";
                    if (eventArgs.Request.Method == "GET")
                        stream = OpenConversionImage(path.Substring("/convert-image/".Length));
                }
                else if (IsAppUri(url))
                    stream = path.StartsWith("/tool-image/",StringComparison.Ordinal)
                        ? OpenToolImage(path.Substring("/tool-image/".Length),out mime)
                        : StudioHotReload.Open(path);
                if (stream == null)
                {
                    eventArgs.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                    return;
                }
                eventArgs.Response = environment.CreateWebResourceResponse(stream, 200, "OK",
                    "Content-Type: " + mime + "\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store" +
                    (conversionSource ? "\r\nContent-Disposition: attachment" : ""));
            };
            EventHandler<CoreWebView2NavigationStartingEventArgs> starting = delegate(object sender, CoreWebView2NavigationStartingEventArgs eventArgs)
            {
                if (!serving) return;
                Uri uri;
                eventArgs.Cancel = !Uri.TryCreate(eventArgs.Uri, UriKind.Absolute, out uri) || !IsAppUri(uri);
            };
            EventHandler<CoreWebView2NewWindowRequestedEventArgs> newWindow = delegate(object sender, CoreWebView2NewWindowRequestedEventArgs eventArgs)
            {
                if (!serving) return;
                eventArgs.Handled = true;
                Uri uri;
                if (!eventArgs.IsUserInitiated || !Uri.TryCreate(eventArgs.Uri, UriKind.Absolute, out uri)) return;
                if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return;
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { }
            };
            EventHandler<CoreWebView2NavigationCompletedEventArgs> completed = async delegate(object sender, CoreWebView2NavigationCompletedEventArgs eventArgs)
            {
                if (IsDisposed || !serving) return;
                loading.Visible = false;
                if (initialized) return;
                if (!eventArgs.IsSuccess) { loaded.TrySetResult(false); return; }
                initialized = true;
                try {
                    var ok = await web.ExecuteScriptAsync("Boolean(globalThis.CampStudioHot?.ready && " +
                        "globalThis.CampStudioHot?.navigation && globalThis.CampStudioHot?.restoreTabs && " +
                        "globalThis.CampStudioHot?.prepareDrawReload && " +
                        "globalThis.camp168AppVersion===" + json.Serialize(UpdateService.FormatVersion(Program.CurrentVersion)) + ")");
                    loaded.TrySetResult(ok == "true");
                } catch { loaded.TrySetResult(false); }
            };
            disconnect=delegate {
                web.WebResourceRequested-=request;
                web.NavigationStarting-=starting;
                web.NewWindowRequested-=newWindow;
                web.WebMessageReceived-=OnMessage;
                web.NavigationCompleted-=completed;
            };
            web.WebResourceRequested+=request;
            web.NavigationStarting+=starting;
            web.NewWindowRequested+=newWindow;
            web.WebMessageReceived+=OnMessage;
            web.NavigationCompleted+=completed;
            initScript=
                "if(location.origin==='https://camp168-qr.local'){globalThis.camp168SystemFonts=" +
                json.Serialize(SystemFontsList()) + ";globalThis.camp168AppVersion=" +
                json.Serialize(UpdateService.FormatVersion(Program.CurrentVersion)) + ";globalThis.camp168UpdateBridge=true;}";
            if (!initial)
                return await web.ExecuteScriptAsync("Boolean(globalThis.CampStudioHot?.ready)")=="true";
            await ResumeSurface();
            return await loaded.Task;
        }
        catch (Exception error)
        {
            if (!TopLevel) throw;
            if (IsDisposed) return false;
            MessageBox.Show("無法載入程式。\n\n" + error.GetBaseException().Message, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return false;
        }
    }

    internal async Task<string> CaptureTabs()
    {
        var web=view.CoreWebView2;
        string tabs=await web.ExecuteScriptAsync(
            "globalThis.__campDrawPrepared=false;globalThis.CampStudioHot.prepareDrawReload()" +
            ".then(()=>globalThis.__campDrawPrepared=true);globalThis.CampStudioHot.navigation()");
        for (int i=0; i<16 && !IsDisposed && serving; ++i) {
            if (await web.ExecuteScriptAsync("globalThis.__campDrawPrepared")== "true") break;
            await Task.Delay(20);
        }
        return tabs;
    }

    internal async Task<bool> LoadUpdatedPage()
    {
        await ResumeSurface();
        return await loaded.Task;
    }

    internal async Task ActivateSurface(string navigation)
    {
        Program.Active = true;
        StartPrivateTasks();
        // A live shell from before the update delegate was introduced can
        // reach the same safe point without closing the existing window.
        if (UpdateRequest == null && !pluginChecked) await PreparePlugin();
        try {
            string script;
            if (navigation != null) {
                var keys = json.Deserialize<string[]>(navigation);
                if (keys == null || keys.Length > 80 ||
                    keys.Any(k => k == null || k.Length > 180 || !Regex.IsMatch(k,@"\A[a-zA-Z0-9_/-]+\z"))) return;
                script = "globalThis.CampStudioHot.restoreTabs(" + json.Serialize(keys) + ")";
            } else {
                string tab = StudioHotReload.InitialTab();
                if (tab.Length == 0) return;
                script = "document.querySelector('[data-category="+tab+"]').click()";
            }
            await view.CoreWebView2.ExecuteScriptAsync(script);
        } catch { /* Missing tabs leave the new view on its default tool. */ }
        finally { UpdateShellIcon(); }
    }

    private void UpdateShellIcon()
    {
        var shell = Parent as Form;
        if (shell == null || IsDisposed || Icon == null) return;
        var replacement = (Icon)Icon.Clone();
        try { shell.Icon = replacement; }
        catch { replacement.Dispose(); return; }
        var previous = shellIcon;
        shellIcon = replacement;
        if (previous != null) previous.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) {
            Program.Active = false;
            try { PauseSurface(); } catch { }
            if (disconnect!=null) { try { disconnect(); } catch { } disconnect=null; }
            if (momoCancellation != null) momoCancellation.Cancel();
            if (splitCancellation != null) splitCancellation.Cancel();
            ClearConversionUpload();
            privateTaskLifetime.Cancel();
            CloseDraw();
            if (shellIcon != null) { shellIcon.Dispose(); shellIcon = null; }
            loaded.TrySetResult(false);
        }
        base.Dispose(disposing);
    }

    private async Task<object> RequestUpdate(string command)
    {
        if (command != "status" && command != "check" && command != "download" && command != "install")
            throw new InvalidDataException();
        if (UpdateRequest == null || (!Program.Active && command != "status") || StudioHotReload.Enabled)
            return new {
                state = "disabled", current = UpdateService.FormatVersion(Program.CurrentVersion), latest = "",
                message = StudioHotReload.Enabled
                    ? "本機開發模式使用熱更新。攜出到其他電腦後，可用一般模式檢查更新。"
                    : "更新功能已準備好。下次正常開啟新版小工具時會載入。"
            };
        // The host owns the release, download and verification. The page can
        // only select one of the four operations and never supplies a path.
        var result = json.Deserialize<Dictionary<string,object>>(await UpdateRequest(command));
        if (pluginChecked && !pluginReady && !Object.Equals(result["state"], "active")) result["pluginPending"] = true;
        return result;
    }

    private static object SystemFontsList()
    {
        var language = System.Windows.Markup.XmlLanguage.GetLanguage("zh-TW");
        return System.Windows.Media.Fonts.SystemFontFamilies
            .Select(font => new {
                family = font.Source,
                label = font.FamilyNames.ContainsKey(language) ? font.FamilyNames[language] : font.Source
            })
            .Where(font => !String.IsNullOrWhiteSpace(font.family) && !font.family.StartsWith("@"))
            .GroupBy(font => font.family, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(font => font.label, StringComparer.Create(CultureInfo.GetCultureInfo("zh-TW"), true))
            .ToArray();
    }

    private static bool IsAppUri(Uri url)
    {
        return url.Scheme == Uri.UriSchemeHttps && url.Host == "camp168-qr.local" && url.IsDefaultPort;
    }

    private static string ContentType(string path)
    {
        switch (Path.GetExtension(path))
        {
            case ".html": return "text/html; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".js": return "text/javascript; charset=utf-8";
            case ".ico": return "image/x-icon";
            default: return "text/plain; charset=utf-8";
        }
    }

    private async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!serving) return;
        Uri origin;
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out origin) || !IsAppUri(origin)) return;
        int id = 0;
        try
        {
            var message = json.Deserialize<Dictionary<string, object>>(e.TryGetWebMessageAsString());
            id = (int)message["id"];
            object result;
            switch ((string)message["action"])
            {
                case "studioUpdate":
                    result = await RequestUpdate((string)message["command"]);
                    break;
                case "selectFolder":
                    result = SelectFolder();
                    break;
                case "writeFile":
                    var name = (string)message["name"];
                    var data = (string)message["data"];
                    result = SaveToFolder(name, data);
                    break;
                default:
                    result = await HandleToolMessage(message,e);
                    break;
            }
            Reply(new { id, value = result });
        }
        catch (Exception error)
        {
            if (id != 0)
            {
                var message = error is MomoError ? error.Message : error is UnauthorizedAccessException
                    ? "沒有寫入這個資料夾的權限，請改選其他位置。"
                    : error is IOException
                        ? "無法寫入圖檔，請確認資料夾仍可使用且磁碟有足夠空間。"
                        : "無法完成檔案操作，請重新選擇資料夾後再試。";
                Reply(new { id, error = message });
            }
        }
    }

    private bool SelectFolder()
    {
#if QA
        exportFolder = Environment.GetEnvironmentVariable("CAMP168_QA_EXPORT");
        if (Directory.Exists(exportFolder)) return true;
#endif
        using (var dialog = new FolderBrowserDialog
        {
            Description = "選擇要存放這批 QR Code 圖檔的資料夾",
            ShowNewFolderButton = true,
            SelectedPath = exportFolder ?? ""
        })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return false;
            exportFolder = dialog.SelectedPath;
            return true;
        }
    }

    private string SaveToFolder(string name, string data)
    {
        if (String.IsNullOrEmpty(exportFolder)) throw new IOException("請先選擇資料夾。");
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_-]{1,190}\.(png|svg)\z", RegexOptions.IgnoreCase))
            throw new IOException("檔名不符合圖檔格式。");
        byte[] bytes = Convert.FromBase64String(data);
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);

        if (Regex.IsMatch(stem, @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase))
            stem = "_" + stem;
        for (int index = 1; index <= 10000; index++)
        {
            string candidate = stem + (index == 1 ? "" : "-" + index) + extension;
            string file = Path.Combine(exportFolder, candidate);
            FileStream stream;
            try { stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException) { if (File.Exists(file) || Directory.Exists(file)) continue; throw; }
            catch (UnauthorizedAccessException) { if (Directory.Exists(file)) continue; throw; }
            try
            {
                using (stream) stream.Write(bytes, 0, bytes.Length);
            }
            catch
            {
                try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            return candidate;
        }
        throw new IOException("資料夾內有太多同名圖檔。");
    }

    private void Reply(object response)
    {
        if (!IsDisposed && serving && view.CoreWebView2 != null) view.CoreWebView2.PostWebMessageAsJson(json.Serialize(response));
    }
}
