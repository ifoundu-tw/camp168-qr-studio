using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

// The complete managed LST runtime lives in Studio.Runtime. Only the immutable
// native authentication engine is a child process; no external API host starts.
internal sealed class StudioLstService:IDisposable
{
    private static readonly byte[] KeyEntropy=Encoding.UTF8.GetBytes("LstDesktop/Lst-Control/v1");
    private static readonly Regex Diagnostic=new Regex(@"\Adiag--(unknown|[0-9]{1,6}(?:p[0-9]{1,6}){1,2})--(login|pending|enroll|code|loggedin|unknown)--(ready|sign-in-required|not-enabled|expired|busy|cooldown|unknown)--(frontend-initialized|frontend-loading|unknown)--([01])([01])([01])\z");
    private readonly object gate=new object(),nativeGate=new object();
    private readonly object markerGate=new object();
    private readonly object settingsGate=new object(),settingsIoGate=new object();
    private readonly object lifecycleGate=new object(),shellGate=new object(),heartbeatGate=new object();
    private readonly JavaScriptSerializer json=new JavaScriptSerializer {MaxJsonLength=65536};
    private readonly string dataRoot;
    private readonly Action requestReload;
    private readonly Action requestFrontend;
    private readonly IStudioLstLifecycleEvents lifecycle;
    private readonly LstShellLifetime shell;
    private readonly Func<long> monotonicNow;
    private readonly long monotonicFrequency;
    private LstEmbeddedAssets.Bundle bundle;
    private LstRuntime runtime;
    private Timer observer;
    private Process native;
    private string lastNativeState,lastError;
    private int? lastNativePid;
    private bool nativeTrayHidden;
    private volatile bool disposed,active,lifecycleAttached;
    private int operationCount;
    private long heartbeatAt;
    private bool heartbeatWritten;
    private int confirmedSessionEnd;
    private int? explorerPid;
    private Task bootstrapTask;
    private CancellationTokenSource bootstrapLifetime;
    private volatile bool frontendReady;
    private volatile string bootstrapCode="starting";
    // Only the existing non-secret settings summary is retained. The native
    // vault remains the sole owner of passwords and TOTP material.
    private Dictionary<string,object> settingsCache;
    private long settingsReadAt;
    private bool settingsRefreshing;

    internal StudioLstService(string profile,Action requestReload,Action requestFrontend=null,
        IStudioLstLifecycleEvents lifecycle=null,Func<int?> shellProbe=null,Func<long> monotonicNow=null,long monotonicFrequency=0)
    {
        dataRoot=Path.Combine(Path.GetFullPath(profile),"Lst");this.requestReload=requestReload;this.requestFrontend=requestFrontend;
        this.lifecycle=lifecycle??new StudioLstSystemEvents();shell=shellProbe==null ? new LstShellLifetime() : new LstShellLifetime(shellProbe);
        this.monotonicNow=monotonicNow??Stopwatch.GetTimestamp;
        this.monotonicFrequency=monotonicFrequency>0 ? monotonicFrequency : Stopwatch.Frequency;
    }
    internal string DataRoot {get{return dataRoot;}}
    internal bool Active {get{lock(gate)return active && !disposed;}}
    internal bool Configured {get{lock(gate)return active && runtime!=null && !disposed;}}

    internal void Activate()
    {
        lock(gate) {
            if(disposed)throw new ObjectDisposedException("StudioLstService");
            if(active){if(runtime!=null)runtime.Resume();return;}
            try {
                StudioLstMigration.Prepare(dataRoot);
                bundle=LstEmbeddedAssets.Prepare(dataRoot);
                int pid;using(var process=Process.GetCurrentProcess())pid=process.Id;
                LstHostDiagnostics.BeginSession(dataRoot,bundle.Version,"studio-embedded",pid);
                byte[] key=LoadKey();
                var next=new LstRuntime();
                try {next.StartEmbedded(key,dataRoot,bundle.EngineDirectory,new Services(this),NativeState,EnsureNative,NativePid);runtime=next;}
                catch {try{next.Stop();}catch{}throw;}
                finally{Array.Clear(key,0,key.Length);}
                active=true;lastError=null;
                string started=EnsureNative();
                if(started!="running" && started!="started" && started!="already-running")throw new StudioLstException(started);
                lastNativeState=null;lastNativePid=null;heartbeatWritten=false;
                AttachLifecycle();ObserveShell(true);Observe();
                WriteIntegratedState(null,"starting",null);
                StartBootstrap(runtime);
                LstHostDiagnostics.Record(dataRoot,"host.ready","running",null);
                observer=new Timer(delegate{Observe();},null,1000,1000);
            } catch(Exception error) {
                lastError=ErrorCode(error);
                if(runtime!=null){try{runtime.Stop();}catch{}runtime=null;}
                active=false;
                DetachLifecycle();
                LstHostDiagnostics.Record(dataRoot,"host.start","failed",error);
                LstHostDiagnostics.EndSession("host-start-failed",1);
                throw;
            }
        }
    }

