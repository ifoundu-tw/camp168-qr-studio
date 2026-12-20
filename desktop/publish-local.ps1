#requires -Version 7.2
param(
    [Parameter(Mandatory,ParameterSetName='Publish')][string] $WebView2Package,
    [Parameter(ParameterSetName='Publish')][string] $NodePath,
    [Parameter(ParameterSetName='Publish')][switch] $Watch,
    [Parameter(Mandatory,ParameterSetName='Retire')][ValidatePattern('^[A-F0-9]{64}$')][string] $RetireHash
)
$ErrorActionPreference = 'Stop'
$base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$project = Join-Path $base '開發原始碼\camp168-qr-studio'
$control = Join-Path $project '.openai'
$ready = Join-Path $control 'studio-installed.sha256'
$published = Join-Path $control 'studio-published.sha256'
$runtimeReceipt = Join-Path $control 'studio-runtime.txt'
$live = Join-Path $base '美工必備小工具.exe'
$build = Join-Path $PSScriptRoot 'build.ps1'
if ($PSScriptRoot -ne (Join-Path $project 'desktop') -or $base -notmatch '^[A-Za-z]:\\') {
    throw '請在本機安裝目錄的「開發原始碼\camp168-qr-studio\desktop」執行。'
}

function Assert-StudioPath([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.FullName -ne $Path -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "不支援連結或重新導向路徑 $Path"
    }
}

function Get-StudioVersion([string]$Path) {
    Assert-StudioPath $Path
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($info.ProductName -cne 'CAMP168 QR 工作台' -or $info.CompanyName -cne 'yue') {
        throw "無法辨識程式 $Path"
    }
    return [Version]::new($info.FileMajorPart,$info.FileMinorPart,$info.FileBuildPart,$info.FilePrivatePart)
}

# The old image is needed only while verifying the atomic replacement.
# A mapped Windows image can be renamed even when it cannot yet be deleted.
function Remove-RetiredStudio([string]$Hash, [switch]$Wait) {
    if ($Hash -cnotmatch '^[A-F0-9]{64}$') { throw '無效的暫存檔識別碼。' }
    foreach ($dir in $base,(Join-Path $base '開發原始碼'),$project,$control) { Assert-StudioPath $dir }
    $path = Join-Path $control "retired-$Hash.tmp"
    while ([IO.File]::Exists($path)) {
        $oldVersion = Get-StudioVersion $path
        if ((Get-StudioVersion $live) -le $oldVersion -or (Get-FileHash -LiteralPath $path).Hash -cne $Hash) {
            throw '暫存檔或安裝版本有變動，已停止清理。'
        }
        try {
            [IO.File]::Delete($path)
            return
        } catch [System.IO.IOException] {
        } catch [System.UnauthorizedAccessException] {
        }
        if (!$Wait) {
            $arguments = '-NoProfile -NonInteractive -File "' + $PSCommandPath + '" -RetireHash ' + $Hash
            Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -WindowStyle Hidden -ArgumentList $arguments
            return
        }
        # Wait without repeatedly hashing the entire image while it is locked.
        for ($i=0; $i -lt 720; $i++) {
            Start-Sleep -Seconds 5
            if (![IO.File]::Exists($path)) { return }
            try {
                [IO.File]::Open($path,'Open','ReadWrite','None').Dispose()
                break
            } catch [System.IO.IOException] {
            } catch [System.UnauthorizedAccessException] {
            }
        }
    }
}

if ($RetireHash) {
    Remove-RetiredStudio -Hash $RetireHash -Wait
    return
}

# Prepare the incremental helper before recording publication inputs.
& (Join-Path $PSScriptRoot 'NativeCoreSource/build-host.ps1') | Out-Null

