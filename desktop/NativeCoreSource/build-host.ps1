#requires -Version 7.2
$ErrorActionPreference='Stop'
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$assets=Join-Path $PSScriptRoot '..\NativeCoreAssets'
$output=Join-Path $assets 'YueDesktopCore.Host.exe'
$sources=@('ProbeHost.cs','ServiceHost.cs','AutoClassifier.cs','FixedViewport.cs','NativeCoreClient.cs','NativeGuardianGate.cs','ShellDesktop.cs','DesktopLayoutJournal.cs')|ForEach-Object{Join-Path $PSScriptRoot $_}
$records=foreach($inputPath in @($sources)+(Join-Path $PSScriptRoot 'shell-smoke.manifest')+$PSCommandPath){
    [IO.Path]::GetFileName($inputPath)+':'+(Get-FileHash -LiteralPath $inputPath).Hash
}
$records+='native:'+(Get-FileHash -LiteralPath (Join-Path $assets 'YueNativeDesktopCore.dll')).Hash
$sourceHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($records -join '|')))).ToLowerInvariant()
$manifestPath=Join-Path $assets 'bundle.json'
if(Test-Path -LiteralPath $manifestPath){
    $existing=Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $current=$existing.schema -eq 1 -and $existing.abi -eq 4 -and $existing.sourceSha256 -ceq $sourceHash -and $existing.hostVersion -ceq '2.0.0.8' -and @($existing.files).Count -eq 2
    foreach($asset in $existing.files){
        if($asset.name -cnotin @('YueDesktopCore.Host.exe','YueNativeDesktopCore.dll')){$current=$false;break}
        $path=Join-Path $assets $asset.name
        if(-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -ne $asset.length -or (Get-FileHash -LiteralPath $path).Hash -ine $asset.sha256){$current=$false;break}
    }
    if($current){return}
}
& $csc /nologo /unsafe+ /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$output" "/win32manifest:$(Join-Path $PSScriptRoot 'shell-smoke.manifest')" /reference:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll,Microsoft.CSharp.dll @sources
if($LASTEXITCODE -ne 0){throw "Native host build failed: $LASTEXITCODE"}
$files=foreach($name in 'YueDesktopCore.Host.exe','YueNativeDesktopCore.dll'){
    $path=Join-Path $assets $name
    [ordered]@{name=$name;length=(Get-Item -LiteralPath $path).Length;sha256=(Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()}
}
$manifest=[ordered]@{schema=1;abi=4;hostVersion='2.0.0.8';sourceSha256=$sourceHash;files=@($files)}
[IO.File]::WriteAllText((Join-Path $assets 'bundle.json'),($manifest|ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($false))
Get-Content -LiteralPath (Join-Path $assets 'bundle.json') -Raw
