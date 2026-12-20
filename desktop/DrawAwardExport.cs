using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

// This is a narrow screenshot sink, not a file bridge. Paths come only from
// the folder picker; the child receives an opaque capability and page count.
internal sealed partial class StudioForm
{
    private DrawAwardExportFiles awardExport;
    private bool awardExportRequest;
    private string awardExportLock;
    private int awardExportSurface;
    private string endedAwardExport;
    private System.Windows.Forms.Timer awardExportSweep;

    private void CloseAwardExport()
    {
        if (awardExportSweep!=null) { awardExportSweep.Stop(); awardExportSweep.Dispose(); awardExportSweep=null; }
        if (awardExport != null) { endedAwardExport=awardExport.Id; awardExport.Dispose(); awardExport = null; }
        awardExportLock=null;
    }

    private async Task<object> HandleAwardExport(string path, Dictionary<string,object> body)
    {
        if (awardExportRequest) throw new MomoError("圖片正在匯出，請稍候。");
        awardExportRequest = true;
        try
        {
            if (path == "/award/begin")
            {
                object exportLock;
                if (!body.TryGetValue("lock",out exportLock) || !(exportLock is string) ||
                    !System.Text.RegularExpressions.Regex.IsMatch((string)exportLock,@"\A[a-f0-9-]{36}\z"))
                    throw new MomoError("無法核對匯出畫面，請稍候重試。");
                string lockValue=(string)exportLock;
                if (awardExport != null && !awardExport.Expired) throw new MomoError("上一批圖片仍在匯出。");
                CloseAwardExport();
                awardExportLock=lockValue;awardExportSurface=surfaceGeneration;
                // Validate the live surface before displaying a native picker.
                await AwardFrameGeometry(null);
                object planned;
                var list = body.TryGetValue("pages",out planned) && !(planned is string) ? planned as IEnumerable : null;
                var names = list==null ? null : list.Cast<object>().ToArray();
                if (names == null || names.Length == 0 || names.Length > 60 ||
                    names.Any(item => !(item is string) || ((string)item).Length > 100 || String.IsNullOrWhiteSpace((string)item)))
                    throw new MomoError("匯出頁數或名稱不正確。");
                string folder = null;
#if QA
                folder = Environment.GetEnvironmentVariable("CAMP168_QA_AWARD_EXPORT");
#endif
                if (String.IsNullOrEmpty(folder))
                {
                    using (var dialog = new FolderBrowserDialog { Description="選擇中獎圖片的儲存位置", ShowNewFolderButton=true })
                    {
                        if (dialog.ShowDialog(this) != DialogResult.OK) return new {cancelled=true};
                        folder = dialog.SelectedPath;
                    }
                }
                if (IsDisposed || !serving) throw new MomoError("畫面已更新，請重新匯出。");
                await AwardFrameGeometry(null);
                awardExport = new DrawAwardExportFiles(folder,names.Cast<string>().ToArray());
                awardExportSweep=new System.Windows.Forms.Timer {Interval=30000};
                awardExportSweep.Tick+=delegate { if(!awardExportRequest && awardExport!=null && awardExport.Expired)CloseAwardExport(); };
                awardExportSweep.Start();
                return new {session=awardExport.Id,count=awardExport.Count};
            }
            object id;
            object wantsCommit;
            if (path=="/award/finish" && body.TryGetValue("session",out id) && Object.Equals(id,endedAwardExport) &&
                body.TryGetValue("commit",out wantsCommit) && Object.Equals(wantsCommit,false)) return new {ok=true,count=0};
            if (awardExport == null || !body.TryGetValue("session",out id) || !Object.Equals(id,awardExport.Id))
                throw new MomoError("匯出工作已結束，請重新匯出。");
            if (path == "/award/finish")
            {
                object commit;
                bool saved = body.TryGetValue("commit",out commit) && Object.Equals(commit,true);
                if (saved) { await AwardFrameGeometry(null); awardExport.Commit(); }
                int count = awardExport.Written;
                string folderName = awardExport.FolderName;
                CloseAwardExport();
                return new {ok=true,count,folderName};
            }
            if (path != "/award/capture" || awardExport.Expired) throw new MomoError("匯出工作已逾時，請重新匯出。");
            object indexValue, rectValue;
            if (!body.TryGetValue("index",out indexValue) || !(indexValue is int) ||
                (int)indexValue != awardExport.Written || !body.TryGetValue("rect",out rectValue))
                throw new MomoError("匯出順序不正確，請重新匯出。");
            var rect = rectValue as Dictionary<string,object>;
            string before = await AwardFrameGeometry(rect);
            var geometry = json.Deserialize<Dictionary<string,object>>(before);
            using (var stream = new MemoryStream())
            {
                await view.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,stream);
                if (IsDisposed || before != await AwardFrameGeometry(rect))
                    throw new MomoError("匯出時視窗大小或顯示內容改變，請重新匯出。");
                stream.Position=0;
                using (var image = new Bitmap(stream))
                {
                    double sx=image.Width/AwardNumber(geometry,"viewportWidth"),sy=image.Height/AwardNumber(geometry,"viewportHeight");
                    if (Math.Abs(sx-sy)>.03 || sx<.25 || sx>8) throw new MomoError("無法核對圖片尺寸，請重新匯出。");
                    int left=(int)Math.Ceiling(AwardNumber(geometry,"left")*sx),top=(int)Math.Ceiling(AwardNumber(geometry,"top")*sy);
                    int right=(int)Math.Floor(AwardNumber(geometry,"right")*sx),bottom=(int)Math.Floor(AwardNumber(geometry,"bottom")*sy);
                    if (left<0 || top<0 || right>image.Width || bottom>image.Height || right-left<100 || bottom-top<100)
                        throw new MomoError("請讓完整中獎圖片顯示在視窗內後重試。");
                    using (var cropped=image.Clone(Rectangle.FromLTRB(left,top,right,bottom),PixelFormat.Format32bppArgb))
                        awardExport.Write(cropped);
                }
            }
            return new {ok=true,count=awardExport.Written};
        }
        catch
        {
            object failedSession;
            // A failed operation with the current capability invalidates its
            // entire batch; a stale or forged capability cannot cancel it.
            if (path!="/award/begin" && awardExport!=null && body.TryGetValue("session",out failedSession) && Object.Equals(failedSession,awardExport.Id))
                CloseAwardExport();
            throw;
        }
        finally { awardExportRequest=false; }
    }

    private static double AwardNumber(Dictionary<string,object> value,string key)
    {
        object number;
        if (value==null || !value.TryGetValue(key,out number) || !(number is int || number is long || number is decimal || number is double))
            throw new MomoError("圖片尺寸不正確。");
        double result=Convert.ToDouble(number,CultureInfo.InvariantCulture);
        if (Double.IsNaN(result) || Double.IsInfinity(result) || Math.Abs(result)>20000) throw new MomoError("圖片尺寸不正確。");
        return result;
    }

    private async Task<string> AwardFrameGeometry(Dictionary<string,object> rect)
    {
        if (IsDisposed || !serving || surfaceGeneration!=awardExportSurface || view==null || view.IsDisposed || view.CoreWebView2==null ||
            !Visible || (FindForm()!=null && FindForm().WindowState==FormWindowState.Minimized))
            throw new MomoError("請讓中獎頁面顯示在視窗內後重試。");
        if (rect!=null)
        {
            foreach (string key in new[] {"left","top","right","bottom","width","height","viewportWidth","viewportHeight"}) AwardNumber(rect,key);
        }
        // The parent owns the iframe rectangle. Never accept desktop or outer-
        // window coordinates from a cross-origin child.
        string script=@"(() => {
          if(location.origin!=='https://camp168-qr.local')return null;
          const f=document.querySelector('#drawTool iframe'),p=document.querySelector('#drawTool');
          if(!f||!p||p.hidden||f.hidden||new URL(f.src).origin!=='https://draw.camp168-qr.local'||new URL(f.src).pathname!=='/')return null;
          if(f.dataset.awardExportLock!==LOCK)return null;
          const b=f.getBoundingClientRect(),r=RECT;
          if(b.width<200||b.height<200||Math.abs(b.width-f.offsetWidth)>.5||Math.abs(b.height-f.offsetHeight)>.5)return null;
          if(!r)return {visible:true};
          if(Math.abs(r.viewportWidth-f.clientWidth)>1||Math.abs(r.viewportHeight-f.clientHeight)>1||r.width<100||r.height<100||
             Math.abs(r.right-r.left-r.width)>.5||Math.abs(r.bottom-r.top-r.height)>.5||r.left<0||r.top<0||r.right>f.clientWidth||r.bottom>f.clientHeight)return null;
          const left=b.left+f.clientLeft+r.left,top=b.top+f.clientTop+r.top,right=b.left+f.clientLeft+r.right,bottom=b.top+f.clientTop+r.bottom;
          if(left<0||top<0||right>innerWidth||bottom>innerHeight)return null;
          for(const [x,y] of [[left+2,top+2],[right-2,top+2],[left+2,bottom-2],[right-2,bottom-2],[(left+right)/2,(top+bottom)/2]])if(document.elementFromPoint(x,y)!==f)return null;
          return {left,top,right,bottom,viewportWidth:innerWidth,viewportHeight:innerHeight};
        })()".Replace("RECT",rect==null ? "null" : json.Serialize(rect)).Replace("LOCK",json.Serialize(awardExportLock));
        string result=await view.CoreWebView2.ExecuteScriptAsync(script);
        if (result=="null" || String.IsNullOrEmpty(result)) throw new MomoError("請完整顯示中獎頁面，關閉遮擋視窗後重試。");
        return result;
    }
}