$package = (Get-Item -LiteralPath $WebView2Package -ErrorAction Stop).FullName
$nodeCandidate=$NodePath
if(-not $nodeCandidate){
    $pin=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Camp168QrStudio\HotReload\build.paths'
    if(Test-Path -LiteralPath $pin -PathType Leaf){
        $pins=[IO.File]::ReadAllLines($pin)
        if($pins.Length -eq 3 -and [IO.Path]::GetFileName($pins[1]) -ieq 'node.exe' -and [IO.File]::Exists($pins[1])){$nodeCandidate=$pins[1]}
    }
}
if(-not $nodeCandidate){$nodeCandidate=(Get-Command node.exe -CommandType Application -ErrorAction Stop|Select-Object -First 1).Source}
$buildNode=(Get-Item -LiteralPath $nodeCandidate -ErrorAction Stop).FullName
if([IO.Path]::GetFileName($buildNode) -ine 'node.exe' -or $buildNode.StartsWith('\\',[StringComparison]::Ordinal)){throw 'Unsupported Node build path.'}

function Get-StudioInputs {
    $files = @(Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs' -Recurse | Sort-Object FullName) +
        @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'LstAssets') -File | Sort-Object Name) +
        @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'NativeCoreAssets') -File -Force | Sort-Object FullName) +
        (Get-Item -LiteralPath $build),(Get-Item -LiteralPath (Join-Path $PSScriptRoot 'app.manifest')),
        (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'NativeCoreSource/build-host.ps1')),
        (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'NativeCoreSource/shell-smoke.manifest'))
    return ($files | ForEach-Object { [IO.Path]::GetRelativePath($PSScriptRoot,$_.FullName) + ':' + (Get-FileHash -LiteralPath $_.FullName).Hash }) -join '|'
}

# Only native changes trigger the watcher. A publish request, however, must
# compare all embedded inputs, including manually published front-end changes.
function Get-StudioPublishHash([string]$Native) {
    $draw=Join-Path $PSScriptRoot 'draw'
    $dist=Join-Path $project 'dist'
    $paths=@(Get-ChildItem -LiteralPath $dist -File -Recurse | Select-Object -ExpandProperty FullName)
    foreach ($name in 'public/index.html','public/app.js','public/draw.css','public/private.html','public/private.js','public/private.css',
        'host.mjs','bridge.mjs','meta-login.mjs','worker.mjs','diagnostics.mjs','receiver.mjs','private-store.mjs','private-tasks.mjs','private-graph.mjs',
        'chrome/manifest.json','chrome/reader.js','chrome/ig-reader.js','chrome/popup.js','chrome/popup.html','chrome/popup.css','chrome/background.js') {
        $paths += [IO.Path]::GetFullPath((Join-Path $draw $name))
    }
    [Array]::Sort($paths,[StringComparer]::Ordinal)
    $records = @($Native,('sdk:'+(Get-FileHash -LiteralPath $package).Hash),('node:'+(Get-FileHash -LiteralPath $buildNode).Hash))
    foreach ($path in $paths) {
        Assert-StudioPath $path
        $records += [IO.Path]::GetRelativePath($project,$path) + ':' + (Get-FileHash -LiteralPath $path).Hash
    }
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($records -join '|'))))
}

