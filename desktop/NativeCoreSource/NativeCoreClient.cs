// Independent ABI 3 host client. No native hooks are installed by construction.
// BeginAttach is explicit; attaching/shutdown complete cooperatively through PollStatus.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Yue.DesktopCore
{
    public sealed class NativeCoreGroup
    { public int Id, X, Y, Width, Height; public uint Color; public string Title; public int BackgroundAlpha,FirstVisibleRow; }
    public sealed class NativeCoreItem
    {
        public int Index, GroupId, X, Y, Flags,LogicalRank=-1; public ulong IdentityHash;
        public bool Hidden {get{return (Flags&2)!=0;}set{Flags=value?Flags|2:Flags&~2;}}
    }
    public sealed class NativeCoreEvent
    { public int Sequence, Type, GroupId, X, Y, Width, Height, Index, Buttons; public bool HasInsertion; public int InsertionIndex,SnapshotSequence; }
    public sealed class NativeCoreStatus
    {
        public bool Attached, AttachTimedOut, ShutdownTimedOut, ReadyToDispose, PopupActive;
        public int NativePid, NativeTid, LastError, PaintCount, ItemDrawCount, HookCount, CommandAck, DiagnosticResult;
        public int EventWrite, EventRead, BootstrapError;
        public int BackgroundLastUs, BackgroundMaxUs, RenderCalls, ResourceCreates, DirtyInvalidates, FullInvalidates;
        public int VisibilityGeneration,HiddenCount,VisibilityFault,ReceiptCommand,ReceiptSnapshot,ReceiptPhase,ReceiptStage,ReceiptItem;
        public string State;
        public NativeGpuStatus Gpu;
    }
    public sealed class NativeGpuStatus
    {
        public bool Active, Hardware, Overlay;
        public uint FeatureLevel, VendorId, DeviceId, Width, Height, Presents, Clears, Holes;
        public int InitializationResult, LastResult, RemovedReason;
        public ulong LastSubmitUs;
        public string Adapter;
        public long Window;
    }

    public sealed class NativeCoreClient : IDisposable
    {
        public const int Abi = 4, MappingSize = 75968, HeaderSize = 192, GroupSize = 192, ItemSize = 32, EventSize = 64;
        public const int MaxGroups = 32, MaxItems = 2048, EventCapacity = 64;
        public const int GroupsOffset = HeaderSize, ItemsOffset = GroupsOffset + MaxGroups * GroupSize,
            EventsOffset = ItemsOffset + MaxItems * ItemSize;
        private const uint Magic = 0x59444331;
        private const int Sequence = 40, GroupCount = 44, ItemCount = 48, Attached = 52,
            NativePid = 56, NativeTid = 60, LastError = 64, EventWrite = 68, EventRead = 72,
            PaintCount = 76, ItemDrawCount = 80, HookCount = 84, CommandSequence = 88, CommandAck = 92,
            CommandOp = 96, DiagnosticResult = 100, PointX = 104, PointY = 108, PointX2 = 112,
            PointY2 = 116, GroupId = 120, HeartbeatOffset = 128;
        private readonly IntPtr hostHwnd, defView, listView;
        private readonly string dllPath;
        private readonly int hostPid, ownerThread;
        private readonly uint explorerPid, explorerThread;
        private readonly bool diagnostics, enableGpu;
        private MemoryMappedFile mapping,gpuMapping;
        private MemoryMappedViewAccessor memory,gpuMemory;
        private EventWaitHandle commandAcknowledged;
        private NativeGpuStatus lastGpu;
        private IntPtr module, hook;
        private uint bootstrapMessage, commandMessage;
        private int snapshotSequence, commandSequence;
        private long attachStarted, shutdownStarted;
        private int bootstrapFinished = 1, bootstrapError;
        private bool begun, stopping, disposed, disposeRequested, attachTimedOut, everAttached, refreshPending;
        private NativeCoreStatus lastStatus;
        public string MappingName { get; private set; }
        public uint ExplorerPid { get { return explorerPid; } }
        public uint ExplorerThreadId { get { return explorerThread; } }
        public bool CommandReady { get { AssertOwner(); return memory.ReadInt32(CommandAck) == commandSequence; } }
        public bool IconDragActive { get { AssertOwner(); return (memory.ReadInt32(12)&16)!=0; } }
        public int PublishedSnapshotSequence { get { AssertOwner();return snapshotSequence; } }
        public void SetLayoutLocked(bool locked) { AssertOwner();UpdateFlags(locked?32:0,locked?0:32); }
        private void UpdateFlags(int set,int clear) { UpdateMappedFlags(memory,set,clear); }
        internal static unsafe void UpdateMappedFlags(MemoryMappedViewAccessor view,int set,int clear)
        {
            byte* address=null;
            try
            {
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
                int* flags=(int*)(address+view.PointerOffset+12);int previous,next;
                do{previous=Interlocked.CompareExchange(ref *flags,0,0);next=(previous|set)&~clear;}
                while(Interlocked.CompareExchange(ref *flags,next,previous)!=previous);
            }
            finally{if(address!=null)view.SafeMemoryMappedViewHandle.ReleasePointer();}
        }

        public NativeCoreClient(IntPtr hostHwnd, string dllPath, IntPtr defView, IntPtr listView, bool diagnostics = false, bool enableGpu = false)
        {
            AbiSelfTest();
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException("原生桌面核心需使用 x64 host。");
            ownerThread = Thread.CurrentThread.ManagedThreadId;
            this.hostHwnd = hostHwnd; this.defView = defView; this.listView = listView;
            this.dllPath = Path.GetFullPath(dllPath); this.diagnostics = diagnostics; this.enableGpu=enableGpu;
            hostPid = Native.GetCurrentProcessId();
            uint windowPid;
            if (hostHwnd == IntPtr.Zero || Native.GetWindowThreadProcessId(hostHwnd, out windowPid) == 0 || windowPid != (uint)hostPid)
                throw new ArgumentException("host HWND 不屬於目前程序。");
            uint pid;
            explorerThread = Native.GetWindowThreadProcessId(defView, out pid); explorerPid = pid;
            if (explorerThread == 0 || !Native.IsWindow(listView) || Native.GetParent(listView) != defView)
                throw new ArgumentException("原生桌面 HWND 不符合目前 Shell 檢視。");
            uint listPid;
            uint listThread = Native.GetWindowThreadProcessId(listView, out listPid);
            if (listPid != explorerPid || listThread != explorerThread) throw new ArgumentException("桌面視窗不在同一個 Explorer UI 執行緒。");
            MappingName = "Local\\YueNativeDesktopCore.Probe." + hostPid;
            try
            {
                bool created;
                commandAcknowledged = new EventWaitHandle(false, EventResetMode.AutoReset,
                    "Local\\YueNativeDesktopCore.Ack." + hostPid, out created);
                if (!created) throw new InvalidOperationException("桌面核心回覆通道已存在。");
                mapping = MemoryMappedFile.CreateNew(MappingName, MappingSize, MemoryMappedFileAccess.ReadWrite);
                memory = mapping.CreateViewAccessor(0, MappingSize, MemoryMappedFileAccess.ReadWrite);
                gpuMapping=MemoryMappedFile.CreateNew("Local\\YueNativeDesktopCore.Gpu."+hostPid,512,MemoryMappedFileAccess.ReadWrite);
                gpuMemory=gpuMapping.CreateViewAccessor(0,512,MemoryMappedFileAccess.ReadWrite);
                gpuMemory.Write(0,0x59475031u);gpuMemory.Write(4,1u);gpuMemory.Write(8,hostPid);
                // A newly-created pagefile mapping is zero-initialized. Never write native-owned fields.
                memory.Write(0, Magic); memory.Write(4, (uint)Abi); memory.Write(8, hostPid); memory.Write(12, (diagnostics ? 1 : 0)|(enableGpu?2:0));
                memory.Write(16, unchecked((ulong)hostHwnd.ToInt64())); memory.Write(24, unchecked((ulong)defView.ToInt64()));
                memory.Write(32, unchecked((ulong)listView.ToInt64()));
                memory.Write(Sequence, 0); memory.Write(GroupCount, 0); memory.Write(ItemCount, 0); memory.Write(EventRead, 0);
                Heartbeat(); Thread.MemoryBarrier();
            }
            catch { CloseResources(); throw; }
        }
        public void BeginAttach()
        {
            AssertOwner();
            if (begun || stopping) throw new InvalidOperationException("原生核心已開始連線。");
            if (!File.Exists(dllPath)) throw new FileNotFoundException("找不到獨立原生桌面核心。", dllPath);
            bootstrapMessage = Native.RegisterWindowMessage("Yue.NativeDesktopCore.Bootstrap.v1");
            commandMessage = Native.RegisterWindowMessage("Yue.NativeDesktopCore.Command.v1");
            if (bootstrapMessage == 0 || commandMessage == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            module = Native.LoadLibraryEx(dllPath, IntPtr.Zero, 0x00000100 | 0x00001000);
            if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "無法載入獨立原生核心。");
            IntPtr abiProc = Native.GetProcAddress(module, "GetAbiVersion"), hookProc = Native.GetProcAddress(module, "CoreHookProc");
            if (abiProc == IntPtr.Zero || hookProc == IntPtr.Zero) { CloseLocalModule(); throw new InvalidOperationException("原生核心缺少 ABI 匯出。"); }
            Native.GetAbiVersion getAbi = (Native.GetAbiVersion)Marshal.GetDelegateForFunctionPointer(abiProc, typeof(Native.GetAbiVersion));
            if (getAbi() != Abi) { CloseLocalModule(); throw new InvalidOperationException("原生核心 ABI 不相容。"); }
            hook = Native.SetWindowsHookEx(4, hookProc, module, explorerThread); // WH_CALLWNDPROC, one known Explorer thread
            if (hook == IntPtr.Zero) { int error = Marshal.GetLastWin32Error(); CloseLocalModule(); throw new Win32Exception(error, "無法啟動桌面執行緒掛鉤。"); }
            begun = true; attachStarted = Tick(); Heartbeat();
            Interlocked.Exchange(ref bootstrapFinished, 0);
            // Do not block the host UI while Explorer processes the bootstrap message.
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    IntPtr ignored;
                    if (Native.SendMessageTimeout(defView, bootstrapMessage, new IntPtr(hostPid), hostHwnd, 2 | 0x20, enableGpu?10000u:1000u, out ignored) == IntPtr.Zero)
                        Interlocked.Exchange(ref bootstrapError, Marshal.GetLastWin32Error());
                }
                catch (Exception) { Interlocked.Exchange(ref bootstrapError, -1); }
                finally { Interlocked.Exchange(ref bootstrapFinished, 1); }
            });
        }
        public NativeCoreStatus PollStatus()
        {
            AssertOwnerThread();
            if (disposed) return lastStatus ?? new NativeCoreStatus { State = "disposed", ReadyToDispose = true };
            Thread.MemoryBarrier();
            int attached = memory.ReadInt32(Attached);
            NativeCoreStatus s = new NativeCoreStatus {
                Attached = attached == 1, NativePid = memory.ReadInt32(NativePid), NativeTid = memory.ReadInt32(NativeTid),
                PopupActive = memory.ReadInt32(124)!=0,
                LastError = memory.ReadInt32(LastError), PaintCount = memory.ReadInt32(PaintCount), ItemDrawCount = memory.ReadInt32(ItemDrawCount),
                HookCount = memory.ReadInt32(HookCount), CommandAck = memory.ReadInt32(CommandAck), DiagnosticResult = memory.ReadInt32(DiagnosticResult),
                EventWrite = memory.ReadInt32(EventWrite), EventRead = memory.ReadInt32(EventRead), BootstrapError = VolatileRead(ref bootstrapError),
                BackgroundLastUs=memory.ReadInt32(136),BackgroundMaxUs=memory.ReadInt32(140),RenderCalls=memory.ReadInt32(144),
                ResourceCreates=memory.ReadInt32(148),DirtyInvalidates=memory.ReadInt32(152),FullInvalidates=memory.ReadInt32(156),Gpu=ReadGpuStatus(),
                VisibilityGeneration=memory.ReadInt32(160),HiddenCount=memory.ReadInt32(164),VisibilityFault=memory.ReadInt32(168),
                ReceiptCommand=memory.ReadInt32(172),ReceiptSnapshot=memory.ReadInt32(176),ReceiptPhase=memory.ReadInt32(180),ReceiptStage=memory.ReadInt32(184),ReceiptItem=memory.ReadInt32(188)
            };
            Thread.MemoryBarrier(); s.Attached = s.Attached && memory.ReadInt32(Attached) == 1;
            if (s.Attached)
            {
                if (unchecked((uint)s.NativePid) != explorerPid || unchecked((uint)s.NativeTid) != explorerThread)
                    throw new InvalidOperationException("原生核心回覆的 Explorer 程序／執行緒不符。");
                everAttached = true; RemoveBootstrapHook(); // native owns its own lifetime after acknowledgement
            }
            if (begun && !s.Attached && !everAttached && !stopping && Tick() - attachStarted > (enableGpu?12000:2500))
            { attachTimedOut = true; Shutdown(); }
            s.AttachTimedOut = attachTimedOut;
            s.ShutdownTimedOut = stopping && Tick() - shutdownStarted > 7000;
            bool noBootstrapCanAttach = hook == IntPtr.Zero && VolatileRead(ref bootstrapFinished) == 1;
            s.ReadyToDispose = !begun || (stopping && noBootstrapCanAttach && s.HiddenCount==0 && (!s.Attached || s.ShutdownTimedOut));
            s.State = stopping ? (s.Attached ? (s.ShutdownTimedOut ? "watchdog-timeout" : "detaching") : "detached") : s.Attached ? "attached" : begun ? "attaching" : "created";
            if (s.Attached && !stopping && refreshPending && s.CommandAck == commandSequence)
            { refreshPending = false; PostCommand(1, 1, 0, 0, 0, 0, 0, false); }
            lastStatus = s;
            if (disposeRequested && s.ReadyToDispose) { CloseResources(); s.State = "disposed"; }
            return s;
        }
        private NativeGpuStatus ReadGpuStatus()
        {
            if(gpuMemory==null)return lastGpu??new NativeGpuStatus();
            for(int attempt=0;attempt<3;attempt++)
            {
                int before=gpuMemory.ReadInt32(12);if((before&1)!=0)continue;
                Thread.MemoryBarrier();long p=16;
                var result=new NativeGpuStatus {Active=gpuMemory.ReadUInt32(p)!=0,Hardware=gpuMemory.ReadUInt32(p+4)!=0,
                    FeatureLevel=gpuMemory.ReadUInt32(p+8),VendorId=gpuMemory.ReadUInt32(p+12),DeviceId=gpuMemory.ReadUInt32(p+16),
                    InitializationResult=gpuMemory.ReadInt32(p+20),LastResult=gpuMemory.ReadInt32(p+24),RemovedReason=gpuMemory.ReadInt32(p+28),
                    Width=gpuMemory.ReadUInt32(p+32),Height=gpuMemory.ReadUInt32(p+36),Presents=gpuMemory.ReadUInt32(p+40),
                    Clears=gpuMemory.ReadUInt32(p+44),Holes=gpuMemory.ReadUInt32(p+48),Overlay=gpuMemory.ReadUInt32(p+52)!=0,
                    LastSubmitUs=gpuMemory.ReadUInt64(p+56),Window=unchecked((long)gpuMemory.ReadUInt64(p+320))};
                var adapter=new byte[256];gpuMemory.ReadArray(p+64,adapter,0,adapter.Length);
                result.Adapter=Encoding.Unicode.GetString(adapter).TrimEnd('\0');
                Thread.MemoryBarrier();if(before==gpuMemory.ReadInt32(12)){lastGpu=result;return result;}
            }
            return lastGpu??new NativeGpuStatus();
        }
        public List<NativeCoreEvent> ReadEvents()
        {
            AssertOwner(); List<NativeCoreEvent> events = new List<NativeCoreEvent>();
            int read = memory.ReadInt32(EventRead), write = memory.ReadInt32(EventWrite);
            uint count = unchecked((uint)(write - read));
            if (count > EventCapacity) throw new InvalidDataException("原生事件佇列超出 ABI 容量。");
            for (uint i = 0; i < count; i++)
            {
                long slot = EventsOffset + (unchecked((uint)read) % EventCapacity) * EventSize;
                int expected = unchecked(read + 1), published = memory.ReadInt32(slot);
                if (published != expected) break;
                Thread.MemoryBarrier();
                NativeCoreEvent e = new NativeCoreEvent { Sequence = published, Type = memory.ReadInt32(slot + 4), GroupId = memory.ReadInt32(slot + 8),
                    X = memory.ReadInt32(slot + 12), Y = memory.ReadInt32(slot + 16), Width = memory.ReadInt32(slot + 20), Height = memory.ReadInt32(slot + 24),
                    Index = memory.ReadInt32(slot + 28), Buttons = memory.ReadInt32(slot + 32),
                    HasInsertion=memory.ReadInt32(slot+36)==1,InsertionIndex=memory.ReadInt32(slot+40),SnapshotSequence=memory.ReadInt32(slot+44) };
                Thread.MemoryBarrier(); if (memory.ReadInt32(slot) != published) break;
                if (e.Type < 1 || e.Type > 8) throw new InvalidDataException("未知的原生核心事件。");
                events.Add(e); read = expected; Thread.MemoryBarrier(); memory.Write(EventRead, read);
            }
            return events;
        }
        public void Publish(IList<NativeCoreGroup> groups, IList<NativeCoreItem> items)
        { PublishSnapshot(groups, items, true); }

        private void PublishSnapshot(IList<NativeCoreGroup> groups, IList<NativeCoreItem> items, bool notify,bool allowPendingAdd=false)
        {
            AssertOwner(); if (stopping) throw new InvalidOperationException("核心正在結束，未更新分類布局。");
            if (groups == null || items == null || groups.Count > MaxGroups || items.Count > MaxItems) throw new ArgumentOutOfRangeException("groups");
            HashSet<int> groupIds = new HashSet<int>(); HashSet<int> indices = new HashSet<int>();
            HashSet<ulong> identities=new HashSet<ulong>();
            List<byte[]> titles = new List<byte[]>();
            foreach (NativeCoreGroup group in groups)
            {
                if (group == null || group.Id <= 0 || !groupIds.Add(group.Id) || group.Width <= 0 || group.Height <= 0)
                    throw new ArgumentException("分類框 ID 或大小不正確。");
                if (group.BackgroundAlpha < 0 || group.BackgroundAlpha > 255 || group.FirstVisibleRow<0)
                    throw new ArgumentException("分類框背景透明度不正確。");
                string title = (group.Title ?? "").Replace('\0', ' ');
                if (title.Length > 79) title = title.Substring(0, Char.IsHighSurrogate(title[78]) ? 78 : 79);
                byte[] encoded = new byte[160]; Encoding.Unicode.GetBytes(title, 0, title.Length, encoded, 0); titles.Add(encoded);
            }
            foreach (NativeCoreItem item in items)
                if (item == null || item.IdentityHash==0 || !identities.Add(item.IdentityHash) || (item.Flags&~3)!=0 ||
                    (item.Hidden ? (item.Index!=-1||item.GroupId==0||(item.Flags&1)!=0) :
                        (item.Index==-1 ? (!allowPendingAdd||(item.Flags&1)==0) : (item.Index<0||!indices.Add(item.Index)))) ||
                    item.LogicalRank < -1 || (item.GroupId != 0 && !groupIds.Contains(item.GroupId)))
                    throw new ArgumentException("桌面項目的索引或分類 ID 不正確。");
            snapshotSequence = unchecked((snapshotSequence + 1) | 1);
            memory.Write(Sequence, snapshotSequence); Thread.MemoryBarrier();
            for (int i = 0; i < groups.Count; i++)
            {
                long p = GroupsOffset + i * GroupSize; NativeCoreGroup g = groups[i];
                memory.Write(p, g.Id); memory.Write(p + 4, g.X); memory.Write(p + 8, g.Y); memory.Write(p + 12, g.Width); memory.Write(p + 16, g.Height);
                // ABI 2 reserved[0]: 0 retains the legacy renderer alpha; 1..255 is per-frame background alpha.
                memory.Write(p + 20, g.Color); memory.Write(p + 24, g.BackgroundAlpha); memory.Write(p + 28, g.FirstVisibleRow); memory.WriteArray(p + 32, titles[i], 0, 160);
            }
            for (int i = 0; i < items.Count; i++)
            {
                long p = ItemsOffset + i * ItemSize; NativeCoreItem item = items[i];
                memory.Write(p, item.Index); memory.Write(p + 4, item.GroupId); memory.Write(p + 8, item.X); memory.Write(p + 12, item.Y);
                memory.Write(p + 16, item.Flags); memory.Write(p + 20, unchecked((uint)item.IdentityHash));
                memory.Write(p + 24, unchecked((uint)(item.IdentityHash >> 32))); memory.Write(p + 28, item.LogicalRank);
            }
            memory.Write(GroupCount, groups.Count); memory.Write(ItemCount, items.Count);
            Thread.MemoryBarrier(); snapshotSequence = unchecked(snapshotSequence + 1); memory.Write(Sequence, snapshotSequence); Thread.MemoryBarrier();
            if (begun && notify)
            {
                if (memory.ReadInt32(Attached) == 1 && memory.ReadInt32(CommandAck) == commandSequence) PostCommand(1, 1, 0, 0, 0, 0, 0, false);
                else refreshPending = true;
            }
        }
        // WAL is owned by the caller. This command commits Shell icon positions and
        // the matching frame together on Explorer's UI thread, then acknowledges.
        public void ApplyBatch(IList<NativeCoreGroup> groups, IList<NativeCoreItem> items, int groupId)
        {ApplyBatchCore(groups,items,groupId,false);}
        public void ApplyViewport(IList<NativeCoreGroup> groups,IList<NativeCoreItem> items,int anchorGroupId)
        {ApplyBatchCore(groups,items,anchorGroupId,true);}
        internal static bool SafePreflightRejection(NativeCoreStatus before,NativeCoreStatus after,int command,int snapshot,int result)
        {
            return before!=null&&after!=null&&result==unchecked((int)0x800704D5)&&before.Attached&&after.Attached&&before.LastError==0&&before.VisibilityFault==0&&
                before.NativePid==after.NativePid&&before.NativeTid==after.NativeTid&&after.CommandAck==command&&
                after.ReceiptCommand==command&&after.ReceiptSnapshot==snapshot&&after.ReceiptPhase==2&&after.LastError==0&&
                after.VisibilityFault==0&&after.VisibilityGeneration==before.VisibilityGeneration&&after.HiddenCount==before.HiddenCount;
        }
        private NativeCoreStatus ReadBatchReceipt()
        {
            Thread.MemoryBarrier();return new NativeCoreStatus{Attached=memory.ReadInt32(Attached)==1,NativePid=memory.ReadInt32(NativePid),NativeTid=memory.ReadInt32(NativeTid),
                CommandAck=memory.ReadInt32(CommandAck),LastError=memory.ReadInt32(LastError),VisibilityGeneration=memory.ReadInt32(160),HiddenCount=memory.ReadInt32(164),VisibilityFault=memory.ReadInt32(168),
                ReceiptCommand=memory.ReadInt32(172),ReceiptSnapshot=memory.ReadInt32(176),ReceiptPhase=memory.ReadInt32(180),ReceiptStage=memory.ReadInt32(184),ReceiptItem=memory.ReadInt32(188)};
        }
        private void ApplyBatchCore(IList<NativeCoreGroup> groups,IList<NativeCoreItem> items,int groupId,bool viewport)
        {
            AssertOwner();
            if (!begun || stopping || memory.ReadInt32(Attached) != 1)
                throw new InvalidOperationException("原生桌面核心尚未就緒。");
            WaitForCommandReady(1500);
            if(IconDragActive)throw new DesktopViewRefreshException("檔案仍在拖曳中，本批尚未送出。");
            NativeCoreStatus beforeReceipt=ReadBatchReceipt();
            Heartbeat(); refreshPending = false;
            UpdateFlags(8,0); Thread.MemoryBarrier();
            try { PublishSnapshot(groups, items, false,viewport); }
            catch { UpdateFlags(0,8); throw; }
            int sentSnapshot=snapshotSequence;
            int operation=viewport?5:4;
            memory.Write(GroupId, groupId); memory.Write(CommandOp, operation); memory.Write(DiagnosticResult, 0);
            commandSequence = unchecked(commandSequence + 1);
            Thread.MemoryBarrier(); memory.Write(CommandSequence, commandSequence); Thread.MemoryBarrier();
            // A sent input-synchronous message forbids outgoing COM during the
            // native Shell view lookup. Dispatch normally, then wait for our
            // exact receipt; positions and frame still commit in one UI callback.
            if (!Native.PostMessage(defView, commandMessage, new IntPtr(operation), new IntPtr(commandSequence)))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "無法送出桌面同步更新。");
            try { WaitForCommandReady(2500); }
            catch (Exception acknowledgementFailure)
            { throw new DesktopMutationPendingException("桌面更新尚未確認完成，保留復原日誌並等待核心停止。", acknowledgementFailure); }
            Thread.MemoryBarrier();
            if (memory.ReadInt32(CommandAck) != commandSequence || (memory.ReadInt32(12) & 8) != 0)
                throw new DesktopMutationPendingException("桌面同步更新尚未完成，已保留復原日誌。");
            int error = memory.ReadInt32(DiagnosticResult);
            NativeCoreStatus receipt=ReadBatchReceipt();
            if(viewport&&!stopping&&memory.ReadInt32(Sequence)==sentSnapshot&&SafePreflightRejection(beforeReceipt,receipt,commandSequence,sentSnapshot,error))
                throw new DesktopViewRefreshException("桌面來源已更新，本批尚未執行，將重新讀取。",true,commandSequence,sentSnapshot,receipt.ReceiptStage,receipt.ReceiptItem);
            if(viewport&&(error!=0||!receipt.Attached||receipt.ReceiptCommand!=commandSequence||receipt.ReceiptSnapshot!=sentSnapshot||receipt.ReceiptPhase!=1||
                receipt.VisibilityFault!=0||receipt.HiddenCount!=items.Count(i=>i.Hidden)||memory.ReadInt32(Sequence)!=sentSnapshot))
                throw new DesktopMutationPendingException("桌面捲動更新未完成，已保留復原日誌，等待核心還原圖示。",
                    error<0?Marshal.GetExceptionForHR(error):new Win32Exception(error));
            if (error < 0) Marshal.ThrowExceptionForHR(error);
            if (error != 0) throw new Win32Exception(error, "桌面項目已變更，已停止此次移動。");
            if(viewport)ReadCanonicalViewport(items,sentSnapshot);
        }
        private void ReadCanonicalViewport(IList<NativeCoreItem> planned,int expectedSnapshot)
        {
            try
            {
                if(memory.ReadInt32(Sequence)!=expectedSnapshot||memory.ReadInt32(ItemCount)!=planned.Count)throw new InvalidDataException();
                var accepted=new List<NativeCoreItem>();var indexes=new HashSet<int>();
                for(int i=0;i<planned.Count;i++)
                {
                    long p=ItemsOffset+i*ItemSize;var item=planned[i];int index=memory.ReadInt32(p),x=memory.ReadInt32(p+8),y=memory.ReadInt32(p+12);
                    ulong hash=memory.ReadUInt32(p+20)|((ulong)memory.ReadUInt32(p+24)<<32);
                    if(hash!=item.IdentityHash||memory.ReadInt32(p+4)!=item.GroupId||memory.ReadInt32(p+16)!=item.Flags||memory.ReadInt32(p+28)!=item.LogicalRank||
                        (item.Hidden?index!=-1:(index<0||!indexes.Add(index)||x!=item.X||y!=item.Y)))throw new InvalidDataException();
                    accepted.Add(new NativeCoreItem{Index=index,X=x,Y=y});
                }
                Thread.MemoryBarrier();if(memory.ReadInt32(Sequence)!=expectedSnapshot||memory.ReadInt32(CommandAck)!=commandSequence)throw new InvalidDataException();
                for(int i=0;i<planned.Count;i++){planned[i].Index=accepted[i].Index;planned[i].X=accepted[i].X;planned[i].Y=accepted[i].Y;}
            }
            catch(Exception error){throw new DesktopMutationPendingException("捲動回執的項目識別資料尚未確認，已保留復原日誌。",error);}
        }
        public void WaitForCommandReady(int timeoutMs)
        {
            AssertOwner(); long until = Tick() + timeoutMs;
            while (memory.ReadInt32(CommandAck) != commandSequence)
            {
                if (stopping || memory.ReadInt32(Attached) != 1 || Tick() >= until)
                    throw new InvalidOperationException("上一筆桌面更新尚未完成。");
                Heartbeat();
                commandAcknowledged.WaitOne((int)Math.Max(1,Math.Min(100,until-Tick())));
                Thread.MemoryBarrier();
            }
        }
        public static ulong PidlIdentityHash(string relativePidlBase64)
        {
            byte[] bytes = Convert.FromBase64String(relativePidlBase64 ?? "");
            if (bytes.Length < 2) throw new InvalidDataException("桌面項目的識別資料不完整。");
            ulong hash = 14695981039346656037UL;
            unchecked { foreach (byte value in bytes) { hash ^= value; hash *= 1099511628211UL; } }
            return hash;
        }
        public void Heartbeat()
        {
            AssertOwner(); if (stopping) return;
            memory.Write(HeartbeatOffset, unchecked((ulong)Native.GetTickCount64())); Thread.MemoryBarrier();
        }
        public int Shutdown()
        {
            AssertOwner(); if (stopping) return commandSequence;
            stopping = true; shutdownStarted = Tick(); RemoveBootstrapHook();
            if (begun) return PostCommand(2, 2, 0, 0, 0, 0, 0, false);
            return commandSequence;
        }
        public int Diagnostic(int operation, int x, int y, int x2, int y2, int groupId)
        {
            AssertOwner();
            if (!diagnostics || !begun || stopping) throw new InvalidOperationException("診斷命令未啟用。");
            if (operation < 1 || operation > 10) throw new ArgumentOutOfRangeException("operation");
            return PostCommand(3, operation, x, y, x2, y2, groupId, true);
        }
        private int PostCommand(int messageOperation, int headerOperation, int x, int y, int x2, int y2, int groupId, bool requirePreviousAck)
        {
            if (requirePreviousAck && memory.ReadInt32(CommandAck) != commandSequence)
                throw new InvalidOperationException("前一筆核心命令尚未完成。");
            // Shutdown is selected by wParam and needs no payload. Keep any in-flight
            // diagnostic's parameters intact until Explorer has left that handler.
            if (messageOperation != 2)
            {
                memory.Write(PointX, x); memory.Write(PointY, y); memory.Write(PointX2, x2); memory.Write(PointY2, y2);
                memory.Write(GroupId, groupId); memory.Write(CommandOp, headerOperation);
            }
            commandSequence = unchecked(commandSequence + 1); Thread.MemoryBarrier(); memory.Write(CommandSequence, commandSequence); Thread.MemoryBarrier();
            if (!Native.PostMessage(defView, commandMessage, new IntPtr(messageOperation), new IntPtr(commandSequence)))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "無法通知原生桌面核心。");
            return commandSequence;
        }
        public void Dispose()
        {
            AssertOwnerThread(); if (disposed) return;
            disposeRequested = true;
            if (!begun) { lastStatus = new NativeCoreStatus { State = "disposed", ReadyToDispose = true }; CloseResources(); return; }
            if (!stopping) Shutdown();
            // Root continues its message pump/PollStatus until ReadyToDispose. Do not unmap active native state here.
            PollStatus();
        }
        private void RemoveBootstrapHook()
        {
            if (hook == IntPtr.Zero) return;
            if (!Native.UnhookWindowsHookEx(hook))
            {
                int error = Marshal.GetLastWin32Error();
                if (error != 1404) throw new Win32Exception(error, "桌面啟動掛鉤尚未解除。");
            }
            hook = IntPtr.Zero;
            if(memory!=null)UpdateFlags(4,0);
        }
        private void CloseLocalModule() { if (module != IntPtr.Zero) { Native.FreeLibrary(module); module = IntPtr.Zero; } }
        private void CloseResources()
        {
            if (disposed) return;
            if (hook != IntPtr.Zero) RemoveBootstrapHook();
            if (memory != null) { memory.Dispose(); memory = null; }
            if (mapping != null) { mapping.Dispose(); mapping = null; }
            if (gpuMemory != null) { gpuMemory.Dispose(); gpuMemory = null; }
            if (gpuMapping != null) { gpuMapping.Dispose(); gpuMapping = null; }
            if (commandAcknowledged != null) { commandAcknowledged.Dispose(); commandAcknowledged = null; }
            CloseLocalModule(); disposed = true;
        }
        private void AssertOwner() { AssertOwnerThread(); if (disposed) throw new ObjectDisposedException("NativeCoreClient"); }
        private void AssertOwnerThread() { if (Thread.CurrentThread.ManagedThreadId != ownerThread) throw new InvalidOperationException("核心 host 請留在同一個 UI 執行緒。"); }
        private static long Tick() { return unchecked((long)Native.GetTickCount64()); }
        private static int VolatileRead(ref int value) { return Interlocked.CompareExchange(ref value, 0, 0); }

        public static Dictionary<string, int> AbiSelfTest()
        {
            if (Marshal.SizeOf(typeof(HeaderLayout)) != HeaderSize || Marshal.SizeOf(typeof(GroupLayout)) != GroupSize ||
                Marshal.SizeOf(typeof(ItemLayout)) != ItemSize || Marshal.SizeOf(typeof(EventLayout)) != EventSize || EventsOffset + EventCapacity * EventSize != MappingSize)
                throw new InvalidOperationException("C# 核心 ABI 結構大小不符。");
            if(Marshal.SizeOf(typeof(GpuLayout))!=328||Marshal.OffsetOf(typeof(GpuLayout),"lastSubmitUs").ToInt32()!=56||
                Marshal.OffsetOf(typeof(GpuLayout),"adapter").ToInt32()!=64||Marshal.OffsetOf(typeof(GpuLayout),"window").ToInt32()!=320)
                throw new InvalidOperationException("C# GPU 狀態結構大小或欄位位移不符。");
            if (Marshal.OffsetOf(typeof(HeaderLayout), "heartbeat").ToInt32() != 128 || Marshal.OffsetOf(typeof(HeaderLayout), "eventRead").ToInt32() != 72 ||
                Marshal.OffsetOf(typeof(GroupLayout), "title").ToInt32() != 32 || Marshal.OffsetOf(typeof(HeaderLayout), "commandOp").ToInt32() != 96)
                throw new InvalidOperationException("C# 核心 ABI 欄位位移不符。");
            Dictionary<string, int> expected = new Dictionary<string, int> { { "magic", 0 }, { "abi", 4 }, { "hostPid", 8 }, { "flags", 12 },
                { "hostWindow", 16 }, { "defView", 24 }, { "listView", 32 }, { "sequence", 40 }, { "groupCount", 44 }, { "itemCount", 48 },
                { "attached", 52 }, { "nativePid", 56 }, { "nativeTid", 60 }, { "lastError", 64 }, { "eventWrite", 68 }, { "eventRead", 72 },
                { "paintCount", 76 }, { "itemDrawCount", 80 }, { "hookCount", 84 }, { "commandSequence", 88 }, { "commandAck", 92 },
                { "commandOp", 96 }, { "diagnosticResult", 100 }, { "pointX", 104 }, { "pointY", 108 }, { "pointX2", 112 }, { "pointY2", 116 },
                { "groupId", 120 }, { "reserved", 124 }, { "heartbeat", 128 }, { "tail0", 136 }, { "tail5", 156 },
                { "visibilityGeneration",160 }, { "hiddenCount",164 }, { "visibilityFault",168 },
                { "receiptCommand",172 }, { "receiptSnapshot",176 }, { "receiptPhase",180 }, { "receiptStage",184 }, { "receiptItem",188 } };
            foreach (KeyValuePair<string, int> field in expected)
                if (Marshal.OffsetOf(typeof(HeaderLayout), field.Key).ToInt32() != field.Value) throw new InvalidOperationException("ABI 欄位不符：" + field.Key);
            return new Dictionary<string, int> { { "header", HeaderSize }, { "group", GroupSize }, { "item", ItemSize }, { "event", EventSize },
                { "groupsOffset", GroupsOffset }, { "itemsOffset", ItemsOffset }, { "eventsOffset", EventsOffset }, { "total", MappingSize },{"gpuStatus",328},{"gpuMap",512} };
        }
        [StructLayout(LayoutKind.Explicit,Pack=8,Size=328,CharSet=CharSet.Unicode)]private struct GpuLayout
        {
            [FieldOffset(0)]public uint active;[FieldOffset(4)]public uint hardware;[FieldOffset(8)]public uint featureLevel;
            [FieldOffset(12)]public uint vendorId;[FieldOffset(16)]public uint deviceId;
            [FieldOffset(20)]public int initializationResult;[FieldOffset(24)]public int lastResult;[FieldOffset(28)]public int removedReason;
            [FieldOffset(32)]public uint width;[FieldOffset(36)]public uint height;[FieldOffset(40)]public uint presents;
            [FieldOffset(44)]public uint clears;[FieldOffset(48)]public uint holes;[FieldOffset(52)]public uint overlay;
            [FieldOffset(56)]public ulong lastSubmitUs;
            [FieldOffset(64),MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string adapter;
            [FieldOffset(320)]public ulong window;
        }
        [StructLayout(LayoutKind.Explicit, Pack = 1, Size = 192)] private struct HeaderLayout
        {
            [FieldOffset(0)] public uint magic; [FieldOffset(4)] public uint abi; [FieldOffset(8)] public int hostPid; [FieldOffset(12)] public int flags;
            [FieldOffset(16)] public ulong hostWindow; [FieldOffset(24)] public ulong defView; [FieldOffset(32)] public ulong listView;
            [FieldOffset(40)] public int sequence; [FieldOffset(44)] public int groupCount; [FieldOffset(48)] public int itemCount; [FieldOffset(52)] public int attached;
            [FieldOffset(56)] public int nativePid; [FieldOffset(60)] public int nativeTid; [FieldOffset(64)] public int lastError; [FieldOffset(68)] public int eventWrite;
            [FieldOffset(72)] public int eventRead; [FieldOffset(76)] public int paintCount; [FieldOffset(80)] public int itemDrawCount; [FieldOffset(84)] public int hookCount;
            [FieldOffset(88)] public int commandSequence; [FieldOffset(92)] public int commandAck; [FieldOffset(96)] public int commandOp; [FieldOffset(100)] public int diagnosticResult;
            [FieldOffset(104)] public int pointX; [FieldOffset(108)] public int pointY; [FieldOffset(112)] public int pointX2; [FieldOffset(116)] public int pointY2;
            [FieldOffset(120)] public int groupId; [FieldOffset(124)] public int reserved; [FieldOffset(128)] public ulong heartbeat;
            [FieldOffset(136)] public int tail0; [FieldOffset(140)] public int tail1; [FieldOffset(144)] public int tail2;
            [FieldOffset(148)] public int tail3; [FieldOffset(152)] public int tail4; [FieldOffset(156)] public int tail5;
            [FieldOffset(160)]public int visibilityGeneration;[FieldOffset(164)]public int hiddenCount;[FieldOffset(168)]public int visibilityFault;
            [FieldOffset(172)]public int receiptCommand;[FieldOffset(176)]public int receiptSnapshot;[FieldOffset(180)]public int receiptPhase;
            [FieldOffset(184)]public int receiptStage;[FieldOffset(188)]public int receiptItem;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)] private struct GroupLayout
        { public int id, x, y, width, height; public uint color; public int reserved0, reserved1; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string title; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct ItemLayout
        { public int index, groupId, x, y, flags, reserved0, reserved1, reserved2; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct EventLayout
        { public int sequence, type, groupId, x, y, width, height, index, buttons, r0, r1, r2, r3, r4, r5, r6; }
        private static class Native
        {
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint GetAbiVersion();
            [DllImport("kernel32.dll")] internal static extern int GetCurrentProcessId();
            [DllImport("kernel32.dll")] internal static extern ulong GetTickCount64();
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadLibraryExW", SetLastError = true)] internal static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
            [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)] internal static extern IntPtr GetProcAddress(IntPtr module, string name);
            [DllImport("kernel32.dll")] internal static extern bool FreeLibrary(IntPtr module);
            [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
            [DllImport("user32.dll")] internal static extern IntPtr GetParent(IntPtr hwnd);
            [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
            [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW", SetLastError = true)] internal static extern uint RegisterWindowMessage(string name);
            [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SetWindowsHookExW", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int kind, IntPtr procedure, IntPtr module, uint thread);
            [DllImport("user32.dll", SetLastError = true)] internal static extern bool UnhookWindowsHookEx(IntPtr hook);
            [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW", SetLastError = true)] internal static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp, uint flags, uint timeout, out IntPtr result);
            [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostMessageW", SetLastError = true)] internal static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
        }
    }
}