internal sealed class DrawAwardExportFiles : IDisposable
{
    internal readonly string Id=Guid.NewGuid().ToString("N");
    private readonly string folder,finalFolder;
    private readonly string[] names;
    private readonly List<string> files=new List<string>();
    private DateTime touched=DateTime.UtcNow;
    private bool committed,disposed;
    internal int Count {get{return names.Length;}}
    internal int Written {get{return files.Count;}}
    internal bool Expired {get{return DateTime.UtcNow-touched>TimeSpan.FromMinutes(10);}}
    internal string FolderName {get{return Path.GetFileName(finalFolder);}}
    internal DrawAwardExportFiles(string parent,string[] pageNames)
    {
        if (!Path.IsPathRooted(parent) || !Directory.Exists(parent) || pageNames.Length<1 || pageNames.Length>60) throw new IOException();
        names=pageNames.Select((name,index)=>(index+1).ToString("D2",CultureInfo.InvariantCulture)+"-"+SafeName(name)+".png").ToArray();
        finalFolder=Path.Combine(Path.GetFullPath(parent),"中獎名單-"+DateTime.Now.ToString("yyyyMMdd-HHmmss",CultureInfo.InvariantCulture)+"-"+Id.Substring(0,8));
        folder=Path.Combine(Path.GetFullPath(parent),".camp168-award-"+Id+".tmp");
        if (File.Exists(folder)||Directory.Exists(folder)||File.Exists(finalFolder)||Directory.Exists(finalFolder)) throw new IOException();
        Directory.CreateDirectory(folder);
    }
    internal static string SafeName(string value)
    {
        var invalid=Path.GetInvalidFileNameChars();
        string result=new string((value??"").Where(c=>!Char.IsControl(c)&&!invalid.Contains(c)).Take(80).ToArray()).Trim().TrimEnd('.');
        return String.IsNullOrWhiteSpace(result) ? "中獎名單" : result;
    }
    internal void Write(Bitmap image)
    {
        if(disposed||committed||Expired||files.Count>=names.Length)throw new IOException();
        string target=Path.Combine(folder,names[files.Count]);
        using(var stream=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            // Register our own file before encoding so a failed write is cleaned.
            files.Add(target);
            image.Save(stream,ImageFormat.Png);
            stream.Flush(true);
        }
        touched=DateTime.UtcNow;
    }
    internal void Commit()
    {
        if(disposed||Expired||files.Count!=names.Length)throw new IOException();
        Directory.Move(folder,finalFolder);
        committed=true;
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        if(committed)return;
        // Delete only exact files created by this capability, never recurse or
        // remove anything the user may have added to the output directory.
        foreach(string file in files)try{File.Delete(file);}catch(IOException){}catch(UnauthorizedAccessException){}
        try{Directory.Delete(folder,false);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