function Assert-StudioResources([string]$Path) {
    # Read the PE manifest without loading or starting the new application.
    $stream = [IO.File]::OpenRead($Path)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $runtimeOffset = $null
            $names = foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if (!$resource.Implementation.IsNil) { continue }
                $name = $metadata.GetString($resource.Name)
                if ($name -ceq 'studio.runtime.dll') {
                    if ($null -ne $runtimeOffset) { throw '建置包含重複的 studio.runtime.dll。' }
                    $runtimeOffset = $resource.Offset
                }
                $name
            }
            $required = @('studio.runtime.dll','studio.updater.exe','lst.bundle.json','lst.engine.exe','lst.frontend-update.json','nativecore.bundle.json','nativecore.host.exe','nativecore.core.dll','ui/index.html','ui/app.js','ui/studio-hot.js','ui/app-icon.ico','draw.index.html','draw.app.js','draw.draw.css','draw.private.html','draw.private.js','draw.private.css',
                'sdk.Microsoft.Web.WebView2.Core.dll','sdk.Microsoft.Web.WebView2.WinForms.dll','sdk.WebView2Loader.dll',
                'sdk.LICENSE.txt','sdk.NOTICE.txt')
            foreach ($module in 'node.exe','host.mjs','worker.mjs','bridge.mjs','meta-login.mjs','diagnostics.mjs','receiver.mjs','private-store.mjs','private-tasks.mjs','private-graph.mjs','manifest.json','reader.js','ig-reader.js','popup.html','popup.css','popup.js','background.js') {
                $required += "draw.$module","draw.hash.$module"
            }
            foreach ($name in $required) {
                if ($name -cnotin $names) { throw "建置缺少必要資源 $name" }
            }
            # Manifest offsets are relative to the CLR resources directory.
            # The length prefix is part of that directory but not of the DLL.
            $headers = $pe.PEHeaders
            $directory = $headers.CorHeader.ResourcesDirectory
            [int]$start = 0
            if (!$headers.TryGetDirectoryOffset($directory,[ref]$start) -or $start -lt 0 -or
                $runtimeOffset -lt 0 -or $runtimeOffset + 4 -ge $directory.Size) {
                throw '無法取得 studio.runtime.dll 的資源位置。'
            }
            $section = $headers.SectionHeaders[$headers.GetContainingSectionIndex($directory.RelativeVirtualAddress)]
            $end = [long]$start + $directory.Size
            if ($end -gt $stream.Length -or $end -gt [long]$section.PointerToRawData + $section.SizeOfRawData) {
                throw '執行模組的資源目錄超出檔案範圍。'
            }
            $stream.Position = $start + $runtimeOffset
            $reader = [IO.BinaryReader]::new($stream,[Text.Encoding]::UTF8,$true)
            try { $length = $reader.ReadInt32() } finally { $reader.Dispose() }
            $offset = $stream.Position
            if ($length -le 0 -or $length -gt 8*1024*1024 -or $offset + $length -gt $end) { throw 'studio.runtime.dll 的長度無效。' }
            $sha = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
            try {
                $buffer = [byte[]]::new(65536)
                $remaining = $length
                while ($remaining -gt 0) {
                    $count = $stream.Read($buffer,0,[Math]::Min($remaining,$buffer.Length))
                    if (!$count) { throw '無法讀取完整的 studio.runtime.dll。' }
                    $sha.AppendData($buffer,0,$count)
                    $remaining -= $count
                }
                return [pscustomobject]@{Offset=$offset; Length=$length; SHA256=[Convert]::ToHexString($sha.GetHashAndReset())}
            } finally { $sha.Dispose() }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

function Get-StudioRuntimeRecord([string]$ExeHash, $Payload) {
    return ($ExeHash,$Payload.Offset,$Payload.Length,$Payload.SHA256) -join ':'
}

