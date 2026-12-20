// Independent desktop helper foundation. No third-party binaries or code.
// Public Shell APIs: IFolderView(2), IShellFolder, IShellWindows.
// All live Shell calls must stay on the creating STA thread. Capturing is read-only.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Yue.DesktopCore
{
    public sealed class DesktopItem
    {
        public string id, displayName, parsingName, relativePidlBase64;
        public int viewIndex, clientX, clientY, screenX, screenY;
        public bool hasPosition, selected, fileSystem, folder, link, viewHidden;
        public uint attributes;
    }
    public sealed class DesktopMonitor
    {
        public string device;
        public int left, top, width, height, workLeft, workTop, workWidth, workHeight;
        public bool primary;
    }
    public sealed class DesktopSnapshot
    {
        public int protocolVersion = 1;
        public string utc, coordinateSpace = "physical-screen-px", topologyFingerprint;
        public string desktopViewHwnd, listViewHwnd;
        public uint explorerPid, folderFlags, viewMode;
        public bool autoArrange;
        public int clientOriginScreenX, clientOriginScreenY, spacingX, spacingY;
        public List<DesktopMonitor> monitors = new List<DesktopMonitor>();
        public List<DesktopItem> items = new List<DesktopItem>();
    }
    public sealed class DesktopPosition
    {
        public string id;
        public int screenX, screenY;
        public DesktopPosition() { }
        public DesktopPosition(string id, int x, int y) { this.id = id; screenX = x; screenY = y; }
    }
    public sealed class DesktopRestorePlan
    {
        public List<DesktopPosition> positions = new List<DesktopPosition>();
        public Dictionary<string, string> skipped = new Dictionary<string, string>();
        public List<string> alreadyRestored = new List<string>();
    }
    public sealed class DesktopDragTiming
    {
        public double VerifyScopeMs, ReadBeforeMs, PrepareMs, ApplyMs, ReadAfterMs, CompleteMs, TotalMs;
        public bool CompletionPersisted;
    }
    // Once a native command was posted, absence of its receipt is not evidence
    // that it did not mutate Shell. Keep the durable PREPARE until native stops.
    public sealed class DesktopMutationPendingException : InvalidOperationException
    {
        public DesktopMutationPendingException(string message, Exception inner = null) : base(message, inner) { }
    }
    // Only a read-only snapshot change or an exact ABI4 phase2 receipt creates
    // this type. Unknown completion always remains DesktopMutationPending.
    public sealed class DesktopViewRefreshException : InvalidOperationException
    {
        public readonly bool NativeRejected;
        public readonly int Command,Snapshot,Stage,Item;
        internal DesktopViewRefreshException(string message,bool nativeRejected=false,int command=0,int snapshot=0,int stage=0,int item=-1)
            :base(message){NativeRejected=nativeRejected;Command=command;Snapshot=snapshot;Stage=stage;Item=item;HResult=unchecked((int)0x800704D5);}
    }
    public sealed class DesktopDragSession : IDisposable
    {
        private readonly Func<IList<DesktopPosition>, DesktopSnapshot> move;
        private readonly Func<DesktopSnapshot> read;
        private readonly Action dispose, commit;
        private readonly Func<DesktopDragTiming> timing;
        private bool disposed;
        public DesktopSnapshot InitialSnapshot { get; private set; }
        public DesktopDragTiming LastMoveTiming { get { return timing(); } }
        internal DesktopDragSession(DesktopSnapshot initial, Func<IList<DesktopPosition>, DesktopSnapshot> move,
            Func<DesktopSnapshot> read, Action commit, Action dispose, Func<DesktopDragTiming> timing)
        { InitialSnapshot = initial; this.move = move; this.read = read; this.commit = commit; this.dispose = dispose; this.timing = timing; }
        public DesktopSnapshot Move(IList<DesktopPosition> targets)
        { if (disposed) throw new ObjectDisposedException("DesktopDragSession"); return move(targets); }
        public DesktopSnapshot ReadCurrent()
        { if (disposed) throw new ObjectDisposedException("DesktopDragSession"); return read(); }
        public void Commit()
        { if (disposed) throw new ObjectDisposedException("DesktopDragSession"); commit(); }
        public void Dispose() { if (disposed) return; dispose(); disposed = true; }
    }

    public sealed class ShellDesktop : IDisposable
    {
        public const uint AutoArrangeFlag = 1, SnapToGridFlag = 4;
        private readonly int threadId;
        private object shellWindows, dispatch, browserObject, viewObject, folderObject;
        private Native.IFolderView view;
        private Native.IFolderView2 view2;
        private Native.IShellFolder folder;
        private IntPtr viewHwnd, listHwnd;
        private bool disposed;
        private readonly List<CachedDrag> dragSessions = new List<CachedDrag>();
        public IntPtr ViewHwnd { get { AssertThread(); return viewHwnd; } }
        public IntPtr ListViewHwnd { get { AssertThread(); return listHwnd; } }

        private ShellDesktop()
        {
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("桌面核心需使用 x64 建置。");
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                throw new InvalidOperationException("桌面 Shell 必須在 STA 執行緒連線。");
            threadId = Thread.CurrentThread.ManagedThreadId;
        }
        public static ShellDesktop Connect()
        {
            ShellDesktop result = new ShellDesktop();
            try { result.Open(); return result; } catch { result.Dispose(); throw; }
        }
        private void Open()
        {
            shellWindows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39")));
            dynamic windows = shellWindows;
            object location = 0, root = null; int ignored;
            dispatch = windows.FindWindowSW(ref location, ref root, 8, out ignored, 1);
            if (dispatch == null) throw new InvalidOperationException("Windows 桌面尚未就緒。");
            Guid service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid = typeof(Native.IShellBrowser).GUID;
            Check(((Native.IServiceProvider)dispatch).QueryService(ref service, ref iid, out browserObject));
            Check(((Native.IShellBrowser)browserObject).QueryActiveShellView(out viewObject));
            view = (Native.IFolderView)viewObject;
            view2 = (Native.IFolderView2)viewObject;
            // The marshaled desktop view may expose IShellView but reject a separate
            // IOleWindow QI. Use its declared interface, then the browser's own HWND.
            try { Check(((Native.IShellViewWindow)viewObject).GetWindow(out viewHwnd)); }
            catch (InvalidCastException) { Check(((Native.IShellBrowser)browserObject).GetWindow(out viewHwnd)); }
            listHwnd = FindListView(viewHwnd);
            if (listHwnd == IntPtr.Zero) throw new InvalidOperationException("找不到原生桌面圖示檢視。");
            viewHwnd = Native.GetParent(listHwnd);
            iid = typeof(Native.IShellFolder).GUID;
            Check(view.GetFolder(ref iid, out folderObject));
            folder = (Native.IShellFolder)folderObject;
        }
        private void AssertThread()
        {
            if (disposed) throw new ObjectDisposedException("ShellDesktop");
            if (Thread.CurrentThread.ManagedThreadId != threadId)
                throw new InvalidOperationException("不可跨執行緒使用桌面 Shell 連線。");
        }
        private void AssertAlive()
        {
            AssertThread();
            if (!Native.IsWindow(viewHwnd) || !Native.IsWindow(listHwnd))
                throw new InvalidOperationException("Explorer 已重建桌面，請重新連線後再操作。");
        }
        public DesktopSnapshot Capture()
        {
            AssertAlive();
            using (Native.PhysicalDpiScope scope = new Native.PhysicalDpiScope())
            {
                try{using(ItemSet items=ReadItems())return items.snapshot;}
                catch(COMException error){if(EnumerationChanged(error.ErrorCode))throw new DesktopViewRefreshException("桌面來源正在更新，請稍後重新讀取。");throw;}
            }
        }
        private ItemSet ReadItems()
        {
            return RetryChangingDesktop(ReadItemsOnce);
        }
        internal static T RetryChangingDesktop<T>(Func<T> read)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try { return read(); }
                catch (COMException error)
                {
                    if (!EnumerationChanged(error.ErrorCode) || attempt == 3) throw;
                    // Explorer may finish removing/adding an item between ItemCount and Item.
                    // Retry the entire view, never splice together partial enumerations.
                    Thread.Sleep(10);
                }
            }
            throw new InvalidOperationException("桌面內容持續變動，請稍後重試。");
        }
        private static bool EnumerationChanged(int hr)
        {
            return hr == unchecked((int)0x8000000B) || hr == unchecked((int)0x80070057);
        }
        private static void CheckEnumerationResult(int hr)
        {
            if (EnumerationChanged(hr)) Check(hr);
        }
        private ItemSet ReadItemsOnce()
        {
            ItemSet result = new ItemSet();
            try
            {
                DesktopSnapshot snapshot = result.snapshot;
                snapshot.utc = DateTime.UtcNow.ToString("o");
                snapshot.desktopViewHwnd = Hex(viewHwnd); snapshot.listViewHwnd = Hex(listHwnd);
                uint pid; Native.GetWindowThreadProcessId(viewHwnd, out pid); snapshot.explorerPid = pid;
                Check(view.GetCurrentViewMode(out snapshot.viewMode));
                Check(view2.GetCurrentFolderFlags(out snapshot.folderFlags));
                int auto = view.GetAutoArrange(); Check(auto); snapshot.autoArrange = auto == 0;
                Native.POINT spacing; Check(view.GetSpacing(out spacing)); snapshot.spacingX = spacing.x; snapshot.spacingY = spacing.y;
                Native.POINT origin = new Native.POINT();
                if (!Native.ClientToScreen(listHwnd, ref origin)) throw new InvalidOperationException("無法取得桌面座標原點。");
                snapshot.clientOriginScreenX = origin.x; snapshot.clientOriginScreenY = origin.y;
                snapshot.monitors = ReadMonitors();
                snapshot.topologyFingerprint = Fingerprint(snapshot.monitors);
                int count; Check(view.ItemCount(2, out count));
                if (count < 0 || count > 20000) throw new InvalidOperationException("桌面項目數量超出可處理範圍。");
                HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    IntPtr pidl; Check(view.Item(i, out pidl));
                    if (pidl == IntPtr.Zero) throw new COMException("列舉期間桌面項目已變更。", unchecked((int)0x8000000B));
                    result.owned.Add(pidl);
                    byte[] bytes = PidlBytes(pidl);
                    DesktopItem item = new DesktopItem(); item.viewIndex = i;
                    item.displayName = ReadName(pidl, 0);
                    item.parsingName = ReadName(pidl, 0x8000);
                    item.relativePidlBase64 = Convert.ToBase64String(bytes);
                    item.id = StableId(item.parsingName, bytes);
                    if (!ids.Add(item.id))
                    {
                        item.id += ":" + Hash(Convert.ToBase64String(bytes));
                        if (!ids.Add(item.id)) throw new InvalidOperationException("桌面包含無法辨識的重複 Shell 項目。");
                    }
                    Native.POINT point;
                    int positionResult = view.GetItemPosition(pidl, out point); CheckEnumerationResult(positionResult);
                    item.hasPosition = positionResult >= 0;
                    if (item.hasPosition)
                    {
                        item.clientX = point.x; item.clientY = point.y;
                        if (!Native.ClientToScreen(listHwnd, ref point)) throw new InvalidOperationException("無法轉換桌面項目座標。");
                        item.screenX = point.x; item.screenY = point.y;
                    }
                    uint selection;
                    int selectionResult = view2.GetSelectionState(pidl, out selection); CheckEnumerationResult(selectionResult);
                    if (selectionResult >= 0) item.selected = (selection & 1) != 0;
                    uint attributes = 0x60010000;
                    int attributesResult = folder.GetAttributesOf(1, new IntPtr[] { pidl }, ref attributes); CheckEnumerationResult(attributesResult);
                    if (attributesResult >= 0)
                    {
                        item.attributes = attributes; item.fileSystem = (attributes & 0x40000000) != 0;
                        item.folder = (attributes & 0x20000000) != 0; item.link = (attributes & 0x10000) != 0;
                    }
                    snapshot.items.Add(item); result.byId.Add(item.id, pidl);
                }
                int countAfter; Check(view.ItemCount(2, out countAfter));
                if (countAfter != count || snapshot.items.Count != count)
                    throw new COMException("列舉期間桌面項目數量已變更。", unchecked((int)0x8000000B));
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        public void Select(IEnumerable<string> ids, bool clearOthers)
        {
            AssertAlive();
            HashSet<string> requested = new HashSet<string>(ids ?? new string[0], StringComparer.Ordinal);
            using (Native.PhysicalDpiScope scope = new Native.PhysicalDpiScope())
            using (ItemSet items = ReadItems())
            {
                foreach (string id in requested) if (!items.byId.ContainsKey(id)) throw new InvalidOperationException("選取的桌面項目已變更，請重新整理。");
                List<DesktopItem> selected = items.snapshot.items.Where(item => requested.Contains(item.id)).ToList();
                if (clearOthers && selected.Count == 0)
                {
                    foreach (DesktopItem item in items.snapshot.items) Check(view.SelectItem(item.viewIndex, 0x40000000));
                }
                else for (int i = 0; i < selected.Count; i++)
                    Check(view.SelectItem(selected[i].viewIndex, 1u | 0x40000000u | (clearOthers && i == 0 ? 4u : 0u)));
            }
        }
        // Mutation entry point: call only after the controller has enabled the proof.
        // Targets are physical SCREEN pixels; PIDLs are freshly read from this same view.
        public DesktopSnapshot PositionBatch(IList<DesktopPosition> positions, DesktopLayoutJournal journal)
        {
            AssertAlive(); if (journal == null) throw new ArgumentNullException("journal");
            if (positions == null || positions.Count == 0) return Capture();
            using (Native.PhysicalDpiScope scope = new Native.PhysicalDpiScope())
            using (ItemSet items = ReadItems())
            {
                ValidatePositions(positions, items);
                journal.Prepare(items.snapshot, positions);
                ApplyRaw(positions, items);
            }
            DesktopSnapshot after = Capture(); journal.Complete(after); return after;
        }
        // Acknowledged hidden entries retain their last owned position solely
        // for recovery. They are explicitly absent from the current Shell view.
        public static DesktopSnapshot MergeViewportSnapshot(DesktopSnapshot actual,IEnumerable<DesktopItem> catalogue,ISet<string> knownHidden)
        {
            if(actual==null||catalogue==null||knownHidden==null)throw new ArgumentNullException();
            var saved=catalogue.ToDictionary(i=>i.id,StringComparer.Ordinal);
            if(knownHidden.Any(id=>!saved.ContainsKey(id)))throw new InvalidOperationException("捲動內容的識別資料不完整，已停止更新。");
            var result=CopySnapshot(actual);
            var present=new HashSet<string>(result.items.Select(i=>i.id),StringComparer.Ordinal);
            foreach(var item in result.items)item.viewHidden=false;
            foreach(string id in knownHidden)if(!present.Contains(id))
            {var item=CopyItem(saved[id]);item.viewHidden=true;item.viewIndex=-1;result.items.Add(item);}
            return result;
        }
        public static DesktopSnapshot MergeViewportSnapshot(DesktopSnapshot actual,DesktopSnapshot catalogue,ISet<string> knownHidden)
        {return MergeViewportSnapshot(actual,catalogue.items,knownHidden);}
        public DesktopSnapshot CaptureViewport(IEnumerable<DesktopItem> catalogue,ISet<string> knownHidden)
        {
            var saved=catalogue.ToList();var byId=saved.ToDictionary(i=>i.id,StringComparer.Ordinal);
            var retained=new HashSet<string>(knownHidden,StringComparer.Ordinal);
            foreach(string id in knownHidden)
            {DesktopItem item;if(byId.TryGetValue(id,out item)&&MissingFilesystemItem(item))retained.Remove(id);}
            return MergeViewportSnapshot(Capture(),saved,retained);
        }
        internal static bool MissingFilesystemItem(DesktopItem item)
        {
            if(!item.fileSystem||String.IsNullOrEmpty(item.parsingName))return false;
            try{File.GetAttributes(item.parsingName);return false;}
            catch(FileNotFoundException){return true;}
            catch(DirectoryNotFoundException){return true;}
            catch(IOException){return false;}
            catch(UnauthorizedAccessException){return false;}
            catch(ArgumentException){return false;}
            catch(NotSupportedException){return false;}
            catch(System.Security.SecurityException){return false;}
        }
        public DesktopSnapshot CaptureViewport(DesktopSnapshot catalogue,ISet<string> knownHidden)
        {return CaptureViewport(catalogue.items,knownHidden);}
        private static DesktopItem CopyItem(DesktopItem i)
        {
            return new DesktopItem{id=i.id,displayName=i.displayName,parsingName=i.parsingName,relativePidlBase64=i.relativePidlBase64,
                viewIndex=i.viewIndex,clientX=i.clientX,clientY=i.clientY,screenX=i.screenX,screenY=i.screenY,
                hasPosition=i.hasPosition,selected=i.selected,fileSystem=i.fileSystem,folder=i.folder,link=i.link,attributes=i.attributes,viewHidden=i.viewHidden};
        }
        private static DesktopSnapshot CopySnapshot(DesktopSnapshot s)
        {
            return new DesktopSnapshot{protocolVersion=s.protocolVersion,utc=s.utc,coordinateSpace=s.coordinateSpace,
                topologyFingerprint=s.topologyFingerprint,desktopViewHwnd=s.desktopViewHwnd,listViewHwnd=s.listViewHwnd,
                explorerPid=s.explorerPid,folderFlags=s.folderFlags,viewMode=s.viewMode,autoArrange=s.autoArrange,
                clientOriginScreenX=s.clientOriginScreenX,clientOriginScreenY=s.clientOriginScreenY,spacingX=s.spacingX,spacingY=s.spacingY,
                monitors=new List<DesktopMonitor>(s.monitors),items=s.items.Select(CopyItem).ToList()};
        }
        public DesktopSnapshot PositionViewportBatch(DesktopSnapshot logicalBefore,IList<DesktopPosition> visibleTargets,
            ISet<string> hiddenAfter,Action callback,DesktopLayoutJournal journal,ISet<string> acknowledgedHiddenBefore=null,
            Func<IList<DesktopPosition>> acknowledgedHiddenPositions=null)
        {
            AssertAlive();
            if(logicalBefore==null||visibleTargets==null||hiddenAfter==null||callback==null||journal==null)throw new ArgumentNullException();
            using(var dpi=new Native.PhysicalDpiScope())
            {
                DesktopSnapshot actual=Capture();
                ValidateViewportBefore(logicalBefore,actual,visibleTargets,hiddenAfter);
                var before=logicalBefore.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
                var targets=new List<DesktopPosition>(visibleTargets);
                var priorHidden=acknowledgedHiddenBefore??new HashSet<string>(logicalBefore.items.Where(i=>i.viewHidden).Select(i=>i.id),StringComparer.Ordinal);
                // A newly hidden item needs durable ownership even if it does
                // not move. Native stop re-adds at this exact owned position.
                foreach(string id in hiddenAfter)if(!before[id].viewHidden)
                {
                    var owned=priorHidden.Contains(id)?journal.LastOwnedPoint(id):new DesktopPosition(id,before[id].screenX,before[id].screenY);
                    if(owned==null)throw new InvalidOperationException("捲動項目的既有還原座標尚待核對。");
                    targets.Add(owned);
                }
                DesktopLayoutJournal.PreparedViewport prepared;
                try{prepared=journal.PrepareViewport(logicalBefore,targets);}
                catch(Exception error){throw new DesktopMutationPendingException("捲動復原資料尚未儲存完成，已停止後續排列。",error);}
                try{callback();}
                catch(DesktopViewRefreshException)
                {
                    // The typed exception proves either no dispatch occurred,
                    // or an exact phase2 receipt proved no native mutation.
                    try{journal.AbortViewportNoMutation(prepared);}catch(Exception failure){throw new DesktopMutationPendingException("尚未完成取消未執行的捲動交易。",failure);}
                    throw;
                }
                catch(DesktopMutationPendingException){throw;}
                catch(Exception error){throw new DesktopMutationPendingException("框內捲動尚未確認，已保留復原日誌，等待還原圖示。",error);}
                try
                {
                    DesktopSnapshot physical=Capture();ValidateViewportAfter(physical,visibleTargets,hiddenAfter);
                    DesktopSnapshot after=MergeViewportSnapshot(physical,logicalBefore,hiddenAfter);
                    var normalized=acknowledgedHiddenPositions==null?null:acknowledgedHiddenPositions();
                    if(normalized==null&&hiddenAfter.Any(id=>priorHidden.Contains(id)&&!before[id].viewHidden))throw new InvalidOperationException("原生回執缺少重新隱藏項目的既有座標。");
                    if(normalized!=null)
                    {
                        if(normalized.Count!=hiddenAfter.Count||normalized.Any(p=>p==null||!hiddenAfter.Contains(p.id)||!OnMonitor(after.monitors,p.screenX,p.screenY))||
                            normalized.Select(p=>p.id).Distinct(StringComparer.Ordinal).Count()!=hiddenAfter.Count)throw new InvalidOperationException("原生隱藏座標回執不完整。");
                        var normalizedById=normalized.ToDictionary(p=>p.id,StringComparer.Ordinal);
                        foreach(var item in after.items.Where(i=>i.viewHidden))
                        {var p=normalizedById[item.id];item.screenX=p.screenX;item.screenY=p.screenY;item.clientX=p.screenX-after.clientOriginScreenX;item.clientY=p.screenY-after.clientOriginScreenY;}
                    }
                    journal.CompleteViewport(prepared,after);return after;
                }
                catch(Exception error){throw new DesktopMutationPendingException("捲動後的圖示尚未核對或儲存完成，已保留復原日誌。",error);}
            }
        }
        internal static void RetryViewport(Action<int> attempt,Func<bool> mayRetry,Action<int> pause)
        {
            for(int i=0;i<3;i++)
            {
                try{attempt(i);return;}
                catch(DesktopViewRefreshException){if(i==2||!mayRetry())throw;pause(i);}
            }
        }
        internal static void ValidateViewportBefore(DesktopSnapshot logical,DesktopSnapshot actual,IList<DesktopPosition> targets,ISet<string> hidden)
        {
            if(logical.topologyFingerprint!=actual.topologyFingerprint||logical.explorerPid!=actual.explorerPid||
                logical.desktopViewHwnd!=actual.desktopViewHwnd||logical.listViewHwnd!=actual.listViewHwnd||
                logical.spacingX!=actual.spacingX||logical.spacingY!=actual.spacingY||logical.viewMode!=actual.viewMode||
                logical.clientOriginScreenX!=actual.clientOriginScreenX||logical.clientOriginScreenY!=actual.clientOriginScreenY||
                actual.autoArrange||(actual.folderFlags&5)!=0)
                throw new InvalidOperationException("桌面或螢幕配置已變更，請重新整理後再捲動。");
            var visible=logical.items.Where(i=>!i.viewHidden).ToDictionary(i=>i.id,StringComparer.Ordinal);
            var all=logical.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
            if(actual.items.Count!=visible.Count||actual.items.Any(i=>!visible.ContainsKey(i.id)||
                i.viewIndex!=visible[i.id].viewIndex||i.relativePidlBase64!=visible[i.id].relativePidlBase64||
                i.hasPosition!=visible[i.id].hasPosition||(i.hasPosition&&(i.screenX!=visible[i.id].screenX||i.screenY!=visible[i.id].screenY))))
                throw new DesktopViewRefreshException("桌面內容已變更，本批尚未執行，將重新讀取。");
            if(hidden.Any(id=>!all.ContainsKey(id)||!all[id].hasPosition||!OnMonitor(actual.monitors,all[id].screenX,all[id].screenY))||
                targets.Any(p=>p==null||String.IsNullOrEmpty(p.id))||targets.Select(p=>p.id).Distinct(StringComparer.Ordinal).Count()!=targets.Count||
                targets.Any(p=>hidden.Contains(p.id)||!all.ContainsKey(p.id)||!all[p.id].hasPosition||
                    !actual.monitors.Any(m=>p.screenX>=m.left&&p.screenY>=m.top&&(long)p.screenX<(long)m.left+m.width&&(long)p.screenY<(long)m.top+m.height)))
                throw new InvalidOperationException("捲動目標或還原座標不完整，已停止更新。");
            if(logical.items.Any(i=>i.viewHidden&&i.viewIndex!=-1))throw new InvalidOperationException("隱藏列的檢視索引不正確。");
        }
        internal static void ValidateViewportAfter(DesktopSnapshot actual,IList<DesktopPosition> visibleTargets,ISet<string> hidden)
        {
            var items=actual.items.ToDictionary(i=>i.id,StringComparer.Ordinal);
            if(hidden.Any(items.ContainsKey)||visibleTargets.Any(p=>!items.ContainsKey(p.id)||!items[p.id].hasPosition||
                items[p.id].screenX!=p.screenX||items[p.id].screenY!=p.screenY))
                throw new InvalidOperationException("Windows 尚未回報完整的捲動結果。");
        }
        // One full enumeration at gesture start, then only the group's cloned PIDLs.
        // The caller derives every target from InitialSnapshot and the original frame,
        // not from a partially-updated current frame. All target coordinates are SCREEN pixels.
        public DesktopDragSession BeginDrag(IEnumerable<string> ids, DesktopLayoutJournal journal)
        {
            HashSet<string> requested = new HashSet<string>(ids ?? new string[0], StringComparer.Ordinal);
            return BeginDrag(delegate(DesktopSnapshot snapshot) { return requested; }, journal);
        }
        // The selector receives the same full read used to clone PIDLs. It may update
        // host membership/current references, but must not mutate this snapshot or Shell.
        // This avoids a second full enumeration merely to discover current members.
        public DesktopDragSession BeginDrag(Func<DesktopSnapshot, IEnumerable<string>> chooseIds, DesktopLayoutJournal journal,
            Action<DesktopSnapshot, IList<DesktopPosition>> nativeApply = null)
        {
            AssertAlive(); if (journal == null) throw new ArgumentNullException("journal");
            if (chooseIds == null) throw new ArgumentNullException("chooseIds");
            using (Native.PhysicalDpiScope scope = new Native.PhysicalDpiScope())
            using (ItemSet items = ReadItems())
            {
                if (items.snapshot.autoArrange || (items.snapshot.folderFlags & 5) != 0)
                    throw new InvalidOperationException("桌面自由定位設定已改變，無法開始移動分類框。");
                HashSet<string> requested = new HashSet<string>(chooseIds(items.snapshot) ?? new string[0], StringComparer.Ordinal);
                foreach (string id in requested)
                    if (!items.byId.ContainsKey(id) || !items.snapshot.items.Any(i => i.id == id && i.hasPosition))
                        throw new InvalidOperationException("分類框成員已改變，請重新整理後再移動。");
                CachedDrag state = new CachedDrag(this, journal, items, requested, nativeApply);
                dragSessions.Add(state);
                return new DesktopDragSession(state.Initial, state.Move, state.ReadCurrent, state.Commit, state.Dispose, state.GetTiming);
            }
        }
        public DesktopRestorePlan RestoreManagedPositions(DesktopLayoutJournal journal)
        {
            AssertAlive(); if (journal == null) throw new ArgumentNullException("journal");
            DesktopSnapshot before = Capture(); DesktopRestorePlan plan = journal.PlanRestore(before);
            if (plan.positions.Count > 0)
            {
                using (Native.PhysicalDpiScope scope = new Native.PhysicalDpiScope())
                using (ItemSet items = ReadItems())
                {
                    // Replan immediately before touching the live view, to preserve intervening user moves.
                    plan = journal.PlanRestore(items.snapshot);
                    ValidatePositions(plan.positions, items);
                    journal.PrepareRestore(items.snapshot, plan.positions);
                    ApplyRaw(plan.positions, items);
                }
                journal.CompleteRestore(Capture());
            }
            else journal.CompleteRestore(before);
            return plan;
        }
        public uint SetManagedLayoutFlags(uint mask, uint value, DesktopLayoutJournal journal)
        {
            AssertAlive();
            if (journal == null) throw new ArgumentNullException("journal");
            if (mask == 0 || (mask & ~(AutoArrangeFlag | SnapToGridFlag)) != 0) throw new ArgumentOutOfRangeException("mask");
            uint current; Check(view2.GetCurrentFolderFlags(out current));
            journal.PrepareFlags(current, mask, value);
            uint after = 0; int result = 0;
            try { result = view2.SetCurrentFolderFlags(mask, value & mask); }
            finally
            {
                // A failing HRESULT does not promise that no bits were applied.
                // Record the actual result before surfacing that failure to the host.
                int readback = view2.GetCurrentFolderFlags(out after);
                if (readback >= 0) journal.CompleteFlags(after);
                Check(readback); // on read failure the durable prepared request remains recoverable
            }
            Check(result);
            if ((after & mask) != (value & mask))
                throw new InvalidOperationException("桌面排列設定僅部分套用，已保留復原資料。");
            return after;
        }
        public bool RestoreManagedLayoutFlags(DesktopLayoutJournal journal, bool externalMovesObserved)
        {
            AssertAlive(); uint current; Check(view2.GetCurrentFolderFlags(out current));
            uint mask, value;
            if (!journal.TryPlanFlagRestore(current, externalMovesObserved, out mask, out value)) return false;
            uint after = 0; int result = 0;
            try { result = view2.SetCurrentFolderFlags(mask, value); }
            finally
            {
                int readback = view2.GetCurrentFolderFlags(out after);
                if (readback >= 0) journal.CompleteFlagRestore(after);
                Check(readback);
            }
            Check(result); return (after & mask) == value;
        }
        private void ValidatePositions(IList<DesktopPosition> positions, ItemSet items)
        {
            if (items.snapshot.autoArrange) throw new InvalidOperationException("桌面目前啟用自動排列，請先由控制器保存並調整排列設定。");
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (DesktopPosition target in positions)
            {
                if (target == null || String.IsNullOrEmpty(target.id) || !seen.Add(target.id) || !items.byId.ContainsKey(target.id))
                    throw new InvalidOperationException("桌面項目已變更，無法套用這批位置。");
                if (!OnMonitor(items.snapshot.monitors, target.screenX, target.screenY))
                    throw new InvalidOperationException("圖示目標位置不在目前螢幕範圍內。");
            }
        }
        private void ApplyRaw(IList<DesktopPosition> positions, ItemSet items)
        {
            if (positions.Count == 0) return;
            IntPtr[] pidls = new IntPtr[positions.Count]; Native.POINT[] points = new Native.POINT[positions.Count];
            for (int i = 0; i < positions.Count; i++)
            {
                DesktopPosition item = positions[i]; pidls[i] = items.byId[item.id];
                Native.POINT point = new Native.POINT { x = item.screenX, y = item.screenY };
                if (!Native.ScreenToClient(listHwnd, ref point)) throw new InvalidOperationException("無法轉換目標位置。");
                points[i] = point;
            }
            // SVSI_POSITIONITEM | SVSI_NOSTATECHANGE | SVSI_NOTAKEFOCUS.
            Check(view.SelectAndPositionItems((uint)pidls.Length, pidls, points, 0xC0000080));
        }
        public static bool OnMonitor(IEnumerable<DesktopMonitor> monitors, int x, int y)
        {
            return monitors.Any(m => x >= m.left && y >= m.top && (long)x < (long)m.left + m.width && (long)y < (long)m.top + m.height);
        }
        private string ReadName(IntPtr pidl, uint flags)
        {
            Native.STRRET result;
            int nameResult = folder.GetDisplayNameOf(pidl, flags, out result); CheckEnumerationResult(nameResult);
            if (nameResult < 0) return null;
            StringBuilder buffer = new StringBuilder(32768);
            int conversionResult = Native.StrRetToBuf(ref result, pidl, buffer, (uint)buffer.Capacity); CheckEnumerationResult(conversionResult);
            return conversionResult < 0 ? null : buffer.ToString();
        }
        private static byte[] PidlBytes(IntPtr pidl)
        {
            uint size = Native.ILGetSize(pidl);
            if (size < 2 || size > 1024 * 1024) throw new InvalidDataException("無效的 Shell 項目識別。");
            byte[] bytes = new byte[size]; Marshal.Copy(pidl, bytes, 0, bytes.Length); return bytes;
        }
        private static string StableId(string name, byte[] pidl)
        {
            return Hash(String.IsNullOrEmpty(name) ? "pidl:" + Convert.ToBase64String(pidl) : "parse:" + name);
        }
        internal static string Hash(string value)
        {
            using (SHA256 hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }
        private static string Fingerprint(IEnumerable<DesktopMonitor> monitors)
        {
            return Hash(String.Join(";", monitors.OrderBy(m => m.device, StringComparer.Ordinal).Select(m =>
                String.Join("|", new object[] { m.device, m.left, m.top, m.width, m.height, m.workLeft, m.workTop, m.workWidth, m.workHeight }))));
        }
        private static List<DesktopMonitor> ReadMonitors()
        {
            List<DesktopMonitor> monitors = new List<DesktopMonitor>();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr monitor, IntPtr dc, ref Native.RECT area, IntPtr context)
            {
                Native.MONITORINFOEX info = new Native.MONITORINFOEX(); info.size = Marshal.SizeOf(typeof(Native.MONITORINFOEX));
                if (!Native.GetMonitorInfo(monitor, ref info)) return true;
                monitors.Add(new DesktopMonitor { device = info.device, left = info.monitor.left, top = info.monitor.top,
                    width = info.monitor.right - info.monitor.left, height = info.monitor.bottom - info.monitor.top,
                    workLeft = info.work.left, workTop = info.work.top, workWidth = info.work.right - info.work.left,
                    workHeight = info.work.bottom - info.work.top, primary = (info.flags & 1) != 0 }); return true;
            }, IntPtr.Zero);
            if (monitors.Count == 0) throw new InvalidOperationException("無法取得目前螢幕配置。"); return monitors;
        }
        private static IntPtr FindListView(IntPtr parent)
        {
            IntPtr result = IntPtr.Zero;
            Native.EnumChildWindows(parent, delegate(IntPtr child, IntPtr ignored)
            {
                StringBuilder name = new StringBuilder(256); Native.GetClassName(child, name, name.Capacity);
                if (name.ToString() == "SysListView32") { result = child; return false; } return true;
            }, IntPtr.Zero); return result;
        }
        internal static string Hex(IntPtr value) { return "0x" + value.ToInt64().ToString("X"); }
        internal static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
        public void Dispose()
        {
            if (disposed) return; AssertThread();
            foreach (CachedDrag drag in dragSessions.ToArray()) drag.Dispose();
            disposed = true;
            object[] objects = { folderObject, viewObject, browserObject, dispatch, shellWindows };
            HashSet<object> released = new HashSet<object>();
            foreach (object value in objects) if (value != null && released.Add(value) && Marshal.IsComObject(value))
            { try { Marshal.ReleaseComObject(value); } catch (InvalidComObjectException) { } catch (COMException) { } }
            folder = null; view = null; view2 = null;
            folderObject = viewObject = browserObject = dispatch = shellWindows = null;
        }
        private sealed class CachedDrag : IDisposable
        {
            private readonly ShellDesktop owner;
            private readonly DesktopLayoutJournal journal;
            private readonly DesktopSnapshot baseline;
            private readonly Dictionary<string, IntPtr> pidls = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
            private readonly List<DesktopItem> members = new List<DesktopItem>();
            private readonly int totalItemCount;
            private bool disposed;
            private uint currentFlags;
            private DesktopDragTiming lastTiming;
            private readonly Action<DesktopSnapshot, IList<DesktopPosition>> nativeApply;
            internal DesktopSnapshot Initial { get; private set; }
            internal CachedDrag(ShellDesktop owner, DesktopLayoutJournal journal, ItemSet source, HashSet<string> ids,
                Action<DesktopSnapshot, IList<DesktopPosition>> nativeApply)
            {
                this.owner = owner; this.journal = journal; this.nativeApply = nativeApply; baseline = source.snapshot;
                totalItemCount = baseline.items.Count; currentFlags = baseline.folderFlags;
                try
                {
                    foreach (DesktopItem item in baseline.items.Where(i => ids.Contains(i.id)))
                    {
                        byte[] data = PidlBytes(source.byId[item.id]);
                        IntPtr clone = Marshal.AllocCoTaskMem(data.Length);
                        try { Marshal.Copy(data, 0, clone, data.Length); pidls.Add(item.id, clone); }
                        catch { Marshal.FreeCoTaskMem(clone); throw; }
                        members.Add(Copy(item));
                    }
                    Initial = Snapshot(members.Select(Copy).ToList());
                }
                catch { Dispose(); throw; }
            }
            private void VerifyScope()
            {
                if (disposed) throw new ObjectDisposedException("DesktopDragSession");
                owner.AssertAlive(); uint pid;
                Native.GetWindowThreadProcessId(owner.viewHwnd, out pid);
                if (pid != baseline.explorerPid || Native.GetParent(owner.listHwnd) != owner.viewHwnd)
                    throw new InvalidOperationException("桌面視窗已重建，已停止移動分類框。");
                if (Fingerprint(ReadMonitors()) != baseline.topologyFingerprint)
                    throw new InvalidOperationException("螢幕配置已變更，已停止移動分類框。");
                Native.POINT origin = new Native.POINT();
                if (!Native.ClientToScreen(owner.listHwnd, ref origin) || origin.x != baseline.clientOriginScreenX || origin.y != baseline.clientOriginScreenY)
                    throw new InvalidOperationException("桌面座標原點已變更，請重新開始移動。");
                Check(owner.view2.GetCurrentFolderFlags(out currentFlags));
                int auto = owner.view.GetAutoArrange(); Check(auto);
                if (auto == 0 || (currentFlags & 5) != 0)
                    throw new InvalidOperationException("桌面排列設定已變更，已停止移動分類框。");
                int count; Check(owner.view.ItemCount(2, out count));
                if (count != totalItemCount) throw new InvalidOperationException("桌面項目數量已改變，請重新開始移動分類框。");
            }
            private DesktopSnapshot ReadPositions(bool verifyIdentity)
            {
                List<DesktopItem> result = new List<DesktopItem>(members.Count);
                foreach (DesktopItem original in members)
                {
                    IntPtr pidl = pidls[original.id];
                    if (verifyIdentity)
                    {
                        IntPtr current = IntPtr.Zero;
                        try
                        {
                            Check(owner.view.Item(original.viewIndex, out current));
                            if (current == IntPtr.Zero) throw new InvalidOperationException("分類框成員已移除。");
                            int same = owner.folder.CompareIDs(IntPtr.Zero, pidl, current); Check(same);
                            if (unchecked((short)(same & 0xffff)) != 0)
                                throw new InvalidOperationException("分類框成員的 Shell 索引已改變，請重新開始移動。");
                        }
                        finally { if (current != IntPtr.Zero) Marshal.FreeCoTaskMem(current); }
                        string parsing = owner.ReadName(pidl, 0x8000);
                        if (!String.Equals(parsing, original.parsingName, StringComparison.Ordinal))
                            throw new InvalidOperationException("分類框成員已重新命名或移除，已停止移動。");
                    }
                    Native.POINT point; Check(owner.view.GetItemPosition(pidl, out point));
                    DesktopItem item = Copy(original); item.clientX = point.x; item.clientY = point.y;
                    if (!Native.ClientToScreen(owner.listHwnd, ref point)) throw new InvalidOperationException("無法轉換桌面項目位置。");
                    item.screenX = point.x; item.screenY = point.y; item.hasPosition = true; result.Add(item);
                }
                return Snapshot(result);
            }
            internal DesktopSnapshot ReadCurrent()
            {
                using (Native.PhysicalDpiScope scope = new Native.PhysicalDpiScope())
                { VerifyScope(); return ReadPositions(true); }
            }
            internal DesktopSnapshot Move(IList<DesktopPosition> targets)
            {
                if (targets == null) throw new ArgumentNullException("targets");
                Stopwatch total = Stopwatch.StartNew(), stage = Stopwatch.StartNew();
                DesktopDragTiming timing = new DesktopDragTiming(); lastTiming = timing;
                try
                {
                    using (Native.PhysicalDpiScope scope = new Native.PhysicalDpiScope())
                    {
                        VerifyScope(); timing.VerifyScopeMs = stage.Elapsed.TotalMilliseconds; stage.Restart();
                        DesktopSnapshot before = ReadPositions(true); timing.ReadBeforeMs = stage.Elapsed.TotalMilliseconds;
                        if (targets.Count == 0) return before;
                        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (DesktopPosition target in targets)
                            if (target == null || !seen.Add(target.id) || !pidls.ContainsKey(target.id) || !OnMonitor(baseline.monitors, target.screenX, target.screenY))
                                throw new InvalidOperationException("分類框移動目標不正確，未套用位置。");
                        IntPtr[] pointers = new IntPtr[targets.Count]; Native.POINT[] points = new Native.POINT[targets.Count];
                        for (int i = 0; i < targets.Count; i++)
                        {
                            pointers[i] = pidls[targets[i].id];
                            Native.POINT point = new Native.POINT { x = targets[i].screenX, y = targets[i].screenY };
                            if (!Native.ScreenToClient(owner.listHwnd, ref point)) throw new InvalidOperationException("無法轉換分類框移動目標。");
                            points[i] = point;
                        }
                        stage.Restart(); journal.Prepare(before, targets); timing.PrepareMs = stage.Elapsed.TotalMilliseconds;
                        // PREPARE is durable every frame. Until the next PREPARE/checkpoint,
                        // it owns the exact current target and the previous applied position.
                        DesktopSnapshot after = null; int result = 0; bool returned = false, exact = false, uncertain = false;
                        stage.Restart();
                        try
                        {
                            if (nativeApply != null) { nativeApply(before, targets); result = 0; }
                            else result = owner.view.SelectAndPositionItems((uint)pointers.Length, pointers, points, 0xC0000080);
                            returned = true;
                        }
                        catch (DesktopMutationPendingException) { uncertain = true; throw; }
                        finally
                        {
                            timing.ApplyMs = stage.Elapsed.TotalMilliseconds; stage.Restart();
                            if (!uncertain)
                            {
                                after = ReadPositions(false); timing.ReadAfterMs = stage.Elapsed.TotalMilliseconds;
                                Dictionary<string, DesktopItem> actual = after.items.ToDictionary(i => i.id, StringComparer.Ordinal);
                                exact = targets.All(t => actual.ContainsKey(t.id) && actual[t.id].screenX == t.screenX && actual[t.id].screenY == t.screenY);
                                timing.CompletionPersisted = !returned || result < 0 || !exact;
                                stage.Restart();
                                journal.Complete(after, timing.CompletionPersisted);
                                timing.CompleteMs = stage.Elapsed.TotalMilliseconds;
                            }
                        }
                        Check(result);
                        if (!exact)
                            throw new InvalidOperationException("Windows 未接受分類框成員的要求位置，已保留復原日誌。");
                        return after;
                    }
                }
                finally { timing.TotalMs = total.Elapsed.TotalMilliseconds; }
            }
            internal DesktopDragTiming GetTiming() { return lastTiming; }
            internal void Commit()
            { if (disposed) throw new ObjectDisposedException("DesktopDragSession"); owner.AssertThread(); journal.Checkpoint(); }
            private DesktopSnapshot Snapshot(List<DesktopItem> items)
            {
                return new DesktopSnapshot { utc = DateTime.UtcNow.ToString("o"), topologyFingerprint = baseline.topologyFingerprint,
                    desktopViewHwnd = baseline.desktopViewHwnd, listViewHwnd = baseline.listViewHwnd, explorerPid = baseline.explorerPid,
                    folderFlags = currentFlags, autoArrange = (currentFlags & 1) != 0, viewMode = baseline.viewMode,
                    clientOriginScreenX = baseline.clientOriginScreenX, clientOriginScreenY = baseline.clientOriginScreenY,
                    spacingX = baseline.spacingX, spacingY = baseline.spacingY, monitors = baseline.monitors, items = items };
            }
            private static DesktopItem Copy(DesktopItem item)
            {
                return new DesktopItem { id = item.id, displayName = item.displayName, parsingName = item.parsingName,
                    relativePidlBase64 = item.relativePidlBase64, viewIndex = item.viewIndex, clientX = item.clientX, clientY = item.clientY,
                    screenX = item.screenX, screenY = item.screenY, hasPosition = item.hasPosition, selected = item.selected,
                    fileSystem = item.fileSystem, folder = item.folder, link = item.link, attributes = item.attributes };
            }
            public void Dispose()
            {
                if (disposed) return; owner.AssertThread();
                try { journal.Checkpoint(); }
                finally
                {
                    disposed = true;
                    foreach (IntPtr pidl in pidls.Values) Marshal.FreeCoTaskMem(pidl);
                    pidls.Clear(); owner.dragSessions.Remove(this);
                }
            }
        }
        private sealed class ItemSet : IDisposable
        {
            internal readonly DesktopSnapshot snapshot = new DesktopSnapshot();
            internal readonly List<IntPtr> owned = new List<IntPtr>();
            internal readonly Dictionary<string, IntPtr> byId = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
            public void Dispose() { foreach (IntPtr pidl in owned) Marshal.FreeCoTaskMem(pidl); owned.Clear(); }
        }

        private static class Native
        {
            [StructLayout(LayoutKind.Sequential)] internal struct POINT { internal int x, y; }
            [StructLayout(LayoutKind.Sequential)] internal struct RECT { internal int left, top, right, bottom; }
            [StructLayout(LayoutKind.Sequential)] internal struct PROPERTYKEY { internal Guid format; internal uint id; }
            [StructLayout(LayoutKind.Explicit, Size = 272)] internal struct STRRET { [FieldOffset(0)] internal uint type; [FieldOffset(8)] internal IntPtr value; }
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct MONITORINFOEX
            { internal int size; internal RECT monitor, work; internal uint flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string device; }
            [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] internal interface IServiceProvider
            { [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result); }
            [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] internal interface IOleWindow
            { [PreserveSig] int GetWindow(out IntPtr hwnd); [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enter); }
            [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] internal interface IShellViewWindow
            { [PreserveSig] int GetWindow(out IntPtr hwnd); [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool enter); }
            [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] internal interface IShellBrowser
            {
                [PreserveSig] int GetWindow(out IntPtr hwnd); [PreserveSig] int ContextSensitiveHelp(bool enter);
                [PreserveSig] int InsertMenusSB(IntPtr shared, IntPtr widths); [PreserveSig] int SetMenuSB(IntPtr shared, IntPtr ole, IntPtr active);
                [PreserveSig] int RemoveMenusSB(IntPtr shared); [PreserveSig] int SetStatusTextSB(IntPtr text); [PreserveSig] int EnableModelessSB(bool enable);
                [PreserveSig] int TranslateAcceleratorSB(IntPtr message, ushort id); [PreserveSig] int BrowseObject(IntPtr pidl, uint flags);
                [PreserveSig] int GetViewStateStream(uint mode, out IntPtr stream); [PreserveSig] int GetControlWindow(uint id, out IntPtr hwnd);
                [PreserveSig] int SendControlMsg(uint id, uint msg, IntPtr wp, IntPtr lp, out IntPtr result);
                [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object result);
            }
            [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] internal interface IFolderView
            {
                [PreserveSig] int GetCurrentViewMode(out uint mode); [PreserveSig] int SetCurrentViewMode(uint mode);
                [PreserveSig] int GetFolder(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object folder);
                [PreserveSig] int Item(int index, out IntPtr pidl); [PreserveSig] int ItemCount(uint flags, out int count);
                [PreserveSig] int Items(uint flags, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object items);
                [PreserveSig] int GetSelectionMarkedItem(out int item); [PreserveSig] int GetFocusedItem(out int item);
                [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT point); [PreserveSig] int GetSpacing(out POINT point);
                [PreserveSig] int GetDefaultSpacing(out POINT point); [PreserveSig] int GetAutoArrange();
                [PreserveSig] int SelectItem(int index, uint flags);
                [PreserveSig] int SelectAndPositionItems(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] pidls,
                    [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] POINT[] points, uint flags);
            }
            // Explicitly repeat the base slots: COM interop must preserve SDK vtable order.
            [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] internal interface IFolderView2
            {
                [PreserveSig] int GetCurrentViewMode(out uint mode); [PreserveSig] int SetCurrentViewMode(uint mode);
                [PreserveSig] int GetFolder(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object folder);
                [PreserveSig] int Item(int index, out IntPtr pidl); [PreserveSig] int ItemCount(uint flags, out int count);
                [PreserveSig] int Items(uint flags, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object items);
                [PreserveSig] int GetSelectionMarkedItem(out int item); [PreserveSig] int GetFocusedItem(out int item);
                [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT point); [PreserveSig] int GetSpacing(out POINT point);
                [PreserveSig] int GetDefaultSpacing(out POINT point); [PreserveSig] int GetAutoArrange();
                [PreserveSig] int SelectItem(int index, uint flags);
                [PreserveSig] int SelectAndPositionItems(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] pidls,
                    [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] POINT[] points, uint flags);
                [PreserveSig] int SetGroupBy(ref PROPERTYKEY key, [MarshalAs(UnmanagedType.Bool)] bool ascending);
                [PreserveSig] int GetGroupBy(out PROPERTYKEY key, [MarshalAs(UnmanagedType.Bool)] out bool ascending);
                [PreserveSig] int SetViewProperty(IntPtr pidl, ref PROPERTYKEY key, IntPtr value);
                [PreserveSig] int GetViewProperty(IntPtr pidl, ref PROPERTYKEY key, IntPtr value);
                [PreserveSig] int SetTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string properties);
                [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string properties);
                [PreserveSig] int SetText(uint type, [MarshalAs(UnmanagedType.LPWStr)] string text);
                [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags); [PreserveSig] int GetCurrentFolderFlags(out uint flags);
                [PreserveSig] int GetSortColumnCount(out int count); [PreserveSig] int SetSortColumns(IntPtr columns, int count);
                [PreserveSig] int GetSortColumns(IntPtr columns, int count);
                [PreserveSig] int GetItem(int item, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
                [PreserveSig] int GetVisibleItem(int start, [MarshalAs(UnmanagedType.Bool)] bool previous, out int item);
                [PreserveSig] int GetSelectedItem(int start, out int item);
                [PreserveSig] int GetSelection([MarshalAs(UnmanagedType.Bool)] bool noneImpliesFolder, out IntPtr result);
                [PreserveSig] int GetSelectionState(IntPtr pidl, out uint flags);
            }
            [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] internal interface IShellFolder
            {
                [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr bind, IntPtr name, IntPtr eaten, IntPtr pidl, IntPtr attributes);
                [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, out IntPtr iterator);
                [PreserveSig] int BindToObject(IntPtr pidl, IntPtr bind, ref Guid iid, out IntPtr result);
                [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr bind, ref Guid iid, out IntPtr result);
                [PreserveSig] int CompareIDs(IntPtr lp, IntPtr one, IntPtr two);
                [PreserveSig] int CreateViewObject(IntPtr hwnd, ref Guid iid, out IntPtr result);
                [PreserveSig] int GetAttributesOf(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] pidls, ref uint attributes);
                [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint count, IntPtr pidls, ref Guid iid, IntPtr reserved, out IntPtr result);
                [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, out STRRET name);
            }
            internal delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr context);
            internal delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref RECT rect, IntPtr context);
            [DllImport("user32.dll")] internal static extern bool EnumChildWindows(IntPtr hwnd, EnumWindowsProc callback, IntPtr context);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
            [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
            [DllImport("user32.dll")] internal static extern IntPtr GetParent(IntPtr hwnd);
            [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
            [DllImport("user32.dll")] internal static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
            [DllImport("user32.dll")] internal static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
            [DllImport("user32.dll")] internal static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc callback, IntPtr context);
            [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] internal static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
            [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] internal static extern int StrRetToBuf(ref STRRET value, IntPtr pidl, StringBuilder buffer, uint count);
            [DllImport("shell32.dll")] internal static extern uint ILGetSize(IntPtr pidl);
            [DllImport("user32.dll")] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
            internal sealed class PhysicalDpiScope : IDisposable
            {
                private IntPtr old;
                internal PhysicalDpiScope() { try { old = SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { } }
                public void Dispose() { if (old != IntPtr.Zero) SetThreadDpiAwarenessContext(old); }
            }
        }
    }
}
