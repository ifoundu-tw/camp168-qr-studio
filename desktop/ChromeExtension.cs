using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

// Chrome remembers the path chosen in "Load unpacked". Keep it independent of
// the development tree, the helper bundle hash and the current Windows profile.
internal sealed class ChromeExtension
{
    private const string Manifest = "manifest.json";
    private const string Pending = ".camp168-manifest.pending";
    private static readonly string[] Files = {
        "background.js","reader.js","ig-reader.js","popup.css","popup.js","popup.html",Manifest
    };
    private readonly Dictionary<string,byte[]> content = new Dictionary<string,byte[]>();
    private readonly Dictionary<string,string> hashes = new Dictionary<string,string>();
    private readonly Version version;
    private readonly string key;

    private ChromeExtension()
    {
        foreach (string name in Files) {
            using (var source = Program.OpenResource("draw."+name))
            using (var expected = Program.OpenResource("draw.hash."+name))
            using (var buffer = new MemoryStream()) {
                if (source==null || expected==null) throw new InvalidDataException();
                source.CopyTo(buffer);
                buffer.Position=0;
                using (var reader = new StreamReader(expected)) hashes[name]=reader.ReadToEnd().Trim();
                if (buffer.Length==0 || DrawConnection.Hash(buffer)!=hashes[name]) throw new InvalidDataException();
                content[name]=buffer.ToArray();
            }
        }
        version=ReadVersion(content[Manifest],out key);
    }

    internal static string Prepare()
    {
        string exe=Program.Host.Location;
        if (String.IsNullOrEmpty(exe) || !Path.IsPathRooted(exe)) throw new IOException();
        string parent=Path.GetDirectoryName(exe);
        string folder=Path.Combine(parent,"Chrome擴充功能");
        var package=new ChromeExtension();
        // Multiple app copies and the outgoing and incoming hot-reload modules
        // can share this directory. Compare versions only after acquiring it.
        using (var mutex=new Mutex(false,@"Local\Camp168QrStudio.ChromeExtension")) {
            try { if (!mutex.WaitOne(5000)) throw new IOException("擴充功能更新中"); }
            catch (AbandonedMutexException) { }
            try {
                if (!Exists(parent,true)) throw new DirectoryNotFoundException();
                if (!Exists(folder,true)) Directory.CreateDirectory(folder);
                package.Install(folder,false);
                package.UpdateLegacy();
                return folder;
            } finally { mutex.ReleaseMutex(); }
        }
    }