function Publish-Studio([string]$Inputs) {
    foreach ($dir in $base,(Join-Path $base '開發原始碼'),$project,$PSScriptRoot) { Assert-StudioPath $dir }
    $old = Get-StudioVersion $live
    $before = (Get-FileHash -LiteralPath $live).Hash
    [IO.Directory]::CreateDirectory($control) | Out-Null
    Assert-StudioPath $control
    if (Test-Path -LiteralPath $ready) { Assert-StudioPath $ready }
    if (Test-Path -LiteralPath $runtimeReceipt) { Assert-StudioPath $runtimeReceipt }
    $fingerprint = Get-StudioPublishHash $Inputs
    if (Test-Path -LiteralPath $published) {
        Assert-StudioPath $published
        if ((Test-Path -LiteralPath $ready) -and (Test-Path -LiteralPath $runtimeReceipt -PathType Leaf) -and
            (Get-Item -LiteralPath $runtimeReceipt).Length -le 160 -and
            (Get-Item -LiteralPath $published).Length -eq 129 -and
            (Get-Item -LiteralPath $ready).Length -eq 64 -and
            [IO.File]::ReadAllText($published) -ceq ($fingerprint + ':' + $before) -and
            [IO.File]::ReadAllText($ready) -ceq $before -and
            [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($runtimeReceipt)) -ceq
                (Get-StudioRuntimeRecord $before (Assert-StudioResources $live))) {
            Write-Output "相同內容已發佈，沿用 $old"
            return
        }
    }
    $keep = Join-Path $control "retired-$before.tmp"
    if (Test-Path -LiteralPath $keep) { throw "暫存檔已存在，未覆寫 $keep" }
    $stage = Join-Path $control ('publish-' + [Guid]::NewGuid().ToString('N'))
    $artifact = Join-Path $stage 'studio.exe'
    $signal = Join-Path $stage 'studio-installed.sha256'
    $record = Join-Path $stage 'studio-published.sha256'
    $runtimeStage = Join-Path $stage 'studio-runtime.txt'
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    try {
        & $build -WebView2Package $package -OutputPath $artifact -NodePath $buildNode | Out-Null
        $new = Get-StudioVersion $artifact
        if ($new -le $old) { throw "建置版號 $new 未高於 $old" }
        $payload = Assert-StudioResources $artifact
        $hash = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash
        [IO.File]::WriteAllText($signal,$hash,[Text.Encoding]::ASCII)
        [IO.File]::WriteAllText($record,($fingerprint + ':' + $hash),[Text.Encoding]::ASCII)
        [IO.File]::WriteAllText($runtimeStage,(Get-StudioRuntimeRecord $hash $payload),[Text.Encoding]::ASCII)
        if ((Get-StudioInputs) -ne $Inputs -or (Get-StudioPublishHash $Inputs) -ne $fingerprint -or
            (Get-FileHash -LiteralPath $live).Hash -ne $before -or
            (Test-Path -LiteralPath $keep)) { throw '建置期間來源、主程式或暫存檔已變更，取消本次安裝。' }
        [IO.File]::Replace($artifact,$live,$keep)
        if ((Get-FileHash -LiteralPath $live).Hash -ne $hash -or (Get-FileHash -LiteralPath $keep).Hash -ne $before) {
            throw '主程式或暫存檔雜湊不符，未寫入安裝紀錄。'
        }
        [IO.File]::Move($record,$published,$true)
        [IO.File]::Move($runtimeStage,$runtimeReceipt,$true)
        [IO.File]::Move($signal,$ready,$true)
        Write-Output "已安裝 $new · SHA256 $hash"
        Remove-RetiredStudio -Hash $before
    } finally {
        [IO.File]::Delete($record)
        [IO.File]::Delete($runtimeStage)
        [IO.File]::Delete($signal)
        [IO.File]::Delete($artifact)
        [IO.Directory]::Delete($stage)
    }
}

$key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($base.ToUpperInvariant())))
$mutex = [Threading.Mutex]::new($false,"Local\Camp168StudioPublish-$key")
$owned = $false
try {
    # Concurrent windows should observe the first publisher's result.
    $waitMs = if ($Watch) { 0 } else { 30000 }
    try { $owned = $mutex.WaitOne($waitMs) } catch [Threading.AbandonedMutexException] { $owned = $true }
    if (!$owned) { throw '此安裝目錄已有建置或監看程序。' }
    $last = Get-StudioInputs
    if (!$Watch) {
        Start-Sleep -Milliseconds 800
        if ($last -ne (Get-StudioInputs)) { throw '來源檔尚未寫入完成，稍後重試。' }
        Publish-Studio $last
        return
    }
    Write-Output "監看 $PSScriptRoot\*.cs、build.ps1，按 Ctrl+C 結束。"
    while ($true) {
        Start-Sleep -Seconds 1
        try {
            $next = Get-StudioInputs
            if ($next -eq $last) { continue }
            Start-Sleep -Milliseconds 800
            if ($next -ne (Get-StudioInputs)) { continue }
            $last = $next
            Publish-Studio $next
        } catch { Write-Warning $_.Exception.Message }
    }
} finally {
    if ($owned) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
