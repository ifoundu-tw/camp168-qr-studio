using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class StudioForm
{
    private LstIntegration lstIntegration;
    private Form lstOwner;
    private StudioLstEntry lstEntryHook;
    private System.Windows.Forms.Timer lstFrontendTimer;
    private int lstFrontendQueued,lstFrontendReplies;
    private bool lstFrontendRunning;
    private LstIntegration LstClient {get{return lstIntegration??(lstIntegration=new LstIntegration(Program.AppData,QueueLstReload,QueueLstFrontend));}}

    private async Task ActivateLstService()
    {
        var owner=TopLevel ? this : Parent as Form;
        if(owner==null || owner.IsDisposed)throw new InvalidOperationException();
        var client=LstClient;
        await Task.Run(()=>client.Activate());
        if(IsDisposed || owner.IsDisposed){LstClient.Exit();throw new OperationCanceledException();}
        if(lstOwner==null) {
            lstOwner=owner;lstOwner.FormClosed+=LstOwnerClosed;
            lstEntryHook=new StudioLstEntry(owner,OpenLstPage,delegate{if(lstIntegration!=null)lstIntegration.RecordTaskbar();});
        }
        ScheduleLstFrontend();
    }
    private void PauseLstService()
    {
        if(lstIntegration!=null)lstIntegration.Suspend();
        DetachLstOwner();
    }
    private void DetachLstOwner()
    {
        if(lstFrontendTimer!=null){lstFrontendTimer.Stop();lstFrontendTimer.Dispose();lstFrontendTimer=null;}
        Interlocked.Exchange(ref lstFrontendQueued,0);
        if(lstEntryHook!=null){lstEntryHook.Dispose();lstEntryHook=null;}
        if(lstOwner!=null){lstOwner.FormClosed-=LstOwnerClosed;lstOwner=null;}
    }
    private void LstOwnerClosed(object sender,FormClosedEventArgs args)
    {
        try{if(lstIntegration!=null)lstIntegration.Exit(args.CloseReason);}
        finally{DetachLstOwner();}
    }
    private void DisposeLstService()
    {
        bool exiting=lstOwner!=null && (lstOwner.IsDisposed || lstOwner.Disposing);
        DetachLstOwner();
        if(lstIntegration==null)return;
        try{if(exiting)lstIntegration.Exit();}
        finally{lstIntegration.Dispose();lstIntegration=null;}
    }
    private void QueueLstReload()
    {
        var owner=lstOwner;
        if(owner==null || owner.IsDisposed || !owner.IsHandleCreated)return;
        try{owner.BeginInvoke(new Action(async delegate {
            try {
                var method=owner.GetType().GetMethod("CheckInstalled",BindingFlags.Instance|BindingFlags.NonPublic);
                var task=method==null ? null : method.Invoke(owner,null) as Task;
                if(task!=null)await task;
            }catch(Exception error){LstHostDiagnostics.Record(Path.Combine(Program.AppData,"Lst"),"runtime.reload","failed",error);}
        }));}catch(InvalidOperationException){}
    }
    private void BeginLstFrontendReply(){Interlocked.Increment(ref lstFrontendReplies);}
    private void EndLstFrontendReply(){if(Interlocked.Decrement(ref lstFrontendReplies)==0)ScheduleLstFrontend();}
    private void QueueLstFrontend()
    {
        if(Interlocked.CompareExchange(ref lstFrontendQueued,1,0)!=0)return;
        ScheduleLstFrontend();
    }
    private void ScheduleLstFrontend()
    {
        var owner=lstOwner;
        if(Interlocked.CompareExchange(ref lstFrontendQueued,0,0)==0 || owner==null || owner.IsDisposed || !owner.IsHandleCreated)return;
        try{owner.BeginInvoke(new Action(delegate {
            if(IsDisposed || !serving || !Program.Active || lstOwner!=owner || Interlocked.CompareExchange(ref lstFrontendReplies,0,0)!=0 ||
                Interlocked.CompareExchange(ref lstFrontendQueued,0,0)==0)return;
            if(lstFrontendTimer!=null || lstFrontendRunning)return;
            // UI callers are acknowledged by OnMessage before this timer is
            // armed; public API callers have already received their ACK.
            lstFrontendTimer=new System.Windows.Forms.Timer {Interval=150};
            lstFrontendTimer.Tick+=async delegate {
                var timer=lstFrontendTimer;lstFrontendTimer=null;if(timer!=null){timer.Stop();timer.Dispose();}
                lstFrontendRunning=true;
                try{await RefreshToolFrontend();}
                finally{lstFrontendRunning=false;Interlocked.Exchange(ref lstFrontendQueued,0);}
            };
            lstFrontendTimer.Start();
        }));}catch(InvalidOperationException){}
    }
    private async void OpenLstPage()
    {
        var owner=lstOwner;if(owner==null||owner.IsDisposed)return;
        owner.Show();if(owner.WindowState==FormWindowState.Minimized)owner.WindowState=FormWindowState.Normal;owner.Activate();
        try{await view.CoreWebView2.ExecuteScriptAsync("document.querySelector('[data-category=lst]')?.click()");}catch{}
    }

    private async Task<object> HandleLstMessage(string action,Dictionary<string,object> message)
    {
        try {
            switch(action) {
                case "lstState":return await LstClient.State();
                case "lstGetSettings":return await LstClient.Settings();
                case "lstGetSchedule":return await LstClient.Schedule();
                case "lstSaveLogin":return await LstClient.SaveLogin(LstText(message,"account",256),LstText(message,"password",1024),LstText(message,"totp",4096),LstText(message,"device",32));
                case "lstSaveSchedule":return await LstClient.SaveSchedule(LstSchedule(message));
                case "lstApiStatus":return await LstClient.Api("status");
                case "lstApiGenerate":return await LstClient.Api("generate");
                case "lstApiCopy":return await LstClient.Api("copy");
                case "lstApiRevoke":return await LstClient.Api("revoke");
                case "lstEnsure":return await LstClient.Operate("ensure");
                case "lstRenew":return await LstClient.Operate("renew");
                case "lstRefresh":return await LstClient.Operate("refresh");
                case "lstReload":return await LstClient.Operate("reload");
                case "lstEvents":return LstClient.Events();
                case "lstOpenLogs":return LstClient.OpenLogs();
                case "lstTrayState":return DesktopManager.TrayState(LstClient.Configured);
                default:throw new ArgumentException();
            }
        }catch(ArgumentException){return new {code="settings-invalid"};}
        catch(UnauthorizedAccessException){throw new MomoError("無法讀取雷神塔的本機設定，請使用原 Windows 帳戶。");}
        catch(IOException){throw new MomoError("雷神塔的本機資料暫時無法存取。");}
    }
    private static string LstText(Dictionary<string,object> message,string name,int maximum)
    {
        object value;if(!message.TryGetValue(name,out value))return "";
        var text=value as string;if(text==null||text.Length>maximum)throw new ArgumentException();return text;
    }
    private string LstSchedule(Dictionary<string,object> message)
    {
        object value;if(!message.TryGetValue("enabled",out value)||!(value is bool))throw new ArgumentException();
        if(!(bool)value)return "null";
        string mode=LstText(message,"mode",6),start=LstText(message,"start",5),end=LstText(message,"end",5);
        object advance,days;
        if(!message.TryGetValue("advance",out advance)||!(advance is int)||!message.TryGetValue("weekdays",out days)||days is string)throw new ArgumentException();
        var sequence=days as IEnumerable;if(sequence==null)throw new ArgumentException();
        var weekdays=new List<int>();foreach(object day in sequence){if(!(day is int)||weekdays.Count>=7)throw new ArgumentException();weekdays.Add((int)day);}
        return json.Serialize(new {mode=mode,start=start,end=end,advance=(int)advance,weekdays=weekdays});
    }
    private void ReportTrayIntegration(){if(desktopOrganizer!=null)desktopOrganizer.SetLstConfigured(lstIntegration!=null && lstIntegration.Configured);}
}

