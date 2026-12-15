param(
    [Parameter(Mandatory)]
    [string] $WebView2Package,
    [string] $OutputPath = (Join-Path $PSScriptRoot '../../CAMP168-QR.exe'),
    [switch] $Qa,
    [string] $NodePath = (Get-Command node.exe -ErrorAction Stop).Source
)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$sources = @('Program.cs','DrawHost.cs','DrawHotReload.cs','StudioHotReload.cs','UpdateService.cs','ToolBridge.cs','MomoBatch.cs','PsdComposite.cs','AdobeRaster.cs','RenameBatch.cs','ImageSplit.cs','ImageConvert.cs','ConversionBridge.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
$dist = (Resolve-Path (Join-Path $PSScriptRoot '../dist')).Path
$output = [IO.Path]::GetFullPath($OutputPath)
$date = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([datetime]::UtcNow,'Taipei Standard Time')
$serial = 1
$folders = @((Split-Path -LiteralPath $output),[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))) | Select-Object -Unique
foreach ($folder in $folders) {
    foreach ($exe in Get-ChildItem -LiteralPath $folder -File -Filter '*.exe' -ErrorAction SilentlyContinue) {
        $info = $exe.VersionInfo
        if ($info.ProductName -eq 'CAMP168 QR 工作台' -and $info.FileMajorPart -eq $date.Year -and
            $info.FileMinorPart -eq $date.Month -and $info.FileBuildPart -eq $date.Day) {
            $serial = [Math]::Max($serial,$info.FilePrivatePart + 1)
        }
    }
}
$version = '{0}.{1}.{2}.{3}' -f $date.Year,$date.Month,$date.Day,$serial
$draw = Join-Path $PSScriptRoot 'draw'
if (([Diagnostics.FileVersionInfo]::GetVersionInfo($NodePath)).FileMajorPart -lt 20) { throw 'Build requires Node.js 20 or newer.' }
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('camp168-sdk-' + [Guid]::NewGuid().ToString('N'))
$entries = [ordered]@{
    'lib/net462/Microsoft.Web.WebView2.Core.dll' = 'sdk.Microsoft.Web.WebView2.Core.dll'
    'lib/net462/Microsoft.Web.WebView2.WinForms.dll' = 'sdk.Microsoft.Web.WebView2.WinForms.dll'
    'runtimes/win-x64/native/WebView2Loader.dll' = 'sdk.WebView2Loader.dll'
    'LICENSE.txt' = 'sdk.LICENSE.txt'
    'NOTICE.txt' = 'sdk.NOTICE.txt'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Directory]::CreateDirectory($temporary) | Out-Null
try {
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $WebView2Package).Path)
    $resources = @()
    $references = @(
        '/reference:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll,System.Net.Http.dll,System.Xaml.dll,Microsoft.CSharp.dll,System.IO.Compression.dll'
        "/reference:$(Join-Path $framework 'WPF/WindowsBase.dll')"
        "/reference:$(Join-Path $framework 'WPF/PresentationCore.dll')"
    )
    try {
        foreach ($record in $entries.GetEnumerator()) {
            $asset = $archive.GetEntry($record.Key)
            if ($null -eq $asset) { throw "SDK file is missing from package: $($record.Key)" }
            $file = Join-Path $temporary (Split-Path $record.Key -Leaf)
            [IO.Compression.ZipFileExtensions]::ExtractToFile($asset,$file)
            $resources += "/resource:$file,$($record.Value)"
            if ($record.Key -like 'lib/*') { $references += "/reference:$file" }
        }
    } finally { $archive.Dispose() }
    foreach ($asset in Get-ChildItem -LiteralPath $dist -File -Recurse) {
        $relative = $asset.FullName.Substring($dist.Length).Replace('\','/')
        $resources += "/resource:$($asset.FullName),ui$relative"
    }
    foreach ($name in @('index.html','draw.css','app.js')) {
        $resources += "/resource:$(Join-Path $draw "public/$name"),draw.$name"
    }
    $moduleHashes = ''
    $extension = @('manifest.json','reader.js','popup.html','popup.css','popup.js','background.js')
    foreach ($name in (@('host.mjs','bridge.mjs','worker.mjs','meta-login.mjs','diagnostics.mjs','receiver.mjs') + $extension + 'node.exe')) {
        $file = if ($name -eq 'node.exe') { $NodePath }
                elseif ($extension -contains $name) { Join-Path $draw "chrome/$name" }
                else { Join-Path $draw $name }
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
        $hashFile = Join-Path $temporary "$name.sha256"
        [IO.File]::WriteAllText($hashFile,$hash)
        $resources += "/resource:$hashFile,draw.hash.$name"
        if ($name -eq 'node.exe') {
            $file = Join-Path $temporary 'node.gz'
            $inputFile = [IO.File]::OpenRead($NodePath)
            $zipped = [IO.Compression.GZipStream]::new([IO.File]::Create($file),[IO.Compression.CompressionLevel]::Fastest)
            try { $inputFile.CopyTo($zipped) } finally { $zipped.Dispose(); $inputFile.Dispose() }
        } else { $moduleHashes += $hash }
        $resources += "/resource:$file,draw.$name"
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $bundle = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($moduleHashes))).Replace('-','') }
    finally { $sha.Dispose() }
    $generated = Join-Path $temporary 'DrawBuild.cs'
    [IO.File]::WriteAllText($generated, ('[assembly: System.Reflection.AssemblyVersion("' + $version + '")] internal static class DrawBuild { public const string Bundle = "' + $bundle + '"; }'))
    $sources += $generated
    $options = @(
        '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001', "/out:$output",
        "/win32icon:$(Join-Path $dist 'app-icon.ico')"
    )
    if ($Qa) { $options += '/define:QA' }
    & (Join-Path $framework 'csc.exe') @options @references @resources @sources
    if ($LASTEXITCODE -ne 0) { throw "C# build failed with exit code $LASTEXITCODE" }
    Get-Item -LiteralPath $output
} finally {
    foreach ($asset in Get-ChildItem -LiteralPath $temporary -File) {
        [IO.File]::Delete($asset.FullName)
    }
    [IO.Directory]::Delete($temporary)
}
