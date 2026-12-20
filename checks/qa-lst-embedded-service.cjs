'use strict';
const test=require('node:test'),assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path');
const {execFileSync}=require('node:child_process');
const fixture=String.raw`
using System;using System.Collections.Generic;using System.Diagnostics;using System.IO;using System.Linq;using System.Reflection;using System.Security.Cryptography;using System.Security.Principal;using System.Text;using System.Threading;using System.Web.Script.Serialization;using Microsoft.Win32;
internal static class LstEmbeddedAssets {
 internal sealed class Bundle{internal string EngineDirectory,EnginePath,FrontendPath,Version,EngineSha256;}
 internal static Bundle Prepare(string root){string dir=Path.Combine(root,"Bundles","fixture");string engine=Path.Combine(dir,"lst-desktop.exe");using(var file=File.OpenRead(engine))using(var sha=SHA256.Create())return new Bundle{EngineDirectory=dir,EnginePath=engine,FrontendPath=Path.Combine(dir,"frontend-update.json"),Version="v1.0.0",EngineSha256=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant()};}
}
public abstract class LstHostServices{public abstract string HealthFields();public abstract void RequestReload();public abstract void RecordDiagnostic(string a,string b,Exception e);public virtual string RefreshFrontend(){return null;}}
internal static class LstHostDiagnostics{
 internal static readonly List<string> Events=new List<string>(),Ends=new List<string>();internal static int Heartbeats;internal static int? Explorer;internal static string LastHeartbeatNative;
 internal static void BeginSession(string a,string b,string c,int d){Explorer=null;}internal static void Record(string a,string b,string c,Exception d){lock(Events)Events.Add(b+"|"+c+(d==null?"":"|"+d.GetType().FullName));}internal static void RecordNative(string a,int? b,bool c,int? d){}internal static void Heartbeat(string a,string b,int? c){LastHeartbeatNative=b;Interlocked.Increment(ref Heartbeats);}internal static void EndSession(string a,int b){lock(Ends)Ends.Add(a);}
 internal static void RecordShell(string state,int? pid){Explorer=pid;lock(Events)Events.Add("shell.state|"+state+"|"+pid);}internal static int Count(string text){lock(Events)return Events.Count(value=>value.StartsWith(text,StringComparison.Ordinal));}
}
internal sealed class LifecycleEvents:IStudioLstLifecycleEvents{
 public event SessionEndingEventHandler SessionEnding;public event SessionEndedEventHandler SessionEnded;public event PowerModeChangedEventHandler PowerModeChanged;public event UnhandledExceptionEventHandler DomainUnhandled;public event EventHandler ProcessExit;
 private static int Count(Delegate value){return value==null?0:value.GetInvocationList().Length;}internal int Subscribers{get{return Count(SessionEnding)+Count(SessionEnded)+Count(PowerModeChanged)+Count(DomainUnhandled)+Count(ProcessExit);}}
 internal bool Ending(SessionEndReasons reason,bool cancel){var args=new SessionEndingEventArgs(reason){Cancel=cancel};if(SessionEnding!=null)SessionEnding(this,args);return args.Cancel;}internal void Ended(SessionEndReasons reason){if(SessionEnded!=null)SessionEnded(this,new SessionEndedEventArgs(reason));}internal void Power(PowerModes mode){if(PowerModeChanged!=null)PowerModeChanged(this,new PowerModeChangedEventArgs(mode));}
 internal void Unhandled(){if(DomainUnhandled!=null)DomainUnhandled(this,new UnhandledExceptionEventArgs(new InvalidOperationException("private-fixture-exception-message"),true));}internal void Exited(){if(ProcessExit!=null)ProcessExit(this,EventArgs.Empty);}
}
internal static class LstEmbeddedNative{internal static int Starts;internal static string Start(string engine,string data){Starts++;using(var p=Process.Start(new ProcessStartInfo(Path.Combine(engine,"lst-desktop.exe")){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden})){}return "started";}}
internal static class LstEmbeddedTray{internal static bool Hide(int pid,string path,string hash,long started){return true;}}
internal static class LstDesktopStartup{internal static bool MatchesProcess(int pid,string path,SecurityIdentifier owner){using(var process=Process.GetProcessById(pid))using(var identity=WindowsIdentity.GetCurrent())return identity.User==owner&&String.Equals(process.MainModule.FileName,path,StringComparison.OrdinalIgnoreCase);}}
internal sealed class LstRuntime{
 internal static int SettingsReads,LoginSaves,ScheduleSaves;internal static ManualResetEvent SettingsWait,SettingsEntered;internal static object ScheduleValue;internal bool IsBusy{get{return Busy;}}
 internal static bool Busy;internal static int Resumes,Starts,Stops,Refreshes,AuthenticationCalls,LastOperationBudget;internal static readonly Queue<string> OperationCodes=new Queue<string>();internal static LstHostServices Host;internal static string PageVersion="1p0p0",SettingsCode="ready";internal void StartEmbedded(byte[] key,string data,string engine,LstHostServices services,Func<string> state,Func<string> ensure,Func<int> pid=null){Starts++;Host=services;Array.Clear(key,0,key.Length);}internal bool TryQuiesce(){return !Busy;}internal void Resume(){Resumes++;}internal void Stop(){Stops++;}
 internal string RunCommand(string command,int budget=110000){if(command=="health")return "{\"code\":\"health\",\"nativeState\":\"running\"}";if(command=="diagnostics")return "diag--"+PageVersion+"--loggedin--ready--frontend-initialized--111";if(command=="refresh-ui"){CheckBudget(budget);Interlocked.Increment(ref Refreshes);PageVersion="1p0p0";return "unavailable";}if(command=="login"||command=="ensure-access"||command=="renew-once"||command=="scheduled-access"){Interlocked.Increment(ref AuthenticationCalls);LastOperationBudget=budget;lock(OperationCodes){if(OperationCodes.Count>0)return OperationCodes.Dequeue();}}return "renewed";}
 private static void CheckBudget(int budget){if(budget<12000)throw new Exception("Refresh budget shorter than native poll cycle");}
 internal Dictionary<string,object> GetSettings(){Interlocked.Increment(ref SettingsReads);if(SettingsEntered!=null)SettingsEntered.Set();if(SettingsWait!=null&&!SettingsWait.WaitOne(5000))throw new Exception("fixture-settings-timeout");return new Dictionary<string,object>{{"code",SettingsCode},{"name",LoginSaves==0?"fixture":"saved-fixture-"+LoginSaves},{"device",""},{"effectiveDevice",new string('A',32)},{"hasPassword",true},{"hasTotp",true},{"schedule",ScheduleValue}};}
 internal Dictionary<string,object> SaveLogin(string a,string b,string c,string d){Interlocked.Increment(ref LoginSaves);return GetSettings();}internal object GetSchedule(){return ScheduleValue;}internal string SaveSchedule(string data){Interlocked.Increment(ref ScheduleSaves);ScheduleValue=data=="null"?null:new JavaScriptSerializer().DeserializeObject(data);return "saved";}internal string ApiAction(string action){return "ready";}
}
internal static class Fixture{
 static void Check(bool okay,string message){if(!okay)throw new Exception(message);}
 static string Json(object value){return new JavaScriptSerializer().Serialize(value);}
 static int Main(string[] args){try{if(args.Length>2){Abrupt(args[0],args[1]);return 0;}Migration(args[0]);Service(args[0],args[1]);Console.WriteLine("ALL-PASSED");return 0;}catch(Exception e){Console.Error.WriteLine(e.GetType().Name+": "+e.Message);return 1;}}
 static void Abrupt(string root,string engine){string profile=Path.Combine(root,"abrupt"),data=Path.Combine(profile,"Lst"),bundle=Path.Combine(data,"Bundles","fixture");Directory.CreateDirectory(bundle);File.Copy(engine,Path.Combine(bundle,"lst-desktop.exe"));File.WriteAllText(Path.Combine(data,"migration.json"),"{\"schema\":1,\"complete\":true}");new StudioLstService(profile,delegate{}).Activate();Environment.Exit(0);}
 static void Migration(string root){
  string source=Path.Combine(root,"legacy"),target=Path.Combine(root,"migrated");Directory.CreateDirectory(Path.Combine(source,"執行資料","WebView2-v2-local","Default"));
  File.WriteAllBytes(Path.Combine(source,"lst-control-key.dpapi"),new byte[]{1,2,3});File.WriteAllBytes(Path.Combine(source,"lst-external-api.dpapi"),new byte[]{4,5,6});
  File.WriteAllText(Path.Combine(source,"執行資料","schedule.json"),"{\"schema\":1,\"config\":null}");File.WriteAllText(Path.Combine(source,"執行資料","WebView2-v2-local","Default","Preferences"),"fixture-profile");
  StudioLstMigration.Prepare(target,source);Check(File.ReadAllBytes(Path.Combine(target,"lst-control-key.dpapi")).SequenceEqual(new byte[]{1,2,3}),"Pairing key changed during migration");
  Check(File.ReadAllText(Path.Combine(target,"執行資料","WebView2-v2-local","Default","Preferences"))=="fixture-profile","Profile not preserved");
  string renamed=source+"-unavailable";Directory.Move(source,renamed);StudioLstMigration.Prepare(target,source);Check(File.Exists(Path.Combine(target,"migration.json")),"Completed migration still depends on legacy");
  string conflict=Path.Combine(root,"conflict");Directory.CreateDirectory(conflict);File.WriteAllBytes(Path.Combine(conflict,"lst-control-key.dpapi"),new byte[]{9});bool rejected=false;try{StudioLstMigration.Prepare(conflict,renamed);}catch(InvalidDataException){rejected=true;}Check(rejected && File.ReadAllBytes(Path.Combine(conflict,"lst-control-key.dpapi"))[0]==9,"Conflicting local data overwritten");
 }
 static void Service(string root,string engine){
  string profile=Path.Combine(root,"profile"),data=Path.Combine(profile,"Lst"),bundle=Path.Combine(data,"Bundles","fixture");Directory.CreateDirectory(bundle);File.Copy(engine,Path.Combine(bundle,"lst-desktop.exe"));File.WriteAllText(Path.Combine(data,"migration.json"),"{\"schema\":1,\"complete\":true}");
  StudioLstService old=null,next=null;Process child=null;
  try{
   int frontendCalls=0,reloadCalls=0;int? explorer=111;long clock=0;var lifecycle=new LifecycleEvents();old=new StudioLstService(profile,()=>reloadCalls++,()=>frontendCalls++,lifecycle,()=>explorer,()=>clock,1000);old.Activate();Check(LstEmbeddedNative.Starts==1,"Embedded native did not start exactly once");
   old.Activate();Check(lifecycle.Subscribers==5&&LstHostDiagnostics.Explorer==111,"Lifecycle attached twice or initial Explorer PID was not recorded");
   var observe=typeof(StudioLstService).GetMethod("Observe",BindingFlags.Instance|BindingFlags.NonPublic);int beats=LstHostDiagnostics.Heartbeats;clock=29999;observe.Invoke(old,null);Check(LstHostDiagnostics.Heartbeats==beats,"Heartbeat used wall time instead of monotonic threshold");clock=30000;observe.Invoke(old,null);Check(LstHostDiagnostics.Heartbeats==beats+1,"Monotonic 30-second heartbeat was not written");
   explorer=null;old.RecordTaskbar();explorer=222;old.RecordTaskbar();Check(LstHostDiagnostics.Explorer==222&&LstHostDiagnostics.Count("shell.state|restarted|222")==1&&LstHostDiagnostics.Count("shell.taskbar-created|observed")==2,"Taskbar/Explorer metadata was not preserved");
   Check(lifecycle.Ending(SessionEndReasons.Logoff,true),"SessionEnding cancellation was modified");lifecycle.Power(PowerModes.Suspend);lifecycle.Power(PowerModes.Resume);lifecycle.Unhandled();lifecycle.Exited();
   Check(old.Active&&LstRuntime.AuthenticationCalls==0&&LstHostDiagnostics.Count("os.power|suspend")==1&&LstHostDiagnostics.Count("os.power|resume")==1&&LstHostDiagnostics.Count("host.unhandled|terminating")==1&&LstHostDiagnostics.Count("host.process-exit|observed")==1,"OS/domain observations changed policy or duplicated callbacks");
   var owner=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(data,"engine-owner.json")));child=Process.GetProcessById(Convert.ToInt32(owner["pid"]));int pid=child.Id;
   Check(StudioLstNativeJob.Attach(child),"Native job could not protect the hidden process lifetime");
   Check(Json(old.State().GetAwaiter().GetResult()).Contains("loggedin"),"Direct runtime diagnostics not translated");
   Check(Json(old.Settings().GetAwaiter().GetResult()).Contains("\"code\":\"settings\""),"Settings success not normalized");
   Check(LstRuntime.SettingsReads==1,"Settings immediately repeated the bootstrap vault read");
   SettingsLatency(old,ref clock);
   Check(LstRuntime.Refreshes==0&&LstRuntime.AuthenticationCalls==0,"Current diagnostic/settings unnecessarily refreshed or authenticated");
   Check(Json(old.Operate("refresh").GetAwaiter().GetResult()).Contains("accepted")&&frontendCalls==1,"UI refresh did not use the visible frontend callback");
   Check(LstRuntime.Host.RefreshFrontend()=="accepted"&&frontendCalls==2,"Public API refresh callback did not reach the visible Tool frontend");
   Check(Json(old.Operate("reload").GetAwaiter().GetResult()).Contains("accepted")&&reloadCalls==1&&frontendCalls==2&&LstRuntime.Refreshes==0&&LstRuntime.AuthenticationCalls==0,"Visible refresh was mixed with native bootstrap, authentication, or runtime reload");
   foreach(string operation in new[]{"ensure","renew","login"}) {
    int count=LstRuntime.AuthenticationCalls;LstRuntime.OperationCodes.Enqueue("busy");LstRuntime.OperationCodes.Enqueue("renewed");
    Check(Json(old.Operate(operation).GetAwaiter().GetResult()).Contains("renewed")&&LstRuntime.AuthenticationCalls==count+2&&LstRuntime.LastOperationBudget<=110000,"Direct busy request did not retry once within its total operation budget");
   }
   foreach(string code in new[]{"unknown","cooldown"}) {
    int count=LstRuntime.AuthenticationCalls;LstRuntime.OperationCodes.Enqueue(code);LstRuntime.OperationCodes.Enqueue("renewed");
    Check(Json(old.Operate("ensure").GetAwaiter().GetResult()).Contains(code)&&LstRuntime.AuthenticationCalls==count+1&&LstRuntime.OperationCodes.Count==1,"Uncertain or cooldown request was replayed");LstRuntime.OperationCodes.Clear();
   }
   LstRuntime.AuthenticationCalls=0;
   string marker=File.ReadAllText(Path.Combine(data,"integrated-state.json"));Check(marker.Contains("\"hasSettings\":true")&&marker.Contains("\"hasTotp\":true")&&marker.Contains("\"jobBound\":true")&&marker.Contains("\"lifecycleObservers\":true")&&marker.Contains("\"heartbeatClock\":\"stopwatch\"")&&!marker.Contains("fixture")&&!marker.Contains(new string('A',32)),"Integrated diagnostics leaked identity or lost verified flags");
   string logs=Path.Combine(data,"執行資料","lifecycle");Directory.CreateDirectory(logs);
   File.WriteAllText(Path.Combine(logs,"2026-12-17.jsonl"),"{\"utc\":\"2026-12-17T01:00:00Z\",\"event\":\"native.state\",\"state\":\"old\",\"password\":\"private-fixture\"}\n");
   File.WriteAllText(Path.Combine(logs,"2026-12-17-001.jsonl"),"{\"utc\":\"2026-12-17T02:00:00Z\",\"event\":\"host.exit\",\"state\":\"new\",\"totp\":\"private-fixture\"}\n");
   using(var adapter=new LstIntegration(profile,delegate{})){string events=Json(adapter.Events());Check(events.IndexOf("new",StringComparison.Ordinal)<events.IndexOf("old",StringComparison.Ordinal)&&!events.Contains("private-fixture"),"Event ordering or secret allowlist failed");}
   LstRuntime.Busy=true;int resumes=LstRuntime.Resumes;bool busy=false;try{old.Suspend();}catch(StudioLstException){busy=true;}Check(busy&&old.Active&&LstRuntime.Resumes>resumes&&lifecycle.Subscribers==5,"Busy handover left old runtime quiesced or detached live logging");LstRuntime.Busy=false;
   old.Suspend();Check(!child.HasExited&&!old.Active&&lifecycle.Subscribers==0,"Hot pause killed native or retained listeners/logging delegates");int power=LstHostDiagnostics.Count("os.power|resume");lifecycle.Power(PowerModes.Resume);Check(LstHostDiagnostics.Count("os.power|resume")==power,"Suspended module still observed OS events");LstRuntime.PageVersion="0p9p0";next=new StudioLstService(profile,delegate{},null,lifecycle,()=>explorer,()=>clock,1000);next.Activate();old.Dispose();old=null;Check(lifecycle.Subscribers==5&&LstHostDiagnostics.Explorer==222,"Hot replacement duplicated events or lost Explorer snapshot");
   Check(!child.HasExited&&LstEmbeddedNative.Starts==1,"Replacement restarted native instead of attaching same PID");
   Check(Json(next.Settings().GetAwaiter().GetResult()).Contains("\"code\":\"settings\"")&&LstRuntime.Refreshes==1&&LstRuntime.AuthenticationCalls==0,"Lost refresh acknowledgement prevented readiness, repeated refresh, or authenticated");
   Check(lifecycle.Ending(SessionEndReasons.Logoff,true),"New module changed cancellable session notification");next.Exit(System.Windows.Forms.CloseReason.UserClosing);next=null;Check(child.WaitForExit(4000),"True exit left owned native running");Check(LstRuntime.Starts==2&&LstRuntime.Stops==2&&lifecycle.Subscribers==0&&LstHostDiagnostics.Ends.Last()=="tool-exit"&&LstHostDiagnostics.LastHeartbeatNative=="exited","Managed exit inferred shutdown, lost observed native exit, or leaked callbacks");
   child.Dispose();child=null;LstRuntime.SettingsCode="failed";next=new StudioLstService(profile,delegate{},null,lifecycle,()=>explorer,()=>clock,1000);next.Activate();
   owner=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(data,"engine-owner.json")));child=Process.GetProcessById(Convert.ToInt32(owner["pid"]));
   DateTime until=DateTime.UtcNow.AddSeconds(2);Dictionary<string,object> failed=null;do{failed=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(data,"integrated-state.json")));if(Object.Equals(failed["code"],"failed"))break;Thread.Sleep(20);}while(DateTime.UtcNow<until);
   Check(Object.Equals(failed["code"],"failed")&&Object.Equals(failed["ready"],false)&&Object.Equals(failed["hasSettings"],false),"Failed settings read incorrectly marked frontend ready or lost its typed code");
   int failedReads=LstRuntime.SettingsReads;var scheduleClock=Stopwatch.StartNew();Check(Json(next.Schedule().GetAwaiter().GetResult()).Contains("\"code\":\"settings\"")&&scheduleClock.ElapsedMilliseconds<500&&LstRuntime.SettingsReads==failedReads,"Managed schedule waited for failed native bootstrap");
   Check(LstRuntime.AuthenticationCalls==0&&LstRuntime.Refreshes==1,"Settings read failure caused authentication or unnecessary UI replacement");
   var exitReason=typeof(StudioLstService).GetMethod("ExitReason",BindingFlags.Instance|BindingFlags.NonPublic);Check(Object.Equals(exitReason.Invoke(next,new object[]{System.Windows.Forms.CloseReason.WindowsShutDown}),"os-session-close"),"Confirmed FormClosed OS reason was lost");lifecycle.Ended(SessionEndReasons.SystemShutdown);next.Exit(System.Windows.Forms.CloseReason.WindowsShutDown);next=null;Check(LstHostDiagnostics.Ends.Last()=="os-shutdown"&&lifecycle.Subscribers==0,"Confirmed SessionEnded reason or shutdown detach was lost");LstRuntime.SettingsCode="ready";
  }finally{if(next!=null)next.Exit();if(old!=null)old.Exit();if(child!=null){try{if(!child.HasExited)child.Kill();}finally{child.Dispose();}}}
 }
 static void SettingsLatency(StudioLstService service,ref long clock){
  var entered=new ManualResetEvent(false);var release=new ManualResetEvent(false);LstRuntime.SettingsEntered=entered;LstRuntime.SettingsWait=release;
  try{
   clock+=30000;var watch=Stopwatch.StartNew();Check(Json(service.Settings().GetAwaiter().GetResult()).Contains("fixture")&&watch.ElapsedMilliseconds<500,"Cached login summary waited for native polling");
   Check(entered.WaitOne(2000),"Expired cache did not refresh in the background");int reads=LstRuntime.SettingsReads;
   var requests=Enumerable.Range(0,12).Select(i=>service.Settings()).ToArray();Check(System.Threading.Tasks.Task.WaitAll(requests,1000)&&LstRuntime.SettingsReads==reads,"Concurrent reads duplicated or waited for an in-flight native refresh");
   watch.Restart();Check(Json(service.Schedule().GetAwaiter().GetResult()).Contains("\"code\":\"settings\"")&&watch.ElapsedMilliseconds<500,"Schedule read waited for native settings refresh");
   string config="{\"mode\":\"daily\",\"start\":\"09:00\",\"end\":\"19:00\",\"advance\":60,\"weekdays\":[1,2,3,4,5]}";watch.Restart();Check(Json(service.SaveSchedule(config).GetAwaiter().GetResult()).Contains("09:00")&&watch.ElapsedMilliseconds<500&&LstRuntime.SettingsReads==reads,"Schedule save re-read the native vault");
   LstRuntime.SettingsCode="failed";release.Set();DateTime until=DateTime.UtcNow.AddSeconds(2);var refreshing=typeof(StudioLstService).GetField("settingsRefreshing",BindingFlags.NonPublic|BindingFlags.Instance);while((bool)refreshing.GetValue(service)&&DateTime.UtcNow<until)Thread.Sleep(10);
   Check(!(bool)refreshing.GetValue(service),"Background refresh ownership was not released");LstRuntime.Busy=true;watch.Restart();Check(Json(service.Settings().GetAwaiter().GetResult()).Contains("fixture")&&watch.ElapsedMilliseconds<500,"Failed refresh poisoned verified summary");LstRuntime.Busy=false;LstRuntime.SettingsCode="ready";
   LstRuntime.SettingsWait=null;LstRuntime.SettingsEntered=null;Check(Json(service.SaveLogin("fixture","","","").GetAwaiter().GetResult()).Contains("saved-fixture"),"Login save did not update summary cache");int savedReads=LstRuntime.SettingsReads;Check(Json(service.Settings().GetAwaiter().GetResult()).Contains("saved-fixture")&&LstRuntime.SettingsReads==savedReads,"Login save reply was replaced by stale summary or another native read");
   entered.Reset();release.Reset();LstRuntime.SettingsWait=release;LstRuntime.SettingsEntered=entered;clock+=30000;service.Settings().GetAwaiter().GetResult();Check(entered.WaitOne(2000),"Refresh/save overlap was not exercised");
   var saving=service.SaveLogin("fixture","","","");Check(!saving.Wait(30),"Login save bypassed native settings serialization");watch.Restart();service.Schedule().GetAwaiter().GetResult();Check(watch.ElapsedMilliseconds<500,"Schedule waited behind login save");release.Set();Check(Json(saving.GetAwaiter().GetResult()).Contains("saved-fixture-2"),"Overlapping save was not acknowledged");Check(Json(service.Settings().GetAwaiter().GetResult()).Contains("saved-fixture-2"),"Older background read overwrote newer login save");
   DateTime settled=DateTime.UtcNow.AddSeconds(2);while((bool)refreshing.GetValue(service)&&DateTime.UtcNow<settled)Thread.Sleep(10);entered.Reset();release.Reset();typeof(StudioLstService).GetField("frontendReady",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(service,false);watch.Restart();service.Settings().GetAwaiter().GetResult();Check(watch.ElapsedMilliseconds<500&&entered.WaitOne(2000),"Cached read blocked or did not recover a lost native page in the background");release.Set();settled=DateTime.UtcNow.AddSeconds(2);while((bool)refreshing.GetValue(service)&&DateTime.UtcNow<settled)Thread.Sleep(10);Check(!(bool)refreshing.GetValue(service),"Recovery refresh retained managed ownership");
   var cache=(Dictionary<string,object>)typeof(StudioLstService).GetField("settingsCache",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(service);Check(cache.Keys.OrderBy(x=>x).SequenceEqual(new[]{"code","device","effectiveDevice","hasPassword","hasTotp","name"}.OrderBy(x=>x)),"Settings cache included secrets or stale schedule state");
  }finally{release.Set();LstRuntime.SettingsWait=null;LstRuntime.SettingsEntered=null;LstRuntime.SettingsCode="ready";LstRuntime.Busy=false;entered.Dispose();release.Dispose();}
 }
}`;

