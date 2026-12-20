'use strict';
const test=require('node:test');
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const os=require('node:os');
const {execFileSync}=require('node:child_process');

const fixture=String.raw`
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
internal sealed class MomoError:Exception{internal MomoError(string text):base(text){}}
// This fixture exercises the real tray/owner lifecycle with desktop features
// disabled. Any attempt to start or mutate a native desktop must fail the
// fixture process immediately, including calls swallowed by product handlers.
internal sealed class NativeDesktopSnapshot{
    public object[] Groups=new object[0];
    public string State="stopped",Notice="";
    public bool Running=false,Pending=false,LayoutLocked=false;
    public int Pid=0;
}
internal sealed class NativeDesktopSession:IDisposable{
    internal NativeDesktopSession(Form owner,string profile,Action changed){}
    private static void Unexpected(){Console.Error.WriteLine("Tray fixture attempted native desktop access");Environment.Exit(99);}
    internal NativeDesktopSnapshot Snapshot(){return new NativeDesktopSnapshot();}
    internal void Poll(){} internal void Stop(){} public void Dispose(){}
    internal void Start(){Unexpected();} internal void Create(string title){Unexpected();}
    internal void Rename(string id,string title){Unexpected();} internal void Remove(string id){Unexpected();}
    internal void Auto(){Unexpected();} internal void SetLayoutLocked(bool locked){Unexpected();}
    internal void SetColor(string id,string color){Unexpected();} internal void SetOpacity(string id,double opacity){Unexpected();}
}
internal sealed class Owner:Form{
    internal bool updateHandoff=false;
    internal Owner(){Opacity=0;ShowInTaskbar=false;}
    internal bool ClosingReason(CloseReason reason){var e=new FormClosingEventArgs(reason,false);base.OnFormClosing(e);return e.Cancel;}
}
internal static class Fixture{
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window,int message,IntPtr w,IntPtr l);
    private static readonly JavaScriptSerializer Json=new JavaScriptSerializer();
    private static void Check(bool okay,string message){if(!okay)throw new Exception(message);}
    [STAThread] private static int Main(string[] args){
        try{Tray(args[0]);Console.WriteLine("ALL-PASSED");return 0;}
        catch(Exception error){Console.Error.WriteLine(error.GetType().Name+": "+error.Message);return 1;}
    }
    private static void Tray(string root){
        var owner=new Owner();var manager=new DesktopOrganizer(owner,Path.Combine(root,"tray-profile"),delegate{});
        Exception failed=null;
        owner.Shown+=delegate{owner.BeginInvoke(new Action(delegate{
            try{
                IntPtr original=owner.Handle;manager.Activate();manager.SetLstConfigured(true);
                Check(Json.Serialize(manager.TrayState(true)).Contains("\"trayReady\":true"),"Tray not ready with no desktop groups");
                int taskbars=0;var entry=new StudioLstEntry(owner,delegate{},()=>taskbars++);
                SendMessage(owner.Handle,StudioLstEntry.TaskbarMessage,IntPtr.Zero,IntPtr.Zero);Check(taskbars==1&&owner.Handle==original,"Taskbar metadata did not reuse the owner HWND");
                entry.Dispose();SendMessage(owner.Handle,StudioLstEntry.TaskbarMessage,IntPtr.Zero,IntPtr.Zero);Check(taskbars==1,"Old TaskbarCreated callback survived detach");
                entry=new StudioLstEntry(owner,delegate{},()=>taskbars++);SendMessage(owner.Handle,StudioLstEntry.TaskbarMessage,IntPtr.Zero,IntPtr.Zero);Check(taskbars==2&&owner.Handle==original,"Hot TaskbarCreated hook duplicated callbacks or recreated the window");entry.Dispose();
                owner.Close();Check(!owner.IsDisposed && !owner.Visible && owner.Handle==original,"User close should hide same HWND");
                owner.Show();Check(owner.Handle==original,"Restore changed HWND");
                Check(!owner.ClosingReason(CloseReason.WindowsShutDown),"OS shutdown blocked");
                Check(!owner.ClosingReason(CloseReason.TaskManagerClosing),"Task manager close blocked");
                owner.updateHandoff=true;Check(!owner.ClosingReason(CloseReason.UserClosing),"Update handoff blocked");owner.updateHandoff=false;
                SendMessage(owner.Handle,0x112,new IntPtr(0xf060),IntPtr.Zero);
                Check(!owner.Visible && !owner.IsDisposed && owner.Handle==original,"SC_CLOSE should hide same HWND");
                manager.Suspend();Check(Json.Serialize(manager.TrayState(true)).Contains("\"trayReady\":false"),"Old tray remains after suspend");
                manager.Dispose();manager=new DesktopOrganizer(owner,Path.Combine(root,"tray-profile"),delegate{});manager.Activate();
                Check(Json.Serialize(manager.TrayState(true)).Contains("\"trayReady\":true"),"New tray not attached after hot swap");
                string collision=Path.Combine(root,"tray-profile","DesktopOrganizer","state.json");Directory.CreateDirectory(collision);
                typeof(DesktopOrganizer).GetField("dirty",BindingFlags.NonPublic|BindingFlags.Instance).SetValue(manager,true);
                bool saveFailed=false;try{manager.Suspend();}catch(MomoError){saveFailed=true;}
                Check(saveFailed && Json.Serialize(manager.TrayState(true)).Contains("\"trayReady\":false"),"Failed persistence leaked old tray or closing handlers");
                manager.Dispose();Directory.Delete(collision);manager=new DesktopOrganizer(owner,Path.Combine(root,"tray-profile"),delegate{});manager.Activate();
                owner.Show();manager.ExitOwner();Check(owner.IsDisposed,"Explicit exit did not close owner");
            }catch(Exception error){failed=error;manager.Suspend();owner.Dispose();}
        }));};
        Application.Run(owner);manager.Dispose();if(failed!=null)throw failed;
    }
}`;

