using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

// Invoked only by the local setup button. Chrome discards chrome://extensions/
// on the command line. Use its own menu in a fresh, identifiable setup window.
// Never send keystrokes or modify extension settings or developer mode.
internal static class ChromeSetup
{
    private delegate bool WindowVisitor(IntPtr handle,IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor,IntPtr data);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle,StringBuilder value,int limit);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr handle,StringBuilder value,int limit);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle,out int pid);
    private static int opening;

    internal static bool Open(string root)
    {
        if (Interlocked.Exchange(ref opening,1)!=0) return false;
        try {
            foreach (var special in new[]{Environment.SpecialFolder.ProgramFiles,Environment.SpecialFolder.ProgramFilesX86,
                                         Environment.SpecialFolder.LocalApplicationData}) {
                string home=Environment.GetFolderPath(special);
                if (String.IsNullOrEmpty(home)) continue;
                string file=Path.Combine(home,"Google","Chrome","Application","chrome.exe");
                if (!File.Exists(file) || (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0 ||
                    FileVersionInfo.GetVersionInfo(file).ProductName!="Google Chrome") continue;
                string title="留言抽獎安裝 "+Guid.NewGuid().ToString("N").Substring(0,16);
                string folder=Path.Combine(root,"Draw");
                Directory.CreateDirectory(folder);
                string guide=Path.Combine(folder,"extension-setup.html");
                if ((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0 ||
                    (File.Exists(guide) && (File.GetAttributes(guide)&FileAttributes.ReparsePoint)!=0)) return false;
                File.WriteAllText(guide,"<!doctype html><html lang=zh-Hant><meta charset=utf-8>"+
                    "<meta name=viewport content='width=device-width,initial-scale=1'>"+
                    "<meta http-equiv=Content-Security-Policy content=\"default-src 'none';style-src 'unsafe-inline'\">"+
                    "<title>"+title+"</title><style>body{background:#f2f6fa;color:#182c40;font:17px/1.8 system-ui;margin:0;padding:8vh 6vw}"+
                    "main{max-width:38em;margin:auto;background:white;border-radius:18px;padding:2em}h1{font-size:1.45em;margin:0}"+
                    "strong{color:#075b62}li{margin:.6em 0}</style><main><h1>安裝「留言抽獎」擴充功能</h1>"+
                    "<p>若未自動開啟管理頁，請在 Chrome 右上角選擇<strong> ⋮ → 擴充功能 → 管理擴充功能</strong>，"+
                    "也可在網址列輸入 <strong>chrome://extensions/</strong>。</p><ol><li>開啟「開發人員模式」。</li>"+
                    "<li>按「載入未封裝項目」。</li><li>在資料夾欄按右鍵貼上小工具複製的路徑，按「選擇資料夾」。</li></ol>"+
                    "<p>安裝完成後，回到 Facebook 活動貼文，點一次「留言抽獎」。</p></main></html>",new UTF8Encoding(false));
                var start=new ProcessStartInfo(file,"--new-window \""+new Uri(guide).AbsoluteUri+"\"") {UseShellExecute=false};
                using (var browser=Process.Start(start)) { if(browser==null) return false; }
                return Navigate(file,guide,title);
            }
        } catch (Exception) { /* The guide or the local UI still provides manual instructions. */ }
        finally { Interlocked.Exchange(ref opening,0); }
        return false;
    }

    private static IntPtr FindSetup(string file,string title)
    {
        IntPtr found=IntPtr.Zero;
        EnumWindows(delegate(IntPtr hwnd,IntPtr ignored) {
            var text=new StringBuilder(160);
            GetClassName(hwnd,text,text.Capacity);
            if (text.ToString()!="Chrome_WidgetWin_1") return true;
            GetWindowText(hwnd,text,text.Capacity);
            if (!text.ToString().StartsWith(title+" - ",StringComparison.Ordinal)) return true;
            int pid;
            GetWindowThreadProcessId(hwnd,out pid);
            try {
                using(var process=Process.GetProcessById(pid))
                    if (String.Equals(process.MainModule.FileName,file,StringComparison.OrdinalIgnoreCase)) found=hwnd;
            } catch (Exception) { }
            return found==IntPtr.Zero;
        },IntPtr.Zero);
        return found;
    }

    private static PropertyCondition NamedClass(string name)
    {
        return new PropertyCondition(AutomationElement.ClassNameProperty,name);
    }

    private static string Location(AutomationElement window)
    {
        var box=window.FindFirst(TreeScope.Descendants,NamedClass("OmniboxViewViews"));
        object value;
        if (box==null || !box.TryGetCurrentPattern(ValuePattern.Pattern,out value)) return "";
        return ((ValuePattern)value).Current.Value;
    }

    private static bool IsGuide(AutomationElement window,string path)
    {
        // The address box may omit file:/// and show a drive path with
        // escaped spaces but unescaped CJK characters.
        string value=Location(window);
        if (value.StartsWith("file:///",StringComparison.OrdinalIgnoreCase)) value=value.Substring(8);
        return String.Equals(Uri.UnescapeDataString(value).Replace('/','\\'),path,StringComparison.OrdinalIgnoreCase);
    }

    private static bool Activate(AutomationElement item,bool expand)
    {
        if (item==null || !item.Current.IsEnabled) return false;
        object action;
        if (expand && item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern,out action)) {
            ((ExpandCollapsePattern)action).Expand();
            return true;
        }
        if (!item.TryGetCurrentPattern(InvokePattern.Pattern,out action)) return false;
        ((InvokePattern)action).Invoke();
        return true;
    }

    private static bool SelectMenu(AutomationElement window,string guide,bool expand,Stopwatch timer)
    {
        string[] labels=expand ? new[]{"擴充功能","扩展程序","Extensions"} :
                                 new[]{"管理擴充功能","管理扩展程序","Manage extensions"};
        for (int n=0;n<18 && timer.ElapsedMilliseconds<9000;n++) {
            Thread.Sleep(85);
            foreach(AutomationElement item in window.FindAll(TreeScope.Descendants,NamedClass("MenuItemView"))) {
                string name=item.Current.Name.Replace("&","").Trim();
                foreach(string label in labels) {
                    if (!name.Equals(label,StringComparison.OrdinalIgnoreCase) &&
                        !name.StartsWith(label+"(",StringComparison.OrdinalIgnoreCase) &&
                        !name.StartsWith(label+" (",StringComparison.OrdinalIgnoreCase)) continue;
                    return IsGuide(window,guide) && Activate(item,expand);
                }
            }
        }
        return false;
    }

    private static bool IsManager(AutomationElement window)
    {
        return Location(window).TrimEnd('/')=="chrome://extensions";
    }

    private static bool Navigate(string file,string guide,string title)
    {
        var timer=Stopwatch.StartNew();
        AutomationElement window=null;
        while(timer.ElapsedMilliseconds<5500) {
            Thread.Sleep(115);
            IntPtr handle=FindSetup(file,title);
            if(handle==IntPtr.Zero) continue;
            var candidate=AutomationElement.FromHandle(handle);
            if(candidate!=null && IsGuide(candidate,guide)) {window=candidate;break;}
        }
        if(window==null || !Activate(window.FindFirst(TreeScope.Descendants,NamedClass("BrowserAppMenuButton")),true) ||
            !SelectMenu(window,guide,true,timer) || !SelectMenu(window,guide,false,timer)) return false;
        while(timer.ElapsedMilliseconds<10500) {
            Thread.Sleep(120);
            if(!IsManager(window)) continue;
            // Remove only our own newly created guide, never an existing tab.
            try {
                var tabs=window.FindAll(TreeScope.Descendants,NamedClass("Tab"));
                if(tabs.Count>1) foreach(AutomationElement tab in tabs) {
                    string name=tab.Current.Name;
                    if (name!=title && !name.StartsWith(title+" - ",StringComparison.Ordinal)) continue;
                    if (IsManager(window)) Activate(tab.FindFirst(TreeScope.Descendants,NamedClass("TabCloseButton")),false);
                    break;
                }
            } catch (Exception) { }
            return true;
        }
        return false;
    }
}
