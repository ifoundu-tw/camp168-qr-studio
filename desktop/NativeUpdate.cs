using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

// This reader runs in a temporary AppDomain. Only the trusted host is executed.
// Reflection-only loading lets the CLR find the exact embedded resource bounds
// without pinning each full EXE (including Node) for the life of the tool.
public sealed class StudioPackageReader
{
    internal static byte[] Embedded(Assembly assembly,string name,int limit)
    {
        var info=assembly.GetManifestResourceInfo(name);
        if (info==null || (info.ResourceLocation & ResourceLocation.Embedded)==0 ||
            info.FileName!=null || info.ReferencedAssembly!=null) throw new InvalidDataException();
        using (var stream=assembly.GetManifestResourceStream(name))
        using (var reader=new BinaryReader(stream)) {
            if (stream.Length<1 || stream.Length>limit) throw new InvalidDataException();
            byte[] bytes=reader.ReadBytes((int)stream.Length);
            if (bytes.Length!=stream.Length) throw new EndOfStreamException();
            return bytes;
        }
    }

    public StudioPackageReader()
    {
        var domain=AppDomain.CurrentDomain;
        var image=Assembly.ReflectionOnlyLoadFrom((string)domain.GetData("image"));
        var profile=Encoding.ASCII.GetString(Embedded(image,"studio.runtime.profile",512));
        if (!Regex.IsMatch(profile,@"\A[0-9]+(:[A-F0-9]{64}){5}\z")) throw new InvalidDataException();
        var runtime=Embedded(image,"studio.runtime.dll",8*1024*1024);
        int split=profile.LastIndexOf(':');
        using (var sha=SHA256.Create())
            if (BitConverter.ToString(sha.ComputeHash(runtime)).Replace("-","")!=profile.Substring(split+1))
                throw new InvalidDataException();
        var module=Assembly.ReflectionOnlyLoad(runtime);
        if (module.GetName().Name!="Studio.Runtime" || module.GetName().Version!=image.GetName().Version)
            throw new InvalidDataException();
        foreach (string name in new[]{"ui/index.html","ui/app.js","ui/studio-hot.js","draw.index.html",
            "draw.manifest.json","draw.reader.js","draw.ig-reader.js","draw.background.js","draw.popup.js","draw.popup.html","draw.popup.css"})
            if (module.GetManifestResourceInfo(name)==null) throw new InvalidDataException();
        domain.SetData("identity",profile.Substring(0,split));
        domain.SetData("runtime",runtime);
    }
}

internal static class NativeUpdate
{
    private static readonly Assembly Host=typeof(NativeUpdate).Assembly;

    // ReplaceFile opens the replacement for write access. The backup can be
    // the process's mapped executable, which may be renamed but not written.
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool MoveFileEx(string source,string destination,int flags);

    internal static string StagePath(string target)
    {
        return Path.Combine(Path.GetDirectoryName(target),".camp168-update-"+Guid.NewGuid().ToString("N")+".exe");
    }

    private static string Digest(string file)
    {
        using (var stream=File.OpenRead(file))
        using (var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","");
    }

    private static string Retired(string target)
    {
        return Path.Combine(Path.GetDirectoryName(target),".camp168-ota");
    }

    // Windows may keep the first EXE mapped until the user leaves the app.
    // A later successful launch can remove just that verified, older image.
    internal static void CleanRetired(string target)
    {
        string folder=Retired(target);
        try {
            if (!Directory.Exists(folder) || (File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0) return;
            var current=AssemblyName.GetAssemblyName(target).Version;
            foreach (string file in Directory.EnumerateFiles(folder,"*.tmp")) {
                string name=Path.GetFileNameWithoutExtension(file);
                if (!Regex.IsMatch(name,@"\A[A-F0-9]{64}\z") ||
                    (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0 || Digest(file)!=name ||
                    System.Diagnostics.FileVersionInfo.GetVersionInfo(file).ProductName!=Program.UpdateProductName ||
                    AssemblyName.GetAssemblyName(file).Version>=current) continue;
                TryDelete(file);
            }
            Directory.Delete(folder,false);
        } catch (IOException) { }
          catch (UnauthorizedAccessException) { }
          catch (BadImageFormatException) { }
    }

    // null means the approved package needs a different shell, SDK or Node.
    // It may be installed on disk, but must not run in this process.
    internal static byte[] Verify(string target,string payload,UpdateService.Release release)
    {
        if (String.IsNullOrEmpty(target) || !Path.IsPathRooted(target) || !Path.IsPathRooted(payload) ||
            !String.Equals(Path.GetDirectoryName(target),Path.GetDirectoryName(payload),StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(payload)&FileAttributes.ReparsePoint)!=0 ||
            (File.GetAttributes(target)&FileAttributes.ReparsePoint)!=0 ||
            release.Size<=0 || release.Size>128L*1024*1024 ||
            AssemblyName.GetAssemblyName(target).Version>=release.Version)
            throw new InvalidDataException();
        using (var locked=File.OpenRead(payload)) {
            if (locked.Length!=release.Size) throw new InvalidDataException();
            UpdateService.ValidateBinary(payload,release.Hash,release.Version);
            if (AssemblyName.GetAssemblyName(payload).Version!=release.Version) throw new InvalidDataException();
            var profile=Encoding.ASCII.GetString(StudioPackageReader.Embedded(Host,"studio.runtime.profile",512));
            var domain=AppDomain.CreateDomain("StudioPackageReader");
            try {
                domain.SetData("image",payload);
                domain.CreateInstanceFrom(Host.Location,typeof(StudioPackageReader).FullName);
                if ((string)domain.GetData("identity")!=profile.Substring(0,profile.LastIndexOf(':'))) return null;
                var bytes=domain.GetData("runtime") as byte[];
                if (bytes==null) throw new InvalidDataException();
                return bytes;
            } finally { AppDomain.Unload(domain); }
        }
    }

    internal static async Task<bool> ApplyAsync(string target,string payload,UpdateService.Release release,
        Func<Assembly,string,Task> activate)
    {
        // A verified download can sit on a USB disk before the user confirms.
        // Revalidate the actual bytes and version immediately before replacing.
        byte[] bytes=await Task.Run(()=>Verify(target,payload,release));
        string hash=release.Hash.ToUpperInvariant();
        string folder=Retired(target);
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0) throw new InvalidDataException();
        string backup=Path.Combine(folder,await Task.Run(()=>Digest(target))+".tmp");
        if (File.Exists(backup)) throw new IOException("舊版備份仍在使用中。");
        File.Replace(payload,target,backup);
        try {
            if (Digest(target)!=hash || AssemblyName.GetAssemblyName(target).Version!=release.Version ||
                AssemblyName.GetAssemblyName(backup).Version>=release.Version) throw new InvalidDataException();
            if (bytes!=null) {
                var runtime=Assembly.Load(bytes);
                if (runtime.GetName().Name!="Studio.Runtime" || runtime.GetName().Version!=release.Version)
                    throw new InvalidDataException();
                await activate(runtime,hash);
            }
        } catch {
            const int ReplaceExisting=1, WriteThrough=8;
            if (!MoveFileEx(backup,target,ReplaceExisting|WriteThrough))
                throw new IOException("無法回復原程式。",new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            RemoveEmpty(folder);
            throw;
        }
        TryDelete(backup);
        RemoveEmpty(folder);
        return bytes!=null;
    }

    private static void RemoveEmpty(string folder)
    {
        try { Directory.Delete(folder,false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void TryDelete(string path)
    {
        if (String.IsNullOrEmpty(path)) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