test('Close-to-tray keeps the HWND and safely replaces its module hooks', {timeout:30000},()=>{
  const tempRoot=path.resolve(__dirname,'..','.test-cache');fs.mkdirSync(tempRoot,{recursive:true});
  const dir=fs.mkdtempSync(path.join(tempRoot,'studio-lst-test-'));
  try{
    const file=path.join(dir,'Fixture.cs');fs.writeFileSync(file,fixture,'utf8');
    const exe=path.join(dir,'Fixture.exe');
    const desktop=path.resolve(__dirname,'..','desktop');
    const bridge=fs.readFileSync(path.join(desktop,'LstBridge.cs'),'utf8'),entryStart=bridge.indexOf('internal sealed class StudioLstEntry:');assert.ok(entryStart>0);
    const entry=path.join(dir,'Entry.cs');fs.writeFileSync(entry,'using System;using System.Windows.Forms;using System.Runtime.InteropServices;\n'+bridge.slice(entryStart),'utf8');
    const framework=path.join(process.env.WINDIR,'Microsoft.NET','Framework64','v4.0.30319');
    execFileSync(path.join(framework,'csc.exe'),[
      '/nologo','/target:exe','/platform:x64','/codepage:65001','/out:'+exe,
      '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll','/r:System.Security.dll','/r:System.Net.Http.dll','/r:System.Xaml.dll',
      ...['WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll','WindowsFormsIntegration.dll'].map(name=>'/r:'+path.join(framework,'WPF',name)),
      path.join(desktop,'DesktopOrganizer.cs'),path.join(desktop,'NoteSurface.cs'),file,entry,
    ],{windowsHide:true,encoding:'utf8'});
    const result=execFileSync(exe,[dir],{windowsHide:true,encoding:'utf8',timeout:20000});assert.match(result,/ALL-PASSED/);
  }finally{
    const resolved=fs.realpathSync(dir);assert.equal(path.dirname(resolved),fs.realpathSync(tempRoot));assert.match(path.basename(resolved),/^studio-lst-test-/);
    fs.rmSync(resolved,{recursive:true,force:true,maxRetries:3});
    if(fs.readdirSync(tempRoot).length===0)fs.rmdirSync(tempRoot);
  }
});
