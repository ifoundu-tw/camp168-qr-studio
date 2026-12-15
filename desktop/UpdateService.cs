using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class UpdateService
{
    private const string Repository = "ifoundu-tw/camp168-qr-studio";
    private const string LatestApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string Releases = "https://github.com/" + Repository + "/releases/";
    private const long MaximumAsset = 128L * 1024 * 1024;
    private static readonly Regex ReleaseTag = new Regex(
        @"\Av(?:[0-9]{1,3}\.[0-9]+\.[0-9]+|[1-9][0-9]{3}\.[0-9]{2}\.[0-9]{2}\.[1-9][0-9]{0,4})\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex HashPattern = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed class Release
    {
        internal Version Version;
        internal string Tag;
        internal string Download;
        internal string Hash;
        internal long Size;
        internal bool CanInstall { get { return Download != null; } }
    }

    internal sealed class DownloadProgress
    {
        internal long Received;
        internal long Total;
        internal bool Verifying;
    }

    public sealed class ReleaseJson
    {
        public string tag_name { get; set; }
        public bool draft { get; set; }
        public bool prerelease { get; set; }
        public AssetJson[] assets { get; set; }
    }

    public sealed class AssetJson
    {
        public string name { get; set; }
        public string state { get; set; }
        public string browser_download_url { get; set; }
        public string digest { get; set; }
        public long size { get; set; }
    }

    private static HttpClient NewClient()
    {
        // The legacy compiler can leave .NET Framework using only SSL 3.0 and TLS 1.0.
        const SecurityProtocolType systemDefault = (SecurityProtocolType)0;
        var protocols = ServicePointManager.SecurityProtocol;
        if (protocols != systemDefault && (protocols & SecurityProtocolType.Tls12) == 0)
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Camp168QrStudio/" + FormatVersion(Program.CurrentVersion));
        return client;
    }

    internal static async Task<Release> CheckAsync(Version current)
    {
        using (var client = NewClient())
        {
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using (var response = await client.GetAsync(LatestApi).ConfigureAwait(false))
            {
                if ((int)response.StatusCode==429 || response.StatusCode==HttpStatusCode.Forbidden)
                    throw new IOException("GitHub 暫時限制更新查詢，請稍後再試。");
                if (response.StatusCode==HttpStatusCode.Unauthorized || response.StatusCode==HttpStatusCode.NotFound)
                    throw new IOException("無法讀取 GitHub 發行頁，請確認更新來源已公開。");
                response.EnsureSuccessStatusCode();
                return ParseRelease(await response.Content.ReadAsStringAsync().ConfigureAwait(false),current);
            }
        }
    }

    internal static Release ParseRelease(string body, Version current)
    {
        var data = new JavaScriptSerializer().Deserialize<ReleaseJson>(body);
        Version latest;
        if (data == null || String.IsNullOrEmpty(data.tag_name)) throw new InvalidDataException();
        if (data.draft || data.prerelease || !TryReleaseTag(data.tag_name,out latest) ||
            FourParts(latest) <= FourParts(current)) return null;
        var release = new Release { Version = latest, Tag = data.tag_name };
        if (data.assets == null) return release;
        var expectedName = "CAMP168-QR-" + FormatVersion(latest) + ".exe";
        foreach (var asset in data.assets)
        {
            if (asset == null) continue;
            if ((asset.name != expectedName && asset.name != "CAMP168-QR.exe") ||
                asset.state != "uploaded" || asset.size <= 0 || asset.size > MaximumAsset ||
                asset.browser_download_url != Releases + "download/" + release.Tag + "/" + asset.name ||
                String.IsNullOrEmpty(asset.digest) || !asset.digest.StartsWith("sha256:",StringComparison.OrdinalIgnoreCase))
                continue;
            string hash = asset.digest.Substring(7);
            if (!HashPattern.IsMatch(hash)) continue;
            release.Download = asset.browser_download_url;
            release.Hash = hash;
            release.Size = asset.size;
            break;
        }
        return release;
    }

    internal static string FormatVersion(Version value)
    {
        if (value.Major < 1000 || value.Revision < 0) return value.ToString(3);
        return String.Format(CultureInfo.InvariantCulture, "{0:D4}.{1:D2}.{2:D2}.{3}",
            value.Major,value.Minor,value.Build,value.Revision);
    }

    // Legacy three-part release tags correspond to an assembly with revision zero.
    private static Version FourParts(Version value)
    {
        return new Version(value.Major,value.Minor,Math.Max(0,value.Build),Math.Max(0,value.Revision));
    }

    private static bool TryReleaseTag(string tag, out Version version)
    {
        version = null;
        if (tag == null || !ReleaseTag.IsMatch(tag) || !Version.TryParse(tag.Substring(1),out version))
            return false;
        if (version.Revision < 0) return version.Minor < 65535 && version.Build < 65535;
        return version.Revision < 65535 && version.Minor >= 1 && version.Minor <= 12 &&
            version.Build >= 1 && version.Build <= DateTime.DaysInMonth(version.Major,version.Minor);
    }

    internal static async Task CopyPayloadAsync(Stream incoming,Stream saved,long expected,
        IProgress<DownloadProgress> progress,CancellationToken cancellation)
    {
        if (expected<=0 || expected>MaximumAsset) throw new InvalidDataException();
        byte[] chunk=new byte[65536];
        long length=0;
        var clock=Stopwatch.StartNew();
        long last=0;
        if (progress!=null) progress.Report(new DownloadProgress {Received=0,Total=expected});
        int count;
        while ((count=await incoming.ReadAsync(chunk,0,chunk.Length,cancellation).ConfigureAwait(false))>0) {
            length+=count;
            if (length>expected) throw new IOException("更新檔大小不相符。");
            await saved.WriteAsync(chunk,0,count,cancellation).ConfigureAwait(false);
            if (progress!=null && (length==expected || clock.ElapsedMilliseconds-last>=80)) {
                progress.Report(new DownloadProgress {Received=length,Total=expected});
                last=clock.ElapsedMilliseconds;
            }
        }
        if (length!=expected) throw new IOException("更新檔大小不相符。");
    }

    internal static async Task DownloadAsync(Release release,string payload,IProgress<DownloadProgress> progress=null)
    {
        if (release==null || !release.CanInstall) throw new InvalidDataException();
        using (var client = NewClient())
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
        using (var response = await client.GetAsync(release.Download,HttpCompletionOption.ResponseHeadersRead,timeout.Token)
            .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            using (var incoming = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var saved = new FileStream(payload,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
            {
                await CopyPayloadAsync(incoming,saved,release.Size,progress,timeout.Token).ConfigureAwait(false);
            }
        }
        if (progress!=null) progress.Report(new DownloadProgress {Received=release.Size,Total=release.Size,Verifying=true});
        ValidateBinary(payload,release.Hash,release.Version);
    }

    internal static void ValidateBinary(string file,string hash,Version version)
    {
        string actual;
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(file))
            actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","");
        var info = FileVersionInfo.GetVersionInfo(file);
        var actualVersion = new Version(info.FileMajorPart,info.FileMinorPart,info.FileBuildPart,info.FilePrivatePart);
        if (!String.Equals(hash,actual,StringComparison.OrdinalIgnoreCase) ||
            info.ProductName != Program.UpdateProductName || actualVersion != FourParts(version))
            throw new IOException("更新檔未通過完整性或版號檢查。");
    }

}
