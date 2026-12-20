using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

internal sealed partial class StudioForm
{
    private DesktopOrganizer desktopOrganizer;
    private bool desktopWasActive;

    private DesktopOrganizer DesktopManager
    {
        get
        {
            if (desktopOrganizer == null)
                desktopOrganizer = new DesktopOrganizer(Parent as Form ?? this,Program.AppData,
                    ()=>ToolProgress("desktopChanged",true));
            return desktopOrganizer;
        }
    }

    private object HandleDesktopMessage(string action,Dictionary<string,object> message,
        CoreWebView2WebMessageReceivedEventArgs args)
    {
        var manager = DesktopManager;
        string group = DesktopText(message,"group");
        switch (action)
        {
            case "desktopState": return manager.Snapshot();
            case "desktopCreate":
                return manager.Create(DesktopText(message,"title"),DesktopText(message,"kind"));
            case "desktopUpdate":
                object opacityValue;
                double opacity = message.TryGetValue("opacity",out opacityValue)
                    ? Convert.ToDouble(opacityValue,CultureInfo.InvariantCulture) : Double.NaN;
                return manager.Update(group,DesktopText(message,"title"),DesktopText(message,"color"),
                    opacity,DesktopText(message,"text"));
            case "desktopCollapse": return manager.Collapse(group);
            case "desktopPin":
                object pinned;
                if (!message.TryGetValue("pinned",out pinned) || !(pinned is bool))
                    throw new MomoError("請選擇是否將這張便籤置頂。");
                return manager.Pin(group,(bool)pinned);
            case "desktopShow":
                object enabled;
                if (!message.TryGetValue("enabled",out enabled) || !(enabled is bool))
                    throw new MomoError("請選擇是否顯示桌面分類。");
                return manager.Show((bool)enabled);
            case "desktopRemove": return manager.Remove(group);
            case "desktopDrop":
                return manager.AddPaths(group,args.AdditionalObjects.OfType<CoreWebView2File>().Select(file=>file.Path));
            case "desktopPick":
                using (var dialog = new OpenFileDialog {
                    Title = "加入分類框", Multiselect = true, CheckFileExists = true, Filter = "所有檔案|*.*"
                })
                    return dialog.ShowDialog(this) == DialogResult.OK
                        ? manager.AddPaths(group,dialog.FileNames) : manager.Snapshot();
            case "desktopFolder":
                using (var dialog = new FolderBrowserDialog {
                    Description = "加入資料夾到分類框", ShowNewFolderButton = false
                })
                    return dialog.ShowDialog(this) == DialogResult.OK
                        ? manager.AddPaths(group,new[] {dialog.SelectedPath}) : manager.Snapshot();
            case "desktopUnlink": return manager.Unlink(group,DesktopText(message,"path"));
            case "desktopOpen": return manager.Open(group,DesktopText(message,"path"));
            case "desktopArrange": return manager.Arrange();
            case "desktopAuto": return manager.Auto();
            case "desktopLock":
                object locked;
                if (!message.TryGetValue("locked",out locked) || !(locked is bool))
                    throw new MomoError("請選擇是否鎖定分類框位置與大小。");
                return manager.SetLayoutLocked((bool)locked);
            default: throw new MomoError("無法辨識這個桌面分類操作。");
        }
    }

    private static string DesktopText(Dictionary<string,object> message,string key)
    {
        object value;
        if (!message.TryGetValue(key,out value)) return null;
        if (!(value is string)) throw new MomoError("桌面分類的設定格式不正確。");
        return (string)value;
    }
}