    internal void Suspend()
    {
        lock(gate) {
            if(!active)return;
            if(operationCount!=0)throw new StudioLstException("busy");
            if(runtime!=null && !runtime.TryQuiesce()){runtime.Resume();throw new StudioLstException("busy");}
            StopManaged("runtime-handover");
        }
    }
    private void StopManaged(string reason)
    {
        active=false;
        DetachLifecycle();
        CancelBootstrap();
        frontendReady=false;
        if(observer!=null){observer.Dispose();observer=null;}
        var previous=runtime;runtime=null;
        try{if(previous!=null)previous.Stop();}
        finally {
            WriteHeartbeat(true,"stopping");
            LstHostDiagnostics.EndSession(reason,0);
            lock(nativeGate){if(native!=null){native.Dispose();native=null;}}
        }
    }

    internal Task<object> State(){return Task.Run<object>(delegate {
        LstRuntime current=Acquire();
        if(current==null)return new {code="state",managed=true,configured=false,available=false,health=(object)null,diagnostics=(object)null,lastError=lastError??"service-paused"};
        try {
            var health=Parse(current.RunCommand("health",6000));
            if(health==null || Word(health,"code")!="health")throw new StudioLstException("unavailable");
            var diagnostic=ParseDiagnostic(current.RunCommand("diagnostics",6000));
            health["frontendState"]=frontendReady ? "ready" : "starting";
            return new {code="state",managed=true,configured=true,available=true,
                health=(object)health,diagnostics=(object)diagnostic,lastError=!frontendReady && bootstrapTask!=null && bootstrapTask.IsCompleted ? bootstrapCode : null};
        }catch(Exception error){lastError=ErrorCode(error);return new {code="state",managed=true,configured=true,available=false,health=(object)null,diagnostics=(object)null,lastError=lastError};}
        finally{Release();}
    });}

    internal Task<object> Operate(string operation){return Task.Run<object>(delegate {
        var operationClock=Stopwatch.StartNew();
        string action;
        switch(operation){case "ensure":action="ensure-access";break;case "renew":action="renew-once";break;case "login":action="login";break;case "refresh":action="refresh-ui";break;
            case "reload":action="reload-runtime";break;default:throw new ArgumentException();}
        LstRuntime current=Acquire();if(current==null)return new {code=lastError??"service-paused"};
        try {
            if(action=="reload-runtime"){if(requestReload!=null)requestReload();return new {code="accepted"};}
            if(action=="refresh-ui") {if(requestFrontend==null)return new {code="frontend-unavailable"};requestFrontend();return new {code="accepted"};}
            if(!WaitForFrontend(current))return new {code="frontend-unavailable"};
            var busyClock=Stopwatch.StartNew();
            int attempts=0;
            while(true) {
                if(attempts!=0 && busyClock.ElapsedMilliseconds>=12000)return new {code="busy"};
                int remaining=110000-(int)Math.Min(110000,operationClock.ElapsedMilliseconds);
                if(remaining<=0 || disposed)return new {code="unavailable"};
                attempts++;
                string code=SafeCode(current.RunCommand(action,remaining));
                if(code!="busy" || busyClock.ElapsedMilliseconds>=12000)return new {code=code};
                int delay=(int)Math.Min(200,Math.Min(12000-busyClock.ElapsedMilliseconds,110000-operationClock.ElapsedMilliseconds));
                if(delay<=0)return new {code="busy"};
                Thread.Sleep(delay);
            }
        }
        catch(Exception error){lastError=ErrorCode(error);return new {code=lastError};}
        finally{Release();}
    });}

