using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Direct same-process adapter. No external launcher, HTTP client, or duplicate
// login/TOTP/API-key store is part of the Tool integration.
internal sealed class LstIntegration:IDisposable
{
    private static readonly Regex Token=new Regex(@"\A[a-zA-Z0-9._-]{1,128}\z");
    private readonly JavaScriptSerializer json=new JavaScriptSerializer {MaxJsonLength=65536};
    private readonly StudioLstService service;
    internal LstIntegration(string profile,Action reload,Action frontend=null){service=new StudioLstService(profile,reload,frontend);}
    internal bool Configured {get{return service.Configured;}}
    internal bool Active {get{return service.Active;}}
    internal void Activate(){service.Activate();}
    internal void Suspend(){service.Suspend();}
    internal void Exit(System.Windows.Forms.CloseReason reason=System.Windows.Forms.CloseReason.UserClosing){service.Exit(reason);}
    internal void RecordTaskbar(){service.RecordTaskbar();}
    internal Task<object> State(){return service.State();}
    internal Task<object> Operate(string operation){return service.Operate(operation);}
    internal Task<object> Settings(){return service.Settings();}
    internal Task<object> Schedule(){return service.Schedule();}
    internal Task<object> SaveLogin(string account,string password,string totp,string device){return service.SaveLogin(account,password,totp,device);}
    internal Task<object> SaveSchedule(string config){return service.SaveSchedule(config);}
    internal Task<object> Api(string action){return service.Api(action);}

    internal object Events()
    {
        var events=new List<Dictionary<string,object>>();
        string directory=Path.Combine(service.DataRoot,"執行資料","lifecycle");
        if(!Directory.Exists(directory))return new {code="events",events,available=false};
        try {
            StudioLstMigration.CheckedDirectory(directory);
            foreach(string file in Directory.GetFiles(directory,"*.jsonl").Where(path=>Regex.IsMatch(Path.GetFileName(path),@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}(?:-[0-9]{3})?\.jsonl\z"))
                .OrderByDescending(path=>Path.GetFileName(path).Substring(0,10),StringComparer.Ordinal)
                .ThenByDescending(path=>Path.GetFileNameWithoutExtension(path).Length>10 ? Int32.Parse(Path.GetFileNameWithoutExtension(path).Substring(11),CultureInfo.InvariantCulture) : 0).Take(4)) {
                StudioLstMigration.CheckedFile(file,1024*1024+4096);
                foreach(string line in ReadEventLines(file).Reverse()) {
                    if(line.Length>16384)continue;
                    Dictionary<string,object> raw;
                    try{raw=json.Deserialize<Dictionary<string,object>>(line);}catch{continue;}
                    var safe=SafeEvent(raw);if(safe.Count>0)events.Add(safe);
                    if(events.Count==80)break;
                }
                if(events.Count==80)break;
            }
            return new {code="events",events,available=true};
        }catch{return new {code="events",events,available=false};}
    }
    internal static Dictionary<string,object> SafeEvent(Dictionary<string,object> raw)
    {
        var safe=new Dictionary<string,object>();if(raw==null)return safe;
        foreach(string field in new[]{"event","phase","state","nativeState","sessionId","build","hostBuild","launchMode","reason","exceptionType","hresult","innerType","innerHresult","socketErrorCode","assemblyName","previousSessionId"}) {
            object value;if(raw.TryGetValue(field,out value)&&value is string&&Token.IsMatch((string)value))safe[field]=value;
        }
        foreach(string field in new[]{"hostPid","nativePid","nativeErrorCode","exitCode","nativeExitCode","previousHostPid","explorerPid"}) {
            object value;long number;if(raw.TryGetValue(field,out value)&&Int64.TryParse(Convert.ToString(value,CultureInfo.InvariantCulture),out number)&&number>=Int32.MinValue&&number<=Int32.MaxValue)safe[field]=number;
        }
        foreach(string field in new[]{"osUptimeMs","previousOsUptimeMs"}) {object value;long number;if(raw.TryGetValue(field,out value)&&Int64.TryParse(Convert.ToString(value,CultureInfo.InvariantCulture),out number)&&number>=0)safe[field]=number;}
        foreach(string field in new[]{"exitObserved","nativeExitObserved","cleanEnd","updateRequested","uptimeResetObserved"}) {object value;if(raw.TryGetValue(field,out value)&&value is bool)safe[field]=value;}
        foreach(string field in new[]{"utc","previousHeartbeatUtc","osBootUtcEstimate","previousOsBootUtcEstimate"}) {
            object value;DateTimeOffset parsed;if(raw.TryGetValue(field,out value)&&value is string&&DateTimeOffset.TryParse((string)value,CultureInfo.InvariantCulture,DateTimeStyles.None,out parsed))safe[field]=parsed.ToUniversalTime().ToString("o");
        }
        return safe;
    }
    private static string[] ReadEventLines(string path)
    {
        using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)) {
            byte[] bytes=new byte[(int)Math.Min(file.Length,1024*1024+4096)];int total=0,count;
            while(total<bytes.Length&&(count=file.Read(bytes,total,bytes.Length-total))>0)total+=count;
            return new UTF8Encoding(false,true).GetString(bytes,0,total).Split('\n');
        }
    }
    internal object OpenLogs()
    {
        string path=Path.Combine(service.DataRoot,"執行資料","lifecycle");
        if(!Directory.Exists(path))return new {code="logs-unavailable"};
        StudioLstMigration.CheckedDirectory(path);
        using(Process.Start(new ProcessStartInfo(path){UseShellExecute=true})){}
        return new {code="opened"};
    }
    public void Dispose(){service.Dispose();}
}
