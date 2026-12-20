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
    internal static bool BackgroundStart {get{return Environment.GetCommandLineArgs().Any(argument=>argument=="--lst-service" || argument=="--hidden");}}

#if !STUDIO_MODULE
    [DllImport("user32.dll",CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
    internal static readonly int ReopenMessage = RegisterWindowMessage("Camp168QrStudio.Open");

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
            if (!owned) {
                if(!BackgroundStart)PostMessage(new IntPtr(0xffff),
                    Environment.GetCommandLineArgs().Contains("--lst") ? StudioLstEntry.OpenMessage : ReopenMessage,IntPtr.Zero,IntPtr.Zero);
                return;
            }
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
            if(BackgroundStart) {
                try {
                    Directory.CreateDirectory(Path.Combine(AppData,"HotReload"));
                    File.WriteAllText(Path.Combine(AppData,"HotReload","background-start.json"),
                        new JavaScriptSerializer().Serialize(new {schema=1,utc=DateTime.UtcNow.ToString("o"),
                            errorType=error.GetType().FullName,hresult=error.HResult.ToString("X8")}));
                }catch{}
                return;
            }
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
        using (var form = new StudioShell()) {
            if(!BackgroundStart){Application.Run(form);return;}
            // Initialize the same shell and WebView without ever showing a
            // top-level window. Showing it later retains the original HWND.
            using(var context=new ApplicationContext()) {
                form.FormClosed+=delegate{context.ExitThread();};
                IntPtr window=form.Handle;
                form.BeginInvoke(new Action(async delegate{
                    await form.Initialize();
                    var active=form.GetType().GetField("active",BindingFlags.Instance|BindingFlags.NonPublic);
                    if(!form.IsDisposed && active!=null && active.GetValue(form)==null)form.Close();
                }));
                Application.Run(context);
            }
        }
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
    private static void FactoryTrace(string phase, bool? nodeHashMatch, Exception error = null)
    {
        try {
            int pid;
            using (var process=Process.GetCurrentProcess()) pid=process.Id;
            string folder=Path.Combine(Program.AppData,"HotReload");
            Directory.CreateDirectory(folder);
            string path=Path.Combine(folder,"surface-"+pid+".json"), pending=path+".factory.tmp";
            var cause=error==null ? null : error.GetBaseException();
            var marker=new { schema=1, pid=pid, version=Program.CurrentVersion.ToString(), phase=phase,
                updatedUtc=DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture), nodeHashMatch=nodeHashMatch,
                errorType=cause==null ? null : cause.GetType().FullName,
                hresult=cause==null ? null : cause.HResult.ToString("X8",CultureInfo.InvariantCulture) };
            try {
                File.WriteAllText(pending,new JavaScriptSerializer().Serialize(marker),new System.Text.UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(pending,path,null); else File.Move(pending,path);
            } finally { if (File.Exists(pending)) File.Delete(pending); }
        } catch { }
    }

    internal static Form Create(Assembly host, string profile)
    {
        Program.Host = host;
        Program.AppData = profile;
        Program.Active = false;
        bool? nodeHashMatch=null;
        FactoryTrace("factory.start",nodeHashMatch);
        try {
            using (var current = new StreamReader(Program.OpenResource("draw.hash.node.exe")))
            using (var pinned = new StreamReader(host.GetManifestResourceStream("draw.hash.node.exe")))
                nodeHashMatch=current.ReadToEnd()==pinned.ReadToEnd();
            FactoryTrace("factory.node-checked",nodeHashMatch);
            if (nodeHashMatch!=true) throw new InvalidOperationException("Node 執行環境版本不同");
            var form=new StudioForm { TopLevel=false, FormBorderStyle=FormBorderStyle.None,
                MinimumSize=Size.Empty, Dock=DockStyle.Fill, ShowInTaskbar=false };
            FactoryTrace("factory.created",nodeHashMatch);
            return form;
        } catch (Exception error) { FactoryTrace("factory.error",nodeHashMatch,error); throw; }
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
    private TaskCompletionSource<bool> loaded = new TaskCompletionSource<bool>();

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
    private int surfaceGeneration;
    private ulong surfaceNavigationId;
    private CoreWebView2WebErrorStatus? navigationFailure;
    private WebView2 retainedFailedView;
    private bool replacementViewOwned;
    private readonly string surfaceId = Guid.NewGuid().ToString("N");
    private readonly List<Dictionary<string, object>> surfaceEvents = new List<Dictionary<string, object>>();
    internal object ExistingView() { return view; }

    // This marker contains structure and booleans only. Never pass page text,
    // input values, URLs or exception messages into the hot reload diagnostic.
    private void SurfaceTrace(string phase, Dictionary<string, object> flags = null, Exception error = null)
    {
        try {
            var owner = TopLevel ? this : Parent as Form;
            string utc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var item = new Dictionary<string, object> {
                {"utc",utc}, {"phase",phase}, {"surfaceId",surfaceId},
                {"version",Program.CurrentVersion.ToString()},
                {"serving",serving}, {"initialized",initialized}, {"disposed",IsDisposed},
                {"topLevel",TopLevel}, {"viewPresent",view!=null},
                {"viewDisposed",view!=null && view.IsDisposed},
                {"ownerHwnd",owner!=null && !owner.IsDisposed && owner.IsHandleCreated ? owner.Handle.ToInt64().ToString(CultureInfo.InvariantCulture) : "0"},
                {"viewHwnd",view!=null && !view.IsDisposed && view.IsHandleCreated ? view.Handle.ToInt64().ToString(CultureInfo.InvariantCulture) : "0"}
            };
            if (flags != null)
                foreach (string key in new[] { "initial", "hasCore", "success", "ready", "versionMatch",
                    "hasNavigation", "hasRestoreTabs", "hasPrepareDrawReload", "hasCampLst", "hasDesktop",
                    "hasChrome", "hasRoot", "hasLstRoot", "hasDesktopRoot", "hasCodeRoot", "hasBridge" }) {
                    object value;
                    if (flags.TryGetValue(key,out value) && value is bool) item[key]=value;
                }
            object navigationError;
            if (flags!=null && flags.TryGetValue("navigationError",out navigationError) && navigationError is string &&
                Regex.IsMatch((string)navigationError,@"\A[a-zA-Z]+\z")) item["navigationError"]=navigationError;
            if (error != null) {
                var cause=error.GetBaseException();
                item["errorType"]=cause.GetType().FullName;
                item["hresult"]=cause.HResult.ToString("X8",CultureInfo.InvariantCulture);
            }
            surfaceEvents.Add(item);
            if (surfaceEvents.Count>64) surfaceEvents.RemoveAt(0);
            int pid;
            using (var process=Process.GetCurrentProcess()) pid=process.Id;
            string folder=Path.Combine(Program.AppData,"HotReload");
            Directory.CreateDirectory(folder);
            string path=Path.Combine(folder,"surface-"+pid+".json");
            string pending=path+"."+surfaceId+".tmp";
            var marker=new { schema=1, pid=pid, version=Program.CurrentVersion.ToString(),
                surfaceId=surfaceId, updatedUtc=utc, phase=phase, events=surfaceEvents };
            try {
                string record=json.Serialize(marker);
                File.WriteAllText(pending,record,new System.Text.UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(pending,path,null);
                else File.Move(pending,path);
                File.WriteAllText(Path.Combine(folder,"surface-"+pid+"-"+Program.CurrentVersion+".json"),record,new System.Text.UTF8Encoding(false));
            } finally { if (File.Exists(pending)) File.Delete(pending); }
        } catch { /* Diagnostics must never change the surface handover outcome. */ }
    }

    private static bool SurfaceFlag(Dictionary<string,object> flags, string key)
    {
        object value;
        return flags!=null && flags.TryGetValue(key,out value) && value is bool && (bool)value;
    }

    internal void PauseSurface()
    {
        PauseLstService();
        if (desktopOrganizer != null) desktopOrganizer.Suspend();
        serving=false;
        if (scriptId!=null) {
            view.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(scriptId);
            scriptId=null;
        }
    }

    internal async Task ResumeSurface()
    {
        SurfaceTrace("resume.start");
        try {
            var web=view.CoreWebView2;
            serving=true;
            if (desktopWasActive) {await ActivateLstService();DesktopManager.Activate();}
            if (scriptId==null) scriptId=await web.AddScriptToExecuteOnDocumentCreatedAsync(initScript);
            SurfaceTrace("resume.navigation");
            web.Navigate(Origin+"index.html?surface="+surfaceId);
        } catch (Exception error) { SurfaceTrace("resume.error",null,error); throw; }
    }

    internal async Task<bool> PreparePlugin()
    {
        pluginChecked = true;
        pluginReady = await Task.Run(() => DrawConnection.PrepareChromeSetup());
        return pluginReady;
    }

    internal async Task<bool> InitializeSurface(object existingView)
    {
        SurfaceTrace("initialize.start",new Dictionary<string,object>{{"initial",existingView==null}});
        // Never stage files from an unconfirmed replacement module. The new
        // shell calls PreparePlugin after the replacement is active.
        try
        {
            if (existingView == null) await PreparePlugin();
            if (IsDisposed) { SurfaceTrace("initialize.disposed"); return false; }
            // Keep a single controller, browser profile and WebView HWND. The
            // persistent outer window owns it independently of each C# module.
            bool initial=existingView==null;
            if (!initial) {
                Controls.Remove(view);
                view.Dispose();
                view=(WebView2)existingView;
                SurfaceTrace("initialize.adopt");
            } else {
                if (!TopLevel) {
                    Parent.Controls.Add(view);
                    if (replacementViewOwned) view.SendToBack();
                }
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
            SurfaceTrace("initialize.core",new Dictionary<string,object>{{"hasCore",web!=null}});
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
                try {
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
                if (path=="/index.html") SurfaceTrace("resource-index.served");
                } catch (Exception error) {
                    SurfaceTrace("resource.error",null,error);
                    eventArgs.Response=environment.CreateWebResourceResponse(null,500,"Resource Error","");
                }
            };
            EventHandler<CoreWebView2NavigationStartingEventArgs> starting = delegate(object sender, CoreWebView2NavigationStartingEventArgs eventArgs)
            {
                if (!serving) return;
                Uri uri;
                eventArgs.Cancel = !Uri.TryCreate(eventArgs.Uri, UriKind.Absolute, out uri) || !IsAppUri(uri);
                if (!eventArgs.Cancel) surfaceNavigationId=eventArgs.NavigationId;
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
                if (IsDisposed || !serving || eventArgs.NavigationId!=surfaceNavigationId) return;
                loading.Visible = false;
                if (initialized) return;
                if (!eventArgs.IsSuccess) {
                    navigationFailure=eventArgs.WebErrorStatus;
                    SurfaceTrace("navigation.completed",new Dictionary<string,object>{{"success",false},{"navigationError",eventArgs.WebErrorStatus.ToString()}});
                    loaded.TrySetResult(false); return;
                }
                initialized = true;
                try {
                    string result=await web.ExecuteScriptAsync("({success:true," +
                        "ready:Boolean(globalThis.CampStudioHot?.ready)," +
                        "hasNavigation:Boolean(globalThis.CampStudioHot?.navigation)," +
                        "hasRestoreTabs:Boolean(globalThis.CampStudioHot?.restoreTabs)," +
                        "hasPrepareDrawReload:Boolean(globalThis.CampStudioHot?.prepareDrawReload)," +
                        "versionMatch:Boolean(globalThis.camp168AppVersion===" + json.Serialize(UpdateService.FormatVersion(Program.CurrentVersion)) + ")," +
                        "hasCampLst:Boolean(globalThis.CampLst),hasDesktop:Boolean(globalThis.CampDesktop)," +
                        "hasChrome:Boolean(globalThis.chrome?.webview),hasRoot:Boolean(document.documentElement)," +
                        "hasLstRoot:Boolean(document.getElementById('lstTool')),hasDesktopRoot:Boolean(document.getElementById('desktopTool'))," +
                        "hasCodeRoot:Boolean(document.getElementById('codesTool')),hasBridge:Boolean(globalThis.camp168UpdateBridge)})");
                    var flags=json.Deserialize<Dictionary<string,object>>(result);
                    SurfaceTrace("navigation.completed",flags);
                    loaded.TrySetResult(SurfaceFlag(flags,"ready") && SurfaceFlag(flags,"hasNavigation") &&
                        SurfaceFlag(flags,"hasRestoreTabs") && SurfaceFlag(flags,"hasPrepareDrawReload") && SurfaceFlag(flags,"versionMatch"));
                } catch (Exception error) { SurfaceTrace("navigation.error",null,error); loaded.TrySetResult(false); }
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
            SurfaceTrace("initialize.wired");
            // A hot handover only adopts this existing browser controller here.
            // Its old page may be incomplete after newly installed resources no
            // longer match the previous module's resource whitelist. Requiring
            // that old page to be ready would prevent loading its replacement.
            // LoadUpdatedPage separately validates the new page and its version
            // through NavigationCompleted before the shell activates this module.
            if (!initial) return true;
            await ResumeSurface();
            return await loaded.Task;
        }
        catch (Exception error)
        {
            SurfaceTrace("initialize.error",null,error);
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
        SurfaceTrace("load-updated.start");
        try {
            await ResumeSurface();
            bool okay=await loaded.Task;
            if (!okay && navigationFailure==CoreWebView2WebErrorStatus.ConnectionAborted) {
                // Recover a controller that can no longer consume its local page.
                // The outer window, process and browser profile remain in place.
                SurfaceTrace("controller-recovery.start");
                serving=false;
                surfaceGeneration++;
                if (scriptId!=null) view.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(scriptId);
                if (disconnect!=null) {disconnect();disconnect=null;}
                retainedFailedView=view;
                view=new WebView2 {Dock=DockStyle.Fill};
                replacementViewOwned=true;
                scriptId=null;
                surfaceNavigationId=0;
                navigationFailure=null;
                initialized=false;
                loaded=new TaskCompletionSource<bool>();
                okay=await InitializeSurface(null);
                SurfaceTrace("controller-recovery.complete",new Dictionary<string,object>{{"success",okay}});
            }
            SurfaceTrace("load-updated.complete",new Dictionary<string,object>{{"success",okay}});
            return okay;
        } catch (Exception error) { SurfaceTrace("load-updated.error",null,error); throw; }
    }

    // Refresh only the visible Tool document in the retained WebView. The
    // embedded LST runtime, its native engine and authentication stay running.
    private async Task RefreshToolFrontend()
    {
        if(IsDisposed || !serving || !Program.Active || view.CoreWebView2==null)return;
        var currentView=view;var web=currentView.CoreWebView2;
        var completed=new TaskCompletionSource<bool>();
        EventHandler<CoreWebView2NavigationStartingEventArgs> starting=null;
        EventHandler<CoreWebView2NavigationCompletedEventArgs> finished=null;
        ulong navigationId=0;int document=surfaceGeneration;
        try {
            SurfaceTrace("frontend-refresh.start");
            string[] tabs=new string[0];
            string lstPage=null;
            try {
                var selected=json.Deserialize<string[]>(await CaptureTabs());
                if(selected!=null && selected.Length<=80 && selected.All(key=>key!=null && key.Length<=180 && Regex.IsMatch(key,@"\A[a-zA-Z0-9_/-]+\z")))tabs=selected;
                string page=json.Deserialize<string>(await web.ExecuteScriptAsync("document.querySelector('#lstTool [data-lst-page][aria-pressed=\"true\"]')?.getAttribute('data-lst-page') ?? ''"));
                if(new[]{"control","login","schedule","api","events"}.Contains(page))lstPage=page;
            }catch { /* A damaged page can still be replaced by a fresh one. */ }
            if(IsDisposed || !serving || !Program.Active || view!=currentView || web!=view.CoreWebView2 || document!=surfaceGeneration)return;
            document=++surfaceGeneration;
            starting=delegate(object sender,CoreWebView2NavigationStartingEventArgs args){navigationId=args.NavigationId;};
            finished=async delegate(object sender,CoreWebView2NavigationCompletedEventArgs args) {
                if(navigationId==0 || args.NavigationId!=navigationId)return;
                if(IsDisposed || !serving || !Program.Active || view!=currentView || document!=surfaceGeneration || !args.IsSuccess){completed.TrySetResult(false);return;}
                try {
                    string ready=await web.ExecuteScriptAsync("Boolean(globalThis.CampStudioHot?.ready && globalThis.CampStudioHot?.restoreTabs && globalThis.camp168AppVersion==="+
                        json.Serialize(UpdateService.FormatVersion(Program.CurrentVersion))+")");
                    if(ready!="true" || IsDisposed || !serving || !Program.Active || document!=surfaceGeneration){completed.TrySetResult(false);return;}
                    await web.ExecuteScriptAsync("globalThis.CampStudioHot.restoreTabs("+json.Serialize(tabs)+")");
                    if(lstPage!=null && !IsDisposed && serving && Program.Active && document==surfaceGeneration)
                        await web.ExecuteScriptAsync("document.querySelector('#lstTool [data-lst-page='+"+json.Serialize(lstPage)+"+']')?.click()");
                    completed.TrySetResult(true);
                }catch(Exception error){SurfaceTrace("frontend-refresh.error",null,error);completed.TrySetResult(false);}
            };
            web.NavigationStarting+=starting;web.NavigationCompleted+=finished;
            web.Navigate(Origin+"index.html");
            bool okay=await Task.WhenAny(completed.Task,Task.Delay(15000))==completed.Task && await completed.Task;
            if(serving && Program.Active)SurfaceTrace("frontend-refresh.complete",new Dictionary<string,object>{{"success",okay}});
        }catch(Exception error){SurfaceTrace("frontend-refresh.error",null,error);}
        finally {
            try{if(starting!=null)web.NavigationStarting-=starting;if(finished!=null)web.NavigationCompleted-=finished;}catch{}
        }
    }

    internal async Task ActivateSurface(string navigation)
    {
        await ActivateLstService();
        Program.Active = true;
        desktopWasActive = true;
        DesktopManager.Activate();
        ReportTrayIntegration();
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
        finally {
            UpdateShellIcon();
            if (retainedFailedView!=null) {
                replacementViewOwned=false;
                var retired=retainedFailedView;retainedFailedView=null;
                BeginInvoke(new Action(delegate {
                    try {
                        if (retired.Parent!=null) retired.Parent.Controls.Remove(retired);
                        retired.Dispose();
                    } catch { }
                }));
            }
        }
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
            DisposeLstService();
            try { PauseSurface(); } catch { }
            if (desktopOrganizer != null) { desktopOrganizer.Dispose(); desktopOrganizer = null; }
            if (disconnect!=null) { try { disconnect(); } catch { } disconnect=null; }
            if (replacementViewOwned && view!=null) {view.Dispose();replacementViewOwned=false;}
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
        int document=surfaceGeneration;
        bool frontendReply=false;
        try
        {
            var message = json.Deserialize<Dictionary<string, object>>(e.TryGetWebMessageAsString());
            id = (int)message["id"];
            if(Object.Equals(message["action"],"lstRefresh")){BeginLstFrontendReply();frontendReply=true;}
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
            if(document==surfaceGeneration)Reply(new { id, value = result });
        }
        catch (Exception error)
        {
            if (id != 0 && document==surfaceGeneration)
            {
                var message = error is MomoError ? error.Message : error is UnauthorizedAccessException
                    ? "沒有寫入這個資料夾的權限，請改選其他位置。"
                    : error is IOException
                        ? "無法寫入圖檔，請確認資料夾仍可使用且磁碟有足夠空間。"
                        : "無法完成檔案操作，請重新選擇資料夾後再試。";
                Reply(new { id, error = message });
            }
        }
        finally {if(frontendReply)EndLstFrontendReply();}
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