// The existing fixed shell can receive this registered message through the
// runtime hook. Explicit --lst launches show this page without authenticating.
internal sealed class StudioLstEntry:NativeWindow,IDisposable
{
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]private static extern int RegisterWindowMessage(string name);
    internal static readonly int OpenMessage=RegisterWindowMessage("Camp168QrStudio.OpenLST.v1");
    internal static readonly int TaskbarMessage=RegisterWindowMessage("TaskbarCreated");
    private readonly Form owner;private readonly Action open,taskbar;
    internal StudioLstEntry(Form owner,Action open,Action taskbar=null){this.owner=owner;this.open=open;this.taskbar=taskbar;owner.HandleCreated+=Created;owner.HandleDestroyed+=Destroyed;if(owner.IsHandleCreated)AssignHandle(owner.Handle);}
    private void Created(object sender,EventArgs args){if(Handle==IntPtr.Zero)AssignHandle(owner.Handle);}
    private void Destroyed(object sender,EventArgs args){if(Handle!=IntPtr.Zero)ReleaseHandle();}
    protected override void WndProc(ref Message message){if(message.Msg==OpenMessage){open();message.Result=IntPtr.Zero;return;}if(message.Msg==TaskbarMessage && taskbar!=null)taskbar();base.WndProc(ref message);}
    public void Dispose(){owner.HandleCreated-=Created;owner.HandleDestroyed-=Destroyed;if(Handle!=IntPtr.Zero)ReleaseHandle();}
}