    internal Task<object> Settings(){return Task.Run<object>(delegate {
        LstRuntime current=Acquire();if(current==null)return new {code=lastError??"service-paused"};
        try {
            var cached=CachedSettings(current);
            if(cached!=null){RefreshSettingsLater(current);return cached;}
            if(!WaitForFrontend(current))return new {code="frontend-unavailable"};
            // Bootstrap has already fetched the summary; do not immediately
            // send a second native request and wait another polling interval.
            return (object)CachedSettings(current)??ReadSettings(current);
        }catch(Exception error){lastError=ErrorCode(error);return new {code=lastError};}
        finally{Release();}
    });}
    internal Task<object> SaveLogin(string account,string password,string totp,string device)
    {return Task.Run<object>(delegate {
        LstRuntime current=Acquire();if(current==null)return new {code=lastError??"service-paused"};
        try {
            if(!WaitForFrontend(current))return new {code="frontend-unavailable"};
            Dictionary<string,object> value;
            lock(settingsIoGate) {value=current.SaveLogin(account,password,totp,device);RememberSettings(value);}
            if(Word(value,"code")=="invalid-settings")value["code"]="settings-invalid";
            if(IsSettings(value))value=CachedSettings(current);
            WriteIntegratedState(value,Word(value,"code"),current);return value;
        }catch(Exception error){lastError=ErrorCode(error);return new {code=lastError};}
        finally{Release();}
    });}
    internal Task<object> Schedule(){return ScheduleAction(null);}
    internal Task<object> SaveSchedule(string config)
    {return ScheduleAction(config);}
    private Task<object> ScheduleAction(string config){return Task.Run<object>(delegate {
        LstRuntime current=Acquire();if(current==null)return new {code=lastError??"service-paused"};
        try {
            if(config!=null) {
                string code=current.SaveSchedule(config);
                if(code!="saved")return new {code=code=="invalid-settings" ? "settings-invalid" : SafeCode(code)};
            }
            // Schedule is managed in this process, including before the native
            // page is ready. Reading or saving it never requires vault polling.
            var value=new Dictionary<string,object>{{"code","settings"},{"schedule",current.GetSchedule()}};
            if(config!=null){var cached=CachedSettings(current);if(cached!=null)WriteIntegratedState(cached,"settings",current);}
            return value;
        }catch(Exception error){lastError=ErrorCode(error);return new {code=lastError};}
        finally{Release();}
    });}
    private static bool IsSettings(Dictionary<string,object> value)
    {string code=Word(value,"code");return code=="ready"||code=="saved"||code=="settings";}
    private void RememberSettings(Dictionary<string,object> value)
    {
        if(!IsSettings(value))return;
        lock(settingsGate) {
            settingsCache=new Dictionary<string,object>{{"code","settings"},{"name",Word(value,"name")},
                {"device",Word(value,"device")},{"effectiveDevice",Word(value,"effectiveDevice")},
                {"hasPassword",Flag(value,"hasPassword")},{"hasTotp",Flag(value,"hasTotp")}};
            settingsReadAt=monotonicNow();
        }
    }
    private Dictionary<string,object> CachedSettings(LstRuntime current)
    {
        Dictionary<string,object> value;
        lock(settingsGate){if(settingsCache==null)return null;value=new Dictionary<string,object>(settingsCache);}
        value["schedule"]=current.GetSchedule();value["api"]=ApiState(current,"status");return value;
    }
    private Dictionary<string,object> ReadSettings(LstRuntime current)
    {
        lock(settingsIoGate) {
            var value=current.GetSettings();RememberSettings(value);
            return IsSettings(value) ? CachedSettings(current) : value;
        }
    }
    private void RefreshSettingsLater(LstRuntime current)
    {
        lock(settingsGate) {
            if(settingsRefreshing || settingsCache==null || (frontendReady && (current.IsBusy ||
                (monotonicNow()-settingsReadAt)/(double)monotonicFrequency<30)))return;
            settingsRefreshing=true;
        }
        // Reserve managed ownership before returning the cached reply, so a
        // hot handover cannot dispose the runtime underneath the refresh.
        var acquired=Acquire();
        if(acquired!=current){if(acquired!=null)Release();lock(settingsGate)settingsRefreshing=false;return;}
        Task.Run(delegate {
            try {
                // Keep showing the last verified summary while the native
                // page recovers; only this background worker waits for it.
                if(!frontendReady){WaitForFrontend(current);return;}
                // Do not queue this optional read behind a foreground save.
                if(!Monitor.TryEnter(settingsIoGate))return;
                try {if(!disposed && frontendReady && !current.IsBusy){var value=ReadSettings(current);if(IsSettings(value))WriteIntegratedState(value,"settings",current);}}
                finally{Monitor.Exit(settingsIoGate);}
            }catch { /* Preserve the last verified summary on transient busy/failure. */ }
            finally{lock(settingsGate)settingsRefreshing=false;Release();}
        });
    }
    internal Task<object> Api(string action){return Task.Run<object>(delegate {
        if(action!="status" && action!="generate" && action!="copy" && action!="revoke")throw new ArgumentException();
        LstRuntime current=Acquire();if(current==null)return new {code=lastError??"service-paused"};
        try{return ApiState(current,action);}
        catch(Exception error){lastError=ErrorCode(error);return new {code=lastError};}
        finally{Release();}
    });}
    private Dictionary<string,object> ApiState(LstRuntime current,string action)
    {
        string code=SafeCode(current.ApiAction(action));
        string status=action=="status" ? code : SafeCode(current.ApiAction("status"));
        return new Dictionary<string,object>{{"code",code},{"enabled",status=="ready"},{"configured",status=="ready"||status=="disabled"},{"address","http://127.0.0.1:17844"}};
    }
    private LstRuntime Acquire(){lock(gate){if(disposed||!active||runtime==null)return null;operationCount++;return runtime;}}
    private void Release(){lock(gate)operationCount--;}

