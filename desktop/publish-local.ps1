#requires -Version 7.2
param(
    [Parameter(Mandatory)][string] $WebView2Package,
    [switch] $Watch
)
$ErrorActionPreference = 'Stop'
$package = (Get-Item -LiteralPath $WebView2Package -ErrorAction Stop).FullName
$base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$project = Join-Path $base '開發原始碼\camp168-qr-studio'
$previous = Join-Path $base '上一版'
$control = Join-Path $project '.openai'
$ready = Join-Path $control 'studio-ready.sha256'
$published = Join-Path $control 'studio-published.sha256'
$buildNode = (Get-Command node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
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

function Get-BackupName([Version]$Version) {
    $label = if ($Version.Major -lt 1000) { $Version.ToString(3) }
             else { '{0}.{1:00}.{2:00}.{3}' -f $Version.Major,$Version.Minor,$Version.Build,$Version.Revision }
    return "CAMP168-QR-$label.exe"
}

function Get-StudioInputs {
    $files = @(Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs' | Sort-Object Name) + (Get-Item -LiteralPath $build)
    return ($files | ForEach-Object { $_.Name + ':' + (Get-FileHash -LiteralPath $_.FullName).Hash }) -join '|'
}

# Only native changes trigger the watcher. A publish request, however, must
# compare all embedded inputs, including manually published front-end changes.
function Get-StudioPublishHash([string]$Native) {
    $draw=Join-Path $PSScriptRoot 'draw'
    $dist=Join-Path $project 'dist'
    $paths=@(Get-ChildItem -LiteralPath $dist -File -Recurse | Select-Object -ExpandProperty FullName)
    foreach ($name in 'public/index.html','public/app.js','public/draw.css',
        'host.mjs','bridge.mjs','meta-login.mjs','worker.mjs','diagnostics.mjs','receiver.mjs',
        'chrome/manifest.json','chrome/reader.js','chrome/popup.js','chrome/popup.html','chrome/popup.css','chrome/background.js') {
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
            $names = foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if ($resource.Implementation.IsNil) { $metadata.GetString($resource.Name) }
            }
            $required = @('ui/index.html','ui/app.js','ui/studio-hot.js','ui/app-icon.ico','draw.index.html','draw.app.js','draw.draw.css',
                'sdk.Microsoft.Web.WebView2.Core.dll','sdk.Microsoft.Web.WebView2.WinForms.dll','sdk.WebView2Loader.dll',
                'sdk.LICENSE.txt','sdk.NOTICE.txt')
            foreach ($module in 'node.exe','host.mjs','worker.mjs','bridge.mjs','meta-login.mjs','diagnostics.mjs','receiver.mjs','manifest.json','reader.js','popup.html','popup.css','popup.js','background.js') {
                $required += "draw.$module","draw.hash.$module"
            }
            foreach ($name in $required) {
                if ($name -cnotin $names) { throw "建置缺少必要資源 $name" }
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

function Move-OlderStudioBackups([Version]$Keep) {
    foreach ($item in Get-ChildItem -LiteralPath $previous -File -Filter 'CAMP168-QR-*.exe') {
        try {
            $path = $item.FullName
            $version = Get-StudioVersion $path
            if ($version -ge $Keep -or $item.Name -cne (Get-BackupName $version) -or $item.DirectoryName -ne $previous) { continue }
            if (-not ('StudioRecycle' -as [type])) {
                Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class StudioRecycle {
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation {
        void Advise(); void Unadvise(); void SetOperationFlags(uint flags);
        void SetProgressMessage(); void SetProgressDialog(); void SetProperties(); void SetOwnerWindow();
        void ApplyPropertiesToItem(); void ApplyPropertiesToItems(); void RenameItem(); void RenameItems();
        void MoveItem(); void MoveItems(); void CopyItem(); void CopyItems();
        void DeleteItem(IntPtr item, IntPtr sink); void DeleteItems(); void NewItem(); void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
    [DllImport("shell32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, PreserveSig=false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IntPtr item);
    public static void Send(string path) {
        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09")));
        var iid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
        IntPtr item = IntPtr.Zero;
        try {
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
            op.SetOperationFlags(0x80000 | 0x100000 | 0x614); // RECYCLEONDELETE, EARLYFAILURE, NO_UI
            op.DeleteItem(item, IntPtr.Zero);
            op.PerformOperations();
            bool aborted;
            op.GetAnyOperationsAborted(out aborted);
            if (aborted) throw new InvalidOperationException("Recycle cancelled");
        } finally {
            if (item != IntPtr.Zero) Marshal.Release(item);
            Marshal.FinalReleaseComObject(op);
        }
    }
}
'@
            }
            if (Get-Process -Name $item.BaseName -ErrorAction SilentlyContinue) { throw '備份程式仍在使用中' }
            # Replacement may leave an older process running under the live name.
            foreach ($app in Get-Process -Name '美工必備小工具' -ErrorAction SilentlyContinue) {
                if ($app.MainWindowTitle -notmatch '^美工必備小工具 by yue\s+v(\d+\.\d+\.\d+(?:\.\d+)?)$') {
                    throw '無法確認執行中的主程式版號'
                }
                if ([Version]$Matches[1] -eq $version -or "CAMP168-QR-$($Matches[1]).exe" -eq $item.Name) {
                    throw '主程式仍在使用這個版本'
                }
            }
            [IO.File]::Open($path,'Open','ReadWrite','None').Dispose()
            [StudioRecycle]::Send($path)
        } catch { Write-Warning "保留舊備份 $($item.Name) · $($_.Exception.Message)" }
    }
}

function Publish-Studio([string]$Inputs) {
    foreach ($dir in $base,(Join-Path $base '開發原始碼'),$project,$PSScriptRoot) { Assert-StudioPath $dir }
    $old = Get-StudioVersion $live
    $before = (Get-FileHash -LiteralPath $live).Hash
    foreach ($dir in $previous,$control) {
        [IO.Directory]::CreateDirectory($dir) | Out-Null
        Assert-StudioPath $dir
    }
    if (Test-Path -LiteralPath $ready) { Assert-StudioPath $ready }
    $fingerprint = Get-StudioPublishHash $Inputs
    if (Test-Path -LiteralPath $published) {
        Assert-StudioPath $published
        if ((Test-Path -LiteralPath $ready) -and
            (Get-Item -LiteralPath $published).Length -eq 129 -and
            (Get-Item -LiteralPath $ready).Length -eq 64 -and
            [IO.File]::ReadAllText($published) -ceq ($fingerprint + ':' + $before) -and
            [IO.File]::ReadAllText($ready) -ceq $before) {
            Write-Output "相同內容已發佈，沿用 $old"
            return
        }
    }
    $keep = Join-Path $previous (Get-BackupName $old)
    if (Test-Path -LiteralPath $keep) { throw "備份已存在，未覆寫 $keep" }
    $stage = Join-Path $control ('publish-' + [Guid]::NewGuid().ToString('N'))
    $artifact = Join-Path $stage 'studio.exe'
    $signal = Join-Path $stage 'studio-ready.sha256'
    $record = Join-Path $stage 'studio-published.sha256'
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    try {
        & $build -WebView2Package $package -OutputPath $artifact -NodePath $buildNode | Out-Null
        $new = Get-StudioVersion $artifact
        if ($new -le $old) { throw "建置版號 $new 未高於 $old" }
        Assert-StudioResources $artifact
        $hash = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash
        [IO.File]::WriteAllText($signal,$hash,[Text.Encoding]::ASCII)
        [IO.File]::WriteAllText($record,($fingerprint + ':' + $hash),[Text.Encoding]::ASCII)
        if ((Get-StudioInputs) -ne $Inputs -or (Get-StudioPublishHash $Inputs) -ne $fingerprint -or
            (Get-FileHash -LiteralPath $live).Hash -ne $before -or
            (Test-Path -LiteralPath $keep)) { throw '建置期間來源、主程式或備份已變更，取消本次安裝。' }
        [IO.File]::Replace($artifact,$live,$keep)
        if ((Get-FileHash -LiteralPath $live).Hash -ne $hash -or (Get-FileHash -LiteralPath $keep).Hash -ne $before) {
            throw '安裝或備份檔案雜湊不符，未發出更新通知。'
        }
        [IO.File]::Move($record,$published,$true)
        [IO.File]::Move($signal,$ready,$true)
        # The verified replacement is now live. Retain no previous builds
        # in the installation except when a process still owns the file.
        Write-Output "已安裝 $new · SHA256 $hash"
        Move-OlderStudioBackups $new
    } finally {
        [IO.File]::Delete($record)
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
