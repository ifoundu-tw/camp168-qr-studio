using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

// The replaceable module stays below the existing shell's 8 MiB limit.
// Large engine resources live in the same installed EXE and are addressed by
// a bounded footer. The trusted module manifest supplies both expected hashes.
internal static class LstEmbeddedAssets
{
    private static readonly byte[] Magic=Encoding.ASCII.GetBytes("STUDIO.LST.INDEX.1");
    private static readonly Regex HashPattern=new Regex(@"\A[0-9a-f]{64}\z");
    private static readonly Regex VersionPattern=new Regex(@"\Av[0-9]+\.[0-9]+\.[0-9]+\z");
    private static readonly object Gate=new object();
    internal sealed class Bundle
    {
        internal string BundleRoot,EngineDirectory,EnginePath,FrontendPath,Version,EngineSha256,FrontendSha256;
    }

    internal static Bundle Prepare(string dataRoot)
    {lock(Gate)return PrepareCore(dataRoot);}

    private static Bundle PrepareCore(string dataRoot)
    {
        var manifest=ReadManifest();
        string version=Word(manifest,"bundleVersion"),engineHash=Word(manifest,"engineSha256"),frontendHash=Word(manifest,"frontendSha256");
        if(manifest.Count!=4 || Number(manifest,"schema")!=1 || !VersionPattern.IsMatch(version) ||
            !HashPattern.IsMatch(engineHash) || !HashPattern.IsMatch(frontendHash))throw new InvalidDataException("Invalid embedded LST manifest.");
        string root=Path.GetFullPath(dataRoot);
        if(root.StartsWith(@"\\",StringComparison.Ordinal))throw new InvalidDataException("Remote LST data paths are not supported.");
        string combined=Hash(Encoding.ASCII.GetBytes(engineHash+"\n"+frontendHash)).Substring(0,12);
        string folder=Path.Combine(root,"Bundles",version+"-"+combined);
        DirectoryChecked(folder);
        var bundle=new Bundle {BundleRoot=folder,EngineDirectory=folder,Version=version,
            EnginePath=Path.Combine(folder,"lst-desktop.exe"),FrontendPath=Path.Combine(folder,"frontend-update.json"),
            EngineSha256=engineHash,FrontendSha256=frontendHash};
        bool engineReady=Existing(bundle.EnginePath,engineHash,64*1024*1024);
        bool frontendReady=Existing(bundle.FrontendPath,frontendHash,2*1024*1024);
        if(engineReady && frontendReady)return bundle;
        string installed=Program.Host.Location;
        if(String.IsNullOrEmpty(installed))throw new InvalidDataException("Installed tool path unavailable.");
        using(var stream=new FileStream(installed,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)){
            long indexStart;
            var index=ReadIndex(stream,out indexStart);
            if(!engineReady)WriteAsset(bundle.EnginePath,ReadAsset(stream,index,indexStart,"engine",engineHash,64*1024*1024));
            if(!frontendReady)WriteAsset(bundle.FrontendPath,ReadAsset(stream,index,indexStart,"frontend",frontendHash,2*1024*1024));
        }
        if(!Existing(bundle.EnginePath,engineHash,64*1024*1024) || !Existing(bundle.FrontendPath,frontendHash,2*1024*1024))
            throw new InvalidDataException("Embedded LST preparation failed.");
        return bundle;
    }

    private static Dictionary<string,object> ReadManifest()
    {
        using(var resource=Assembly.GetExecutingAssembly().GetManifestResourceStream("lst.bundle.json")){
            if(resource==null || resource.Length<2 || resource.Length>4096)throw new InvalidDataException("Embedded LST manifest unavailable.");
            using(var reader=new StreamReader(resource,new UTF8Encoding(false,true)))
                return Parse(reader.ReadToEnd());
        }
    }