    private void StartBootstrap(LstRuntime current)
    {
        CancelBootstrap();
        bootstrapLifetime=new CancellationTokenSource();
        var cancellation=bootstrapLifetime.Token;frontendReady=false;bootstrapCode="starting";
        bootstrapTask=Task.Run(delegate {
            DateTime deadline=DateTime.UtcNow.AddSeconds(35);
            try {
                string nativeCode=EnsureNative();
                if(nativeCode!="running"){bootstrapCode=SafeCode(nativeCode);WriteIntegratedState(null,bootstrapCode,current);return;}
                while(!cancellation.IsCancellationRequested && DateTime.UtcNow<deadline) {
                    if((deadline-DateTime.UtcNow).TotalMilliseconds<8000)break;
                    // The hidden native page polls every five seconds. Query
                    // its current version before considering a UI replacement;
                    // a lost refresh acknowledgement is not proof of failure.
                    var diagnostic=ParseDiagnostic(current.RunCommand("diagnostics",8000));
                    if(cancellation.IsCancellationRequested)return;
                    if(diagnostic!=null && Word(diagnostic,"pageVersion")==bundle.Version && Word(diagnostic,"boot")=="frontend-initialized") {
                        int remaining=(int)Math.Max(0,(deadline-DateTime.UtcNow).TotalMilliseconds);
                        if(remaining==0)break;
                        var reading=Task.Run(()=>ReadSettings(current));
                        var completed=Task.WhenAny(reading,Task.Delay(remaining,cancellation)).GetAwaiter().GetResult();
                        if(completed!=reading) {
                            reading.ContinueWith(delegate(Task<Dictionary<string,object>> failed){failed.Exception.Handle(delegate{return true;});},TaskContinuationOptions.OnlyOnFaulted);
                            break;
                        }
                        var settings=reading.GetAwaiter().GetResult();
                        if(cancellation.IsCancellationRequested)return;
                        string code=Word(settings,"code");
                        if(code=="ready" || code=="saved" || code=="settings") {
                            frontendReady=true;bootstrapCode="ready";
                            WriteIntegratedState(settings,code,current);LstHostDiagnostics.Record(dataRoot,"frontend.embedded","ready",null);return;
                        }
                        bootstrapCode=SafeCode(code);WriteIntegratedState(settings,bootstrapCode,current);
                    } else if(diagnostic!=null && Word(diagnostic,"pageVersion")!=bundle.Version) {
                        if((deadline-DateTime.UtcNow).TotalMilliseconds<12000)break;
                        current.RunCommand("refresh-ui",12000);
                        // Always inspect the resulting page on the next pass,
                        // including when the side effect's ACK was unavailable.
                    }
                    if(cancellation.WaitHandle.WaitOne(200))return;
                }
                if(!cancellation.IsCancellationRequested){if(bootstrapCode=="starting")bootstrapCode="frontend-unavailable";WriteIntegratedState(null,bootstrapCode,current);LstHostDiagnostics.Record(dataRoot,"frontend.embedded","unavailable",null);}
            }catch(Exception error){if(!cancellation.IsCancellationRequested){bootstrapCode=ErrorCode(error);WriteIntegratedState(null,bootstrapCode,current);LstHostDiagnostics.Record(dataRoot,"frontend.embedded","failed",error);}}
        });
    }
    private void CancelBootstrap()
    {
        var lifetime=bootstrapLifetime;var pending=bootstrapTask;bootstrapLifetime=null;bootstrapTask=null;
        if(lifetime==null)return;
        lifetime.Cancel();
        if(pending!=null && !pending.IsCompleted)pending.ContinueWith(delegate{lifetime.Dispose();},TaskScheduler.Default);
        else lifetime.Dispose();
    }
    private bool WaitForFrontend(LstRuntime current)
    {
        Task pending;
        lock(gate) {
            if(disposed || !active || runtime!=current)return false;
            if(frontendReady && NativeState()=="running")return true;
            if(bootstrapTask==null || bootstrapTask.IsCompleted)StartBootstrap(current);
            pending=bootstrapTask;
        }
        pending.GetAwaiter().GetResult();
        return frontendReady && !disposed;
    }

