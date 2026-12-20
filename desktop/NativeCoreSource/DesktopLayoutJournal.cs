// Write-ahead journal for OUR desktop position/flag changes. It never moves files.
// Entries retain identity, owned coordinates and an optional filesystem path
// used only to distinguish confirmed deletion from temporary view absence.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace Yue.DesktopCore
{
    public sealed class DesktopLayoutJournal : IDisposable
    {
        public sealed class Entry
        {
            public string id,recoveryPath;
            public int originalX, originalY, lastAppliedX, lastAppliedY, beforeX, beforeY, targetX, targetY;
            public bool hasLastApplied, pending, restoring, externalOverride;
            internal Entry Copy(){return (Entry)MemberwiseClone();}
        }
        public sealed class Document
        {
            public int version = 1;
            public string sessionId, createdUtc, updatedUtc, topologyFingerprint;
            public uint originalFolderFlags, flagMask, flagOriginalBits, flagExpectedBits, flagPendingBefore, flagPendingTarget;
            public uint flagPendingMask, flagPriorOwnedMask, flagPriorExpectedBits, flagExternalMask;
            public int flagTrackingVersion;
            public bool flagPending, flagExternalOverride;
            public List<Entry> entries = new List<Entry>();
        }
        private readonly string filename;
        private readonly FileStream ownerLock;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        private Document document;
        private bool disposed, deferredChanges;
        internal sealed class PreparedViewport {internal DesktopLayoutJournal Owner;internal List<Entry> Prior;internal bool Settled;}
        private PreparedViewport activeViewport;
        public string Filename { get { return filename; } }
        public int ManagedCount { get { return document.entries.Count; } }
        public bool HasPendingChanges { get { return document.flagPending || document.entries.Any(e => e.pending); } }
        public bool HasDeferredChanges { get { return deferredChanges; } }

        private DesktopLayoutJournal(string path)
        {
            filename = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(filename));
            ownerLock = new FileStream(filename + ".owner", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        public static DesktopLayoutJournal Create(string path, DesktopSnapshot baseline)
        {
            if (baseline == null || String.IsNullOrEmpty(baseline.topologyFingerprint)) throw new ArgumentException("缺少桌面原始配置。");
            DesktopLayoutJournal journal = new DesktopLayoutJournal(path);
            try
            {
                if (File.Exists(journal.filename)) throw new InvalidOperationException("先前的桌面復原日誌仍存在，請先檢查恢復計畫。");
                journal.document = new Document { sessionId = Guid.NewGuid().ToString("N"), createdUtc = DateTime.UtcNow.ToString("o"),
                    topologyFingerprint = baseline.topologyFingerprint, originalFolderFlags = baseline.folderFlags, flagTrackingVersion = 2 };
                journal.Save(); return journal;
            }
            catch { journal.Dispose(); throw; }
        }
        public static DesktopLayoutJournal Load(string path)
        {
            DesktopLayoutJournal journal = new DesktopLayoutJournal(path);
            try
            {
                if (new FileInfo(journal.filename).Length > 8 * 1024 * 1024) throw new InvalidDataException("桌面復原日誌過大。");
                journal.document = journal.json.Deserialize<Document>(File.ReadAllText(journal.filename, Encoding.UTF8));
                Document d = journal.document; Guid session;
                if (d == null || d.version != 1 || !Guid.TryParseExact(d.sessionId, "N", out session) ||
                    String.IsNullOrEmpty(d.topologyFingerprint) || d.entries == null || d.entries.Count > 20000 ||
                    ((d.flagMask | d.flagPendingMask | d.flagPriorOwnedMask | d.flagExternalMask) & ~5u) != 0 ||
                    d.flagTrackingVersion < 0 || d.flagTrackingVersion > 2 || (d.flagTrackingVersion == 2 && d.flagPending && d.flagPendingMask == 0) ||
                    d.entries.Any(e => e == null || !ValidId(e.id)) ||
                    d.entries.Select(e => e.id).Distinct(StringComparer.Ordinal).Count() != d.entries.Count)
                    throw new InvalidDataException("桌面復原日誌格式不正確，未套用任何位置。");
                if (d.flagTrackingVersion < 2)
                {
                    // Older prototype journals preclaimed the whole requested mask.
                    // Retain only bits observably different from their saved baseline.
                    if (d.flagPending)
                    {
                        d.flagPendingMask = d.flagMask;
                        d.flagPriorOwnedMask = d.flagMask & (d.flagPendingBefore ^ d.flagOriginalBits);
                        d.flagPriorExpectedBits = d.flagPendingBefore;
                        d.flagMask = d.flagPriorOwnedMask;
                    }
                    else d.flagMask &= d.flagExpectedBits ^ d.flagOriginalBits;
                    d.flagExternalOverride = false; d.flagTrackingVersion = 2; journal.Save();
                }
                return journal;
            }
            catch { journal.Dispose(); throw; }
        }
        internal void Prepare(DesktopSnapshot before, IList<DesktopPosition> targets)
        {PrepareCore(before,targets,false);}
        private void PrepareCore(DesktopSnapshot before,IList<DesktopPosition> targets,bool preserveOwnedBaseline)
        {
            Assert(); RequireTopology(before);
            Dictionary<string, DesktopItem> current = before.items.ToDictionary(i => i.id, StringComparer.Ordinal);
            foreach (DesktopPosition target in targets)
            {
                DesktopItem candidate; Entry prior = document.entries.Find(x => x.id == target.id);
                if (!current.TryGetValue(target.id, out candidate) || !candidate.hasPosition)
                    throw new InvalidOperationException("桌面項目已變更。");
                if (prior != null && prior.pending && !prior.externalOverride)
                    throw new InvalidOperationException("前一批桌面位置尚待核對，請先讀取並完成日誌。");
            }
            foreach (DesktopPosition target in targets)
            {
                DesktopItem item;
                if (!current.TryGetValue(target.id, out item) || !item.hasPosition) throw new InvalidOperationException("桌面項目已變更。");
                Entry e = document.entries.Find(x => x.id == target.id);
                if (e == null)
                {
                    e = new Entry { id = target.id, originalX = item.screenX, originalY = item.screenY };
                    document.entries.Add(e);
                }
                else if (e.externalOverride || (!preserveOwnedBaseline&&!e.pending && e.hasLastApplied && !At(item, e.lastAppliedX, e.lastAppliedY)))
                {
                    // A later explicit command may reclaim an item; preserve its newer manual position as the baseline.
                    e.originalX = item.screenX; e.originalY = item.screenY; e.hasLastApplied = false;
                }
                else if (e.pending) throw new InvalidOperationException("前一批桌面位置尚待核對，請先讀取並完成日誌。");
                e.recoveryPath=item.fileSystem?item.parsingName:null;
                e.externalOverride = false; e.beforeX = item.screenX; e.beforeY = item.screenY;
                e.targetX = target.screenX; e.targetY = target.screenY; e.pending = true; e.restoring = false;
            }
            Save(); // must durably succeed before the Shell mutation
        }
        internal DesktopPosition LastOwnedPoint(string id)
        {
            Assert();var e=document.entries.Find(x=>x.id==id);
            return e!=null&&e.hasLastApplied&&!e.externalOverride&&!e.pending?new DesktopPosition(id,e.lastAppliedX,e.lastAppliedY):null;
        }
        internal PreparedViewport PrepareViewport(DesktopSnapshot before,IList<DesktopPosition> targets)
        {
            Assert();if(activeViewport!=null)throw new InvalidOperationException("前一批捲動復原資料尚待核對。");
            var token=new PreparedViewport{Owner=this,Prior=document.entries.Select(e=>e.Copy()).ToList()};
            PrepareCore(before,targets,true);activeViewport=token;return token;
        }
        internal void AbortViewportNoMutation(PreparedViewport token)
        {
            Assert();ValidateViewportToken(token);
            document.entries=token.Prior.Select(e=>e.Copy()).ToList();Save();token.Settled=true;activeViewport=null;
        }
        internal void CompleteViewport(PreparedViewport token,DesktopSnapshot after)
        {Assert();ValidateViewportToken(token);Complete(after);token.Settled=true;activeViewport=null;}
        private void ValidateViewportToken(PreparedViewport token)
        {if(token==null||token.Owner!=this||token.Settled||activeViewport!=token)throw new InvalidOperationException("捲動復原交易已變更。");}
        // A successful exact readback may defer COMPLETE until the next PREPARE
        // or gesture-end checkpoint. The durable PREPARE still contains both
        // the new target and the previous lastApplied position for crash recovery.
        // Failure/partial/uncertain readbacks must retain the default persistence.
        internal void Complete(DesktopSnapshot after, bool persist = true)
        {
            Assert(); RequireTopology(after);
            Dictionary<string, DesktopItem> current = after.items.ToDictionary(i => i.id, StringComparer.Ordinal);
            foreach (Entry e in document.entries.Where(e => e.pending && !e.restoring))
            {
                DesktopItem item;
                if (!current.TryGetValue(e.id, out item) || !item.hasPosition) continue;
                if (At(item, e.targetX, e.targetY))
                { e.lastAppliedX = item.screenX; e.lastAppliedY = item.screenY; e.hasLastApplied = true; }
                else if (!At(item, e.beforeX, e.beforeY)&&!(e.hasLastApplied&&At(item,e.lastAppliedX,e.lastAppliedY)))
                { e.externalOverride = true; } // do not claim an unexplained/snapped/user-changed position
                e.pending = false;
            }
            document.entries.RemoveAll(e => (!current.ContainsKey(e.id)&&ConfirmedRemoved(e))||(!e.pending && !e.hasLastApplied && !e.externalOverride));
            if (persist) Save(); else deferredChanges = true;
        }
        internal void Checkpoint()
        {
            Assert(); if (deferredChanges) Save();
        }
        public void ReconcileAfterInterruptedBatch(DesktopSnapshot current)
        {
            // Only mark exact intended targets as ours. Unknown positions remain protected.
            Complete(current);
            CompleteRestore(current);
        }
        // Caller must first prove native stop + restored presence. No movement:
        // unknown settled coordinates are released as external, never guessed.
        public void ReconcileStoppedPositions(DesktopSnapshot current)
        {
            Assert();activeViewport=null;ReconcileAfterInterruptedBatch(current);
            if(current.topologyFingerprint!=document.topologyFingerprint)return;
            var items=current.items.ToDictionary(i=>i.id,StringComparer.Ordinal);bool changed=false;
            bool externalLayout=(current.folderFlags&5)!=0;
            foreach(var e in document.entries)
            {
                DesktopItem item;
                if(!e.pending&&!e.restoring&&!e.externalOverride&&e.hasLastApplied&&items.TryGetValue(e.id,out item)&&item.hasPosition&&
                    !At(item,e.originalX,e.originalY)&&(externalLayout||!At(item,e.lastAppliedX,e.lastAppliedY)))
                {e.externalOverride=true;changed=true;}
            }
            if(changed)Save();
        }
        public void RecordExternalMoves(IEnumerable<string> ids)
        {
            Assert(); HashSet<string> moved = new HashSet<string>(ids ?? new string[0], StringComparer.Ordinal);
            foreach (Entry e in document.entries) if (moved.Contains(e.id)) e.externalOverride = true;
            Save();
        }
        public DesktopRestorePlan PlanRestore(DesktopSnapshot current)
        {
            Assert(); DesktopRestorePlan plan = new DesktopRestorePlan();
            Dictionary<string, DesktopItem> items = current.items.ToDictionary(i => i.id, StringComparer.Ordinal);
            bool topologyMatches = current.topologyFingerprint == document.topologyFingerprint;
            foreach (Entry e in document.entries)
            {
                DesktopItem item;
                if (!topologyMatches) { plan.skipped[e.id] = "螢幕配置已變更，保留目前位置"; continue; }
                if (!items.TryGetValue(e.id, out item) || !item.hasPosition)
                { plan.skipped[e.id] = ConfirmedRemoved(e)?ConfirmedRemovedReason:"項目已移除或尚未載入"; continue; }
                if (At(item, e.originalX, e.originalY)) { plan.alreadyRestored.Add(e.id); continue; }
                if (e.externalOverride) { plan.skipped[e.id] = "使用者已另外調整位置"; continue; }
                if (current.autoArrange) { plan.skipped[e.id] = "自動排列已啟用，保留目前排列"; continue; }
                bool ours = (e.hasLastApplied && At(item, e.lastAppliedX, e.lastAppliedY)) ||
                    (e.pending && At(item, e.targetX, e.targetY));
                if (!ours) { plan.skipped[e.id] = "目前位置與程式最後套用位置不同"; continue; }
                if (!ShellDesktop.OnMonitor(current.monitors, e.originalX, e.originalY))
                { plan.skipped[e.id] = "原始位置所在螢幕目前不可用"; continue; }
                plan.positions.Add(new DesktopPosition(e.id, e.originalX, e.originalY));
            }
            return plan;
        }
        internal const string ConfirmedRemovedReason="已確認檔案不存在";
        internal static bool SafeSkippedReason(string reason)
        {return reason=="使用者已另外調整位置"||reason==ConfirmedRemovedReason;}
        private static bool ConfirmedRemoved(Entry entry)
        {return !String.IsNullOrEmpty(entry.recoveryPath)&&ShellDesktop.MissingFilesystemItem(new DesktopItem{fileSystem=true,parsingName=entry.recoveryPath});}
        internal void PrepareRestore(DesktopSnapshot before, IList<DesktopPosition> targets)
        {
            Assert(); RequireTopology(before);
            Dictionary<string, DesktopItem> current = before.items.ToDictionary(i => i.id, StringComparer.Ordinal);
            foreach (DesktopPosition target in targets)
            {
                Entry e = document.entries.Find(x => x.id == target.id); DesktopItem item = current[target.id];
                e.beforeX = item.screenX; e.beforeY = item.screenY; e.targetX = target.screenX; e.targetY = target.screenY;
                e.pending = true; e.restoring = true;
            }
            Save();
        }
        internal void CompleteRestore(DesktopSnapshot after)
        {
            Assert(); if (after.topologyFingerprint != document.topologyFingerprint) return;
            Dictionary<string, DesktopItem> current = after.items.ToDictionary(i => i.id, StringComparer.Ordinal);
            document.entries.RemoveAll(e => (!current.ContainsKey(e.id)&&ConfirmedRemoved(e))||
                (current.ContainsKey(e.id) && current[e.id].hasPosition && At(current[e.id], e.originalX, e.originalY)));
            foreach (Entry e in document.entries.Where(e => e.pending && e.restoring))
            {
                DesktopItem item;
                if (!current.TryGetValue(e.id, out item) || !item.hasPosition) continue;
                if (!At(item, e.beforeX, e.beforeY)) e.externalOverride = true;
                e.pending = false; e.restoring = false;
            }
            Save();
        }
        internal void PrepareFlags(uint current, uint mask, uint value)
        {
            Assert();
            if (mask == 0 || (mask & ~5u) != 0) throw new ArgumentOutOfRangeException("mask");
            if (document.flagPending) throw new InvalidOperationException("前一筆桌面排列設定尚待核對。");
            uint external = document.flagMask & (current ^ document.flagExpectedBits);
            if (external != 0)
            {
                document.flagExternalMask |= external; document.flagMask &= ~external;
                document.flagExternalOverride = true; Save();
                if ((external & mask) != 0) throw new InvalidOperationException("桌面排列設定已由使用者變更，未覆蓋目前設定。");
            }
            uint newlyManaged = mask & ~document.flagMask;
            document.flagOriginalBits = (document.flagOriginalBits & ~newlyManaged) | (current & newlyManaged);
            document.flagPriorOwnedMask = document.flagMask;
            document.flagPriorExpectedBits = document.flagExpectedBits;
            document.flagPendingMask = mask;
            document.flagPendingBefore = current;
            document.flagPendingTarget = (current & ~mask) | (value & mask);
            document.flagPending = true; Save();
        }
        internal void CompleteFlags(uint current)
        {
            Assert(); ResolvePendingFlags(current); Save();
        }
        private void ResolvePendingFlags(uint current)
        {
            if (!document.flagPending) return;
            uint requested = document.flagPendingMask, prior = document.flagPriorOwnedMask;
            uint requestedChanges = requested & (document.flagPendingBefore ^ document.flagPendingTarget);
            uint actualChanges = requested & (current ^ document.flagPendingBefore);
            uint applied = requestedChanges & actualChanges;
            uint priorStillExpected = prior & ~(current ^ document.flagPriorExpectedBits);
            uint unexplainedPriorChange = prior & (current ^ document.flagPriorExpectedBits) & ~applied;
            uint unexpectedRequestChange = actualChanges & ~requestedChanges;
            document.flagExternalMask |= unexplainedPriorChange | unexpectedRequestChange;
            // Unapplied/unsupported requested bits are never claimed. If an owned bit
            // was returned to its original value, it needs no further restoration.
            document.flagMask = (priorStillExpected | applied) & (current ^ document.flagOriginalBits);
            document.flagExpectedBits = current;
            document.flagPending = false;
            document.flagExternalOverride = document.flagExternalMask != 0;
        }
        internal bool TryPlanFlagRestore(uint current, bool externalMovesObserved, out uint mask, out uint value)
        {
            Assert(); mask = 0; value = 0;
            bool changed = document.flagPending;
            ResolvePendingFlags(current); // crash recovery can observe a partially-applied request
            uint external = document.flagMask & (current ^ document.flagExpectedBits);
            if (external != 0)
            {
                document.flagExternalMask |= external; document.flagMask &= ~external;
                document.flagExternalOverride = true; changed = true;
            }
            if (changed) Save();
            if (document.flagMask == 0) return false;
            mask = document.flagMask;
            // Re-enabling auto-arrange could shuffle later manual moves, even if those are outside our groups.
            if (externalMovesObserved && (mask & document.flagOriginalBits & ShellDesktop.AutoArrangeFlag) != 0)
                mask &= ~ShellDesktop.AutoArrangeFlag;
            value = document.flagOriginalBits & mask; return mask != 0;
        }
        internal void CompleteFlagRestore(uint current)
        {
            Assert();
            ResolvePendingFlags(current);
            // Retain only bits that are still modified after a failed or partial restore.
            document.flagMask &= current ^ document.flagOriginalBits;
            document.flagExpectedBits = current; document.flagPending = false;
            document.flagExternalOverride = document.flagExternalMask != 0; Save();
        }
        private static bool At(DesktopItem item, int x, int y) { return item.screenX == x && item.screenY == y; }
        private void RequireTopology(DesktopSnapshot snapshot)
        {
            if (snapshot.topologyFingerprint != document.topologyFingerprint)
                throw new InvalidOperationException("螢幕配置已變更，先保留桌面位置並重新核對復原日誌。");
        }
        private static bool ValidId(string id)
        {
            if (String.IsNullOrEmpty(id) || id.Length > 129 || (id.Length != 64 && id.Length != 129)) return false;
            if (id.Length == 129 && (id[64] != ':' || id.Count(c => c == ':') != 1)) return false;
            if (id.Length == 64 && id.Contains(':')) return false;
            return id.Where(c => c != ':').All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        }
        private void Assert() { if (disposed) throw new ObjectDisposedException("DesktopLayoutJournal"); }
        private void Save()
        {
            Assert(); deferredChanges = true;
            document.updatedUtc = DateTime.UtcNow.ToString("o"); string pending = filename + ".pending";
            byte[] bytes = new UTF8Encoding(false).GetBytes(json.Serialize(document));
            using (FileStream stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
            if (File.Exists(filename)) File.Replace(pending, filename, null); else File.Move(pending, filename);
            deferredChanges = false;
        }
        // Do not implicitly checkpoint here: a guardian opening the durable
        // PREPARE after a host crash must observe the same recoverable state.
        public void Dispose() { if (disposed) return; disposed = true; ownerLock.Dispose(); }
    }
}
