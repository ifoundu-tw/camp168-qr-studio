// Product adapter for the independently verified R2 controller. Shell and native
// transactions remain on the original STA; the product only exchanges local JSON.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Yue.DesktopCore;

internal sealed class ServiceOptions
{
    internal string Profile, Session, Output;
    internal int OwnerPid;
    internal long OwnerStart;
    internal static string Arg(string[] args,string key)
    {
        int at=Array.IndexOf(args,key);
        if(at<0||at+1>=args.Length)throw new InvalidDataException("缺少桌面核心啟動參數。");
        return args[at+1];
    }
    internal static ServiceOptions Parse(string[] args,string output)
    {
        var o=new ServiceOptions {Profile=Path.GetFullPath(Arg(args,"--profile")),Session=Arg(args,"--session"),
            OwnerPid=Int32.Parse(Arg(args,"--owner")),OwnerStart=Int64.Parse(Arg(args,"--owner-start")),Output=Path.GetFullPath(output)};
        Guid id;
        if(!Guid.TryParseExact(o.Session,"N",out id)||o.OwnerPid<=0||o.OwnerStart<=0||
            !String.Equals(o.Output,Path.Combine(o.Profile,"runs",o.Session),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("桌面核心工作階段資料不正確。");
        CheckPath(o.Profile);CheckPath(o.Output);
        return o;
    }
    internal static void CheckPath(string path)
    {
        string next=Path.GetFullPath(path);
        while(!String.IsNullOrEmpty(next))
        {
            if((Directory.Exists(next)||File.Exists(next))&&(File.GetAttributes(next)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("桌面核心不接受重新導向的資料路徑。");
            next=Path.GetDirectoryName(next);
        }
    }
    internal bool OwnerAlive()
    {
        try {using(var p=Process.GetProcessById(OwnerPid))return !p.HasExited&&p.StartTime.ToUniversalTime().Ticks==OwnerStart;}
        catch(ArgumentException){return false;}catch(InvalidOperationException){return false;}
    }
}

internal static partial class ProbeProgram
{
    internal static int RunService(string[] args,string output)
    {
        ServiceOptions o=ServiceOptions.Parse(args,output);
        string identity;
        using(var sha=SHA256.Create())identity=BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(o.Profile.ToUpperInvariant()))).Replace("-","");
        using(var mutex=new Mutex(false,"Local\\YueDesktopCore.Service."+identity))
        {
            bool locked=false,entered=false;
            try
            {
                try{locked=mutex.WaitOne(0);}catch(AbandonedMutexException){locked=true;}
                if(!locked)throw new InvalidOperationException("桌面核心已在執行，請勿重複啟動。");
                if(!o.OwnerAlive())throw new InvalidOperationException("找不到原本的小工具程序。");
                Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
                using(var form=new ProbeHost(false,false,output))
                {
                    form.ConfigureService(o);entered=true;Application.Run(form);return form.ExitCode;
                }
            }
            catch(Exception error)
            {
                if(!entered)Write(output,"recovery-complete.json",new {safe=true,noMutation=true,nativeStopped=true,positionsRestored=false,preservedLaterUserChanges=false});
                Write(output,"status.json",new {session=o.Session,pid=Process.GetCurrentProcess().Id,ownerPid=o.OwnerPid,
                    service=true,ready=false,stopping=true,error=error.Message,groups=new object[0]});return 1;
            }
            finally{if(locked)mutex.ReleaseMutex();}
        }
    }
}

internal sealed partial class ProbeHost
{
    internal sealed class SavedGroup { public int id,x,y,width,height,rowOffset;public string title,color=AutoClassifier.DefaultColor;public double opacity=AutoClassifier.DefaultOpacity;public List<string> memberIds=new List<string>(); }
    internal sealed class SavedPlacement {public string id;public int expectedX,expectedY,desiredX,desiredY;}
    internal sealed class SavedLayout
    {
        public int schema=1;public string topology;public bool layoutLocked;
        public List<SavedGroup> groups=new List<SavedGroup>();
        public List<SavedPlacement> placements=new List<SavedPlacement>();
    }
    sealed class AutoTransaction {public int schema=1;public SavedLayout previous;}
    sealed class ServiceCommand {public string session {get;set;}public string requestId {get;set;}public string action {get;set;}public string title {get;set;}public string color {get;set;}public double? opacity {get;set;}public bool? locked {get;set;}public int? rowOffset {get;set;}public int groupId {get;set;}}
    ServiceOptions service;
    SavedLayout serviceLayout;
    string serviceError,serviceNotice,lastServiceRequest;
    DateTime nextServicePoll;
    bool serviceDirty,serviceMutationStarted;

    internal void ConfigureService(ServiceOptions options)
    {
        service=options;ShowInTaskbar=false;Opacity=0;
        Text="美工必備小工具 桌面核心 · by yue";
        Shown+=delegate{Hide();};
    }
    void ServiceBeforeAttach()
    {
        // Never stack this controller on the test controller, another bundle,
        // or a previous guardian that has not completed recovery.
        using(var explorer=Process.GetProcessById((int)baseline.explorerPid))
            foreach(ProcessModule module in explorer.Modules)
                if(String.Equals(module.ModuleName,"YueNativeDesktopCore.dll",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("另一個原生桌面核心尚未結束；請先關閉獨立測試版，再啟用桌面分類。");
        string runs=Path.Combine(service.Profile,"runs");
        if(Directory.Exists(runs))foreach(string run in Directory.GetDirectories(runs))
        {
            ServiceOptions.CheckPath(run);
            if(String.Equals(run,output,StringComparison.OrdinalIgnoreCase)||!File.Exists(Path.Combine(run,"layout-journal.json")))continue;
            if(!ServiceRecoveryComplete(run))
                throw new InvalidOperationException("上次桌面核心仍有待核對的還原日誌，暫不再次附掛。請稍候再啟用；日誌已保留。");
        }
        RecoverAutoLayout();
        string path=Path.Combine(service.Profile,"layout.json");ServiceOptions.CheckPath(path);
        serviceLayout=new SavedLayout();
        if(File.Exists(path))
        {
            if(new FileInfo(path).Length>2*1024*1024)throw new InvalidDataException("原生分類框設定過大。");
            serviceLayout=ProbeProgram.Json.Deserialize<SavedLayout>(File.ReadAllText(path));
            ValidateLayout(serviceLayout);
        }
        layoutLocked=serviceLayout.layoutLocked;
        foreach(var g in serviceLayout.groups)
            groups.Add(new Group{id=g.id,title=g.title,color=g.color,opacity=g.opacity,x=g.x,y=g.y,width=g.width,height=g.height,rowOffset=g.rowOffset,members=new List<string>(g.memberIds)});
        nextGroup=groups.Count==0?1:groups.Max(g=>g.id)+1;
        ProbeProgram.Write(output,"service-owner.json",new {service.Session,service.OwnerPid,service.OwnerStart});
    }
    static bool ServiceRecoveryComplete(string run)
    {
        try
        {
            string receipt=Path.Combine(run,"recovery-complete.json");
            if(File.Exists(receipt))
            {
                var value=ProbeProgram.Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(receipt));
                if(Flag(value,"safe")&&Flag(value,"nativeStopped")&&(Flag(value,"positionsRestored")||Flag(value,"noMutation")))return true;
            }
            string result=Path.Combine(run,"guardian-result.json"),gate=Path.Combine(run,"guardian-native-stop.json");
            if(!File.Exists(result)||!File.Exists(gate))return false;
            var restored=ProbeProgram.Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(result));
            var stopped=ProbeProgram.Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(gate));
            var skipped=restored.ContainsKey("skipped")?restored["skipped"] as Dictionary<string,object>:null;
            return Flag(restored,"ok")&&Flag(stopped,"SafeToRestore")&&skipped!=null&&skipped.Values.All(v=>DesktopLayoutJournal.SafeSkippedReason(Convert.ToString(v)))&&
                (Flag(restored,"flags")||Flag(restored,"flagsVerified")||skipped.Count>0);
        }
        catch(IOException){return false;}catch(ArgumentException){return false;}catch(InvalidOperationException){return false;}
    }
    static bool Flag(Dictionary<string,object> value,string key){object v;return value!=null&&value.TryGetValue(key,out v)&&v is bool&&(bool)v;}
    void ServiceGuardianReady()
    {
        var watch=Stopwatch.StartNew();string ready=Path.Combine(output,"guardian-ready.json");
        bool grant=false;
        while(watch.ElapsedMilliseconds<5000)
        {
            if(File.Exists(ready))
            {
                var value=ProbeProgram.Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(ready));
                grant=Flag(value,"ok")&&Convert.ToUInt32(value["explorerPid"])==baseline.explorerPid;break;
            }
            Thread.Sleep(20);
        }
        if(!grant)throw new InvalidOperationException("另一個桌面核心仍在執行或還原，請稍候再啟用。");
        var refreshed=CaptureLogical();
        if(refreshed.explorerPid!=baseline.explorerPid)throw new InvalidOperationException("Windows 桌面已重建，請重新啟用。");
        baseline=current=refreshed;
        journal=DesktopLayoutJournal.Create(Path.Combine(output,"layout-journal.json"),baseline);
        ProbeProgram.Write(output,"baseline.json",Redacted(baseline));
    }
    internal static void ValidateLayout(SavedLayout layout)
    {
        if(layout==null||layout.schema!=1||layout.groups==null||layout.groups.Count>32||layout.placements==null||layout.placements.Count>2048)
            throw new InvalidDataException("原生分類框設定格式不正確，原檔已保留。");
        var ids=new HashSet<int>();var orderedMembers=new HashSet<string>(StringComparer.Ordinal);
        foreach(var g in layout.groups)
        {
            if(g==null||g.id<1||g.id>=Int32.MaxValue||!ids.Add(g.id)||String.IsNullOrWhiteSpace(g.title)||g.title.Length>80||
                g.width<1||g.height<1||g.width>32768||g.height>32768||g.rowOffset<0||g.rowOffset>2048||Math.Abs((long)g.x)>1000000||Math.Abs((long)g.y)>1000000)
                throw new InvalidDataException("原生分類框設定有無效尺寸或名稱，原檔已保留。");
            g.color=AutoClassifier.NormalizeColor(g.color);
            g.opacity=AutoClassifier.ValidateOpacity(g.opacity);
            if(g.memberIds==null)g.memberIds=new List<string>();
            if(g.memberIds.Count>2048||g.memberIds.Any(id=>String.IsNullOrEmpty(id)||id.Length>4096||!orderedMembers.Add(id)))
                throw new InvalidDataException("原生分類框的排序資料不正確，原檔已保留。");
        }
        var members=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in layout.placements)
            if(p==null||String.IsNullOrEmpty(p.id)||p.id.Length>4096||!members.Add(p.id)||
                Math.Abs((long)p.expectedX)>1000000||Math.Abs((long)p.expectedY)>1000000||
                Math.Abs((long)p.desiredX)>1000000||Math.Abs((long)p.desiredY)>1000000)
                throw new InvalidDataException("原生圖示位置設定不正確，原檔已保留。");
    }
    internal static HashSet<string> StartupLogicalMembers(SavedLayout layout,DesktopSnapshot physical)
    {
        if(layout==null||physical==null)throw new ArgumentNullException();
        var result=new HashSet<string>(StringComparer.Ordinal);
        if(layout.topology!=physical.topologyFingerprint)return result;
        var members=new HashSet<string>(layout.groups.SelectMany(g=>g.memberIds),StringComparer.Ordinal);
        var saved=layout.placements.ToDictionary(p=>p.id,StringComparer.Ordinal);
        foreach(var item in physical.items)
        {
            SavedPlacement p;
            if(item.hasPosition&&members.Contains(item.id)&&saved.TryGetValue(item.id,out p)&&item.screenX==p.expectedX&&item.screenY==p.expectedY)result.Add(item.id);
        }
        return result;
    }
    void ServicePrepareRestorePlacements()
    {
        // Disabling the Shell's AutoArrange/Snap flags may itself reflow icons.
        // Authorize saved membership against the fresh, unmodified snapshot.
        startupLogicalMembers.Clear();startupLogicalMembers.UnionWith(StartupLogicalMembers(serviceLayout,current));
    }
    internal static List<DesktopPosition> StartupRestoreTargets(SavedLayout layout,DesktopSnapshot physical,ISet<string> eligible)
    {
        var targets=new List<DesktopPosition>();
        if(layout.topology!=physical.topologyFingerprint)return targets;
        var byId=physical.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
        foreach(var p in layout.placements)
        {
            DesktopItem item;
            if(eligible.Contains(p.id)&&byId.TryGetValue(p.id,out item)&&item.hasPosition&&
                (item.screenX!=p.desiredX||item.screenY!=p.desiredY))targets.Add(new DesktopPosition(p.id,p.desiredX,p.desiredY));
        }
        return targets;
    }
    void ServiceRestorePlacements()
    {
        if(current.topologyFingerprint!=baseline.topologyFingerprint||current.explorerPid!=baseline.explorerPid||
            current.desktopViewHwnd!=baseline.desktopViewHwnd||current.listViewHwnd!=baseline.listViewHwnd)
            throw new InvalidOperationException("Windows 桌面已重建，已保留原始分類資料，請重新啟用。");
        if(serviceLayout.topology==current.topologyFingerprint)
        {
            var targets=StartupRestoreTargets(serviceLayout,current,startupLogicalMembers);
            if(targets.Count>0)current=shell.PositionBatch(targets,journal);
        }
        UpdateMembership(current,false,false);
        // Visibility/positioning starts only after ABI3 native acknowledgement.
        UpdateMembership(current,false,false);ServiceMarkDirty();
    }
    void ServiceMarkDirty(){if(service!=null)serviceDirty=true;}
    void SaveServiceLayout(DesktopSnapshot expected,DesktopSnapshot desired,bool projectJournal=false)
    {
        if(service==null||expected==null||desired==null)return;
        var before=(projectJournal?desired:expected).items.ToDictionary(i=>i.id,i=>new DesktopPosition(i.id,i.screenX,i.screenY),StringComparer.Ordinal);
        if(projectJournal&&journal!=null)foreach(var p in journal.PlanRestore(desired).positions)before[p.id]=p;
        var members=new HashSet<string>(groups.SelectMany(g=>g.members),StringComparer.Ordinal);
        var layout=new SavedLayout {topology=desired.topologyFingerprint,layoutLocked=layoutLocked,
            groups=groups.Select(g=>new SavedGroup{id=g.id,title=g.title,color=AutoClassifier.NormalizeColor(g.color),opacity=AutoClassifier.ValidateOpacity(g.opacity),x=g.x,y=g.y,width=g.width,height=g.height,rowOffset=g.rowOffset,memberIds=new List<string>(g.members)}).ToList(),
            placements=desired.items.Where(i=>members.Contains(i.id)&&i.hasPosition&&before.ContainsKey(i.id)).Select(i=>
                new SavedPlacement{id=i.id,expectedX=before[i.id].screenX,expectedY=before[i.id].screenY,desiredX=i.screenX,desiredY=i.screenY}).ToList()};
        ValidateLayout(layout);ServiceOptions.CheckPath(Path.Combine(service.Profile,"layout.json"));
        WriteProfileFile("layout.json",layout);serviceLayout=layout;serviceDirty=false;
    }
    void ServiceTick(NativeCoreStatus status)
    {
        if(DateTime.UtcNow<nextServicePoll)return;
        nextServicePoll=DateTime.UtcNow.AddMilliseconds(250);
        if(!service.OwnerAlive()){BeginStop();return;}
        if(!stopping&&status.Attached)ReadServiceCommand();
        if(serviceDirty&&!stopping&&dragGroup==null&&!core.IconDragActive&&GetAsyncKeyState(1)>=0)SaveServiceLayout(baseline,current,true);
        WriteServiceStatus(status);
    }
    void WriteServiceStatus(NativeCoreStatus status)
    {
        if(service==null)return;
        ProbeProgram.Write(output,"status.json",new {session=service.Session,pid=Process.GetCurrentProcess().Id,ownerPid=service.OwnerPid,
            service=true,ready=status!=null&&status.Attached&&!stopping,stopping,layoutLocked,error=serviceError,notice=serviceNotice,
            groups=groups.Select(g=>new {g.id,g.title,color=AutoClassifier.NormalizeColor(g.color),opacity=AutoClassifier.ValidateOpacity(g.opacity),g.x,g.y,g.width,g.height,g.rowOffset,
                items=g.members.Select(id=>current==null?null:current.items.Find(i=>i.id==id)).Where(i=>i!=null)
                    .Select(i=>new {id=i.id,name=i.displayName,exists=true,hidden=i.viewHidden}).ToArray()}).ToArray()});
    }
    void ReadServiceCommand()
    {
        string path=Path.Combine(output,"request.json");if(!File.Exists(path))return;
        ServiceOptions.CheckPath(path);
        if(new FileInfo(path).Length>65536)throw new InvalidDataException("桌面核心操作資料過大。");
        var cmd=ProbeProgram.Json.Deserialize<ServiceCommand>(File.ReadAllText(path));
        Guid id;
        if(cmd==null||cmd.session!=service.Session||!Guid.TryParseExact(cmd.requestId,"N",out id))
            throw new InvalidDataException("桌面核心操作驗證失敗。");
        File.Delete(path);
        if(cmd.requestId==lastServiceRequest)return;
        lastServiceRequest=cmd.requestId;
        bool visibilityModelChanged=false;
        var groupsBefore=groups.Select(CopyServiceGroup).ToList();int nextBefore=nextGroup;bool lockBefore=layoutLocked;long commitsBefore=viewportCommitSerial;
        try
        {
            serviceNotice=null;
            if(cmd.action!="stop"&&(dragGroup!=null||core.IconDragActive))throw new InvalidOperationException("請先放開滑鼠，再調整分類框設定。");
            if(cmd.action=="stop")BeginStop();
            else if(cmd.action=="lock")
            {
                if(!cmd.locked.HasValue)throw new InvalidOperationException("請指定是否鎖定分類框位置與大小。");
                layoutLocked=cmd.locked.Value;core.SetLayoutLocked(layoutLocked);Publish();ServiceMarkDirty();
                serviceNotice=layoutLocked?"已鎖定所有分類框的位置與大小；檔案仍可移入、移出與排序。":"已解除分類框位置與大小鎖定。";
            }
            else if(cmd.action=="auto")AutoClassify();
            else if(cmd.action=="scroll")
            {
                var g=groups.Find(v=>v.id==cmd.groupId);
                if(g==null||!cmd.rowOffset.HasValue||cmd.rowOffset.Value<0||cmd.rowOffset.Value>2048)
                    throw new InvalidOperationException("分類框或捲動列數不正確。");
                UpdateMembership(CaptureLogical(),true,false);visibilityModelChanged=true;g.rowOffset=cmd.rowOffset.Value;
                ApplyViewports(g.id,false,true);Publish();ServiceMarkDirty();
            }
            else if(cmd.action=="create")
            {
                string title=(cmd.title??"").Trim();
                if(title.Length<1||title.Length>80)throw new InvalidOperationException("分類名稱請填寫 1 到 80 個字。");
                if(groups.Count>=32)throw new InvalidOperationException("最多可以建立 32 個原生分類框。");
                var m=current.monitors.FirstOrDefault(v=>v.primary)??current.monitors.First();
                visibilityModelChanged=true;
                groups.Add(new Group{id=nextGroup++,title=title,x=m.workLeft-current.clientOriginScreenX+40+(groups.Count%6)*32,
                    y=m.workTop-current.clientOriginScreenY+40+(groups.Count%6)*32,width=320,height=280});
                RefreshMembership(true,false);ApplyViewports(groups.Last().id);Publish();ServiceMarkDirty();
            }
            else if(cmd.action=="rename"||cmd.action=="remove"||cmd.action=="color"||cmd.action=="opacity")
            {
                var g=groups.Find(v=>v.id==cmd.groupId);
                if(g==null)throw new InvalidOperationException("找不到這個原生分類框。");
                if(cmd.action=="remove")
                {
                    current=CaptureLogical();PublishReady();
                    visibilityModelChanged=true;groups.Remove(g);ApplyViewports(0,true);
                }
                else if(cmd.action=="color")
                {
                    if(String.IsNullOrEmpty(cmd.color))throw new InvalidOperationException("請選擇分類框顏色。");
                    g.color=AutoClassifier.NormalizeColor(cmd.color);serviceNotice="已更新分類框顏色。";
                }
                else if(cmd.action=="opacity")
                {
                    if(!cmd.opacity.HasValue)throw new InvalidOperationException("請設定分類框不透明度。");
                    g.opacity=AutoClassifier.ValidateOpacity(cmd.opacity.Value);serviceNotice="已更新分類框不透明度。";
                }
                else
                {
                    string title=(cmd.title??"").Trim();
                    if(title.Length<1||title.Length>80)throw new InvalidOperationException("分類名稱請填寫 1 到 80 個字。");
                    g.title=title;
                }
                Publish();ServiceMarkDirty();
            }
            else throw new InvalidOperationException("無法辨識這個原生桌面操作。");
            // The response follows the durable layout write and native receipt.
            if(!stopping){core.WaitForCommandReady(1500);if(serviceDirty)SaveServiceLayout(baseline,current,true);}
            WriteServiceStatus(stopping?null:core.PollStatus());
            ProbeProgram.Write(output,"response.json",new {session=service.Session,requestId=cmd.requestId,ok=true,error=(string)null,notice=serviceNotice});
        }
        catch(DesktopViewRefreshException error)
        {
            if(viewportCommitSerial!=commitsBefore)throw new DesktopMutationPendingException("更新結果尚未完成核對，已保留復原資料。",error);
            groups.Clear();groups.AddRange(groupsBefore);nextGroup=nextBefore;layoutLocked=lockBefore;core.SetLayoutLocked(layoutLocked);
            try{UpdateMembership(CaptureLogical(),false,false);if(!core.IconDragActive)PublishReady();}catch(DesktopViewRefreshException){}
            DeferViewportRefresh();WriteServiceStatus(core.PollStatus());
            ProbeProgram.Write(output,"response.json",new {session=service.Session,requestId=cmd.requestId,ok=false,error="桌面內容正在更新，本次未執行；請稍後再試。"});
        }
        catch(Exception error)
        {
            ProbeProgram.Write(output,"response.json",new {session=service.Session,requestId=cmd.requestId,ok=false,error=error.Message});
            // Unknown native completion must follow the original fail/guardian path.
            if(error is DesktopMutationPendingException)throw;
            if(visibilityModelChanged)throw new DesktopMutationPendingException("分類框更新尚未完成，已停止並保留圖示復原資料。",error);
        }
    }
    static Group CopyServiceGroup(Group g)
    {return new Group{id=g.id,x=g.x,y=g.y,width=g.width,height=g.height,rowOffset=g.rowOffset,title=g.title,color=g.color,opacity=g.opacity,members=new List<string>(g.members)};}
    void RecoverAutoLayout()
    {
        string path=Path.Combine(service.Profile,"auto-transaction.json");ServiceOptions.CheckPath(path);
        if(!File.Exists(path))return;
        if(new FileInfo(path).Length>3*1024*1024)throw new InvalidDataException("自動分類復原資料過大，已保留原檔。");
        var transaction=ProbeProgram.Json.Deserialize<AutoTransaction>(File.ReadAllText(path));
        if(transaction==null||transaction.schema!=1)throw new InvalidDataException("自動分類復原資料不正確。");
        ValidateLayout(transaction.previous);
        // ServiceBeforeAttach calls this only after previous native sessions
        // have a restoration receipt. Never replay an unfinished auto layout.
        WriteProfileFile("layout.json",transaction.previous);File.Delete(path);
    }
    void WriteProfileFile(string leaf,object value)
    {
        string path=Path.Combine(service.Profile,leaf),pending=path+".pending";
        ServiceOptions.CheckPath(path);ServiceOptions.CheckPath(pending);
        byte[] bytes=new UTF8Encoding(false).GetBytes(ProbeProgram.Json.Serialize(value));
        using(var stream=new FileStream(pending,FileMode.Create,FileAccess.Write,FileShare.None))
        {stream.Write(bytes,0,bytes.Length);stream.Flush(true);}
        if(File.Exists(path))File.Replace(pending,path,null);else File.Move(pending,path);
    }
    void AutoClassify()
    {
        if(GetAsyncKeyState(1)<0||GetAsyncKeyState(2)<0||core.PollStatus().PopupActive)
            throw new InvalidOperationException("請先放開滑鼠並關閉桌面選單，再執行自動分類。");
        core.WaitForCommandReady(1500);
        var before=CaptureLogical();UpdateMembership(before,true,false);
        var protectedIds=new HashSet<string>(groups.SelectMany(g=>g.members),StringComparer.Ordinal);
        foreach(var item in before.items.Where(i=>i.hasPosition))
            if(groups.Any(g=>item.clientX>=g.x&&item.clientX<(long)g.x+g.width&&item.clientY>=g.y&&item.clientY<(long)g.y+g.height))
                protectedIds.Add(item.id);
        var plan=AutoClassifier.BuildFixed(before.items.Select(i=>new AutoClassifier.Item{Id=i.id,Name=i.displayName,Path=i.parsingName,ViewHidden=i.viewHidden,
                X=i.clientX,Y=i.clientY,HasPosition=i.hasPosition&&before.monitors.Any(m=>i.screenX>=m.left&&i.screenY>=m.top&&
                    (long)i.screenX<(long)m.left+m.width&&(long)i.screenY<(long)m.top+m.height),FileSystem=i.fileSystem,Folder=i.folder,Link=i.link}).ToList(),
            before.monitors.OrderByDescending(m=>m.primary).Select(m=>new AutoClassifier.Area{X=m.workLeft-before.clientOriginScreenX,
                Y=m.workTop-before.clientOriginScreenY,Width=m.workWidth,Height=m.workHeight}).ToList(),
            groups.Select(g=>new AutoClassifier.Area{X=g.x,Y=g.y,Width=g.width,Height=g.height}).ToList(),
            protectedIds,groups.Count,nextGroup,before.spacingX,before.spacingY,FrameTitleHeight(before),FrameScrollbarWidth(before));
        if(plan.Groups.Count==0){serviceNotice=plan.Summary();return;}
        SaveServiceLayout(baseline,current,true);
        var previous=ProbeProgram.Json.Deserialize<SavedLayout>(ProbeProgram.Json.Serialize(serviceLayout));
        WriteProfileFile("auto-transaction.json",new AutoTransaction{previous=previous});
        var created=new List<Group>();int oldNext=nextGroup;bool committed=false;
        int anchor=plan.Groups[0].Id;
        try
        {
            PublishReady();
            foreach(var g in plan.Groups)
            {
                var added=new Group{id=g.Id,title=g.Title,color=g.Color,x=g.Bounds.X,y=g.Bounds.Y,width=g.Bounds.Width,height=g.Bounds.Height,members=new List<string>(g.Members)};
                created.Add(added);groups.Add(added);
            }
            nextGroup=oldNext+created.Count;ApplyViewports(anchor);committed=true;
            current=CaptureLogical();UpdateMembership(current,false,false);
            foreach(var planned in plan.Groups)
            {
                var actual=groups.Find(g=>g.id==planned.Id);
                if(actual==null||!new HashSet<string>(actual.members,StringComparer.Ordinal).SetEquals(planned.Members))
                    throw new InvalidOperationException("自動分類的圖示範圍未通過核對。");
            }
            PublishReady();SaveServiceLayout(baseline,current,true);
            File.Delete(Path.Combine(service.Profile,"auto-transaction.json"));
            serviceNotice=plan.Summary();
        }
        catch(DesktopMutationPendingException){throw;}
        catch(Exception error)
        {
            if(committed)throw new DesktopMutationPendingException("自動分類的捲動結果尚未完成核對，已保留復原資料。",error);
            try
            {
                foreach(var g in created)groups.Remove(g);
                nextGroup=oldNext;current=CaptureLogical();UpdateMembership(current,false,false);
                PublishReady();
                WriteProfileFile("layout.json",previous);serviceLayout=previous;serviceDirty=false;
                File.Delete(Path.Combine(service.Profile,"auto-transaction.json"));
            }
            catch(Exception rollback)
            {throw new DesktopMutationPendingException("自動分類尚未完成還原，已保留日誌並停止桌面核心。",new AggregateException(error,rollback));}
            throw new InvalidOperationException("自動分類未完成，已還原本次調整。"+error.Message,error);
        }
    }
}
