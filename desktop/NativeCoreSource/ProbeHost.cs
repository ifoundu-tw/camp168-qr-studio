using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Yue.DesktopCore;

[assembly: System.Reflection.AssemblyTitle("美工必備小工具 桌面核心 · by yue")]
[assembly: System.Reflection.AssemblyVersion("2.0.0.8")]
[assembly: System.Reflection.AssemblyFileVersion("2.0.0.8")]

internal static partial class ProbeProgram
{
    internal static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16*1024*1024 };
    [STAThread] static int Main(string[] args)
    {
        string output = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"runs","run-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Process.GetCurrentProcess().Id);
        for(int i=0;i+1<args.Length;i++) if(args[i]=="--output") output=Path.GetFullPath(args[i+1]);
        Directory.CreateDirectory(output);
        try
        {
            if(args.Contains("--guardian")) return Guard(args,output);
            if(args.Contains("--service")) return RunService(args,output);
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            var form = new ProbeHost(args.Contains("--selftest")||args.Contains("--crash-test"),args.Contains("--crash-test"),output);
            Application.Run(form); return form.ExitCode;
        }
        catch(Exception error) { Write(output,"fatal.json",new {ok=false,error=error.ToString()}); return 1; }
    }
    internal static void Write(string output,string leaf,object data)
    {
        string path=Path.Combine(output,leaf),pending=path+".pending";
        File.WriteAllText(pending,Json.Serialize(data),new UTF8Encoding(false));
        if(File.Exists(path))File.Replace(pending,path,null);else File.Move(pending,path);
    }
    internal static int Guard(string[] args,string output)
    {
        int claim=Array.IndexOf(args,"--desktop-claim");
        if(claim<0)return GuardCore(args,output);
        uint explorer=UInt32.Parse(args[claim+1]);
        using(var mutex=new Mutex(false,"Local\\YueDesktopCore.Desktop."+explorer))
        {
            bool owned=false;
            try
            {
                try{owned=mutex.WaitOne(4000);}catch(AbandonedMutexException){owned=true;}
                Write(output,"guardian-ready.json",new {ok=owned,explorerPid=explorer,guardianPid=Process.GetCurrentProcess().Id});
                if(!owned)return 2;
                return GuardCore(args,output);
            }
            finally{if(owned)mutex.ReleaseMutex();}
        }
    }
    static int GuardCore(string[] args,string output)
    {
        int index=Array.IndexOf(args,"--guardian"),pid=Int32.Parse(args[index+1]);
        try { using(var process=Process.GetProcessById(pid))process.WaitForExit(); }catch(ArgumentException){}
        string scopePath=Path.Combine(output,"guardian-scope.json");
        if(!File.Exists(scopePath))
        { Write(output,"guardian-pending.json",new {ok=false,reason="缺少原生核心生命週期資料，保留復原日誌。"});return 2; }
        var scope=Json.Deserialize<NativeGuardianScope>(File.ReadAllText(scopePath));
        var gate=NativeGuardianGate.WaitForStop(scope,15000);
        Write(output,"guardian-native-stop.json",gate);
        if(!gate.SafeToRestore)
        { Write(output,"guardian-pending.json",new {ok=false,reason="原生核心尚未確認停止，保留復原日誌。",gate});return 2; }
        if(GuardianCompletionVerified(output))return 0;
        string journalPath=Path.Combine(output,"layout-journal.json");
        for(int attempt=0;attempt<15;attempt++)
        {
            try
            {
                if(!File.Exists(journalPath))
                {Write(output,"guardian-pending.json",new {ok=false,reason="缺少可核對的復原日誌與安全收據，無法自動解除工作階段。"});return 2;}
                using(var shell=ShellDesktop.Connect())
                using(var journal=DesktopLayoutJournal.Load(journalPath))
                {
                    var snapshot=shell.Capture(); journal.ReconcileStoppedPositions(snapshot);
                    var saved=Json.Deserialize<DesktopLayoutJournal.Document>(File.ReadAllText(journalPath));
                    var plan=shell.RestoreManagedPositions(journal);
                    bool external=(snapshot.folderFlags&5)!=0||plan.skipped.Values.Any(s=>s.Contains("使用者")||s.Contains("最後套用"));
                    bool flags=shell.RestoreManagedLayoutFlags(journal,external);
                    var after=shell.Capture();bool flagsVerified=flags||(after.folderFlags&5)==(saved.originalFolderFlags&5)||external;
                    CleanupFixtures(output,pid);
                    Write(output,"guardian-result.json",new {ok=true,restored=plan.positions.Count,skipped=plan.skipped,flags,flagsVerified,attempt});
                    return 0;
                }
            }
            catch(Exception error) { Write(output,"guardian-retry.json",new {attempt,error=error.Message}); Thread.Sleep(500); }
        }
        return 2;
    }
    // Called only after owner exit AND NativeStopGate.SafeToRestore.
    internal static bool GuardianCompletionVerified(string output)
    {
        var recovery=ReadGuardianReceipt(Path.Combine(output,"recovery-complete.json"));
        var clean=ReadGuardianReceipt(Path.Combine(output,"clean-exit.json"));
        return ReceiptFlag(recovery,"safe")&&ReceiptFlag(recovery,"nativeStopped")&&(ReceiptFlag(recovery,"positionsRestored")||ReceiptFlag(recovery,"noMutation"))||
            ReceiptFlag(clean,"detached")&&ReceiptFlag(clean,"restoreComplete");
    }
    static bool ReceiptFlag(Dictionary<string,object> value,string key)
    {object result;return value!=null&&value.TryGetValue(key,out result)&&result is bool&&(bool)result;}
    static Dictionary<string,object> ReadGuardianReceipt(string path)
    {
        try{return File.Exists(path)&&new FileInfo(path).Length<=65536?Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(path)):null;}
        catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}catch(ArgumentException){return null;}catch(InvalidOperationException){return null;}
    }
    internal static void CleanupFixtures(string output,int ownerPid)
    {
        string file=Path.Combine(output,"fixtures.json");if(!File.Exists(file))return;
        var paths=Json.Deserialize<string[]>(File.ReadAllText(file));
        string desktop=Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)).TrimEnd('\\');
        foreach(string candidate in paths)
        {
            string path=Path.GetFullPath(candidate),name=Path.GetFileName(path);
            if(!String.Equals(Path.GetDirectoryName(path).TrimEnd('\\'),desktop,StringComparison.OrdinalIgnoreCase))continue;
            if(name!="桌面核心驗證_A_"+ownerPid+".txt"&&name!="桌面核心驗證_B_"+ownerPid+".txt"&&name!="桌面核心驗證_C_"+ownerPid+".txt")continue;
            if(File.Exists(path)&&File.ReadAllText(path)=="YueNativeDesktopCore fixture "+ownerPid)File.Delete(path);
        }
    }
}

internal sealed partial class ProbeHost : Form
{
    sealed class Group
    {
        public int id,x,y,width,height,rowOffset; public string title,color=AutoClassifier.DefaultColor;
        public double opacity=AutoClassifier.DefaultOpacity;
        public List<string> members=new List<string>();
    }
    readonly bool selfTest;
    readonly bool crashTest;
    readonly string output;
    readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer { Interval=16 };
    readonly List<Group> groups=new List<Group>();
    readonly List<string> fixtures=new List<string>();
    readonly List<object> checks=new List<object>();
    readonly List<NativeCoreEvent> gestureTraces=new List<NativeCoreEvent>();
    readonly Label label=new Label { Dock=DockStyle.Fill,Padding=new Padding(16),AutoSize=false };
    ShellDesktop shell; DesktopLayoutJournal journal; NativeCoreClient core;
    NativeGuardianScope guardianScope;
    DesktopSnapshot baseline,current;
    HashSet<string> knownHidden=new HashSet<string>(StringComparer.Ordinal);
    readonly HashSet<string> startupLogicalMembers=new HashSet<string>(StringComparer.Ordinal);
    bool viewportInitialized;
    List<NativeCoreGroup> lastSourceGroups;
    List<NativeCoreItem> lastSourceItems;
    bool viewportRefreshPending;
    DateTime viewportRetryAfter;
    long viewportCommitSerial;
    DesktopSnapshot iconDragBefore;
    Dictionary<int,List<string>> iconDragOrder;
    Dictionary<int,AutoClassifier.Area> iconDragBounds;
    Dictionary<int,int> iconDragRows;
    bool layoutLocked,wasIconDragActive,pendingHasInsertion,iconDragBaselineFrozen,iconDragBaselineFresh;
    int pendingInsertionTarget,pendingInsertionIndex,pendingInsertionSnapshot;
    bool pendingIconDrop,pendingDropFallback;
    DateTime pendingDropDue,pendingDropRetryUntil;
    int pendingDropX,pendingDropY,pendingDropIndex;
    readonly Dictionary<string,Point> ungroupedDropPositions=new Dictionary<string,Point>(StringComparer.Ordinal);
    DesktopDragSession dragSession;
    Group dragGroup;
    int dragOriginX,dragOriginY,dragSteps;
    readonly List<double> dragMoveMs=new List<double>();
    readonly List<DesktopDragTiming> dragStageTimings=new List<DesktopDragTiming>();
    readonly List<object> dragMeasurements=new List<object>();
    List<DesktopPosition> performanceAnchors;
    bool stopping,finished,externalMoves,wasLeftDown,dirty,inTick,tickQueued,menuActive;
    DateTime startedAt,nextCapture,nextStatus,phaseStarted,nextPerformanceStep;
    int nextGroup=1,phase,attachPaintCount,performanceStep,performanceFrameX,performanceFrameY,verifySequence;
    string fixtureA,fixtureB,fixtureC;
    string lastGestureMessage="右鍵拖曳可自由畫框，放開後選擇新增分類框。";
    int popupTraceStart;
    NativeCoreEvent redrawBefore;
    NativeGpuStatus gpuBefore;
    Rectangle arena,popupExpected;
    public int ExitCode {get;private set;}