    private void WriteIntegratedState(Dictionary<string,object> settings,string code,LstRuntime current)
    {
        try {
            lock(markerGate) {
                bool hasSettings=settings!=null && (Word(settings,"code")=="ready" || Word(settings,"code")=="saved" || Word(settings,"code")=="settings");
                string device=hasSettings ? Word(settings,"effectiveDevice") : "";
                string deviceHash=null;
                if(Regex.IsMatch(device,@"\A[0-9A-F]{32}\z"))using(var sha=SHA256.Create())deviceHash=Hex(sha.ComputeHash(Encoding.ASCII.GetBytes(device)));
                var api=current==null ? null : ApiState(current,"status");
                int pid;using(var process=Process.GetCurrentProcess())pid=process.Id;
                int? nativePid=null;bool hidden=false,bound=false;
                lock(nativeGate){if(native!=null && !native.HasExited){nativePid=native.Id;hidden=nativeTrayHidden;bound=StudioLstNativeJob.Bound(native);}}
                object schedule=null;
                if(hasSettings){object raw;if(settings.TryGetValue("schedule",out raw))schedule=SafeSchedule(raw);}
                int? shellPid;lock(shellGate)shellPid=explorerPid;
                var marker=new {schema=1,updatedUtc=DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture),hostPid=pid,nativePid=nativePid,
                    bundleVersion=bundle==null ? null : bundle.Version,ready=frontendReady,code=SafeCode(code),hasSettings=hasSettings,
                    hasAccount=hasSettings && !String.IsNullOrEmpty(Word(settings,"name")),hasPassword=hasSettings && Flag(settings,"hasPassword"),hasTotp=hasSettings && Flag(settings,"hasTotp"),
                    effectiveDeviceSha256=deviceHash,schedule=schedule,
                    api=new {enabled=Flag(api,"enabled"),configured=Flag(api,"configured")},nativeTrayHidden=hidden,jobBound=bound,
                    lifecycleObservers=lifecycleAttached,explorerPid=shellPid,heartbeatClock="stopwatch"};
                StudioLstMigration.CheckedDirectory(dataRoot);
                string target=Path.Combine(dataRoot,"integrated-state.json"),temporary=target+"."+Guid.NewGuid().ToString("N")+".tmp";
                try {
                    File.WriteAllText(temporary,json.Serialize(marker),new UTF8Encoding(false));
                    if(File.Exists(target)){StudioLstMigration.CheckedFile(target,16384);File.Replace(temporary,target,null);}else File.Move(temporary,target);
                }finally{if(File.Exists(temporary))File.Delete(temporary);}
            }
        }catch { /* This metadata never participates in authentication or startup. */ }
    }
    private static object SafeSchedule(object value)
    {
        var config=value as Dictionary<string,object>;if(config==null)return null;
        string mode=Word(config,"mode"),start=Word(config,"start"),end=Word(config,"end");object advance,days;
        if((mode!="always"&&mode!="daily") || !Regex.IsMatch(start,@"\A(?:[01][0-9]|2[0-3]):[0-5][0-9]\z") ||
            !Regex.IsMatch(end,@"\A(?:[01][0-9]|2[0-3]):[0-5][0-9]\z") || !config.TryGetValue("advance",out advance) || !(advance is int) || (int)advance<1 || (int)advance>60 ||
            !config.TryGetValue("weekdays",out days) || days is string || !(days is IEnumerable))return null;
        var weekdays=new List<int>();foreach(object day in (IEnumerable)days){if(!(day is int)||(int)day<0||(int)day>6||weekdays.Contains((int)day)||weekdays.Count==7)return null;weekdays.Add((int)day);}
        return new {mode=mode,start=start,end=end,advance=(int)advance,weekdays=weekdays};
    }
    private static bool Flag(Dictionary<string,object> values,string name){object value;return values!=null&&values.TryGetValue(name,out value)&&value is bool&&(bool)value;}

    private byte[] LoadKey()
    {
        string path=Path.Combine(dataRoot,"lst-control-key.dpapi");
        if(!File.Exists(path)) {
            byte[] clear=new byte[32],encrypted=null;
            try {
                using(var random=RandomNumberGenerator.Create())random.GetBytes(clear);
                encrypted=ProtectedData.Protect(clear,KeyEntropy,DataProtectionScope.CurrentUser);
                using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(encrypted,0,encrypted.Length);file.Flush(true);}
            }finally{Array.Clear(clear,0,clear.Length);if(encrypted!=null)Array.Clear(encrypted,0,encrypted.Length);}
        }
        StudioLstMigration.CheckedFile(path,4096);
        byte[] key=ProtectedData.Unprotect(File.ReadAllBytes(path),KeyEntropy,DataProtectionScope.CurrentUser);
        if(key.Length==32)return key;
        Array.Clear(key,0,key.Length);throw new CryptographicException();
    }

    private string NativeState()
    {
        lock(nativeGate) {
            if(native!=null) {
                try {
                    if(!native.HasExited)return "running";
                    if(lastNativeState!="exited" || lastNativePid!=native.Id)LstHostDiagnostics.RecordNative("exited",native.Id,true,native.ExitCode);
                    lastNativeState="exited";lastNativePid=native.Id;frontendReady=false;
                    return "not-running";
                }catch(InvalidOperationException){}
                native.Dispose();native=null;
            }
            native=FindNative();nativeTrayHidden=false;
            if(native==null)frontendReady=false;else AttachNativeJob();
            return native==null ? "not-running" : "running";
        }
    }
    private int NativePid(){lock(nativeGate){return NativeState()=="running" && native!=null ? native.Id : 0;}}
    private string EnsureNative()
    {
        lock(nativeGate) {
            if(NativeState()=="running")return "running";
            if(native!=null){native.Dispose();native=null;}
            string started=LstEmbeddedNative.Start(bundle.EngineDirectory,dataRoot);
            if(started!="started" && started!="already-running" && started!="running")return started;
            DateTime deadline=DateTime.UtcNow.AddSeconds(8);
            do {native=FindNative();if(native!=null){nativeTrayHidden=false;AttachNativeJob();WriteNativeReceipt(native);HideNativeTray();return "running";}Thread.Sleep(100);}while(DateTime.UtcNow<deadline);
            return "host-unavailable";
        }
    }
    private Process FindNative()
    {
        if(bundle==null)return null;
        string bundles=Path.GetFullPath(Path.Combine(dataRoot,"Bundles"))+Path.DirectorySeparatorChar;
        using(var identity=WindowsIdentity.GetCurrent())
        using(var self=Process.GetCurrentProcess())
        foreach(var process in Process.GetProcessesByName("lst-desktop")) {
            bool keep=false;
            try {
                if(process.HasExited || process.SessionId!=self.SessionId || identity.User==null)continue;
                string path=Path.GetFullPath(process.MainModule.FileName);
                if(!path.StartsWith(bundles,StringComparison.OrdinalIgnoreCase) || !LstDesktopStartup.MatchesProcess(process.Id,path,identity.User))continue;
                StudioLstMigration.CheckedFile(path,64*1024*1024);
                using(var file=File.OpenRead(path))using(var sha=SHA256.Create())
                    if(Hex(sha.ComputeHash(file))!=bundle.EngineSha256)continue;
                IntPtr handle=process.Handle;if(process.HasExited)continue;
                keep=true;return process;
            }catch(InvalidOperationException){}catch(Win32Exception){}catch(IOException){}
            finally{if(!keep)process.Dispose();}
        }
        return null;
    }
    private void WriteNativeReceipt(Process process)
    {
        try {
            string target=Path.Combine(dataRoot,"engine-owner.json"),temporary=target+".tmp";
            var value=new {schema=1,pid=process.Id,startUtcTicks=process.StartTime.ToUniversalTime().Ticks,
                path=process.MainModule.FileName,sha256=bundle.EngineSha256};
            File.WriteAllText(temporary,json.Serialize(value),new UTF8Encoding(false));
            if(File.Exists(target))File.Replace(temporary,target,null);else File.Move(temporary,target);
        }catch{}
    }
    private void HideNativeTray()
    {
        if(nativeTrayHidden||native==null||native.HasExited)return;
        nativeTrayHidden=LstEmbeddedTray.Hide(native.Id,native.MainModule.FileName,bundle.EngineSha256,native.StartTime.ToUniversalTime().Ticks);
    }
    private void AttachNativeJob()
    {
        if(!StudioLstNativeJob.Attach(native))LstHostDiagnostics.Record(dataRoot,"native.job","unavailable",null);
    }
    private void AttachLifecycle()
    {
        lock(lifecycleGate) {
            if(lifecycleAttached)return;
            try {
                lifecycle.SessionEnding+=SessionEnding;
                lifecycle.SessionEnded+=SessionEnded;
                lifecycle.PowerModeChanged+=PowerModeChanged;
                lifecycle.DomainUnhandled+=DomainUnhandled;
                lifecycle.ProcessExit+=ProcessExitObserved;
                lifecycleAttached=true;
            }catch(Exception error){DetachLifecycle();LstHostDiagnostics.Record(dataRoot,"host.system-events","unavailable",error);}
        }
    }
    private void DetachLifecycle()
    {
        lock(lifecycleGate) {
            lifecycleAttached=false;
            foreach(Action detach in new Action[]{
                ()=>lifecycle.SessionEnding-=SessionEnding,()=>lifecycle.SessionEnded-=SessionEnded,
                ()=>lifecycle.PowerModeChanged-=PowerModeChanged,()=>lifecycle.DomainUnhandled-=DomainUnhandled,
                ()=>lifecycle.ProcessExit-=ProcessExitObserved}) {
                try{detach();}catch(Exception error){LstHostDiagnostics.Record(dataRoot,"host.system-events","detach-failed",error);}
            }
        }
    }
    private void SessionEnding(object sender,SessionEndingEventArgs args)
    {
        if(!active || disposed || !lifecycleAttached)return;
        // SessionEnding can be cancelled by another application. Do not record
        // it as a confirmed shutdown, alter Cancel, or stop any Tool feature.
        LstHostDiagnostics.Record(dataRoot,"os.session-ending",args.Reason==SessionEndReasons.Logoff ? "logoff" : "shutdown",null);
    }
    private void SessionEnded(object sender,SessionEndedEventArgs args)
    {
        if(!active || disposed || !lifecycleAttached)return;
        Interlocked.Exchange(ref confirmedSessionEnd,args.Reason==SessionEndReasons.Logoff ? 1 : 2);
        LstHostDiagnostics.Record(dataRoot,"os.session-ended",args.Reason==SessionEndReasons.Logoff ? "logoff" : "shutdown",null);
        WriteHeartbeat(true,"session-ended");
    }
    private void PowerModeChanged(object sender,PowerModeChangedEventArgs args)
    {
        if(!active || disposed || !lifecycleAttached || (args.Mode!=PowerModes.Suspend && args.Mode!=PowerModes.Resume))return;
        LstHostDiagnostics.Record(dataRoot,"os.power",args.Mode==PowerModes.Suspend ? "suspend" : "resume",null);
        ObserveShell(false);WriteHeartbeat(true,null);
    }
    private void DomainUnhandled(object sender,UnhandledExceptionEventArgs args)
    {
        if(!active || disposed || !lifecycleAttached)return;
        LstHostDiagnostics.Record(dataRoot,"host.unhandled",args.IsTerminating ? "terminating" : "continuing",args.ExceptionObject as Exception);
        WriteHeartbeat(true,args.IsTerminating ? "terminating" : null);
    }
    private void ProcessExitObserved(object sender,EventArgs args)
    {
        if(!active || disposed || !lifecycleAttached)return;
        // Observation only: do not mark a clean stop, close the owner or native
        // engine, or interfere with the Tool's existing exception policy.
        LstHostDiagnostics.Record(dataRoot,"host.process-exit","observed",null);
        WriteHeartbeat(true,"process-exit-observed");
    }
    private void ObserveShell(bool force)
    {
        try {
            lock(shellGate) {
                int? pid;string state=shell.Observe(out pid);explorerPid=pid;
                if(state!=null || force)LstHostDiagnostics.RecordShell(state??(pid.HasValue ? "available" : "missing"),pid);
            }
        }catch(Exception error){LstHostDiagnostics.Record(dataRoot,"shell.observe","unavailable",error);}
    }
    private void WriteHeartbeat(bool force,string hostState)
    {
        lock(nativeGate)lock(heartbeatGate) {
            long stamp=monotonicNow();
            if(!force && heartbeatWritten && stamp>=heartbeatAt && stamp-heartbeatAt<monotonicFrequency*30)return;
            heartbeatAt=stamp;heartbeatWritten=true;
            LstHostDiagnostics.Heartbeat(hostState??(active ? "running" : "stopping"),lastNativeState??"not-observed",lastNativePid);
        }
    }
    internal void RecordTaskbar()
    {
        if(!active || disposed)return;
        Observe();LstHostDiagnostics.Record(dataRoot,"shell.taskbar-created","observed",null);WriteHeartbeat(true,null);
    }
    private string ExitReason(System.Windows.Forms.CloseReason reason)
    {
        int ended=Interlocked.CompareExchange(ref confirmedSessionEnd,0,0);
        if(ended!=0)return ended==1 ? "os-logoff" : "os-shutdown";
        switch(reason) {
            case System.Windows.Forms.CloseReason.WindowsShutDown:return "os-session-close";
            case System.Windows.Forms.CloseReason.TaskManagerClosing:return "task-manager-close";
            case System.Windows.Forms.CloseReason.ApplicationExitCall:return "application-exit";
            case System.Windows.Forms.CloseReason.FormOwnerClosing:case System.Windows.Forms.CloseReason.MdiFormClosing:return "owner-close";
            case System.Windows.Forms.CloseReason.UserClosing:return "tool-exit";
            default:return "application-loop-ended";
        }
    }
    private void Observe()
    {
        if(!active||disposed)return;
        try {
            lock(nativeGate) {
                string state;int? pid=null,exitCode=null;bool observed=false;
                if(native!=null) {
                    pid=native.Id;
                    if(native.HasExited){state="exited";observed=true;exitCode=native.ExitCode;}
                    else {state="running";HideNativeTray();}
                }else {state=NativeState();if(native!=null)pid=native.Id;}
                if(state!=lastNativeState || pid!=lastNativePid){LstHostDiagnostics.RecordNative(state,pid,observed,exitCode);lastNativeState=state;lastNativePid=pid;}
                ObserveShell(false);WriteHeartbeat(false,null);
            }
        }catch(Exception error){LstHostDiagnostics.Record(dataRoot,"native.observe","unavailable",error);}
    }

    internal void Exit(System.Windows.Forms.CloseReason closeReason=System.Windows.Forms.CloseReason.UserClosing)
    {
        lock(gate) {
            if(disposed)return;
            string reason=ExitReason(closeReason);
            LstHostDiagnostics.Record(dataRoot,"host.exit-request",reason,null);
            lock(nativeGate) {
                if(NativeState()=="running" && native!=null) {
                    // This retained handle was opened only after checking the
                    // same-user/session path and the embedded engine hash.
                    try{native.Kill();if(native.WaitForExit(4000)){LstHostDiagnostics.RecordNative("exited",native.Id,true,native.ExitCode);lastNativeState="exited";lastNativePid=native.Id;}}
                    catch(InvalidOperationException){}catch(Win32Exception error){LstHostDiagnostics.Record(dataRoot,"native.stop","failed",error);}
                }
            }
            try{StopManaged(reason);}
            finally{StudioLstNativeJob.Close();disposed=true;}
        }
    }
    public void Dispose()
    {
        lock(gate){if(disposed)return;try{if(active)StopManaged("runtime-dispose");}finally{DetachLifecycle();disposed=true;}}
    }
    private sealed class Services:LstHostServices
    {
        private readonly StudioLstService owner;
        internal Services(StudioLstService owner){this.owner=owner;}
        public override string HealthFields(){return "\"hostBuild\":\"studio-embedded\",\"runtimeVersion\":\""+owner.bundle.Version+"\",\"reloadState\":\"current\"";}
        public override void RequestReload(){LstHostDiagnostics.Record(owner.dataRoot,"runtime.reload","studio-managed",null);if(owner.requestReload!=null)owner.requestReload();}
        public override string RefreshFrontend(){if(owner.requestFrontend==null)return null;owner.requestFrontend();return "accepted";}
        public override void RecordDiagnostic(string phase,string state,Exception error){LstHostDiagnostics.Record(owner.dataRoot,phase,state,error);}
    }
    private Dictionary<string,object> Parse(string value){if(String.IsNullOrEmpty(value)||value.Length>65536)return null;return json.Deserialize<Dictionary<string,object>>(value);}
    private static Dictionary<string,object> ParseDiagnostic(string code)
    {
        var match=Diagnostic.Match(code??"");if(!match.Success)return null;
        return new Dictionary<string,object>{{"code","diagnostics"},{"pageVersion",match.Groups[1].Value=="unknown" ? null : "v"+match.Groups[1].Value.Replace('p','.')},
            {"screen",match.Groups[2].Value},{"renewal",match.Groups[3].Value},{"boot",match.Groups[4].Value},
            {"updateAvailable",match.Groups[5].Value=="1"},{"oneClickAvailable",match.Groups[6].Value=="1"},{"vaultAvailable",match.Groups[7].Value=="1"}};
    }
    private static string Word(Dictionary<string,object> value,string name){object found;return value!=null&&value.TryGetValue(name,out found)&&found is string ? (string)found : "";}
    private static string SafeCode(string value){return value!=null&&Regex.IsMatch(value,@"\A[a-z][a-z0-9-]{0,63}\z") ? value : "unavailable";}
    private static string ErrorCode(Exception error){var known=error as StudioLstException;return known!=null ? SafeCode(known.Code) : error is ArgumentException||error is InvalidDataException ? "settings-invalid" : error is CryptographicException ? "key-unavailable" : "unavailable";}
    private static string Hex(byte[] bytes){return BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();}
}

