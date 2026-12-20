using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;

// Migration runs once, before either the native profile or its managed API is
// opened. It copies the existing encrypted material without decoding any secret.
internal static class StudioLstMigration
{
    internal static void Prepare(string dataRoot)
    {
        string legacy=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "ChatGPT","DC","outputs","雷神塔本機API版");
        Prepare(dataRoot,legacy);
    }

    internal static void Prepare(string dataRoot,string legacy)
    {
        dataRoot=Path.GetFullPath(dataRoot);legacy=Path.GetFullPath(legacy);
        CheckedDirectory(dataRoot);
        string receipt=Path.Combine(dataRoot,"migration.json");
        if(File.Exists(receipt)) {
            CheckedFile(receipt,4096);
            var marker=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(receipt,Encoding.UTF8));
            object schema,complete;
            if(marker==null || !marker.TryGetValue("schema",out schema) || !Object.Equals(schema,1) ||
                !marker.TryGetValue("complete",out complete) || !Object.Equals(complete,true))throw new InvalidDataException("Invalid LST migration receipt.");
            return;
        }
        bool found=Directory.Exists(legacy);
        if(found) {
            CheckAncestors(legacy);
            if(Running(legacy,"啟動程式.exe") || Running(legacy,"lst-desktop.exe"))throw new StudioLstException("legacy-running");
        }
        string staging=Path.Combine(dataRoot,".migration-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var files=new List<string>();var directories=new List<string>();
        try {
            if(found) {
                foreach(string name in new[]{"lst-control-key.dpapi","lst-external-api.dpapi"}) {
                    string source=Path.Combine(legacy,name);
                    if(!File.Exists(source))continue;
                    CheckedFile(source,4096);File.Copy(source,Path.Combine(staging,name));files.Add(name);
                }
                string data=Path.Combine(legacy,"執行資料");
                if(Directory.Exists(data)) {
                    foreach(string name in new[]{"schedule.json","host-diagnostics.json"}) {
                        string source=Path.Combine(data,name);
                        if(!File.Exists(source))continue;
                        CheckedFile(source,65536);
                        Directory.CreateDirectory(Path.Combine(staging,"執行資料"));
                        string relative=Path.Combine("執行資料",name);
                        File.Copy(source,Path.Combine(staging,relative));files.Add(relative);
                    }
                    foreach(string name in new[]{"WebView2-v2-local","lifecycle"}) {
                        string source=Path.Combine(data,name);
                        if(!Directory.Exists(source))continue;
                        string relative=Path.Combine("執行資料",name);
                        long total=0;int count=0;
                        CopyTree(source,Path.Combine(staging,relative),0,ref total,ref count);
                        directories.Add(relative);
                    }
                }
            }
            // Existing data is never replaced. A retried partial migration can
            // finish only if each already committed file is byte-identical.
            foreach(string relative in files) {
                string source=Path.Combine(staging,relative),target=Path.Combine(dataRoot,relative);
                CheckedDirectory(Path.GetDirectoryName(target));
                if(File.Exists(target)){if(!Same(source,target))throw new InvalidDataException("LST migration data differs.");}
                else File.Move(source,target);
            }
            foreach(string relative in directories) {
                string source=Path.Combine(staging,relative),target=Path.Combine(dataRoot,relative);
                CheckedDirectory(Path.GetDirectoryName(target));
                if(Directory.Exists(target))MergeTree(source,target);
                else Directory.Move(source,target);
            }
            string json=new JavaScriptSerializer().Serialize(new {schema=1,complete=true,legacyFound=found,
                completedUtc=DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture)});
            string temporary=Path.Combine(staging,"receipt.json");
            File.WriteAllText(temporary,json,new UTF8Encoding(false));File.Move(temporary,receipt);
        } finally {
            // This is the exact GUID directory created above, under our checked
            // private data root. Never remove or move the legacy installation.
            if(Directory.Exists(staging) && Path.GetDirectoryName(Path.GetFullPath(staging))==dataRoot)Directory.Delete(staging,true);
        }
    }

    private static bool Running(string root,string executable)
    {
        using(var identity=WindowsIdentity.GetCurrent())
        foreach(var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        using(process) {
            try {if(identity.User!=null && LstDesktopStartup.MatchesProcess(process.Id,Path.Combine(root,executable),identity.User))return true;}
            catch(InvalidOperationException) { }
        }
        return false;
    }
    private static void CopyTree(string source,string target,int depth,ref long total,ref int count)
    {
        if(depth>32)throw new InvalidDataException("LST profile depth exceeded.");
        CheckAncestors(source);Directory.CreateDirectory(target);
        foreach(string file in Directory.GetFiles(source)) {
            CheckedFile(file,256L*1024*1024);
            total+=new FileInfo(file).Length;
            if(++count>50000 || total>2L*1024*1024*1024)throw new InvalidDataException("LST profile size exceeded.");
            File.Copy(file,Path.Combine(target,Path.GetFileName(file)));
        }
        foreach(string folder in Directory.GetDirectories(source))CopyTree(folder,Path.Combine(target,Path.GetFileName(folder)),depth+1,ref total,ref count);
    }
    private static void MergeTree(string source,string target)
    {
        CheckedDirectory(target);
        foreach(string file in Directory.GetFiles(source)) {
            string next=Path.Combine(target,Path.GetFileName(file));
            if(File.Exists(next)){if(!Same(file,next))throw new InvalidDataException("LST migration profile differs.");}
            else File.Move(file,next);
        }
        foreach(string folder in Directory.GetDirectories(source))MergeTree(folder,Path.Combine(target,Path.GetFileName(folder)));
    }
    private static bool Same(string first,string second)
    {
        CheckedFile(first,256L*1024*1024);CheckedFile(second,256L*1024*1024);
        if(new FileInfo(first).Length!=new FileInfo(second).Length)return false;
        using(var sha=SHA256.Create())using(var a=File.OpenRead(first))using(var b=File.OpenRead(second))
            return BitConverter.ToString(sha.ComputeHash(a))==BitConverter.ToString(sha.ComputeHash(b));
    }
    internal static void CheckedDirectory(string path){CheckAncestors(path);Directory.CreateDirectory(path);CheckAncestors(path);}
    internal static void CheckedFile(string path,long maximum)
    {
        CheckAncestors(Path.GetDirectoryName(path));var info=new FileInfo(path);
        if(!info.Exists || info.Length<0 || info.Length>maximum || (info.Attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new InvalidDataException("Invalid LST data file.");
    }
    private static void CheckAncestors(string path)
    {
        for(string part=Path.GetFullPath(path);!String.IsNullOrEmpty(part);part=Path.GetDirectoryName(part))
            if((Directory.Exists(part)||File.Exists(part)) && (File.GetAttributes(part)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Linked LST data is not supported.");
    }
}

internal sealed class StudioLstException:Exception
{
    internal readonly string Code;
    internal StudioLstException(string code):base(code){Code=code;}
}