    internal ProbeHost(bool selfTest,bool crashTest,string output)
    {
        this.selfTest=selfTest;this.crashTest=crashTest;this.output=output;
        Text="原生桌面核心修正版 R2 · by yue";ClientSize=new Size(460,330);
        StartPosition=FormStartPosition.CenterScreen; ShowInTaskbar=!selfTest;
        if(selfTest)Opacity=0;
        Font=new Font("Microsoft JhengHei UI",10); BackColor=Color.FromArgb(17,24,39);ForeColor=Color.White;
        var stop=new Button {Text="解除核心並結束驗證",Dock=DockStyle.Bottom,Height=46};
        stop.Click+=delegate{BeginStop();};Controls.Add(label);Controls.Add(stop);
        label.Text="正在連接 Windows 原生桌面…";
        timer.Tick+=Tick; Shown+=delegate{if(selfTest)Hide();Start();};
        FormClosing+=delegate(object sender,FormClosingEventArgs e){if(!finished){e.Cancel=true;BeginStop();}};
    }
    protected override bool ShowWithoutActivation {get{return selfTest||service!=null;}}
    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        // The owned native event notifier wakes this host without waiting for WM_TIMER.
        if(message.Msg==0&&timer.Enabled&&!tickQueued&&!finished)
        {
            tickQueued=true;
            BeginInvoke((Action)delegate{tickQueued=false;if(!finished)Tick(this,EventArgs.Empty);});
        }
    }
    void Start()
    {
        try
        {
            NativeCoreClient.AbiSelfTest();
            shell=ShellDesktop.Connect();baseline=current=CaptureLogical();
            if(service!=null)ServiceBeforeAttach();
            ProbeProgram.Write(output,"baseline.json",Redacted(baseline));
            if(baseline.items.Count>2048)throw new InvalidOperationException("桌面項目超出驗證版支援數量。");
            if(service==null)journal=DesktopLayoutJournal.Create(Path.Combine(output,"layout-journal.json"),baseline);
            guardianScope=NativeGuardianGate.CaptureScope(baseline.explorerPid,
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"YueNativeDesktopCore.dll"));
            ProbeProgram.Write(output,"guardian-scope.json",guardianScope);
            StartGuardian();
            if(service!=null)ServiceGuardianReady();
            // No layout mutation is implicit in Shell position calls.
            if(service!=null)serviceMutationStarted=true;
            if(service!=null)ServicePrepareRestorePlacements();
            uint flags=shell.SetManagedLayoutFlags(ShellDesktop.AutoArrangeFlag|ShellDesktop.SnapToGridFlag,0,journal);
            if((flags&5)!=0)throw new InvalidOperationException("Windows 未接受自由定位設定，已停止附掛。");
            current=CaptureLogical();
            if(service!=null)ServiceRestorePlacements();
            core=new NativeCoreClient(Handle,Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"YueNativeDesktopCore.dll"),shell.ViewHwnd,shell.ListViewHwnd,selfTest,false);
            Publish();core.BeginAttach();startedAt=phaseStarted=DateTime.UtcNow;
            nextCapture=DateTime.UtcNow;timer.Start();
        }
        catch(Exception error){Fail(error);}
    }
    void StartGuardian()
    {
        var info=new ProcessStartInfo(Application.ExecutablePath,"--guardian "+Process.GetCurrentProcess().Id+" --output "+Quote(output)+
            (service==null?"":" --desktop-claim "+baseline.explorerPid));
        info.UseShellExecute=false;info.CreateNoWindow=true;info.WindowStyle=ProcessWindowStyle.Hidden;
        using(Process.Start(info)){}
    }
    static string Quote(string value){return "\""+value.Replace("\"","")+"\"";}
    static object Redacted(DesktopSnapshot s)
    {
        return new {s.explorerPid,s.desktopViewHwnd,s.listViewHwnd,s.topologyFingerprint,s.folderFlags,s.autoArrange,s.spacingX,s.spacingY,s.monitors,
            items=s.items.Select(i=>new {i.id,i.viewIndex,i.screenX,i.screenY,i.clientX,i.clientY,i.hasPosition,i.selected,i.fileSystem}).ToArray()};
    }
    void Tick(object sender,EventArgs args)
    {
        if(finished||inTick)return;
        inTick=true;
        try
        {
            core.Heartbeat();var status=core.PollStatus();
            if(status.Attached&&!viewportInitialized&&!stopping&&!core.IconDragActive&&GetAsyncKeyState(1)>=0&&!status.PopupActive&&DateTime.UtcNow>=viewportRetryAfter)
            {try{if(groups.Count>0)ApplyViewports(groups[0].id,false,true);viewportInitialized=true;Publish();}catch(DesktopViewRefreshException){DeferViewportRefresh();}}
            if(service!=null)ServiceTick(status);
            var events=core.ReadEvents();
            var scrolls=events.Where(e=>e.Type==8).GroupBy(e=>e.GroupId).ToDictionary(g=>g.Key,g=>g.Last().Sequence);
            NativeCoreEvent pending=null;
            foreach(var item in events)
            {
                if(item.Type==8&&scrolls[item.GroupId]!=item.Sequence)continue;
                bool active=item.Type==2&&(item.Buttons&1)!=0;
                if(pending!=null&&(!active||pending.GroupId!=item.GroupId)){ProcessEvent(pending);pending=null;}
                if(active)pending=item;else ProcessEvent(item);
            }
            if(pending!=null)ProcessEvent(pending);
            if(stopping)
            {
                if(!status.Attached&&status.ReadyToDispose)FinishStop();
                else if((DateTime.UtcNow-phaseStarted).TotalSeconds>8)throw new InvalidOperationException("桌面核心尚未確認解除附掛，已保留復原日誌。");
                return;
            }
            if(status.AttachTimedOut)throw new InvalidOperationException("無法在 Windows 桌面執行緒附掛原生核心。");
            if(!status.Attached && (DateTime.UtcNow-startedAt).TotalSeconds>15)throw new InvalidOperationException("原生核心未回報附掛成功。");
            if(status.LastError!=0)throw new InvalidOperationException("原生核心錯誤代碼 "+status.LastError);
            if(status.VisibilityFault!=0)throw new InvalidOperationException("分類框捲動狀態需要還原，已停止後續排列（0x"+unchecked((uint)status.VisibilityFault).ToString("X8")+"）。");
            bool left=GetAsyncKeyState(1)<0,iconActive=core.IconDragActive;
            if(iconActive&&!wasIconDragActive)
            {
                if(pendingDropFallback){pendingIconDrop=false;pendingDropFallback=false;iconDragBaselineFrozen=false;iconDragBefore=null;}
                if(!iconDragBaselineFrozen||iconDragBefore==null)FreezeIconDrag(current);
            }
            wasIconDragActive=iconActive;
            if(left&&!wasLeftDown&&dragGroup==null&&!menuActive&&!status.PopupActive)
            {
                if(pendingDropFallback){pendingIconDrop=false;pendingDropFallback=false;}
                if(!iconActive||!iconDragBaselineFrozen||iconDragBefore==null)FreezeIconDrag(iconActive?current:CaptureLogical(),!iconActive);
            }
            if(wasLeftDown&&!left)
            {
                dirty=true;nextCapture=DateTime.UtcNow.AddMilliseconds(180);
                if(!pendingIconDrop&&iconDragBefore!=null&&dragGroup==null&&!menuActive&&!status.PopupActive)
                {
                    NativePoint point;
                    if(GetCursorPos(out point))
                    {
                        int x=point.X-current.clientOriginScreenX,y=point.Y-current.clientOriginScreenY;
                        if(groups.Any(g=>x>=g.x+3&&x<g.x+g.width-3&&y>=g.y+FrameTitleHeight(current)&&y<g.y+g.height-3))
                        {
                            pendingIconDrop=true;pendingDropFallback=true;pendingDropIndex=-1;pendingDropX=x;pendingDropY=y;
                            pendingHasInsertion=false;
                            pendingDropDue=DateTime.UtcNow.AddMilliseconds(180);pendingDropRetryUntil=DateTime.UtcNow.AddSeconds(2);
                        }
                    }
                }
                if(!pendingIconDrop&&!iconActive){iconDragBaselineFrozen=false;iconDragBefore=null;iconDragOrder=null;iconDragBounds=null;}
            }
            wasLeftDown=left;
            if(pendingIconDrop&&!left&&DateTime.UtcNow>=pendingDropDue)nextCapture=DateTime.UtcNow;
            if(status.Attached && !left && !iconActive && !menuActive && !status.PopupActive && dragGroup==null && DateTime.UtcNow>=nextCapture)
            {
                RefreshMembership(!selfTest);nextCapture=DateTime.UtcNow.AddMilliseconds(dirty?180:900);dirty=false;
            }
            if(selfTest&&status.Attached)SelfTest(status);
            if(DateTime.UtcNow>=nextStatus)
            {
                if(service==null)ProbeProgram.Write(output,"status.json",new {pid=Process.GetCurrentProcess().Id,hwnd=Handle.ToInt64(),selfTest,phase,stopping,
                    status,menuActive,lastGestureMessage,groups=groups.Select(g=>new {g.id,g.x,g.y,g.width,g.height,g.title,members=g.members.Count}).ToArray(),itemCount=current.items.Count});
                else WriteServiceStatus(status);
                label.Text="原生桌面核心修正版 R2 · by yue\r\n版號 2.0.0.8\r\n\r\n桌面空白處按住右鍵拖曳 → 新增分類框\r\n拖標題移動框，圖示同步跟隨\r\n拖框邊緣調整大小；Esc 取消本次操作\r\n\r\n結束時移除測試框並復原程式調整的位置，\r\n保留你另外手動移動的位置。\r\n\r\n"+lastGestureMessage;
                nextStatus=DateTime.UtcNow.AddMilliseconds(600);
            }
            if(selfTest&&(DateTime.UtcNow-startedAt).TotalSeconds>75)throw new InvalidOperationException("原生核心診斷超過預期時間。");
        }
        catch(Exception error){Fail(error);}
        finally{inTick=false;}
    }
    void ProcessEvent(NativeCoreEvent e)
    {
        if(stopping)return;
        if(e.Type==7)
        {
            gestureTraces.Add(e);if(gestureTraces.Count>64)gestureTraces.RemoveAt(0);
            if(e.Index==2)menuActive=true;
            if(e.Index==3||e.Index==4||e.Index==6)menuActive=false;
            lastGestureMessage=e.Index==1?"已放開右鍵，正在開啟新增選單。":
                e.Index==2?"新增分類框選單已開啟。":e.Index==3?(e.Buttons==1?"已選擇新增分類框。":"選單已關閉，未新增分類框。"):
                e.Index==4?"右鍵畫框已取消。":e.Index==5?"新增分類框選單已顯示。":
                e.Index==6?"無法顯示新增選單，Windows 錯誤碼："+e.Buttons:"右鍵操作狀態已更新。";
            if(selfTest&&e.Index==5)CapturePopup();
            ProbeProgram.Write(output,"gesture-trace.json",gestureTraces);return;
        }
        if(e.Type==1)
        {
            if(groups.Count>=32)return;
            var g=new Group{id=nextGroup++,title=selfTest?"原生桌面驗證":"新分類框",x=e.X,y=e.Y,width=Math.Max(1,e.Width),height=Math.Max(1,e.Height)};
            groups.Add(g);current=CaptureLogical();RefreshMembership(false);Publish();dirty=true;ServiceMarkDirty();
        }
        else if(e.Type==2)
        {
            if(layoutLocked){Publish();return;}
            var g=groups.Find(x=>x.id==e.GroupId);if(g==null)return;
            if(dragGroup!=g)BeginGeometry(g);
            int dx=e.X-dragOriginX,dy=e.Y-dragOriginY;
            bool cancelled=e.Index==1;
            g.x=e.X;g.y=e.Y;g.width=Math.Max(1,e.Width);g.height=Math.Max(1,e.Height);
            core.WaitForCommandReady(1500);
            if(dragSession!=null&&dragSession.InitialSnapshot.items.Count>0)
            {
                var targets=dragSession.InitialSnapshot.items.Select(i=>new DesktopPosition(i.id,i.screenX+dx,i.screenY+dy)).ToList();
                if(targets.Any(p=>!current.items.Any(i=>i.id==p.id&&i.screenX==p.screenX&&i.screenY==p.screenY)))
                {
                    var watch=Stopwatch.StartNew();
                    try { MergePositions(dragSession.Move(targets)); }
                    catch(Exception error)
                    {
                        ProbeProgram.Write(output,"drag-failure-context.json",new {groupId=g.id,dragOriginX,dragOriginY,
                            proposed=new {e.X,e.Y,e.Width,e.Height,e.Buttons},targets,error=error.Message});
                        throw;
                    }
                    dragStageTimings.Add(dragSession.LastMoveTiming);
                    watch.Stop();dragMoveMs.Add(watch.Elapsed.TotalMilliseconds);dragSteps++;
                }
                else ApplyNativeGeometry(new List<DesktopPosition>());
            }
            else ApplyNativeGeometry(new List<DesktopPosition>());
            if((e.Buttons&1)==0)EndGeometry(!cancelled);
            return;
        }
        else if(e.Type==3)
        {
            if((e.Buttons&1)!=0)
            {
                if(iconDragBefore==null)FreezeIconDrag(current);
                pendingIconDrop=true;pendingDropFallback=false;pendingDropDue=DateTime.UtcNow;pendingDropX=e.X;pendingDropY=e.Y;pendingDropIndex=e.Index;
                pendingHasInsertion=e.HasInsertion;pendingInsertionTarget=e.GroupId;pendingInsertionIndex=e.InsertionIndex;pendingInsertionSnapshot=e.SnapshotSequence;
            }
            dirty=true;nextCapture=DateTime.UtcNow.AddMilliseconds((e.Buttons&1)!=0?0:150);
        }
        else if(e.Type==4)
        {
            var prior=groups.ToList();
            try{current=CaptureLogical();PublishReady();groups.RemoveAll(g=>g.id==e.GroupId);ApplyViewports(0,true);Publish();ServiceMarkDirty();}
            catch(DesktopViewRefreshException){groups.Clear();groups.AddRange(prior);DeferViewportRefresh();}
        }
        else if(e.Type==8)
        {
            var group=groups.Find(g=>g.id==e.GroupId);if(group==null)return;
            if(core.IconDragActive||dragGroup!=null){dirty=true;return;}
            int priorRow=group.rowOffset;
            try{UpdateMembership(CaptureLogical(),!selfTest,false);group.rowOffset=Math.Max(0,e.Index);ApplyViewports(group.id,false,true);Publish();ServiceMarkDirty();}
            catch(DesktopViewRefreshException){group.rowOffset=priorRow;DeferViewportRefresh();}
        }
        else if(e.Type==5)throw new InvalidOperationException("原生桌面控制器回報操作失敗。");
        ProbeProgram.Write(output,"groups.json",groups);
    }
    void BeginGeometry(Group group)
    {
        if(dragGroup!=null)EndGeometry(true);
        dragGroup=group;dragOriginX=group.x;dragOriginY=group.y;dragSteps=0;dragMoveMs.Clear();dragStageTimings.Clear();
        // Membership and owned PIDL clones share one capture, including a just-completed Shell drop.
        dragSession=shell.BeginDrag(snapshot=>
        {
            UpdateMembership(ShellDesktop.MergeViewportSnapshot(snapshot,current,knownHidden),!selfTest,false);
            return group.members.Where(id=>current.items.Any(i=>i.id==id&&!i.viewHidden));
        },journal,delegate(DesktopSnapshot before,IList<DesktopPosition> targets)
        {
            // The journal has durably prepared this exact batch before entering here.
            ApplyNativeGeometry(targets);
        });
        PublishReady();
    }
    void EndGeometry(bool arrange)
    {
        if(dragGroup==null)return;
        var group=dragGroup;
        var session=dragSession;dragSession=null;dragGroup=null;
        if(session!=null)session.Dispose();
        if(dragMoveMs.Count>0)
        {
            var ordered=dragMoveMs.OrderBy(x=>x).ToArray();
            dragMeasurements.Add(new {groupId=group.id,members=group.members.Count,steps=dragSteps,
                averageMs=dragMoveMs.Average(),p95Ms=ordered[(int)Math.Ceiling(ordered.Length*.95)-1],maxMs=ordered.Last(),
                stageAverageMs=new {verify=dragStageTimings.Average(t=>t.VerifyScopeMs),before=dragStageTimings.Average(t=>t.ReadBeforeMs),
                    prepare=dragStageTimings.Average(t=>t.PrepareMs),apply=dragStageTimings.Average(t=>t.ApplyMs),
                    after=dragStageTimings.Average(t=>t.ReadAfterMs),complete=dragStageTimings.Average(t=>t.CompleteMs)},
                completionWrites=dragStageTimings.Count(t=>t.CompletionPersisted)});
            ProbeProgram.Write(output,"drag-performance.json",dragMeasurements);
        }
        if(arrange){current=CaptureLogical();Arrange(group);Publish();ProbeProgram.Write(output,"groups.json",groups);}
        nextCapture=DateTime.UtcNow.AddMilliseconds(180);dirty=true;
        ServiceMarkDirty();
    }
    void MergePositions(DesktopSnapshot subset)
    {
        foreach(var updated in subset.items)
        {
            int index=current.items.FindIndex(i=>i.id==updated.id);
            if(index<0)throw new InvalidOperationException("分類框成員已改變，已停止移動。");
            current.items[index]=updated;
        }
    }
    DesktopSnapshot CaptureLogical()
    {
        if(current==null)return shell.Capture();
        var logical=shell.CaptureViewport(current,knownHidden);
        var present=new HashSet<string>(logical.items.Select(i=>i.id),StringComparer.Ordinal);knownHidden.RemoveWhere(id=>!present.Contains(id));
        return logical;
    }
    FixedViewport.Layout Viewport(Group group,DesktopSnapshot snapshot)
    {
        return FixedViewport.Build(new FixedViewport.Bounds{X=group.x,Y=group.y,Width=group.width,Height=group.height},
            group.members,group.rowOffset,snapshot.spacingX,snapshot.spacingY,FrameTitleHeight(snapshot),FrameScrollbarWidth(snapshot));
    }
    static int FrameScrollbarWidth(DesktopSnapshot snapshot)
    {
        long window;uint dpi=96;
        if(snapshot!=null&&!String.IsNullOrEmpty(snapshot.listViewHwnd)&&Int64.TryParse(snapshot.listViewHwnd.Replace("0x",""),System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture,out window))
        {try{uint d=GetDpiForWindow(new IntPtr(window));if(d>=48&&d<=768)dpi=d;}catch(EntryPointNotFoundException){}}
        try{return Math.Max(1,GetSystemMetricsForDpi(2,dpi));}catch(EntryPointNotFoundException){return Math.Max(1,(int)((17*dpi+48)/96));}
    }
    [DllImport("user32.dll")]static extern int GetSystemMetricsForDpi(int index,uint dpi);
    void ApplyViewports(int anchorGroup=0,bool sourceReady=false,bool reconcileOnRetry=false)
    {
        if(core==null||current==null)return;
        List<NativeCoreGroup> sourceGroups=null;List<NativeCoreItem> sourceItems=null;
        ShellDesktop.RetryViewport(attempt=>
            {
                if(core.IconDragActive||GetAsyncKeyState(1)<0)throw new DesktopViewRefreshException("桌面操作尚未結束，已保留目前頁面。");
                if(attempt==0){if(!sourceReady)PublishReady();sourceGroups=lastSourceGroups;sourceItems=lastSourceItems;}
                else
                {
                    var latest=CaptureLogical();
                    if(reconcileOnRetry)UpdateMembership(latest,true,false);else current=latest;
                    PublishRetrySource(sourceGroups,sourceItems);
                }
                ApplyViewportsOnce(anchorGroup);viewportRefreshPending=false;return;
            },delegate
            {
                if(stopping)throw new DesktopMutationPendingException("桌面核心已停止，保留尚待核對的復原資料。");
                return !core.IconDragActive&&GetAsyncKeyState(1)>=0;
            },attempt=>{core.Heartbeat();Thread.Sleep(20*(attempt+1));});
    }
    void ApplyViewportsOnce(int anchorGroup)
    {
        if(core==null||current==null)return;
        if(core.IconDragActive)throw new DesktopViewRefreshException("檔案仍在拖曳中，本批尚未執行。");
        var before=current;var byId=before.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
        var owner=new Dictionary<string,int>(StringComparer.Ordinal);var ranks=new Dictionary<string,int>(StringComparer.Ordinal);
        var cells=new Dictionary<string,FixedViewport.Cell>(StringComparer.Ordinal);var hidden=new HashSet<string>(StringComparer.Ordinal);
        var oldOffsets=groups.ToDictionary(g=>g.id,g=>g.rowOffset);
        foreach(var group in groups)
        {
            if(group.members.Any(id=>!byId.ContainsKey(id)))throw new InvalidOperationException("分類框的邏輯成員已變更，請重新整理。");
            var layout=Viewport(group,before);group.rowOffset=layout.RowOffset;
            for(int i=0;i<group.members.Count;i++){owner.Add(group.members[i],group.id);ranks.Add(group.members[i],i);hidden.Add(group.members[i]);}
            foreach(var cell in layout.Visible){cells.Add(cell.Id,cell);hidden.Remove(cell.Id);}
        }
        var targets=new List<DesktopPosition>();
        foreach(var item in before.items)
        {
            FixedViewport.Cell cell;
            if(cells.TryGetValue(item.id,out cell))targets.Add(new DesktopPosition(item.id,cell.X+before.clientOriginScreenX,cell.Y+before.clientOriginScreenY));
            else if(item.viewHidden&&!hidden.Contains(item.id))targets.Add(new DesktopPosition(item.id,item.screenX,item.screenY));
        }
        ApplyViewportPlan(before,targets,hidden,owner,ranks,oldOffsets,anchorGroup);
    }
    void ApplyViewportPlan(DesktopSnapshot before,List<DesktopPosition> targets,HashSet<string> hidden,
        Dictionary<string,int> owner,Dictionary<string,int> ranks,Dictionary<int,int> oldOffsets,int anchorGroup)
    {
        var targetById=targets.ToDictionary(p=>p.id,StringComparer.Ordinal);
        var nativeGroups=groups.Select(g=>new NativeCoreGroup{Id=g.id,X=g.x,Y=g.y,Width=g.width,Height=g.height,FirstVisibleRow=g.rowOffset,
            Color=AutoClassifier.ColorRef(g.color),BackgroundAlpha=AutoClassifier.BackgroundAlpha(g.opacity),Title=g.title}).ToList();
        var nativeItems=before.items.Select(i=>
        {
            DesktopPosition p;bool move=targetById.TryGetValue(i.id,out p);int groupId,rank;
            return new NativeCoreItem{Index=hidden.Contains(i.id)?-1:i.viewIndex,GroupId=owner.TryGetValue(i.id,out groupId)?groupId:0,
                LogicalRank=ranks.TryGetValue(i.id,out rank)?rank:-1,X=move?p.screenX-before.clientOriginScreenX:i.clientX,
                Y=move?p.screenY-before.clientOriginScreenY:i.clientY,Flags=move?1:0,Hidden=hidden.Contains(i.id),IdentityHash=NativeCoreClient.PidlIdentityHash(i.relativePidlBase64)};
        }).ToList();
        try
        {
            current=shell.PositionViewportBatch(before,targets,hidden,delegate{core.ApplyViewport(nativeGroups,nativeItems,anchorGroup);},journal,
                new HashSet<string>(knownHidden,StringComparer.Ordinal),
                delegate{return Enumerable.Range(0,before.items.Count).Where(i=>nativeItems[i].Hidden)
                    .Select(i=>new DesktopPosition(before.items[i].id,nativeItems[i].X+before.clientOriginScreenX,nativeItems[i].Y+before.clientOriginScreenY)).ToList();});
            knownHidden=hidden;startupLogicalMembers.Clear();viewportInitialized=true;viewportCommitSerial++;ServiceMarkDirty();
        }
        catch(DesktopMutationPendingException){throw;}
        catch{foreach(var g in groups)g.rowOffset=oldOffsets[g.id];throw;}
    }
    void RefreshMembership(bool recordExternal,bool arrange=true)
    {
        if(core!=null&&core.IconDragActive){dirty=true;nextCapture=DateTime.UtcNow.AddMilliseconds(100);return;}
        DesktopSnapshot latest;
        try{latest=CaptureLogical();}catch(DesktopViewRefreshException){DeferViewportRefresh();return;}
        if(pendingIconDrop&&arrange&&dragGroup==null)
        {
            bool handled=CompleteIconDrop(latest,recordExternal);
            if(!handled&&pendingDropFallback&&DateTime.UtcNow<pendingDropRetryUntil)
            {
                pendingDropDue=DateTime.UtcNow.AddMilliseconds(180);UpdateMembership(latest,recordExternal,false);return;
            }
            pendingIconDrop=false;pendingDropFallback=false;pendingHasInsertion=false;iconDragBaselineFrozen=false;iconDragBefore=null;iconDragOrder=null;iconDragBounds=null;
            if(handled)return;
        }
        UpdateMembership(latest,recordExternal,arrange);
    }
    void UpdateMembership(DesktopSnapshot latest,bool recordExternal,bool arrange)
    {
        if(latest.topologyFingerprint!=baseline.topologyFingerprint)throw new InvalidOperationException("螢幕配置已變更，結束驗證以保留桌面。");
        var before=current.items.ToDictionary(i=>i.id);
        bool visibilityDrift=latest.items.Any(i=>knownHidden.Contains(i.id)&&!i.viewHidden);
        var managedBefore=new HashSet<string>(groups.SelectMany(g=>g.members),StringComparer.Ordinal);
        bool sourceChanged=before.Count!=latest.items.Count||latest.items.Any(i=>!before.ContainsKey(i.id)||before[i.id].viewIndex!=i.viewIndex||
            before[i.id].viewHidden!=i.viewHidden||before[i.id].relativePidlBase64!=i.relativePidlBase64||before[i.id].hasPosition!=i.hasPosition);
        var moved=latest.items.Where(i=>i.hasPosition&&!i.viewHidden&&before.ContainsKey(i.id)&&!before[i.id].viewHidden&&
            (i.clientX!=before[i.id].clientX||i.clientY!=before[i.id].clientY)).Select(i=>i.id).ToList();
        var external=moved.Where(id=>!visibilityDrift||!managedBefore.Contains(id)).ToList();
        if(recordExternal&&external.Count>0){externalMoves=true;journal.RecordExternalMoves(external);}
        current=latest;
        foreach(string id in ungroupedDropPositions.Keys.ToArray())
        {
            var item=latest.items.Find(i=>i.id==id);var old=ungroupedDropPositions[id];
            if(item==null||item.clientX!=old.X||item.clientY!=old.Y)ungroupedDropPositions.Remove(id);
        }
        bool membershipChange=false;
        foreach(var g in groups)
        {
            var ids=latest.items.Where(i=>i.hasPosition&&(!selfTest||IsFixture(i))&&GroupAt(i,latest)==g)
                .OrderBy(i=>i.clientY).ThenBy(i=>i.clientX).Select(i=>i.id).ToList();
            ids=AutoClassifier.PreserveOrder(g.members,ids);
            bool changed=!g.members.SequenceEqual(ids);
            bool reordered=moved.Any(id=>ids.Contains(id));
            if(changed||reordered){g.members=ids;membershipChange=true;}
        }
        bool needsViewport=membershipChange||visibilityDrift||moved.Any(id=>managedBefore.Contains(id)||groups.Any(g=>g.members.Contains(id)))||viewportRefreshPending;
        if(arrange&&needsViewport&&DateTime.UtcNow>=viewportRetryAfter)
        {
            try{ApplyViewports(0,false,true);Publish();}
            catch(DesktopViewRefreshException){DeferViewportRefresh();}
        }
        else if(arrange&&(sourceChanged||moved.Count>0))Publish();
        if(membershipChange||moved.Count>0||visibilityDrift)ServiceMarkDirty();
    }
    void DeferViewportRefresh()
    {
        viewportRefreshPending=true;viewportRetryAfter=DateTime.UtcNow.AddMilliseconds(900);dirty=true;
        serviceNotice="桌面內容正在更新，已保留目前頁面，稍後重新整理。";lastGestureMessage=serviceNotice;
    }
    Group GroupAt(DesktopItem item,DesktopSnapshot snapshot)
    {
        if(item.viewHidden||knownHidden.Contains(item.id)||startupLogicalMembers.Contains(item.id))return groups.LastOrDefault(g=>g.members.Contains(item.id));
        if(ungroupedDropPositions.ContainsKey(item.id))return null;
        return groups.LastOrDefault(g=>ItemFitsBody(g,item,snapshot));
    }
    static bool ItemFitsBody(Group group,DesktopItem item,DesktopSnapshot snapshot)
    {
        int sx=Math.Max(60,snapshot.spacingX),sy=Math.Max(65,snapshot.spacingY);
        return !item.viewHidden&&item.hasPosition&&item.clientX>=group.x+3&&item.clientY>=group.y+FrameTitleHeight(snapshot)&&
            (long)item.clientX+sx<=(long)group.x+group.width-3&&
            (long)item.clientY+sy<=(long)group.y+group.height-3;
    }
    static int CellCapacity(Group group,DesktopSnapshot snapshot)
    {
        return AutoClassifier.IconCapacity(group.width,group.height,snapshot.spacingX,snapshot.spacingY,FrameTitleHeight(snapshot));
    }
    void Arrange(Group group)
    {
        try{ApplyViewports(group.id,false,true);}catch(DesktopViewRefreshException){DeferViewportRefresh();}
    }
    static AutoClassifier.Item ToPlannerItem(DesktopItem item)
    {return new AutoClassifier.Item{Id=item.id,Name=item.displayName,Path=item.parsingName,X=item.clientX,Y=item.clientY,
        ViewIndex=item.viewIndex,HasPosition=item.hasPosition,FileSystem=item.fileSystem,Folder=item.folder,Link=item.link,ViewHidden=item.viewHidden,Selected=item.selected&&!item.viewHidden};}
    void FreezeIconDrag(DesktopSnapshot snapshot,bool readFresh=false)
    {
        iconDragBefore=snapshot;
        iconDragBaselineFrozen=true;
        iconDragBaselineFresh=readFresh;
        iconDragOrder=groups.ToDictionary(g=>g.id,g=>new List<string>(g.members));
        iconDragBounds=groups.ToDictionary(g=>g.id,g=>new AutoClassifier.Area{X=g.x,Y=g.y,Width=g.width,Height=g.height});
        iconDragRows=groups.ToDictionary(g=>g.id,g=>g.rowOffset);
    }
    bool CompleteIconDrop(DesktopSnapshot latest,bool recordExternal)
    {
        if(core.IconDragActive)return false;
        var target=groups.LastOrDefault(g=>pendingDropX>=g.x+3&&pendingDropX<g.x+g.width-3&&
            pendingDropY>=g.y+FrameTitleHeight(latest)&&pendingDropY<g.y+g.height-3);
        var source=pendingDropFallback?latest.items.Where(i=>i.hasPosition&&i.selected&&!i.viewHidden)
            .OrderByDescending(i=>target!=null&&ItemFitsBody(target,i,latest))
            .ThenBy(i=>Math.Abs((long)i.clientX-pendingDropX)+Math.Abs((long)i.clientY-pendingDropY)).FirstOrDefault():
            latest.items.Find(i=>i.viewIndex==pendingDropIndex&&!i.viewHidden);
        var before=iconDragBefore??current;
        if(source==null||before.topologyFingerprint!=latest.topologyFingerprint)return false;
        if(!iconDragBaselineFresh)
        {
            UpdateMembership(latest,recordExternal,false);Publish();
            serviceNotice="本次未取得完整拖放起點，已保留 Windows 的實際落點；請重新拖放以插入排序。";
            lastGestureMessage=serviceNotice;ServiceMarkDirty();return true;
        }
        if(!pendingDropFallback)
        {
            var originalSource=before.items.Find(i=>i.viewIndex==pendingDropIndex);
            if(originalSource==null||originalSource.id!=source.id)
            {
                UpdateMembership(latest,recordExternal,false);
                LeaveDropVisible(latest.items.Where(i=>i.hasPosition&&i.selected).Select(i=>i.id).ToList(),"桌面項目索引已變更，請重新拖放；本次未改動圖示位置。");
                return true;
            }
        }
        var batch=AutoClassifier.DropBatch(before.items.Select(ToPlannerItem).ToList(),latest.items.Select(ToPlannerItem).ToList(),source.id);
        if(batch.Count==0)return false;
        var inputBefore=before.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
        var manualMoves=batch.Where(id=>!inputBefore.ContainsKey(id)||latest.items.Any(i=>i.id==id&&
            (i.screenX!=inputBefore[id].screenX||i.screenY!=inputBefore[id].screenY))).ToList();
        if(manualMoves.Count>0){externalMoves=true;journal.RecordExternalMoves(manualMoves);}
        var releasedHidden=batch.Where(id=>knownHidden.Contains(id)&&latest.items.Any(i=>i.id==id&&!i.viewHidden)).ToList();
        if(releasedHidden.Count>0)
        {
            externalMoves=true;journal.RecordExternalMoves(releasedHidden);
            foreach(string id in releasedHidden)knownHidden.Remove(id);
        }
        var ids=new HashSet<string>(batch,StringComparer.Ordinal);
        var orderedBatch=AutoClassifier.VisualOrder(before.items.Select(ToPlannerItem).Where(i=>ids.Contains(i.Id))).Select(i=>i.Id).ToList();
        orderedBatch.AddRange(latest.items.Where(i=>ids.Contains(i.id)&&!orderedBatch.Contains(i.id)).OrderBy(i=>i.viewIndex).Select(i=>i.id));
        var preferred=target==null?new List<string>():iconDragOrder!=null&&iconDragOrder.ContainsKey(target.id)?iconDragOrder[target.id]:new List<string>(target.members);
        UpdateMembership(latest,false,false);
        if(target==null){LeaveDropVisible(batch,"已將 "+batch.Count+" 個圖示移出分類框。");return true;}
        var remaining=AutoClassifier.PreserveOrder(preferred.Where(id=>!ids.Contains(id)),latest.items.Where(i=>i.hasPosition&&!ids.Contains(i.id)&&target.members.Contains(i.id))
            .OrderBy(i=>i.clientY).ThenBy(i=>i.clientX).ThenBy(i=>i.viewIndex).Select(i=>i.id));
        var byId=latest.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
        int slot;
        if(pendingHasInsertion)
        {
            AutoClassifier.Area frozen;
            var oldItems=before.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
            var nativeOrder=preferred.Where(id=>!ids.Contains(id)&&oldItems.ContainsKey(id)).ToList();
            bool sameBounds=iconDragBounds!=null&&iconDragBounds.TryGetValue(target.id,out frozen)&&frozen.X==target.x&&frozen.Y==target.y&&frozen.Width==target.width&&frozen.Height==target.height&&
                iconDragRows!=null&&iconDragRows.ContainsKey(target.id)&&iconDragRows[target.id]==target.rowOffset;
            bool samePositions=remaining.All(id=>oldItems.ContainsKey(id)&&byId[id].viewHidden==oldItems[id].viewHidden&&
                (byId[id].viewHidden||(byId[id].clientX==oldItems[id].clientX&&byId[id].clientY==oldItems[id].clientY)));
            if(!AutoClassifier.ValidInsertion(pendingInsertionTarget,target.id,pendingInsertionSnapshot,core.PublishedSnapshotSequence,pendingInsertionIndex,nativeOrder,remaining,sameBounds,samePositions))
            {LeaveDropVisible(batch,"插入位置已變更，這批圖示維持原位，請重新拖放。");return true;}
            slot=pendingInsertionIndex;
        }
        else
        {
            var page=FixedViewport.Build(new FixedViewport.Bounds{X=target.x,Y=target.y,Width=target.width,Height=target.height},preferred,target.rowOffset,
                latest.spacingX,latest.spacingY,FrameTitleHeight(latest),FrameScrollbarWidth(latest));
            int local=page.HasViewport?AutoClassifier.InsertionSlot(remaining.Where(id=>!byId[id].viewHidden).Select(id=>ToPlannerItem(byId[id])).ToList(),pendingDropX,pendingDropY,Math.Max(60,latest.spacingX),Math.Max(65,latest.spacingY)):0;
            slot=page.HasViewport?Math.Min(remaining.Count,page.FirstVisible+local):remaining.Count;
        }
        var memberOrder=AutoClassifier.InsertBatch(remaining,orderedBatch,slot);
        var members=memberOrder.Select(id=>byId[id]).ToList();
        if(members.Any(i=>!latest.monitors.Any(m=>i.screenX>=m.left&&i.screenY>=m.top&&
            (long)i.screenX<(long)m.left+m.width&&(long)i.screenY<(long)m.top+m.height)))
        {LeaveDropVisible(batch,"部分圖示不在可安全還原的螢幕範圍，整批未接收，已解除分類裁切。");return true;}
        var originalMembers=groups.ToDictionary(g=>g.id,g=>new List<string>(g.members));
        var originalOffsets=groups.ToDictionary(g=>g.id,g=>g.rowOffset);
        bool viewportCommitted=false;
        try
        {
            // Stage the actual user drop; cmd5 then applies fixed-page presence
            // and exact coordinates after the journal PREPARE is durable.
            PublishReady();
            foreach(var group in groups)group.members.RemoveAll(id=>ids.Contains(id));
            target.members=members.Select(i=>i.id).ToList();ApplyViewports(target.id);viewportCommitted=true;
            foreach(string id in batch)ungroupedDropPositions.Remove(id);
            current=CaptureLogical();UpdateMembership(current,false,false);PublishReady();
            serviceNotice="已將 "+batch.Count+" 個圖示加入「"+target.title+"」。";lastGestureMessage=serviceNotice;ServiceMarkDirty();
            return true;
        }
        catch(DesktopMutationPendingException){throw;}
        catch(Exception error)
        {
            if(viewportCommitted)throw new DesktopMutationPendingException("捲動結果尚未完成核對，已保留復原日誌。",error);
            foreach(var group in groups){group.members=originalMembers[group.id];group.rowOffset=originalOffsets[group.id];}
            try
            {
                // Any failure after cmd5 dispatch is already Pending. Reaching
                // here means preflight failed before any native mutation.
                UpdateMembership(CaptureLogical(),true,false);
                LeaveDropVisible(batch,"這批圖示未完成分類，未更動程式排列。"+error.Message);
            }
            catch(Exception rollback){throw new DesktopMutationPendingException("批次拖入尚未完成還原，已保留復原日誌。",new AggregateException(error,rollback));}
            return true;
        }
    }
    void LeaveDropVisible(IList<string> batch,string notice)
    {
        foreach(string id in batch)
        {
            var item=current.items.Find(i=>i.id==id);
            if(item!=null&&!item.viewHidden)ungroupedDropPositions[id]=new Point(item.clientX,item.clientY);
        }
        UpdateMembership(current,false,false);ApplyViewports();PublishReady();
        serviceNotice=notice;lastGestureMessage=notice;ServiceMarkDirty();
    }
    void ApplyPositions(List<DesktopPosition> positions)
    {
        if(positions.Count==0)return;
        current=shell.PositionBatch(positions,journal);
        foreach(var p in positions)
        {
            var actual=current.items.Find(i=>i.id==p.id);
            if(actual==null||actual.screenX!=p.screenX||actual.screenY!=p.screenY)
                throw new InvalidOperationException("Windows 未接受要求的圖示位置，已停止套用。");
        }
    }
    void PublishReady()
    {core.WaitForCommandReady(1500);Publish();core.WaitForCommandReady(1500);}
    void PublishRetrySource(IList<NativeCoreGroup> sourceGroups,IList<NativeCoreItem> sourceItems)
    {
        if(sourceGroups==null||sourceItems==null)throw new InvalidOperationException("缺少已核對的來源快照。");
        var source=sourceItems.ToDictionary(i=>i.IdentityHash);
        var refreshed=current.items.Select(i=>
        {
            NativeCoreItem old;ulong hash=NativeCoreClient.PidlIdentityHash(i.relativePidlBase64);source.TryGetValue(hash,out old);
            if(i.viewHidden&&(old==null||old.GroupId==0))throw new InvalidOperationException("隱藏項目的來源歸屬尚待核對。");
            return new NativeCoreItem{Index=i.viewIndex,Hidden=i.viewHidden,GroupId=old==null?0:old.GroupId,LogicalRank=old==null?-1:old.LogicalRank,
                X=i.clientX,Y=i.clientY,IdentityHash=hash};
        }).ToList();
        foreach(var g in sourceGroups)
        {int rank=0;foreach(var item in refreshed.Where(i=>i.GroupId==g.Id).OrderBy(i=>i.LogicalRank))item.LogicalRank=rank++;}
        core.WaitForCommandReady(1500);core.Publish(sourceGroups,refreshed);core.WaitForCommandReady(1500);
        lastSourceGroups=sourceGroups.ToList();lastSourceItems=refreshed;
    }
    void Publish()
    {
        if(core==null||current==null)return;
        core.SetLayoutLocked(layoutLocked);
        var nativeGroups=groups.Select(g=>new NativeCoreGroup{Id=g.id,X=g.x,Y=g.y,Width=g.width,Height=g.height,FirstVisibleRow=g.rowOffset,
                Color=AutoClassifier.ColorRef(g.color),BackgroundAlpha=AutoClassifier.BackgroundAlpha(g.opacity),Title=g.title}).ToList();
        var nativeItems=current.items.Select(i=>new NativeCoreItem{Index=i.viewIndex,Hidden=i.viewHidden,GroupId=groups.Where(g=>g.members.Contains(i.id)).Select(g=>g.id).FirstOrDefault(),
                LogicalRank=groups.Where(g=>g.members.Contains(i.id)).Select(g=>g.members.IndexOf(i.id)).DefaultIfEmpty(-1).First(),X=i.clientX,Y=i.clientY,
                IdentityHash=NativeCoreClient.PidlIdentityHash(i.relativePidlBase64)}).ToList();
        core.Publish(nativeGroups,nativeItems);lastSourceGroups=nativeGroups;lastSourceItems=nativeItems;
    }
    void ApplyNativeGeometry(IList<DesktopPosition> targets)
    {
        if(dragGroup==null)throw new InvalidOperationException("缺少進行中的框移動。");
        ApplyNativeBatch(targets,dragGroup.id);
    }
    void ApplyNativeBatch(IList<DesktopPosition> targets,int anchorGroup)
    {
        var planned=targets.ToDictionary(t=>t.id,StringComparer.Ordinal);
        var nativeGroups=groups.Select(g=>new NativeCoreGroup{Id=g.id,X=g.x,Y=g.y,Width=g.width,Height=g.height,FirstVisibleRow=g.rowOffset,
            Color=AutoClassifier.ColorRef(g.color),BackgroundAlpha=AutoClassifier.BackgroundAlpha(g.opacity),Title=g.title}).ToList();
        var nativeItems=current.items.Select(i=>
        {
            DesktopPosition target;bool apply=planned.TryGetValue(i.id,out target);
            int x=apply?target.screenX-current.clientOriginScreenX:i.clientX;
            int y=apply?target.screenY-current.clientOriginScreenY:i.clientY;
            return new NativeCoreItem {Index=i.viewIndex,Hidden=i.viewHidden,GroupId=groups.Where(g=>g.members.Contains(i.id)).Select(g=>g.id).FirstOrDefault(),
                LogicalRank=groups.Where(g=>g.members.Contains(i.id)).Select(g=>g.members.IndexOf(i.id)).DefaultIfEmpty(-1).First(),
                X=x,Y=y,Flags=(apply?1:0)|(i.viewHidden?2:0),IdentityHash=NativeCoreClient.PidlIdentityHash(i.relativePidlBase64)};
        }).ToList();
        core.ApplyBatch(nativeGroups,nativeItems,anchorGroup);
    }
    static int FrameTitleHeight(DesktopSnapshot snapshot)
    {
        long window;uint dpi=96;
        if(snapshot!=null&&!String.IsNullOrEmpty(snapshot.listViewHwnd)&&
            Int64.TryParse(snapshot.listViewHwnd.Replace("0x",""),System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture,out window))
        {uint value=GetDpiForWindow(new IntPtr(window));if(value>=48&&value<=768)dpi=value;}
        return Math.Max(16,(int)((32*dpi+48)/96));
    }
    [DllImport("user32.dll")]static extern uint GetDpiForWindow(IntPtr hwnd);
    void Check(bool condition,string name,object evidence)
    {
        checks.Add(new {name,pass=condition,evidence});ProbeProgram.Write(output,"checks.json",checks);
        if(!condition)throw new InvalidOperationException("驗證未通過："+name);
    }
    static string GpuFailure(string action,int result)
    {
        string reason;
        switch(unchecked((uint)result))
        {
            case 0x887A0004:reason="顯示卡或驅動程式不支援此繪圖功能";break;
            case 0x887A0005:reason="顯示卡裝置已移除";break;
            case 0x887A0006:reason="顯示卡未正常回應";break;
            case 0x887A0007:reason="顯示卡裝置已重設";break;
            case 0x8007000E:reason="繪圖資源不足";break;
            case 0x80070005:reason="繪圖圖層存取遭拒";break;
            default:reason="無法完成顯示卡操作";break;
        }
        return action+"："+reason+"（0x"+unchecked((uint)result).ToString("X8")+"）";
    }
    void Advance(int next){phase=next;phaseStarted=DateTime.UtcNow;}
    void SelfTest(NativeCoreStatus status)
    {
        double elapsed=(DateTime.UtcNow-phaseStarted).TotalMilliseconds;
        if((phase==1||phase==11||phase==3||phase==5)&&!core.CommandReady)return;
        if(phase==0)
        {
            Check(status.NativePid==baseline.explorerPid,"原生模組位於既有 Explorer",new {status.NativePid,baseline.explorerPid});
            gpuBefore=status.Gpu;
            Check(gpuBefore==null||(!gpuBefore.Active&&gpuBefore.Window==0),
                "使用原生桌面繪圖且未建立額外圖示覆蓋層",gpuBefore);
            var m=baseline.monitors.OrderBy(monitor=>baseline.items.Count(i=>i.hasPosition&&i.screenX>=monitor.workLeft&&i.screenX<monitor.workLeft+monitor.workWidth&&i.screenY>=monitor.workTop&&i.screenY<monitor.workTop+monitor.workHeight)).ThenBy(monitor=>monitor.primary?1:0).First();
            arena=new Rectangle(m.workLeft+160-current.clientOriginScreenX,m.workTop+150-current.clientOriginScreenY,520,380);
            string desktop=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),token=Process.GetCurrentProcess().Id.ToString();
            fixtureA=Path.Combine(desktop,"桌面核心驗證_A_"+token+".txt");fixtureB=Path.Combine(desktop,"桌面核心驗證_B_"+token+".txt");fixtureC=Path.Combine(desktop,"桌面核心驗證_C_"+token+".txt");
            foreach(var path in new[]{fixtureA,fixtureB,fixtureC}){using(var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write)){var bytes=Encoding.UTF8.GetBytes("YueNativeDesktopCore fixture "+token);stream.Write(bytes,0,bytes.Length);}fixtures.Add(path);ProbeProgram.Write(output,"fixtures.json",fixtures);}
            attachPaintCount=status.PaintCount;Advance(1);
        }
        else if(phase==1&&elapsed>900)
        {
            current=CaptureLogical();if(Fixture(fixtureA)==null||Fixture(fixtureB)==null||Fixture(fixtureC)==null)return;
            Publish();Advance(11);
        }
        else if(phase==11&&elapsed>150)
        {
            verifySequence=core.Diagnostic(8,0,0,0,0,0);Advance(110);
        }
        else if(phase==110&&core.CommandReady&&elapsed>50)
        {
            var verified=core.PollStatus();redrawBefore=gestureTraces.LastOrDefault(e=>e.Index==8);
            Check(verified.CommandAck>=verifySequence&&verified.DiagnosticResult==0&&redrawBefore!=null,
                "取得原生背景還原基線",new {verified.CommandAck,verified.DiagnosticResult,counts=redrawBefore});
            popupTraceStart=gestureTraces.Count;popupExpected=new Rectangle(arena.X+30,arena.Y+30,80,40);
            verifySequence=core.Diagnostic(7,popupExpected.X,popupExpected.Y,popupExpected.X+80,popupExpected.Y+40,0);Advance(12);
        }
        else if(phase==12&&core.CommandReady&&elapsed>100)
        {
            CheckPopup("小範圍拖曳仍顯示真正新增選單");
            popupTraceStart=gestureTraces.Count;popupExpected=new Rectangle(arena.Right-80,arena.Bottom-40,80,40);
            verifySequence=core.Diagnostic(7,arena.Right,arena.Bottom,arena.Right-80,arena.Bottom-40,0);Advance(13);
        }
        else if(phase==13&&core.CommandReady&&elapsed>100)
        {
            CheckPopup("反向小範圍拖曳的選單與精確尺寸");
            core.Diagnostic(1,arena.X+60,arena.Y+60,arena.X+140,arena.Y+100,0);Advance(14);
        }
        else if(phase==14&&groups.Count==1&&core.CommandReady)
        {
            var g=groups[0];Check(g.x==arena.X+60&&g.y==arena.Y+60&&g.width==80&&g.height==40&&g.members.Count==0,
                "小框建立保持80×40且不擷取無法容納的圖示",new {g.x,g.y,g.width,g.height,members=g.members.Count});
            core.Diagnostic(2,10,10,0,0,g.id);Advance(15);
        }
        else if(phase==15&&core.CommandReady&&elapsed>120)
        {
            var g=groups[0];Check(g.x==arena.X+70&&g.y==arena.Y+70&&g.width==80&&g.height==40,
                "移動小框不跳回固定最小尺寸",new {g.x,g.y,g.width,g.height});
            core.Diagnostic(3,0,0,1,1,g.id);Advance(16);
        }
        else if(phase==16&&core.CommandReady&&elapsed>120)
        {
            var g=groups[0];Check(g.width==1&&g.height==1&&g.members.Count==0,"退化尺寸只保留一像素空框",new {g.width,g.height,members=g.members.Count});
            core.Diagnostic(3,0,0,arena.Width,arena.Height,g.id);Advance(17);
        }
        else if(phase==17&&core.CommandReady&&elapsed>120)
        {
            var g=groups[0];core.Diagnostic(2,arena.X-g.x,arena.Y-g.y,0,0,g.id);Advance(2);
        }
        else if(phase==2&&groups.Count==1)
        {
            var g=groups[0];Check(g.x==arena.X&&g.y==arena.Y&&g.width==arena.Width&&g.height==arena.Height,"反向拖曳矩形正規化及精確大小",new {g.x,g.y,g.width,g.height});
            var a=Fixture(fixtureA);var b=Fixture(fixtureB);var c=Fixture(fixtureC);
            ApplyPositions(new List<DesktopPosition>{new DesktopPosition(a.id,arena.X+30+current.clientOriginScreenX,arena.Y+70+current.clientOriginScreenY),
                new DesktopPosition(b.id,arena.Right+130+current.clientOriginScreenX,arena.Y+80+current.clientOriginScreenY),
                new DesktopPosition(c.id,arena.Right+130+current.clientOriginScreenX,arena.Y+180+current.clientOriginScreenY)});
            RefreshMembership(false);Publish();Advance(3);
        }
        else if(phase==3&&elapsed>500)
        {
            var g=groups[0];var a=Fixture(fixtureA);var b=Fixture(fixtureB);
            Check(g.members.Contains(a.id)&&!g.members.Contains(b.id),"真實 Shell 圖示進框與框外歸屬",new {members=g.members.Count,total=current.items.Count});
            Check(current.items.Count==baseline.items.Count+3,"保留單一原生圖示集合",new {before=baseline.items.Count,after=current.items.Count});
            Check(status.PaintCount>attachPaintCount&&status.ItemDrawCount>0,"原生繪製通知實際經過核心",new {status.PaintCount,status.ItemDrawCount});
            Check(status.Gpu==null||(!status.Gpu.Active&&status.Gpu.Window==0),
                "原生圖示維持於原桌面視窗",new {baseline.listViewHwnd,status.Gpu});
            CaptureArena();
            core.Diagnostic(2,100,60,0,0,g.id);Advance(4);
        }
        else if(phase==4&&elapsed>500)
        {
            var g=groups[0];Check(g.x==arena.X+100&&g.y==arena.Y+60,"分類框移動控制器",new {g.x,g.y});
            var a=Fixture(fixtureA);Check(a.clientX==g.x+AutoClassifier.HorizontalPadding&&a.clientY==g.y+42,"移動框同步移動原圖示",new {a.clientX,a.clientY});
            var members=new[]{Fixture(fixtureA),Fixture(fixtureB),Fixture(fixtureC)}.OrderBy(i=>i.viewIndex).ToList();
            // Make the native first-index anchor the third layout item, so narrowing forces it to a new row.
            var ordered=new[]{members[1],members[2],members[0]};
            ApplyPositions(ordered.Select((i,index)=>new DesktopPosition(i.id,g.x+30+index*current.spacingX+current.clientOriginScreenX,
                g.y+70+current.clientOriginScreenY)).ToList());
            RefreshMembership(false);Publish();
            Check(g.members.Count==3,"三個原生圖示的拖曳成員",new {members=g.members.Count});
            performanceAnchors=current.items.Where(i=>g.members.Contains(i.id)).Select(i=>new DesktopPosition(i.id,i.screenX,i.screenY)).ToList();
            performanceFrameX=g.x;performanceFrameY=g.y;performanceStep=0;nextPerformanceStep=DateTime.UtcNow;Advance(41);
        }
        else if(phase==41&&core.CommandReady&&DateTime.UtcNow>=nextPerformanceStep)
        {
            var g=groups[0];
            if(performanceStep>0)
            {
                Check(g.x==performanceFrameX+performanceStep*4&&g.y==performanceFrameY+performanceStep*2&&
                    performanceAnchors.All(p=>current.items.Any(i=>i.id==p.id&&i.screenX==p.screenX+performanceStep*4&&i.screenY==p.screenY+performanceStep*2)),
                    "拖曳途中圖示同步 "+performanceStep,new {g.x,g.y,members=performanceAnchors.Count});
                if(crashTest&&performanceStep==20)
                {
                    ProbeProgram.Write(output,"intentional-host-exit.json",new {intentional=true,hostPid=Process.GetCurrentProcess().Id,
                        nativePid=status.NativePid,guardExpected=true,activeDrag=true,step=performanceStep,members=performanceAnchors.Count,
                        completionPersisted=dragSession.LastMoveTiming.CompletionPersisted});
                    Process.GetCurrentProcess().Kill();return;
                }
            }
            if(performanceStep<40)
            {
                performanceStep++;core.Diagnostic(4,performanceStep*4,performanceStep*2,0,0,g.id);nextPerformanceStep=DateTime.UtcNow.AddMilliseconds(20);
            }
            else {core.Diagnostic(5,160,80,0,0,g.id);Advance(42);}
        }
        else if(phase==42&&dragGroup==null&&core.CommandReady)
        {
            Check(dragMeasurements.Count>=2,"連續拖曳效能記錄",new {measurements=dragMeasurements,status.BackgroundMaxUs,status.ResourceCreates,status.FullInvalidates});
            verifySequence=core.Diagnostic(8,0,0,0,0,0);Advance(421);
        }
        else if(phase==421&&core.CommandReady&&elapsed>50)
        {
            var verified=core.PollStatus();var redrawAfter=gestureTraces.LastOrDefault(e=>e.Index==8);
            var background=gestureTraces.LastOrDefault(e=>e.Index==9);
            Check(verified.CommandAck>=verifySequence&&verified.DiagnosticResult==0&&redrawAfter!=null&&
                verified.RenderCalls>0&&(redrawAfter.X+redrawAfter.Y+redrawAfter.Height)>(redrawBefore.X+redrawBefore.Y+redrawBefore.Height)&&
                (verified.Gpu==null||!verified.Gpu.Active),
                "拖曳時原生背景還原與框繪圖路徑持續執行",new {before=gpuBefore,after=verified.Gpu,redrawBefore,redrawAfter,background,
                    verified.CommandAck,verified.DiagnosticResult});
            core.Diagnostic(3,0,0,200,420,groups[0].id);Advance(43);
        }
        else if(phase==43&&dragGroup==null&&core.CommandReady&&elapsed>300)
        {
            var g=groups[0];
            Check(g.width==200&&g.members.Count==3&&current.items.Count(i=>g.members.Contains(i.id)&&i.clientY==g.y+42+current.spacingY)==1,
                "多圖示縮窄後跨列重排",new {g.width,g.height,members=g.members.Count});
            verifySequence=core.Diagnostic(6,g.x,g.y,g.width,g.height,g.id);Advance(44);
        }
        else if(phase==44&&core.CommandReady&&elapsed>80)
        {
            var verified=core.PollStatus();
            Check(verified.CommandAck>=verifySequence&&verified.DiagnosticResult==0,"重排後原生框與錨點同步已完成",
                new {expectedSequence=verifySequence,verified.CommandAck,verified.DiagnosticResult});
            var g=groups[0];performanceFrameX=g.x;performanceFrameY=g.y;
            performanceAnchors=current.items.Where(i=>g.members.Contains(i.id)).Select(i=>new DesktopPosition(i.id,i.screenX,i.screenY)).ToList();
            core.Diagnostic(4,32,16,0,0,g.id);Advance(45);
        }
        else if(phase==45&&core.CommandReady&&elapsed>80)
        {
            Check(performanceAnchors.All(p=>current.items.Any(i=>i.id==p.id&&i.screenX==p.screenX+32&&i.screenY==p.screenY+16)),
                "取消前圖示已跟隨位移",new {members=performanceAnchors.Count});
            core.Diagnostic(10,0,0,0,0,groups[0].id);Advance(46);
        }
        else if(phase==46&&dragGroup==null&&core.CommandReady&&elapsed>80)
        {
            Check(groups[0].x==performanceFrameX&&groups[0].y==performanceFrameY&&
                performanceAnchors.All(p=>current.items.Any(i=>i.id==p.id&&i.screenX==p.screenX&&i.screenY==p.screenY)),
                "取消拖曳同步還原框與全部成員",new {members=performanceAnchors.Count});
            core.Diagnostic(3,0,0,80,40,groups[0].id);Advance(47);
        }
        else if(phase==47&&dragGroup==null&&core.CommandReady&&elapsed>120)
        {
            Check(groups[0].width==80&&groups[0].height==40&&
                performanceAnchors.All(p=>current.items.Any(i=>i.id==p.id&&i.screenX==p.screenX&&i.screenY==p.screenY)),
                "縮小至無內容空間時不強制搬動圖示",new {groups[0].width,groups[0].height,members=performanceAnchors.Count});
            verifySequence=core.Diagnostic(6,groups[0].x,groups[0].y,80,40,groups[0].id);Advance(49);
        }
        else if(phase==49&&core.CommandReady&&elapsed>120)
        {
            var verified=core.PollStatus();
            Check(verified.CommandAck>=verifySequence&&verified.DiagnosticResult==0,"自由縮小後的原生框尺寸讀回",
                new {expectedSequence=verifySequence,verified.CommandAck,verified.DiagnosticResult});
            CaptureArena("small-frame-icons-visible.png");
            core.Diagnostic(3,0,0,200,420,groups[0].id);Advance(48);
        }
        else if(phase==48&&dragGroup==null&&core.CommandReady&&elapsed>120)
        {
            RefreshMembership(false);Publish();
            var a=Fixture(fixtureA);
            var g=groups[0];
            ApplyPositions(new List<DesktopPosition>{new DesktopPosition(a.id,g.x+g.width+180+current.clientOriginScreenX,g.y+g.height+10+current.clientOriginScreenY)});
            RefreshMembership(false);Publish();Advance(5);
        }
        else if(phase==5&&elapsed>400)
        {
            Check(!groups[0].members.Contains(Fixture(fixtureA).id),"原圖示拖出後解除分組",new {members=groups[0].members.Count});
            core.Diagnostic(3,0,0,600,420,groups[0].id);Advance(6);
        }
        else if(phase==6&&elapsed>400)
        {
            Check(groups[0].width==600&&groups[0].height==420,"分類框尺寸控制器",new {groups[0].width,groups[0].height});
            ProbeProgram.Write(output,"selftest-interaction.json",new {ok=true,checks=checks.Count,inputInjection=false,method="native-owned diagnostic controller + real Shell positioning; no physical mouse test"});
            BeginStop();
        }
    }
    DesktopItem Fixture(string path){return current.items.Find(i=>String.Equals(i.parsingName,path,StringComparison.OrdinalIgnoreCase));}
    void CheckGpuInputRegion(Group group,DesktopItem fixture,NativeGpuStatus gpu)
    {
        IntPtr window=new IntPtr(gpu.Window);uint owner;uint thread=GetWindowThreadProcessId(window,out owner);
        var hole=new NativePoint {X=fixture.clientX+current.spacingX/2,Y=fixture.clientY+16};
        var body=new NativePoint {X=group.x+group.width-12,Y=group.y+group.height-12};
        ClientToScreen(shell.ListViewHwnd,ref hole);ClientToScreen(shell.ListViewHwnd,ref body);
        IntPtr packed=new IntPtr(unchecked((body.Y<<16)|(body.X&0xffff))),hit;
        bool queried=SendMessageTimeout(window,0x84,IntPtr.Zero,packed,0x22,1000,out hit)!=IntPtr.Zero;
        ScreenToClient(window,ref hole);ScreenToClient(window,ref body);
        IntPtr region=CreateRectRgn(0,0,0,0);int kind=0;bool holeExcluded=false,bodyIncluded=false;
        try
        {
            if(region!=IntPtr.Zero){kind=GetWindowRgn(window,region);holeExcluded=!PtInRegion(region,hole.X,hole.Y);bodyIncluded=PtInRegion(region,body.X,body.Y);}
        }
        finally{if(region!=IntPtr.Zero)DeleteObject(region);}
        Check(owner==baseline.explorerPid&&thread==core.ExplorerThreadId&&GetParent(window)==shell.ViewHwnd&&
            queried&&hit.ToInt64()==-1&&kind>1&&holeExcluded&&bodyIncluded,
            "GPU圖層輸入穿透及原生圖示區域保留",new {owner,thread,gpu.Window,queried,hit=hit.ToInt64(),kind,holeExcluded,bodyIncluded});
    }
    void CheckPopup(string name)
    {
        var verified=core.PollStatus();var recent=gestureTraces.Skip(popupTraceStart).ToList();
        bool visible=recent.Any(e=>e.Index==5&&e.X==popupExpected.X&&e.Y==popupExpected.Y&&e.Width==popupExpected.Width&&e.Height==popupExpected.Height);
        bool closed=recent.Any(e=>e.Index==3);
        Check(verified.CommandAck>=verifySequence&&verified.DiagnosticResult==0&&visible&&closed&&!verified.PopupActive,
            name,new {expectedSequence=verifySequence,verified.CommandAck,verified.DiagnosticResult,visible,closed,verified.PopupActive,
                popupExpected.X,popupExpected.Y,popupExpected.Width,popupExpected.Height});
    }
    bool IsFixture(DesktopItem item){return String.Equals(item.parsingName,fixtureA,StringComparison.OrdinalIgnoreCase)||String.Equals(item.parsingName,fixtureB,StringComparison.OrdinalIgnoreCase)||String.Equals(item.parsingName,fixtureC,StringComparison.OrdinalIgnoreCase);}
    void CaptureArena(string leaf="native-frame.png")
    {
        using(var bitmap=new Bitmap(arena.Width+24,arena.Height+24))
        using(var graphics=Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(arena.X-12+current.clientOriginScreenX,arena.Y-12+current.clientOriginScreenY,0,0,bitmap.Size);
            bitmap.Save(Path.Combine(output,leaf),System.Drawing.Imaging.ImageFormat.Png);
        }
    }
    void CapturePopup()
    {
        EnumThreadWindows(core.ExplorerThreadId,delegate(IntPtr window,IntPtr ignored)
        {
            var name=new StringBuilder(64);GetClassName(window,name,name.Capacity);
            NativeRect bounds;
            if(name.ToString()!="#32768"||!IsWindowVisible(window)||!GetWindowRect(window,out bounds))return true;
            int width=bounds.Right-bounds.Left,height=bounds.Bottom-bounds.Top;
            if(width<1||height<1||width>1000||height>600)return true;
            using(var bitmap=new Bitmap(width,height))
            using(var graphics=Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.Left,bounds.Top,0,0,bitmap.Size);
                bitmap.Save(Path.Combine(output,"native-create-menu-"+gestureTraces.Count+".png"),System.Drawing.Imaging.ImageFormat.Png);
            }
            return false;
        },IntPtr.Zero);
    }
    void BeginStop()
    {
        if(stopping||finished)return;stopping=true;phaseStarted=DateTime.UtcNow;
        EndGeometry(false);
        if(core!=null){core.Shutdown();timer.Start();}else FinishStop();
    }
    void FinishStop()
    {
        if(finished)return;timer.Stop();bool restoreComplete=false,servicePositionsSafe=false;
        try
        {
            if(core!=null)
            {
                var detached=core.PollStatus();ProbeProgram.Write(output,"native-detach.json",detached);
                if(selfTest)Check(detached.Gpu==null||(!detached.Gpu.Active&&detached.Gpu.Window==0),
                    "退出後沒有殘留的自有覆蓋視窗",detached.Gpu);
                core.Dispose();core=null;
            }
            if(guardianScope!=null&&(service==null||serviceMutationStarted))
            {
                var gate=NativeGuardianGate.WaitForStop(guardianScope,8000);
                ProbeProgram.Write(output,"native-stop-gate.json",gate);
                if(!gate.SafeToRestore)throw new InvalidOperationException("原生核心尚未確認停止，已保留復原日誌。");
            }
            if(shell!=null&&journal!=null)
            {
                knownHidden.Clear();startupLogicalMembers.Clear();viewportInitialized=false;
                var stoppedPhysical=shell.Capture();externalMoves|=(stoppedPhysical.folderFlags&5)!=0;journal.ReconcileStoppedPositions(stoppedPhysical);
                DesktopSnapshot serviceDesired=service==null?null:stoppedPhysical;
                if(serviceDesired!=null)
                {
                    var present=new HashSet<string>(serviceDesired.items.Select(i=>i.id),StringComparer.Ordinal);
                    foreach(var g in groups)g.members.RemoveAll(id=>!present.Contains(id));
                }
                var plan=shell.RestoreManagedPositions(journal);
                externalMoves|=plan.skipped.Values.Any(reason=>reason.Contains("使用者")||reason.Contains("最後套用"));
                bool flags=shell.RestoreManagedLayoutFlags(journal,externalMoves);
                servicePositionsSafe=plan.skipped.Count==0||plan.skipped.Values.All(DesktopLayoutJournal.SafeSkippedReason);
                ProbeProgram.CleanupFixtures(output,Process.GetCurrentProcess().Id);
                for(int i=0;i<15;i++)
                {
                    current=CaptureLogical();
                    if(!selfTest||current.items.Count==baseline.items.Count)break;
                    Thread.Sleep(100);
                }
                ProbeProgram.Write(output,"restored.json",new {restored=plan.positions.Count,skipped=plan.skipped,flags,after=Redacted(current)});
                servicePositionsSafe=servicePositionsSafe&&((current.folderFlags&5)==(baseline.folderFlags&5)||externalMoves);
                if(service!=null&&serviceError==null)SaveServiceLayout(current,serviceDesired);
                if(selfTest)
                {
                    Check((current.folderFlags&5)==(baseline.folderFlags&5),"自動排列與格線旗標已還原",new {before=baseline.folderFlags,after=current.folderFlags});
                    var afterById=current.items.ToDictionary(i=>i.id);
                    var mismatches=baseline.items.Where(i=>!afterById.ContainsKey(i.id)||afterById[i.id].screenX!=i.screenX||afterById[i.id].screenY!=i.screenY).Select(i=>i.id).ToList();
                    Check(current.items.Count==baseline.items.Count&&mismatches.Count==0,"原有桌面項目與位置逐項核對",new {count=current.items.Count,mismatches});
                }
                restoreComplete=plan.skipped.Count==0&&(current.folderFlags&5)==(baseline.folderFlags&5);
            }
            ProbeProgram.Write(output,"clean-exit.json",new {ok=ExitCode==0,detached=true,restoreComplete,preservedLaterUserChanges=externalMoves,utc=DateTime.UtcNow.ToString("o")});
            if(service!=null&&(!serviceMutationStarted||servicePositionsSafe))
                ProbeProgram.Write(output,"recovery-complete.json",new {safe=true,noMutation=!serviceMutationStarted,nativeStopped=true,
                    positionsRestored=servicePositionsSafe,preservedLaterUserChanges=externalMoves});
            if(service!=null)WriteServiceStatus(null);
        }
        catch(Exception error){ExitCode=1;ProbeProgram.Write(output,"restore-error.json",new {error=error.ToString()});}
        finally
        {
            if(journal!=null){journal.Dispose();journal=null;}if(shell!=null){shell.Dispose();shell=null;}
            finished=true;Close();
        }
    }
    void Fail(Exception error)
    {
        serviceError=error.Message;
        ExitCode=1;ProbeProgram.Write(output,"error.json",new {phase,error=error.ToString()});
        label.Text="驗證已停止："+error.Message;
        if(stopping){timer.Stop();finished=true;Close();return;}
        BeginStop();
    }
    [DllImport("user32.dll")]static extern short GetAsyncKeyState(int key);
    delegate bool EnumWindowCallback(IntPtr window,IntPtr context);
    [StructLayout(LayoutKind.Sequential)]struct NativeRect {public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)]struct NativePoint {public int X,Y;}
    [DllImport("user32.dll")]static extern bool EnumThreadWindows(uint thread,EnumWindowCallback callback,IntPtr context);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="GetClassNameW")]static extern int GetClassName(IntPtr window,StringBuilder name,int capacity);
    [DllImport("user32.dll")]static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]static extern bool GetWindowRect(IntPtr window,out NativeRect bounds);
    [DllImport("user32.dll")]static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")]static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    [DllImport("user32.dll")]static extern bool ClientToScreen(IntPtr window,ref NativePoint point);
    [DllImport("user32.dll")]static extern bool ScreenToClient(IntPtr window,ref NativePoint point);
    [DllImport("user32.dll")]static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW",SetLastError=true)]static extern IntPtr SendMessageTimeout(IntPtr window,uint message,IntPtr wp,IntPtr lp,uint flags,uint timeout,out IntPtr result);
    [DllImport("user32.dll")]static extern int GetWindowRgn(IntPtr window,IntPtr region);
    [DllImport("gdi32.dll")]static extern IntPtr CreateRectRgn(int left,int top,int right,int bottom);
    [DllImport("gdi32.dll")]static extern bool PtInRegion(IntPtr region,int x,int y);
    [DllImport("gdi32.dll")]static extern bool DeleteObject(IntPtr value);
}