// Injectable event source permits deterministic metadata tests without sending
// a real logoff/shutdown/power notification or changing exception policy.
internal interface IStudioLstLifecycleEvents
{
    event SessionEndingEventHandler SessionEnding;
    event SessionEndedEventHandler SessionEnded;
    event PowerModeChangedEventHandler PowerModeChanged;
    event UnhandledExceptionEventHandler DomainUnhandled;
    event EventHandler ProcessExit;
}
internal sealed class StudioLstSystemEvents:IStudioLstLifecycleEvents
{
    public event SessionEndingEventHandler SessionEnding {add{SystemEvents.SessionEnding+=value;}remove{SystemEvents.SessionEnding-=value;}}
    public event SessionEndedEventHandler SessionEnded {add{SystemEvents.SessionEnded+=value;}remove{SystemEvents.SessionEnded-=value;}}
    public event PowerModeChangedEventHandler PowerModeChanged {add{SystemEvents.PowerModeChanged+=value;}remove{SystemEvents.PowerModeChanged-=value;}}
    public event UnhandledExceptionEventHandler DomainUnhandled {add{AppDomain.CurrentDomain.UnhandledException+=value;}remove{AppDomain.CurrentDomain.UnhandledException-=value;}}
    public event EventHandler ProcessExit {add{AppDomain.CurrentDomain.ProcessExit+=value;}remove{AppDomain.CurrentDomain.ProcessExit-=value;}}
}

