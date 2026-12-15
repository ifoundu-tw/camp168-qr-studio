using System;
using System.IO;
using System.Text;

// Draw remains on its own origin, even in whole-studio development mode.
internal static class DrawHotReload
{
    private static readonly string Root = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "開發原始碼", "camp168-qr-studio", "desktop", "draw", "public");
    internal static readonly bool Enabled = StudioHotReload.Enabled;

    private static string Stamp(string asset)
    {
        return File.GetLastWriteTimeUtc(Path.Combine(Root,asset)).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static MemoryStream Text(string value) { return new MemoryStream(Encoding.UTF8.GetBytes(value)); }

    private static string ScriptStamp() { return Stamp("index.html")+"-"+Stamp("app.js")+"-"+Stamp("hot.js")+"-"+Stamp("private.html")+"-"+Stamp("private.js")+"-"+Stamp("private-hot.js"); }
    private static string CssStamp() { return Stamp("draw.css")+"-"+Stamp("private.css"); }
    internal static Stream Revision()
    {
        return Text("{\"script\":\""+ScriptStamp()+"\",\"css\":\""+CssStamp()+"\",\"backend\":\""+StudioHotReload.BackendStamp()+"\"}");
    }

    private static string lastView;
    private static DateTime lastWrite;
    internal static void RecordView(string counts)
    {
        // Only counts on the currently rendered page. A page has up to 20 rows.
        if (String.IsNullOrEmpty(counts) || counts.Length > 11) return;
        string[] fields = counts.Split(',');
        if (fields.Length != 4) return;
        int[] n = new int[4];
        for (int i=0; i<n.Length; ++i)
            if (!Int32.TryParse(fields[i],System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out n[i]) || n[i] < 0 || n[i] > 20) return;
        if (n[1]+n[2]>n[0] || n[3]>n[0] || n[2]>n[3]) return;
        var now = DateTime.UtcNow;
        if (counts==lastView && (now-lastWrite).TotalSeconds < 30) return;
        var dir = Path.Combine(Program.AppData,"DrawDiagnostics");
        string temp = Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
        try {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir,"view.json");
            string json = String.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{{\"schema\":1,\"updatedAt\":\"{0:yyyy-MM-ddTHH:mm:ss.fffZ}\",\"rows\":{1},\"names\":{2},\"linkedNames\":{3},\"links\":{4}}}",
                now,n[0],n[0]-n[1],n[2],n[3]);
            File.WriteAllText(temp,json,new UTF8Encoding(false));
            if (File.Exists(file)) File.Replace(temp,file,null);
            else File.Move(temp,file);
            lastView=counts;
            lastWrite=now;
        } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static readonly object portraitLock = new object();
    private static string lastPortraitView;
    private static DateTime lastPortraitWrite;
    internal static void RecordPortraitView(string counts)
    {
        if (String.IsNullOrEmpty(counts) || counts.Length > 17 ||
            !System.Text.RegularExpressions.Regex.IsMatch(counts,@"\A[0-9]{1,5},[0-9]{1,5},[0-9]{1,5}\z")) return;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        int[] n = Array.ConvertAll(counts.Split(','),field => Int32.Parse(field,culture));
        // One received portrait can be rendered in several places at once.
        if (n[0] > 20000 || n[1] > n[0] || n[2] > 20000) return;
        lock (portraitLock) {
            var now = DateTime.UtcNow;
            if (counts == lastPortraitView && (now-lastPortraitWrite).TotalSeconds < 30) return;
            var dir = Path.Combine(Program.AppData,"DrawDiagnostics");
            var temp = Path.Combine(dir,Guid.NewGuid().ToString("N")+".tmp");
            try {
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir,"portraits.json");
                string json = String.Format(culture,
                    "{{\"schema\":1,\"time\":\"{0:yyyy-MM-ddTHH:mm:ss.fffZ}\",\"participants\":{1},\"received\":{2},\"rendered\":{3}}}",
                    now,n[0],n[1],n[2]);
                File.WriteAllText(temp,json,new UTF8Encoding(false));
                if (File.Exists(file)) File.Replace(temp,file,null);
                else File.Move(temp,file);
                lastPortraitView = counts;
                lastPortraitWrite = now;
            } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static Stream Open(string asset)
    {
        if (!Enabled || (asset!="index.html" && asset!="draw.css" && asset!="app.js" && asset!="hot.js" &&
            asset!="private.html" && asset!="private.css" && asset!="private.js" && asset!="private-hot.js"))
            throw new InvalidOperationException();
        string content = File.ReadAllText(Path.Combine(Root,asset),Encoding.UTF8);
        if (asset=="index.html" || asset=="private.html") {
            var script="<script src=\"/"+(asset=="private.html" ? "private-hot.js" : "hot.js")+"\" defer data-script=\""+ScriptStamp()+"\" data-css=\""+CssStamp()+"\" data-backend=\""+StudioHotReload.BackendStamp()+"\"></script>";
            content=content.Replace("</body>",script+"</body>");
        }
        return Text(content);
    }
}