    private static bool Exists(string path,bool directory)
    {
        FileAttributes flags;
        try { flags=File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((flags&FileAttributes.ReparsePoint)!=0 || ((flags&FileAttributes.Directory)!=0)!=directory)
            throw new InvalidDataException();
        return true;
    }

    private static Version ReadVersion(byte[] bytes,out string identity)
    {
        try {
            var json=new JavaScriptSerializer { MaxJsonLength=65536, RecursionLimit=16 };
            var fields=json.DeserializeObject(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')) as Dictionary<string,object>;
            object k,v;
            Version parsed;
            if (fields==null || !fields.TryGetValue("key",out k) || String.IsNullOrEmpty(k as string) ||
                !fields.TryGetValue("version",out v) || !Version.TryParse(v as string,out parsed) ||
                parsed.Revision<0) throw new InvalidDataException();
            identity=(string)k;
            return parsed;
        } catch (ArgumentException ex) { throw new InvalidDataException("擴充功能資料無效",ex); }
          catch (InvalidOperationException ex) { throw new InvalidDataException("擴充功能資料無效",ex); }
    }

    private Version InstalledVersion(string file)
    {
        if (!Exists(file,false)) return null;
        if (new FileInfo(file).Length>65536) throw new InvalidDataException();
        string identity;
        var result=ReadVersion(File.ReadAllBytes(file),out identity);
        if (identity!=key) throw new InvalidDataException("此資料夾屬於其他擴充功能");
        return result;
    }

    private bool Verified(string file,string name)
    {
        if (!Exists(file,false)) return false;
        using (var input=File.OpenRead(file))
            return input.Length==content[name].Length && DrawConnection.Hash(input)==hashes[name];
    }

    private static void Move(string from,string to,Stack<Action> undo)
    {
        File.Move(from,to);
        undo.Push(delegate { File.Move(to,from); });
    }

    private void Install(string folder,bool legacy)
    {
        if (!Exists(folder,true)) return;
        string manifest=Path.Combine(folder,Manifest), pending=Path.Combine(folder,Pending);
        var installed=InstalledVersion(manifest);
        var interrupted=InstalledVersion(pending);
        if (installed==null && interrupted==null) {
            if (legacy) return;
            if (Directory.GetFileSystemEntries(folder).Length!=0) throw new InvalidDataException();
        }
        if (interrupted!=null && interrupted>version) throw new InvalidDataException();
        if (installed!=null && installed>version) return;
        bool complete=interrupted==null;
        foreach (var name in Files)
            if (!Verified(Path.Combine(folder,name),name)) complete=false;
        if (complete) return;

        // Stage the full set on the destination volume, including FAT/exFAT USB
        // drives. Move only owned files and keep any unrelated files intact.
        string stage=Path.Combine(folder,".camp168-"+Guid.NewGuid().ToString("N"));
        var undo=new Stack<Action>();
        Directory.CreateDirectory(stage);
        bool clean=true;
        try {
            foreach (string name in Files) {
                string file=Path.Combine(stage,name);
                using (var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                    output.Write(content[name],0,content[name].Length);
                    output.Flush(true);
                }
                if (!Verified(file,name)) throw new InvalidDataException();
            }
            // Pending records a version floor if power is lost during a USB
            // update. Chrome cannot load a partially committed manifest.
            if (interrupted!=null) Move(pending,Path.Combine(stage,"old.pending"),undo);
            Move(Path.Combine(stage,Manifest),pending,undo);
            if (installed!=null) Move(manifest,Path.Combine(stage,"old."+Manifest),undo);
            foreach (string name in Files) {
                if (name==Manifest) continue;
                string target=Path.Combine(folder,name);
                if (Exists(target,false)) Move(target,Path.Combine(stage,"old."+name),undo);
                Move(Path.Combine(stage,name),target,undo);
            }
            File.Move(pending,manifest);
        } catch {
            // Restore the old manifest only after every old file is back.
            clean=false;
            while (undo.Count!=0) undo.Pop()();
            clean=true;
            throw;
        } finally {
            if (clean) {
                foreach (var name in Files) {
                    File.Delete(Path.Combine(stage,name));
                    File.Delete(Path.Combine(stage,"old."+name));
                }
                File.Delete(Path.Combine(stage,"old.pending"));
                Directory.Delete(stage);
            }
        }
    }

    private void UpdateLegacy()
    {
        // Older unpacked installations stay bound to Draw\<bundle>\Chrome.
        // Only existing, same-key packages qualify. A locked legacy folder must
        // never prevent installation on this computer or a portable drive.
        try {
            string root=Path.Combine(Program.AppData,"Draw");
            if (!Exists(Program.AppData,true) || !Exists(root,true)) return;
            foreach (string bundle in Directory.EnumerateDirectories(root)) {
                if (!Regex.IsMatch(Path.GetFileName(bundle),@"\A[0-9A-Fa-f]{64}\z")) continue;
                try {
                    if (Exists(bundle,true)) Install(Path.Combine(bundle,"Chrome"),true);
                } catch (InvalidDataException) { }
                  catch (IOException) { }
                  catch (UnauthorizedAccessException) { }
            }
        } catch (InvalidDataException) { }
          catch (IOException) { }
          catch (UnauthorizedAccessException) { }
    }
}
