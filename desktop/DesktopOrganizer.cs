using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class DesktopOrganizer : IDisposable
{
    public sealed class Group
    {
        public string id, title, kind, color = "#23416a", text = "";
        public double opacity = .94;
        public bool collapsed, pinned;
        public int x, y, width = 310, height = 280;
        public List<string> paths = new List<string>();
    }

    public sealed class Document
    {
        public int version = 1;
        public bool enabled;
        public List<Group> groups = new List<Group>();
    }

    private readonly Form owner;
    private readonly string directory, filename;
    private readonly string profile;
    private readonly Action changed;
    private readonly NativeDesktopSession nativeSession;
    private readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 12 * 1024 * 1024 };
    private readonly Dictionary<string, IDesktopOrganizerWindow> windows = new Dictionary<string, IDesktopOrganizerWindow>();
    private readonly Timer persistence = new Timer { Interval = 500 };
    private readonly Timer recovery = new Timer { Interval = 2500 };
    private Document document = new Document();
    private NotifyIcon tray;
    private Icon trayIcon;
    private bool active, disposed, dirty, closing, canSave = true;
    private bool lstConfigured;
    private CloseCommandHook closeHook;
    private DateTime trayReported;
    private string notice = "", nativeStartNotice = "";
    private IntPtr desktop;

    internal DesktopOrganizer(Form owner, string appData, Action changed)
    {
        this.owner = owner;
        profile = appData;
        this.changed = changed ?? delegate { };
        directory = Path.Combine(appData, "DesktopOrganizer");
        filename = Path.Combine(directory, "state.json");
        Load();
        nativeSession = new NativeDesktopSession(owner, appData, this.changed);
        persistence.Tick += delegate { persistence.Stop(); SavePending(); };
        recovery.Tick += delegate { nativeSession.Poll(); ReportTray(); RecoverDesktop(); };
    }

    private void Load()
    {
        if (!File.Exists(filename))
        {
            if (!dirty) document = new Document();
            canSave = true;
            return;
        }
        try
        {
            if (new FileInfo(filename).Length > 12 * 1024 * 1024) throw new InvalidDataException();
            var loaded = serializer.Deserialize<Document>(File.ReadAllText(filename));
            if (loaded == null || loaded.version != 1 || loaded.groups == null || loaded.groups.Count > 32)
                throw new InvalidDataException();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in loaded.groups)
            {
                Guid parsed;
                if (group == null || !Guid.TryParseExact(group.id, "N", out parsed) || !ids.Add(group.id) ||
                    (group.kind != "files" && group.kind != "note") || String.IsNullOrWhiteSpace(group.title) ||
                    group.title.Length > 80 || !ValidColor(group.color) || Double.IsNaN(group.opacity) ||
                    group.opacity < (group.kind == "note" ? .1 : .5) || group.opacity > 1 || group.paths == null || group.paths.Count > 2000 ||
                    (group.text ?? "").Length > 100000 || group.width < 200 || group.height < 120 ||
                    group.width > 4096 || group.height > 4096)
                    throw new InvalidDataException();
                group.text = group.text ?? "";
                if (group.kind != "note") group.pinned = false;
                group.paths = group.paths.Where(path => !String.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                Clamp(group);
            }
            document = loaded;
            canSave = true;
        }
        catch (Exception error)
        {
            if (!(error is IOException || error is UnauthorizedAccessException || error is ArgumentException ||
                  error is InvalidOperationException || error is FormatException)) throw;
            canSave = false;
            notice = "桌面分類設定無法讀取，請檢查 " + filename;
        }
    }

    internal void Activate()
    {
        if (disposed || active) return;
        Load();
        active = true;
        owner.FormClosing += OwnerClosing;
        owner.VisibleChanged += OwnerVisibilityChanged;
        owner.HandleCreated += OwnerHandleCreated;
        owner.HandleDestroyed += OwnerHandleDestroyed;
        AttachCloseHook();
        recovery.Start();
        Synchronize();
        changed();
    }

    internal void Suspend()
    {
        if (!active) return;
        persistence.Stop();
        try { SavePending(true); }
        finally {
            nativeSession.Stop();
            active = false;
            recovery.Stop();
            owner.FormClosing -= OwnerClosing;
            owner.VisibleChanged -= OwnerVisibilityChanged;
            owner.HandleCreated -= OwnerHandleCreated;
            owner.HandleDestroyed -= OwnerHandleDestroyed;
            if(closeHook!=null){closeHook.ReleaseHandle();closeHook=null;}
            CloseWindows();
            if (tray != null) { tray.Visible = false; tray.ContextMenuStrip.Dispose(); tray.Dispose(); tray = null; }
            if (trayIcon != null) { trayIcon.Dispose(); trayIcon = null; }
            ReportTray(true);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        try { Suspend(); }
        finally {
            disposed = true;
            nativeSession.Dispose();
            persistence.Dispose();
            recovery.Dispose();
        }
    }

    internal object Snapshot()
    {
        var native = nativeSession.Snapshot();
        var legacy = document.groups.Select(group => (object)new {
            group.id, group.title, group.kind, group.color, group.opacity, group.collapsed, group.pinned,
            group.text, group.x, group.y, group.width, group.height,
            attached = windows.ContainsKey(group.id) && windows[group.id].Attached,
            items = group.paths.Select(path => new {
                path, name = DisplayName(path),
                exists = File.Exists(path) || Directory.Exists(path)
            }).ToArray()
        }).ToArray();
        return new {
            enabled = document.enabled,
            groups = (native.Groups ?? new object[0]).Concat(legacy).ToArray(),
            native = new {state=native.State,notice=native.Notice,running=native.Running,pending=native.Pending,pid=native.Pid,layoutLocked=native.LayoutLocked},
            notice = String.IsNullOrEmpty(nativeStartNotice) ? notice : nativeStartNotice
        };
    }

    private static string DisplayName(string path)
    {
        string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return String.IsNullOrEmpty(name) ? path : name;
    }

    private Group Find(string id)
    {
        Group group = document.groups.Find(value => value.id == id);
        if (group == null) throw new MomoError("找不到這個分類框或便籤。");
        return group;
    }

    private void AssertWritable()
    {
        if (!canSave) throw new MomoError(notice);
    }

    internal object Create(string title, string kind)
    {
        AssertWritable();
        if (kind != "files" && kind != "note") throw new MomoError("無法辨識這種桌面工具。");
        string name = (title ?? "").Trim();
        if (name.Length == 0 || name.Length > 80) throw new MomoError("名稱請填寫 1 到 80 個字。");
        if (kind == "files")
        {
            document.enabled = true;
            Commit();
            nativeSession.Create(name);
            changed();
            return Snapshot();
        }
        if (document.groups.Count >= 32) throw new MomoError("最多可以建立 32 個便籤或舊檔案清單。");
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        var group = new Group {
            id = Guid.NewGuid().ToString("N"), kind = kind, title = name,
            color = kind == "note" ? "#69521a" : "#23416a",
            x = area.Left + 28 + (document.groups.Count % 6) * 34,
            y = area.Top + 28 + (document.groups.Count % 6) * 34
        };
        Clamp(group);
        document.groups.Add(group);
        document.enabled = true;
        Commit();
        return Snapshot();
    }

    internal object Update(string id, string title, string color, double opacity, string text)
    {
        AssertWritable();
        if (IsNative(id))
        {
            if (title != null && (String.IsNullOrWhiteSpace(title) || title.Trim().Length > 80))
                throw new MomoError("名稱請填寫 1 到 80 個字。");
            if (color != null && !ValidColor(color)) throw new MomoError("請選擇有效的顏色。");
            if (!Double.IsNaN(opacity) && (opacity < .1 || opacity > 1))
                throw new MomoError("分類框背景不透明度須介於 10% 到 100%。");
            if (text != null) throw new MomoError("便籤文字只適用於便籤。");
            if (title == null && color == null && Double.IsNaN(opacity)) throw new MomoError("請提供名稱、顏色或背景不透明度。");
            if (title != null) nativeSession.Rename(id, title.Trim());
            if (color != null) nativeSession.SetColor(id, color.ToLowerInvariant());
            if (!Double.IsNaN(opacity)) nativeSession.SetOpacity(id, opacity);
            changed();
            return Snapshot();
        }
        Group group = Find(id);
        if (title != null && (String.IsNullOrWhiteSpace(title) || title.Trim().Length > 80))
            throw new MomoError("名稱請填寫 1 到 80 個字。");
        if (color != null && !ValidColor(color)) throw new MomoError("請選擇有效的顏色。");
        if (!Double.IsNaN(opacity) && (opacity < (group.kind == "note" ? .1 : .5) || opacity > 1))
            throw new MomoError(group.kind == "note" ? "便籤背景不透明度須介於 10% 到 100%。" : "不透明度須介於 50% 到 100%。");
        if (text != null && (group.kind != "note" || text.Length > 100000))
            throw new MomoError("便籤文字最多可填寫 100,000 個字。");
        if (title != null) group.title = title.Trim();
        if (color != null) group.color = color.ToLowerInvariant();
        if (!Double.IsNaN(opacity)) group.opacity = opacity;
        if (text != null) group.text = text;
        Commit();
        return Snapshot();
    }

    internal object Collapse(string id)
    {
        AssertWritable();
        if (IsNative(id)) throw new MomoError("原生桌面框目前尚未支援收合。");
        Group group = Find(id);
        group.collapsed = !group.collapsed;
        Commit();
        return Snapshot();
    }

    internal object Pin(string id, bool pinned)
    {
        AssertWritable();
        if (IsNative(id)) throw new MomoError("大頭針置頂只適用於便籤。");
        Group group = Find(id);
        if (group.kind != "note") throw new MomoError("大頭針置頂只適用於便籤。");
        group.pinned = pinned;
        Commit();
        return Snapshot();
    }

    internal object Show(bool enabled)
    {
        AssertWritable();
        document.enabled = enabled;
        Commit();
        return Snapshot();
    }

    internal object Remove(string id)
    {
        AssertWritable();
        if (IsNative(id))
        {
            nativeSession.Remove(id);
            changed();
            return Snapshot();
        }
        document.groups.Remove(Find(id));
        Commit();
        return Snapshot();
    }

    internal object AddPaths(string id, IEnumerable<string> paths)
    {
        AssertWritable();
        Group group = Find(id);
        if (group.kind != "files") throw new MomoError("請將檔案加入分類框。");
        var existing = new HashSet<string>(group.paths, StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths ?? Enumerable.Empty<string>())
        {
            if (group.paths.Count >= 2000) break;
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ||
                !(File.Exists(path) || Directory.Exists(path))) continue;
            string normalized = Path.GetFullPath(path);
            if (existing.Add(normalized)) group.paths.Add(normalized);
        }
        Commit();
        return Snapshot();
    }

    internal object Unlink(string id, string path)
    {
        AssertWritable();
        Find(id).paths.RemoveAll(value => String.Equals(value, path, StringComparison.OrdinalIgnoreCase));
        Commit();
        return Snapshot();
    }

    internal object Open(string id, string path)
    {
        Group group = Find(id);
        string selected = group.paths.Find(value => String.Equals(value, path, StringComparison.OrdinalIgnoreCase));
        if (selected == null || !(File.Exists(selected) || Directory.Exists(selected)))
            throw new MomoError("找不到這個檔案，可能已移動或刪除。");
        using (Process.Start(new ProcessStartInfo(selected) { UseShellExecute = true })) { }
        return Snapshot();
    }

    internal object Arrange()
    {
        AssertWritable();
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        int x = area.Left + 20, y = area.Top + 20, rowHeight = 0;
        foreach (var group in document.groups)
        {
            Clamp(group);
            int height = group.collapsed ? DesktopGroupWindow.HeaderHeight : group.height;
            if (x + group.width > area.Right - 20 && x > area.Left + 20)
            {
                x = area.Left + 20;
                y += rowHeight + 16;
                rowHeight = 0;
            }
            if (y + height > area.Bottom) y = area.Top + 20;
            group.x = x; group.y = y;
            x += group.width + 16;
            rowHeight = Math.Max(rowHeight, height);
            Clamp(group);
        }
        Commit();
        return Snapshot();
    }

    internal object Auto()
    {
        AssertWritable();
        document.enabled = true;
        Commit();
        nativeSession.Auto();
        changed();
        return Snapshot();
    }

    internal object SetLayoutLocked(bool locked)
    {
        AssertWritable();
        if (!document.enabled) throw new MomoError("請先啟用桌面分類，再鎖定框架。");
        nativeSession.SetLayoutLocked(locked);
        changed();
        return Snapshot();
    }

    private static bool IsNative(string id) { return id != null && id.StartsWith("native:", StringComparison.Ordinal); }

    private static string Category(string path)
    {
        if (Directory.Exists(path)) return "資料夾";
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (new[] { ".lnk", ".url", ".exe", ".appref-ms" }.Contains(extension)) return "常用程式";
        if (new[] { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".bmp", ".tif", ".tiff", ".psd", ".ai", ".svg" }.Contains(extension)) return "圖片素材";
        if (new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv", ".json" }.Contains(extension)) return "文件";
        return "其他檔案";
    }

    private static bool ValidColor(string value)
    {
        return value != null && value.Length == 7 && value[0] == '#' &&
            value.Skip(1).All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
    }

    private static void Clamp(Group group)
    {
        var candidate = new Rectangle(group.x, group.y, group.width, group.height);
        Rectangle area = Screen.FromRectangle(candidate).WorkingArea;
        group.width = Math.Max(200, Math.Min(group.width, Math.Max(200, area.Width)));
        group.height = Math.Max(120, Math.Min(group.height, Math.Max(120, area.Height)));
        group.x = Math.Max(area.Left, Math.Min(group.x, area.Right - group.width));
        group.y = Math.Max(area.Top, Math.Min(group.y, area.Bottom - (group.collapsed ? DesktopGroupWindow.HeaderHeight : group.height)));
    }

    private void Commit()
    {
        dirty = true;
        SavePending(true);
        Synchronize();
        changed();
    }

    private void DeferredChange()
    {
        dirty = true;
        persistence.Stop();
        persistence.Start();
        changed();
    }

    private void SavePending(bool required = false)
    {
        if (!dirty || !canSave) return;
        string temp = null;
        try
        {
            Directory.CreateDirectory(directory);
            temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temp, serializer.Serialize(document), new System.Text.UTF8Encoding(false));
            if (File.Exists(filename)) File.Replace(temp, filename, null);
            else File.Move(temp, filename);
            dirty = false;
        }
        catch (IOException)
        {
            notice = "無法儲存桌面分類，請檢查資料夾和可用空間。";
            if (required) throw new MomoError(notice);
        }
        catch (UnauthorizedAccessException)
        {
            notice = "沒有儲存桌面分類的權限。";
            if (required) throw new MomoError(notice);
        }
        finally { if (temp != null && File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private void Synchronize()
    {
        if (!active || disposed) return;
        if (!document.enabled)
        {
            nativeSession.Stop();
            nativeStartNotice = "";
            CloseWindows();
            UpdateTray();
            return;
        }
        try { nativeSession.Start(); nativeStartNotice = ""; }
        catch (Exception error) { nativeStartNotice = "原生桌面核心未能啟用：" + error.Message; }
        IntPtr current = DesktopHost.Find();
        if (current != desktop || !DesktopHost.Valid(desktop))
        {
            CloseWindows();
            desktop = current;
        }
        if (desktop == IntPtr.Zero)
        {
            notice = "正在等候 Windows 桌面就緒，分類框會自動恢復。";
            UpdateTray();
            return;
        }
        if (notice == "正在等候 Windows 桌面就緒，分類框會自動恢復。") notice = "";
        var ids = new HashSet<string>(document.groups.Select(group => group.id));
        foreach (string id in windows.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            windows[id].Dispose(); windows.Remove(id);
        }
        foreach (Group group in document.groups)
        {
            IDesktopOrganizerWindow window;
            if (!windows.TryGetValue(group.id, out window) || window.IsDisposed)
            {
                Clamp(group);
                if (group.kind == "note")
                    window = new NoteSurface(group, desktop,
                        delegate { DeferredChange(); }, delegate { Clamp(group); },
                        delegate { Safe(delegate { Pin(group.id, !group.pinned); }); },
                        delegate { Safe(delegate { Collapse(group.id); }); },
                        delegate {
                            if (group.text.Length > 0 && MessageBox.Show(owner, "要移除這張便籤和文字嗎？", "移除便籤",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                            Safe(delegate { Remove(group.id); });
                        }, delegate { OpenOwner(); });
                else window = new DesktopGroupWindow(this, group, desktop);
                windows[group.id] = window;
                window.Show();
            }
            window.Apply();
        }
        UpdateTray();
    }

    private void RecoverDesktop()
    {
        if (!active || !document.enabled) return;
        try
        {
            bool lost = !DesktopHost.Valid(desktop) || windows.Values.Any(window => window.IsDisposed || !window.Attached);
            var native = nativeSession.Snapshot();
            // Older modules can issue a final stop after the replacement was
            // activated. The saved enabled state is the resume intent, even
            // if this controller first encountered an older pending lease.
            // Pending or failed recovery is never reattached.
            bool resume = !native.Running && !native.Pending && native.State == "stopped";
            if (lost || resume) Synchronize();
            foreach (var window in windows.Values) window.EnsureReachable();
        }
        catch (InvalidOperationException) { }
    }

    private void CloseWindows()
    {
        foreach (var window in windows.Values) window.Dispose();
        windows.Clear();
    }

    private void UpdateTray()
    {
        if (tray == null)
        {
            trayIcon = (Icon)(owner.Icon ?? SystemIcons.Application).Clone();
            tray = new NotifyIcon { Icon = trayIcon, Text = "美工必備小工具", Visible = true };
            tray.DoubleClick += delegate { OpenOwner(); };
            var menu = new ContextMenuStrip();
            menu.Items.Add("開啟小工具", null, delegate { OpenOwner(); });
            menu.Items.Add("顯示／隱藏分類框", null, delegate { Safe(delegate { Show(!document.enabled); }); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("結束小工具", null, delegate { ExitOwner(); });
            tray.ContextMenuStrip = menu;
        }
        ReportTray(true);
    }

    private void OwnerClosing(object sender, FormClosingEventArgs args)
    {
        if (!active || disposed || closing || UpdateHandoff() || args.CloseReason != CloseReason.UserClosing) return;
        args.Cancel = true;
        HideOwner();
    }

    private void OpenOwner()
    {
        owner.Show();
        if (owner.WindowState == FormWindowState.Minimized) owner.WindowState = FormWindowState.Normal;
        owner.Activate();
        ReportTray(true);
    }

    private void HideOwner(){owner.Hide();ReportTray(true);}
    internal void ExitOwner(){closing=true;try{owner.Close();}finally{if(!owner.IsDisposed)closing=false;ReportTray(true);}}
    private bool UpdateHandoff(){
        try{var field=owner.GetType().GetField("updateHandoff",BindingFlags.Instance|BindingFlags.NonPublic);return field!=null && field.FieldType==typeof(bool) && (bool)field.GetValue(owner);}catch{return false;}
    }
    private void OwnerVisibilityChanged(object sender,EventArgs args){ReportTray(true);}
    private void OwnerHandleCreated(object sender,EventArgs args){AttachCloseHook();ReportTray(true);}
    private void OwnerHandleDestroyed(object sender,EventArgs args){if(closeHook!=null){closeHook.ReleaseHandle();closeHook=null;}}
    private void AttachCloseHook(){
        if(!owner.IsHandleCreated || closeHook!=null)return;
        closeHook=new CloseCommandHook(this);closeHook.AssignHandle(owner.Handle);
    }
    private sealed class CloseCommandHook:NativeWindow{
        private readonly DesktopOrganizer manager;
        internal CloseCommandHook(DesktopOrganizer manager){this.manager=manager;}
        protected override void WndProc(ref Message message){
            if(message.Msg==0x112 && ((long)message.WParam&0xfff0)==0xf060 && manager.active && !manager.disposed && !manager.closing && !manager.UpdateHandoff()){
                manager.HideOwner();message.Result=IntPtr.Zero;return;
            }
            base.WndProc(ref message);
        }
    }
    internal object TrayState(bool configured){return new {trayReady=active && tray!=null && tray.Visible,ownerHwnd=owner.IsHandleCreated ? owner.Handle.ToInt64() : 0,hidden=!owner.Visible,lstConfigured=configured};}
    internal void SetLstConfigured(bool value){lstConfigured=value;ReportTray(true);}
    private void ReportTray(bool force=false){
        if(!force && DateTime.UtcNow<trayReported.AddSeconds(30))return;
        trayReported=DateTime.UtcNow;
        try{
            string folder=Path.Combine(profile,"HotReload");Directory.CreateDirectory(folder);
            if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)return;
            int pid=Process.GetCurrentProcess().Id;
            string path=Path.Combine(folder,"tray-"+pid+".json"),temporary=path+".tmp";
            if(File.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return;
            var noteIds=new HashSet<string>(document.groups.Where(g=>g.kind=="note").Select(g=>g.id));
            int noteWindows=windows.Count(pair=>noteIds.Contains(pair.Key));
            int attachedNotes=windows.Count(pair=>noteIds.Contains(pair.Key) && pair.Value.Attached);
            int pinnedNotes=document.groups.Count(g=>g.kind=="note" && g.pinned && windows.ContainsKey(g.id) && windows[g.id].Attached);
            string report=serializer.Serialize(new {schema=1,pid,version=Assembly.GetExecutingAssembly().GetName().Version.ToString(),updatedUtc=DateTime.UtcNow.ToString("o"),trayReady=active && tray!=null && tray.Visible,ownerHwnd=owner.IsHandleCreated ? owner.Handle.ToInt64() : 0,hidden=!owner.Visible,lstConfigured,noteWindows,attachedNotes,pinnedNotes});
            File.WriteAllText(temporary,report,new UTF8Encoding(false));
            if(File.Exists(path))File.Replace(temporary,path,null);else File.Move(temporary,path);
        }catch{ }
    }

    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception error)
        {
            string message = error is MomoError ? error.Message : "無法完成這個桌面分類操作。";
            MessageBox.Show(owner, message, "桌面分類", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private sealed class DesktopGroupWindow : Form, IDesktopOrganizerWindow
    {
        internal const int HeaderHeight = 36;
        private readonly DesktopOrganizer organizer;
        private readonly Group group;
        private readonly IntPtr desktop;
        private readonly Panel header = new Panel { Dock = DockStyle.Top, Height = HeaderHeight };
        private readonly TextBox note;
        private readonly FileSurface files;
        private Point origin;
        private Rectangle starting;
        private bool moving, resizing, applying;
        private readonly Font headingFont = new Font("Microsoft JhengHei UI", 10, FontStyle.Bold);

        internal DesktopGroupWindow(DesktopOrganizer organizer, Group group, IntPtr desktop)
        {
            this.organizer = organizer; this.group = group; this.desktop = desktop;
            TopLevel = false;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.None;
            Padding = new Padding(1, 0, 1, 12);
            DoubleBuffered = true;
            AllowDrop = true;
            header.Paint += PaintHeader;
            header.MouseDown += HeaderDown;
            header.MouseMove += HeaderMove;
            header.MouseUp += HeaderUp;
            header.MouseDoubleClick += delegate(object sender, MouseEventArgs args) { if (args.X < Width - 36) organizer.Safe(delegate { organizer.Collapse(group.id); }); };
            if (group.kind == "note")
            {
                note = new TextBox { Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true,
                    AcceptsTab = true, BorderStyle = BorderStyle.None, Font = new Font("Microsoft JhengHei UI", 11),
                    MaxLength = 100000, ScrollBars = ScrollBars.Vertical, Text = group.text };
                note.TextChanged += delegate { if (!applying) { group.text = note.Text; organizer.DeferredChange(); } };
                Controls.Add(note);
            }
            else
            {
                files = new FileSurface(organizer, group) { Dock = DockStyle.Fill };
                Controls.Add(files);
            }
            Controls.Add(header);
            DragEnter += DropEnter; DragDrop += DropFiles;
            if (files != null) { files.DragEnter += DropEnter; files.DragDrop += DropFiles; files.AllowDrop = true; }
            header.AllowDrop = true; header.DragEnter += DropEnter; header.DragDrop += DropFiles;
            ContextMenuStrip = new ContextMenuStrip();
            ContextMenuStrip.Items.Add("開啟小工具", null, delegate { organizer.OpenOwner(); });
            ContextMenuStrip.Items.Add("收合／展開", null, delegate { organizer.Safe(delegate { organizer.Collapse(group.id); }); });
            ContextMenuStrip.Items.Add(group.kind == "note" ? "移除便籤" : "移除分類框", null, delegate {
                if (group.kind == "note" && group.text.Length > 0 &&
                    MessageBox.Show(this, "要移除這張便籤和文字嗎？", "移除便籤", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                organizer.Safe(delegate { organizer.Remove(group.id); });
            });
            Apply();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.Parent = desktop;
                parameters.Style = (parameters.Style & unchecked((int)~0x80000000)) | 0x40000000;
                parameters.ExStyle |= 0x00000080 | 0x00080000;
                return parameters;
            }
        }

        public bool Attached { get { return IsHandleCreated && DesktopHost.Parent(Handle) == desktop && DesktopHost.Valid(desktop); } }

        protected override void OnHandleCreated(EventArgs args)
        {
            base.OnHandleCreated(args);
            DesktopHost.SetParent(Handle, desktop);
            if (DesktopHost.Parent(Handle) != desktop) throw new MomoError("無法將分類框放到 Windows 桌面。");
        }

        public void Apply()
        {
            if (IsDisposed) return;
            applying = true;
            try
            {
                Color color = ColorTranslator.FromHtml(group.color);
                BackColor = color;
                header.BackColor = ControlPaint.Dark(color, .14f);
                if (note != null)
                {
                    note.BackColor = color;
                    note.ForeColor = Contrast(color);
                    if (note.Text != group.text)
                    {
                        int start = note.SelectionStart;
                        note.Text = group.text;
                        note.SelectionStart = Math.Min(start, note.TextLength);
                    }
                    note.Visible = !group.collapsed;
                }
                if (files != null) { files.BackColor = color; files.ForeColor = Contrast(color); files.Visible = !group.collapsed; files.RefreshItems(); }
                var local = new Point(group.x, group.y);
                DesktopHost.ScreenToClient(desktop, ref local);
                SetBounds(local.X, local.Y, group.width, group.collapsed ? HeaderHeight : group.height);
                if (IsHandleCreated) DesktopHost.SetLayeredWindowAttributes(Handle, 0, (byte)Math.Round(255 * group.opacity), 2);
                header.Invalidate(); Invalidate();
            }
            finally { applying = false; }
        }

        public void EnsureReachable()
        {
            var before = new Rectangle(group.x, group.y, group.width, group.height);
            Clamp(group);
            if (before != new Rectangle(group.x, group.y, group.width, group.height))
            {
                Apply(); organizer.DeferredChange();
            }
        }

        private static Color Contrast(Color color)
        {
            return color.R * .2126 + color.G * .7152 + color.B * .0722 > 155 ? Color.FromArgb(16, 27, 44) : Color.White;
        }

        private void PaintHeader(object sender, PaintEventArgs args)
        {
            Color text = Contrast(header.BackColor);
            TextRenderer.DrawText(args.Graphics, group.title, headingFont, new Rectangle(10, 0, Width - 48, HeaderHeight),
                text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(args.Graphics, group.collapsed ? "+" : "−", headingFont,
                new Rectangle(Width - 34, 0, 28, HeaderHeight), text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            if (group.collapsed) return;
            using (var pen = new Pen(Color.FromArgb(150, Contrast(BackColor))))
                for (int i = 0; i < 3; i++)
                    args.Graphics.DrawLine(pen, Width - 5 - i * 4, Height - 3, Width - 3, Height - 5 - i * 4);
        }

        private void HeaderDown(object sender, MouseEventArgs args)
        {
            if (args.Button != MouseButtons.Left) return;
            if (args.X >= Width - 36) { organizer.Safe(delegate { organizer.Collapse(group.id); }); return; }
            moving = true;
            origin = Cursor.Position;
            starting = new Rectangle(group.x, group.y, group.width, group.height);
            header.Capture = true;
        }

        private void HeaderMove(object sender, MouseEventArgs args)
        {
            if (!moving) return;
            Point now = Cursor.Position;
            group.x = starting.X + now.X - origin.X;
            group.y = starting.Y + now.Y - origin.Y;
            Apply();
        }

        private void HeaderUp(object sender, MouseEventArgs args)
        {
            if (!moving) return;
            moving = false; header.Capture = false;
            Clamp(group); Apply(); organizer.DeferredChange();
        }

        protected override void OnMouseDown(MouseEventArgs args)
        {
            base.OnMouseDown(args);
            if (args.Button != MouseButtons.Left || group.collapsed || args.X < Width - 22 || args.Y < Height - 15) return;
            resizing = true;
            origin = Cursor.Position;
            starting = new Rectangle(group.x, group.y, group.width, group.height);
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs args)
        {
            base.OnMouseMove(args);
            if (!resizing) return;
            Point now = Cursor.Position;
            group.width = Math.Max(200, Math.Min(4096, starting.Width + now.X - origin.X));
            group.height = Math.Max(120, Math.Min(4096, starting.Height + now.Y - origin.Y));
            Apply();
        }

        protected override void OnMouseUp(MouseEventArgs args)
        {
            base.OnMouseUp(args);
            if (!resizing) return;
            resizing = false; Capture = false;
            Clamp(group); Apply(); organizer.DeferredChange();
        }

        private void DropEnter(object sender, DragEventArgs args)
        {
            args.Effect = group.kind == "files" && args.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
        }

        private void DropFiles(object sender, DragEventArgs args)
        {
            var paths = args.Data.GetData(DataFormats.FileDrop) as string[];
            if (group.kind == "files" && paths != null) organizer.Safe(delegate { organizer.AddPaths(group.id, paths); });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                headingFont.Dispose();
                if (note != null) note.Font.Dispose();
                if (ContextMenuStrip != null) ContextMenuStrip.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class FileSurface : ScrollableControl
    {
        private const int TileWidth = 86, TileHeight = 84;
        private readonly DesktopOrganizer organizer;
        private readonly Group group;
        private readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private readonly ToolTip tooltip = new ToolTip();
        private string hover;

        internal FileSurface(DesktopOrganizer organizer, Group group)
        {
            this.organizer = organizer; this.group = group;
            DoubleBuffered = true; AutoScroll = true;
            Font = new Font("Microsoft JhengHei UI", 9);
            MouseDoubleClick += delegate(object sender, MouseEventArgs args)
            {
                string path = ItemAt(args.Location);
                if (path != null) organizer.Safe(delegate { organizer.Open(group.id, path); });
            };
            MouseDown += delegate(object sender, MouseEventArgs args)
            {
                if (args.Button != MouseButtons.Right) return;
                string path = ItemAt(args.Location);
                if (path == null) return;
                var menu = new ContextMenuStrip();
                menu.Items.Add("開啟", null, delegate { organizer.Safe(delegate { organizer.Open(group.id, path); }); });
                menu.Items.Add("從分類移除", null, delegate { organizer.Safe(delegate { organizer.Unlink(group.id, path); }); });
                menu.Closed += delegate { menu.Dispose(); };
                menu.Show(this, args.Location);
            };
            MouseMove += delegate(object sender, MouseEventArgs args)
            {
                string path = ItemAt(args.Location);
                if (hover != path) { hover = path; tooltip.SetToolTip(this, path); }
            };
        }

        private int Columns { get { return Math.Max(1, ClientSize.Width / TileWidth); } }
        internal void RefreshItems()
        {
            if (group == null) return;
            int rows = (group.paths.Count + Columns - 1) / Columns;
            var minimum = new Size(0, rows * TileHeight);
            if (AutoScrollMinSize != minimum) AutoScrollMinSize = minimum;
            Invalidate();
        }
        protected override void OnSizeChanged(EventArgs args) { base.OnSizeChanged(args); RefreshItems(); }

        private string ItemAt(Point point)
        {
            int column = point.X / TileWidth, row = (point.Y - AutoScrollPosition.Y) / TileHeight;
            int index = row * Columns + column;
            return column < Columns && index >= 0 && index < group.paths.Count ? group.paths[index] : null;
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            if (group.paths.Count == 0)
            {
                TextRenderer.DrawText(args.Graphics, "把檔案、資料夾或捷徑拖進來", Font, ClientRectangle, ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                return;
            }
            int firstRow = Math.Max(0, -AutoScrollPosition.Y / TileHeight);
            int lastRow = firstRow + ClientSize.Height / TileHeight + 2;
            for (int index = firstRow * Columns; index < Math.Min(group.paths.Count, lastRow * Columns); index++)
            {
                string path = group.paths[index];
                int x = index % Columns * TileWidth, y = index / Columns * TileHeight + AutoScrollPosition.Y;
                Bitmap image = GetIcon(path);
                if (image != null) args.Graphics.DrawImage(image, x + 27, y + 7, 32, 32);
                TextRenderer.DrawText(args.Graphics, DisplayName(path), Font, new Rectangle(x + 3, y + 43, TileWidth - 6, 35),
                    ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private Bitmap GetIcon(string path)
        {
            string extension = Path.GetExtension(path);
            bool folder = Directory.Exists(path);
            string key = folder ? "#folder" : new[] { ".exe", ".lnk", ".ico" }.Contains(extension.ToLowerInvariant()) ? path : extension;
            Bitmap result;
            if (icons.TryGetValue(key, out result)) return result;
            result = DesktopHost.FileIcon(path, folder);
            if (icons.Count >= 512)
            {
                foreach (var image in icons.Values) image.Dispose();
                icons.Clear();
            }
            icons[key] = result;
            return result;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var icon in icons.Values) icon.Dispose();
                icons.Clear();
                tooltip.Dispose(); Font.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static class DesktopHost
    {
        private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string name, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string title);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
        [DllImport("user32.dll", EntryPoint = "GetParent")] internal static extern IntPtr Parent(IntPtr handle);
        [DllImport("user32.dll")] internal static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll")] internal static extern bool ScreenToClient(IntPtr window, ref Point point);
        [DllImport("user32.dll")] internal static extern bool SetLayeredWindowAttributes(IntPtr window, uint color, byte alpha, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileInfo
        {
            public IntPtr icon; public int index; public uint attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string display;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string type;
        }

        internal static bool Valid(IntPtr handle) { return handle != IntPtr.Zero && IsWindow(handle); }

        internal static IntPtr Find()
        {
            IntPtr found = FindWindowEx(FindWindow("Progman", null), IntPtr.Zero, "SHELLDLL_DefView", null);
            if (found != IntPtr.Zero) return found;
            EnumWindows(delegate(IntPtr window, IntPtr parameter) {
                found = FindWindowEx(window, IntPtr.Zero, "SHELLDLL_DefView", null);
                return found == IntPtr.Zero;
            }, IntPtr.Zero);
            return found;
        }

        internal static Bitmap FileIcon(string path, bool folder)
        {
            var info = new ShellFileInfo();
            uint flags = 0x100;
            if (folder || (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                flags |= 0x10;
            SHGetFileInfo(path, folder ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf(info), flags);
            if (info.icon == IntPtr.Zero) return SystemIcons.Application.ToBitmap();
            try { return Icon.FromHandle(info.icon).ToBitmap(); }
            finally { DestroyIcon(info.icon); }
        }
    }
}