test('embedded LST migrates once, replaces managed ownership, and retains the verified native PID', {skip:process.platform!=='win32'},()=>{
 const base=path.join(__dirname,'.test-cache');fs.mkdirSync(base,{recursive:true});const directory=fs.mkdtempSync(path.join(base,'embedded-'));
 const compiler=path.join(process.env.WINDIR,'Microsoft.NET/Framework64/v4.0.30319/csc.exe');
 try{
  const engineSource=path.join(directory,'engine.cs'),engine=path.join(directory,'fixture-engine.exe');
  fs.writeFileSync(engineSource,'using System.Threading;internal static class Engine{static void Main(){Thread.Sleep(300000);}}');
  execFileSync(compiler,['/nologo','/target:winexe','/out:'+engine,engineSource],{windowsHide:true,stdio:'pipe'});
  const fixtureSource=path.join(directory,'fixture.cs'),fixtureExe=path.join(directory,'fixture.exe');fs.writeFileSync(fixtureSource,fixture);
  const desktop=path.resolve(__dirname,'../desktop');
  try{execFileSync(compiler,['/nologo','/target:exe','/out:'+fixtureExe,'/r:System.Core.dll','/r:System.Security.dll','/r:System.Web.Extensions.dll','/r:System.Windows.Forms.dll',fixtureSource,path.join(desktop,'StudioLstMigration.cs'),path.join(desktop,'StudioLstService.cs'),path.join(desktop,'LstIntegration.cs'),path.join(desktop,'LstCore/LstShellLifetime.cs')],{windowsHide:true,stdio:'pipe',encoding:'utf8'});}catch(error){throw new Error(error.stdout||error.stderr||error.message);}
  const output=execFileSync(fixtureExe,[directory,engine],{windowsHide:true,encoding:'utf8',timeout:25000});assert.match(output,/ALL-PASSED/);
  execFileSync(fixtureExe,[directory,engine,'abrupt'],{windowsHide:true,encoding:'utf8',timeout:10000});
  const owner=JSON.parse(fs.readFileSync(path.join(directory,'abrupt/Lst/engine-owner.json'),'utf8'));
  let exists=true;for(let attempt=0;attempt<30;attempt++){try{process.kill(owner.pid,0);}catch{exists=false;break;}Atomics.wait(new Int32Array(new SharedArrayBuffer(4)),0,0,50);}
  assert.equal(exists,false,'Abrupt Tool termination left its invisible native process alive');
 }finally{assert.equal(path.dirname(fs.realpathSync(directory)),fs.realpathSync(base));fs.rmSync(directory,{recursive:true,force:true,maxRetries:3});}
});