    private static Dictionary<string,object> ReadIndex(FileStream stream,out long start)
    {
        if(stream.Length<Magic.Length+6)throw new InvalidDataException("Embedded LST index unavailable.");
        stream.Position=stream.Length-Magic.Length;
        byte[] magic=new byte[Magic.Length];ReadExactly(stream,magic);
        for(int i=0;i<magic.Length;i++)if(magic[i]!=Magic[i])throw new InvalidDataException("Invalid embedded LST footer.");
        stream.Position=stream.Length-Magic.Length-4;
        int length;
        using(var reader=new BinaryReader(stream,Encoding.UTF8,true))length=reader.ReadInt32();
        if(length<2 || length>4096 || length>stream.Length-Magic.Length-4)throw new InvalidDataException("Invalid embedded LST index length.");
        start=stream.Length-Magic.Length-4-length;stream.Position=start;
        var bytes=new byte[length];ReadExactly(stream,bytes);
        var data=Parse(new UTF8Encoding(false,true).GetString(bytes));
        if(data.Count!=3 || Number(data,"schema")!=1 || !data.ContainsKey("engine") || !data.ContainsKey("frontend"))
            throw new InvalidDataException("Invalid embedded LST index.");
        return data;
    }

    private static byte[] ReadAsset(FileStream stream,Dictionary<string,object> index,long indexStart,string name,string expected,int maximum)
    {
        var entry=index[name] as Dictionary<string,object>;
        if(entry==null || entry.Count!=2)throw new InvalidDataException("Invalid embedded LST resource entry.");
        long offset=Number(entry,"offset"),length=Number(entry,"length");
        if(offset<4 || length<1 || length>maximum || offset>indexStart || length>indexStart-offset)
            throw new InvalidDataException("Embedded LST resource is outside its container.");
        stream.Position=offset-4;
        using(var reader=new BinaryReader(stream,Encoding.UTF8,true))if(reader.ReadInt32()!=length)
            throw new InvalidDataException("Invalid embedded LST resource prefix.");
        var bytes=new byte[(int)length];ReadExactly(stream,bytes);
        if(Hash(bytes)!=expected)throw new InvalidDataException("Embedded LST resource checksum mismatch.");
        return bytes;
    }

    private static bool Existing(string path,string expected,int maximum)
    {
        if(!File.Exists(path))return false;
        var file=new FileInfo(path);
        if((file.Attributes&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0 || file.Length<1 || file.Length>maximum)
            throw new InvalidDataException("Invalid prepared LST resource.");
        using(var stream=File.OpenRead(path))using(var sha=SHA256.Create())
            if(Hex(sha.ComputeHash(stream))!=expected)throw new InvalidDataException("Prepared LST resource checksum mismatch.");
        return true;
    }

    private static void DirectoryChecked(string path)
    {
        CheckAncestors(path);Directory.CreateDirectory(path);CheckAncestors(path);
    }
    private static void CheckAncestors(string path)
    {
        for(string part=Path.GetFullPath(path);!String.IsNullOrEmpty(part);part=Path.GetDirectoryName(part))
            if((File.Exists(part)||Directory.Exists(part)) && (File.GetAttributes(part)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Linked LST data paths are not supported.");
    }
    private static void WriteAsset(string path,byte[] bytes)
    {
        string temporary=Path.Combine(Path.GetDirectoryName(path),".lst-asset-"+Guid.NewGuid().ToString("N")+".tmp");
        try{
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){stream.Write(bytes,0,bytes.Length);stream.Flush(true);}
            File.Move(temporary,path);
        }finally{Array.Clear(bytes,0,bytes.Length);if(File.Exists(temporary))File.Delete(temporary);}
    }
    private static Dictionary<string,object> Parse(string json)
    {
        var data=new JavaScriptSerializer {MaxJsonLength=4096}.Deserialize<Dictionary<string,object>>(json);
        if(data==null)throw new InvalidDataException("Invalid embedded LST metadata.");return data;
    }
    private static string Word(Dictionary<string,object> data,string name)
    {object value;if(!data.TryGetValue(name,out value)||!(value is string))throw new InvalidDataException("Invalid LST metadata field.");return (string)value;}
    private static long Number(Dictionary<string,object> data,string name)
    {object value;if(!data.TryGetValue(name,out value)||(!(value is int)&&!(value is long)))throw new InvalidDataException("Invalid LST metadata integer.");return Convert.ToInt64(value,System.Globalization.CultureInfo.InvariantCulture);}
    private static void ReadExactly(Stream stream,byte[] bytes)
    {int read=0;while(read<bytes.Length){int count=stream.Read(bytes,read,bytes.Length-read);if(count==0)throw new EndOfStreamException();read+=count;}}
    private static string Hash(byte[] bytes){using(var sha=SHA256.Create())return Hex(sha.ComputeHash(bytes));}
    private static string Hex(byte[] bytes){return BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();}
}