// A raw non-inheritable kernel handle is deliberately retained in AppDomain data
// across replacement assemblies. The OS also closes it if the Tool is killed,
// so the hidden engine cannot outlive its sole managed API/UI owner.
internal static class StudioLstNativeJob
{
    private const string Slot="Camp168QrStudio.Lst.NativeJob.v1";
    private static readonly object Sync=String.Intern(Slot+".lock");
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern IntPtr CreateJobObject(IntPtr security,string name);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool SetInformationJobObject(IntPtr job,int info,IntPtr value,uint length);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool IsProcessInJob(IntPtr process,IntPtr job,out bool result);
    [DllImport("kernel32.dll")]private static extern bool CloseHandle(IntPtr handle);
    [StructLayout(LayoutKind.Sequential)]private struct Limits {
        internal long ProcessTime,JobTime;internal uint Flags;internal UIntPtr MinimumWorkingSet,MaximumWorkingSet;
        internal uint ActiveProcesses;internal UIntPtr Affinity;internal uint Priority,Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]private struct IoCounters {
        internal ulong ReadOperations,WriteOperations,OtherOperations,ReadBytes,WriteBytes,OtherBytes;
    }
    [StructLayout(LayoutKind.Sequential)]private struct Extended {
        internal Limits Basic;internal IoCounters Io;internal UIntPtr ProcessMemory,JobMemory,PeakProcessMemory,PeakJobMemory;
    }
    internal static bool Attach(Process process)
    {
        if(process==null)return false;
        lock(Sync) {
            object saved=AppDomain.CurrentDomain.GetData(Slot);IntPtr job=saved is IntPtr ? (IntPtr)saved : IntPtr.Zero;
            if(job==IntPtr.Zero) {
                job=CreateJobObject(IntPtr.Zero,null);if(job==IntPtr.Zero)return false;
                var limits=new Extended {Basic=new Limits {Flags=0x2000}};
                int size=Marshal.SizeOf(typeof(Extended));IntPtr memory=Marshal.AllocHGlobal(size);
                try {
                    Marshal.StructureToPtr(limits,memory,false);
                    if(!SetInformationJobObject(job,9,memory,(uint)size)){CloseHandle(job);return false;}
                }finally{Marshal.FreeHGlobal(memory);}
                AppDomain.CurrentDomain.SetData(Slot,job);
            }
            bool included;
            return IsProcessInJob(process.Handle,job,out included)&&included || AssignProcessToJobObject(job,process.Handle);
        }
    }
    internal static void Close()
    {
        lock(Sync) {
            object saved=AppDomain.CurrentDomain.GetData(Slot);
            AppDomain.CurrentDomain.SetData(Slot,IntPtr.Zero);
            if(saved is IntPtr && (IntPtr)saved!=IntPtr.Zero)CloseHandle((IntPtr)saved);
        }
    }
    internal static bool Bound(Process process)
    {
        lock(Sync) {
            object saved=AppDomain.CurrentDomain.GetData(Slot);bool included;
            return process!=null && saved is IntPtr && (IntPtr)saved!=IntPtr.Zero && IsProcessInJob(process.Handle,(IntPtr)saved,out included)&&included;
        }
    }
}
