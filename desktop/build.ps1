#requires -Version 7.2
param(
    [Parameter(Mandatory)]
    [string] $WebView2Package,
    [string] $OutputPath = (Join-Path $PSScriptRoot '../../CAMP168-QR.exe'),
    [switch] $Qa,
    [string] $NodePath = (Get-Command node.exe -ErrorAction Stop).Source
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'NativeCoreSource/build-host.ps1') | Out-Null
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$sources = @('Program.cs','DrawHost.cs','DrawHotReload.cs','StudioHotReload.cs','UpdateService.cs','ToolBridge.cs','MomoBatch.cs','PsdComposite.cs','AdobeRaster.cs','ImageSplit.cs','ImageConvert.cs','ConversionBridge.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
$dist = (Resolve-Path (Join-Path $PSScriptRoot '../dist')).Path
$output = [IO.Path]::GetFullPath($OutputPath)
$sources += Join-Path $PSScriptRoot 'ChromeSetup.cs'
$sources += Join-Path $PSScriptRoot 'DrawAwardExport.cs'
$sources += Join-Path $PSScriptRoot 'ChromeExtension.cs'
$sources += Join-Path $PSScriptRoot 'DesktopOrganizer.cs'
$sources += Join-Path $PSScriptRoot 'NoteSurface.cs'
$sources += Join-Path $PSScriptRoot 'DesktopBridge.cs'
$sources += Join-Path $PSScriptRoot 'NativeDesktopSession.cs'
$sources += Join-Path $PSScriptRoot 'LstIntegration.cs'
$sources += Join-Path $PSScriptRoot 'LstBridge.cs'
$sources += Join-Path $PSScriptRoot 'LstEmbeddedAssets.cs'
$sources += Join-Path $PSScriptRoot 'StudioLstService.cs'
$sources += Join-Path $PSScriptRoot 'StudioLstMigration.cs'
$sources += @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'LstCore') -Filter '*.cs' -File | Sort-Object Name | Select-Object -ExpandProperty FullName)
# Bump this when the in-process shell and tool module cease to be compatible.
$shellAbi = '2'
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
function Add-LstResourceIndex([string]$Executable) {
    $stream=[IO.File]::Open($Executable,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    try {
        $pe=[Reflection.PortableExecutable.PEReader]::new($stream,[Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            $metadata=[Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $directory=$pe.PEHeaders.CorHeader.ResourcesDirectory
            [int]$start=0
            if(-not $pe.PEHeaders.TryGetDirectoryOffset($directory,[ref]$start)){throw 'LST resource directory unavailable.'}
            $index=[ordered]@{schema=1}
            foreach($handle in $metadata.ManifestResources){
                $resource=$metadata.GetManifestResource($handle)
                if(-not $resource.Implementation.IsNil){continue}
                $name=$metadata.GetString($resource.Name)
                $key=if($name -ceq 'lst.engine.exe'){'engine'}elseif($name -ceq 'lst.frontend-update.json'){'frontend'}else{''}
                if(-not $key){continue}
                if($index.Contains($key)){throw 'Duplicate LST resource.'}
                $stream.Position=[long]$start+$resource.Offset
                $reader=[IO.BinaryReader]::new($stream,[Text.Encoding]::UTF8,$true)
                try{$length=$reader.ReadInt32()}finally{$reader.Dispose()}
                if($length -lt 1 -or $stream.Position+$length -gt $start+$directory.Size){throw 'LST resource out of bounds.'}
                $index[$key]=[ordered]@{offset=$stream.Position;length=$length}
            }
            if($index.Count -ne 3){throw 'Embedded LST resources incomplete.'}
        } finally {$pe.Dispose()}
        $bytes=[Text.Encoding]::UTF8.GetBytes(($index|ConvertTo-Json -Depth 4 -Compress))
        $stream.Position=$stream.Length
        $stream.Write($bytes,0,$bytes.Length)
        $lengthBytes=[BitConverter]::GetBytes([int]$bytes.Length);$stream.Write($lengthBytes,0,4)
        $magic=[Text.Encoding]::ASCII.GetBytes('STUDIO.LST.INDEX.1');$stream.Write($magic,0,$magic.Length)
        $stream.Flush($true)
    } finally {$stream.Dispose()}
}
[IO.Directory]::CreateDirectory($temporary) | Out-Null
try {
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $WebView2Package).Path)
    $resources = @()
    $runtimeIdentity = @($shellAbi,(Get-FileHash -LiteralPath $NodePath -Algorithm SHA256).Hash)
    $references = @(
        '/reference:System.dll,System.Core.dll,System.Security.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll,System.Net.Http.dll,System.Xaml.dll,Microsoft.CSharp.dll,System.IO.Compression.dll'
        "/reference:$(Join-Path $framework 'WPF/WindowsBase.dll')"
        "/reference:$(Join-Path $framework 'WPF/UIAutomationClient.dll')"
        "/reference:$(Join-Path $framework 'WPF/UIAutomationTypes.dll')"
        "/reference:$(Join-Path $framework 'WPF/PresentationCore.dll')"
        "/reference:$(Join-Path $framework 'WPF/PresentationFramework.dll')"
        "/reference:$(Join-Path $framework 'WPF/WindowsFormsIntegration.dll')"
    )
    try {
        foreach ($record in $entries.GetEnumerator()) {
            $asset = $archive.GetEntry($record.Key)
            if ($null -eq $asset) { throw "SDK file is missing from package: $($record.Key)" }
            $file = Join-Path $temporary (Split-Path $record.Key -Leaf)
            [IO.Compression.ZipFileExtensions]::ExtractToFile($asset,$file)
            $resources += "/resource:$file,$($record.Value)"
            if ($record.Key -like 'lib/*') { $references += "/reference:$file" }
            if ($record.Key -like '*.dll') { $runtimeIdentity += (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash }
        }
    } finally { $archive.Dispose() }
    $uiFiles = foreach ($asset in Get-ChildItem -LiteralPath $dist -File -Recurse) {
        $relative = $asset.FullName.Substring($dist.Length).Replace('\','/')
        $resources += "/resource:$($asset.FullName),ui$relative"
        if ($relative -notlike '*.txt') { '"' + $relative.Substring(1) + '"' }
    }
    foreach ($name in @('index.html','draw.css','app.js','private.html','private.css','private.js')) {
        $resources += "/resource:$(Join-Path $draw "public/$name"),draw.$name"
    }
    $moduleHashes = ''
    $extension = @('manifest.json','reader.js','ig-reader.js','popup.html','popup.css','popup.js','background.js')
    foreach ($name in (@('host.mjs','bridge.mjs','worker.mjs','meta-login.mjs','diagnostics.mjs','receiver.mjs','private-store.mjs','private-tasks.mjs','private-graph.mjs') + $extension + 'node.exe')) {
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
    [IO.File]::WriteAllText($generated, ('[assembly: System.Reflection.AssemblyVersion("' + $version + '")] internal static class DrawBuild { public const string Bundle = "' + $bundle + '"; public static readonly string[] UiFiles = {' + ($uiFiles -join ',') + '}; }'))
    $sources += $generated
    $lstAssets=Join-Path $PSScriptRoot 'LstAssets'
    $lstManifestPath=Join-Path $lstAssets 'bundle.json'
    $lstManifest=Get-Content -LiteralPath $lstManifestPath -Raw -Encoding utf8|ConvertFrom-Json
    if($lstManifest.schema -ne 1 -or $lstManifest.bundleVersion -notmatch '\Av\d+\.\d+\.\d+\z' -or
       $lstManifest.engineSha256 -notmatch '\A[0-9a-f]{64}\z' -or $lstManifest.frontendSha256 -notmatch '\A[0-9a-f]{64}\z'){throw 'Invalid LST bundle manifest.'}
    foreach($asset in @(@{name='engine.exe';hash=$lstManifest.engineSha256},@{name='frontend-update.json';hash=$lstManifest.frontendSha256})){
        if((Get-FileHash -LiteralPath (Join-Path $lstAssets $asset.name)).Hash -ine $asset.hash){throw 'LST bundle source checksum mismatch.'}
    }
    $resources += "/resource:$lstManifestPath,lst.bundle.json"
    # Small native desktop resources belong to the replaceable module as well
    # as the portable EXE. Existing shells can deploy them without a restart.
    $nativeAssets = Join-Path $PSScriptRoot 'NativeCoreAssets'
    $nativeManifestPath = Join-Path $nativeAssets 'bundle.json'
    $nativeManifestInfo = Get-Item -LiteralPath $nativeManifestPath -Force
    if ($nativeManifestInfo.Length -lt 2 -or $nativeManifestInfo.Length -gt 16384 -or
        ($nativeManifestInfo.Attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory))) {
        throw 'Invalid native desktop manifest source.'
    }
    $nativeManifest = Get-Content -LiteralPath $nativeManifestPath -Raw -Encoding utf8 | ConvertFrom-Json
    $nativeVersion = $null
    if ($nativeManifest.schema -ne 1 -or $nativeManifest.abi -ne 4 -or
        -not [Version]::TryParse([string]$nativeManifest.hostVersion,[ref]$nativeVersion) -or
        $nativeVersion.Major -ne 2 -or $nativeVersion.Revision -lt 0 -or
        $nativeManifest.hostVersion -cne $nativeVersion.ToString(4) -or @($nativeManifest.files).Count -ne 2) {
        throw 'Invalid native desktop bundle manifest.'
    }
    $nativeNames = @('YueDesktopCore.Host.exe','YueNativeDesktopCore.dll')
    $nativeSeen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($asset in $nativeManifest.files) {
        if ($asset.name -cnotin $nativeNames -or -not $nativeSeen.Add($asset.name) -or
            $asset.length -lt 1 -or $asset.length -gt 4*1024*1024 -or
            $asset.sha256 -cnotmatch '\A[0-9a-f]{64}\z') { throw 'Invalid native desktop bundle asset.' }
        $assetPath = Join-Path $nativeAssets $asset.name
        for ($part=$assetPath; $part; $part=[IO.Path]::GetDirectoryName($part)) {
            if ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Native desktop source paths must not contain redirected paths.'
            }
        }
        if ((Get-Item -LiteralPath $assetPath).Length -ne $asset.length -or
            (Get-FileHash -LiteralPath $assetPath -Algorithm SHA256).Hash -ine $asset.sha256) {
            throw 'Native desktop source checksum mismatch.'
        }
        $resourceName = if ($asset.name -ceq 'YueDesktopCore.Host.exe') {'nativecore.host.exe'} else {'nativecore.core.dll'}
        $resources += "/resource:$assetPath,$resourceName"
    }
    if ([Reflection.AssemblyName]::GetAssemblyName((Join-Path $nativeAssets 'YueDesktopCore.Host.exe')).Version.ToString(4) -cne $nativeManifest.hostVersion) {
        throw 'Native desktop host version mismatch.'
    }
    $resources += "/resource:$nativeManifestPath,nativecore.bundle.json"
    # Only the managed application layer changes while the process is live.
    # Use the already bound WebView2 SDK and Node runtime, never another EXE.
    $module = Join-Path $temporary 'Studio.Runtime.dll'
    $moduleResources = @($resources | Where-Object { ($_ -match ',(draw\.|ui/|nativecore\.)' -or $_ -match ',lst\.bundle\.json$') -and $_ -notmatch ',draw\.node\.exe$' })
    $moduleOptions = @('/nologo','/target:library','/platform:x64','/optimize+','/codepage:65001',"/out:$module",'/define:STUDIO_MODULE')
    if ($Qa) { $moduleOptions += '/define:QA' }
    & (Join-Path $framework 'csc.exe') @moduleOptions @references @moduleResources @sources
    if ($LASTEXITCODE -ne 0) { throw "C# runtime build failed with exit code $LASTEXITCODE" }
    if((Get-Item -LiteralPath $module).Length -gt 8*1024*1024){throw 'Managed module exceeds the existing hot loader limit.'}
    $resources += "/resource:$module,studio.runtime.dll"
    $resources += "/resource:$(Join-Path $lstAssets 'engine.exe'),lst.engine.exe"
    $resources += "/resource:$(Join-Path $lstAssets 'frontend-update.json'),lst.frontend-update.json"
    $profile = Join-Path $temporary 'studio.runtime.profile'
    [IO.File]::WriteAllText($profile,(($runtimeIdentity -join ':') + ':' + (Get-FileHash -LiteralPath $module -Algorithm SHA256).Hash),[Text.Encoding]::ASCII)
    $resources += "/resource:$profile,studio.runtime.profile"
    $updateWorker = Join-Path $temporary 'StudioUpdate.exe'
    & (Join-Path $framework 'csc.exe') /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$updateWorker" /reference:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll (Join-Path $PSScriptRoot 'ShellUpdateWorker.cs')
    if ($LASTEXITCODE -ne 0) { throw "C# updater build failed with exit code $LASTEXITCODE" }
    $resources += "/resource:$updateWorker,studio.updater.exe"
    $sources += Join-Path $PSScriptRoot 'StudioShell.cs'
    $sources += Join-Path $PSScriptRoot 'NativeUpdate.cs'
    $sources += Join-Path $PSScriptRoot 'ShellUpdate.cs'
    $options = @(
        '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001', "/out:$output",
        "/win32icon:$(Join-Path $dist 'app-icon.ico')",
        "/win32manifest:$(Join-Path $PSScriptRoot 'app.manifest')"
    )
    if ($Qa) { $options += '/define:QA' }
    & (Join-Path $framework 'csc.exe') @options @references @resources @sources
    if ($LASTEXITCODE -ne 0) { throw "C# build failed with exit code $LASTEXITCODE" }
    Add-LstResourceIndex $output
    Get-Item -LiteralPath $output
} finally {
    foreach ($asset in Get-ChildItem -LiteralPath $temporary -File) {
        [IO.File]::Delete($asset.FullName)
    }
    [IO.Directory]::Delete($temporary)
}
