param(
    [ValidatePattern('^[A-Za-z0-9-]+\.exe$')][string]$StandaloneName = 'deaddockStatcollector.exe',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist')
)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework csc.exe is required.' }
$dist = $OutputDirectory
$stage = Join-Path $dist 'app'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$sdk = Join-Path $dist 'webview2-1.0.4022.49.nupkg'
$sha = 'EE9DE67E5BB9EF3A96C5689B2EFC8188E2DF160A0E79234C0404243782FDE5FB'
if (-not (Test-Path -LiteralPath $sdk)) {
    Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/1.0.4022.49/microsoft.web.webview2.1.0.4022.49.nupkg' -OutFile $sdk
}
if ((Get-FileHash -LiteralPath $sdk).Hash -ne $sha) { throw 'WebView2 SDK SHA-256 mismatch.' }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$sdkArchive = [IO.Compression.ZipFile]::OpenRead($sdk)
$components = [ordered]@{
    'lib/net462/Microsoft.Web.WebView2.Core.dll' = 'Microsoft.Web.WebView2.Core.dll'
    'lib/net462/Microsoft.Web.WebView2.WinForms.dll' = 'Microsoft.Web.WebView2.WinForms.dll'
    'runtimes/win-x64/native/WebView2Loader.dll' = 'WebView2Loader.dll'
    'LICENSE.txt' = 'WebView2-LICENSE.txt'
}
try {
    foreach ($entry in $components.GetEnumerator()) {
        $sourceStream = $sdkArchive.GetEntry($entry.Key).Open()
        try {
            $targetStream = [IO.File]::Create((Join-Path $stage $entry.Value))
            try { $sourceStream.CopyTo($targetStream) } finally { $targetStream.Dispose() }
        } finally { $sourceStream.Dispose() }
    }
} finally { $sdkArchive.Dispose() }

$pageSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Statcollector.html') -Raw -Encoding UTF8
$scriptSource = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Statcollector.js') -Raw -Encoding UTF8
$public = Join-Path $PSScriptRoot '..\public'
$portraits = @{}
foreach ($hero in (Get-Content (Join-Path $public 'draft-assets\heroes.json') -Raw -Encoding UTF8 | ConvertFrom-Json)) {
    $asset = Join-Path $public $hero.image.TrimStart('/')
    $portraits[[string]$hero.id] = @{name=$hero.name; image=('data:image/webp;base64,' + [Convert]::ToBase64String([IO.File]::ReadAllBytes($asset)))}
}
$pageSource = $pageSource.Replace('/*PORTRAITS*/{}', ($portraits | ConvertTo-Json -Depth 3 -Compress))
$png = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot '..\public\deaddock-favicon.png'))
$image = 'data:image/png;base64,' + [Convert]::ToBase64String($png)
$page = Join-Path $dist 'embedded.html'
$pageSource.Replace('src="deaddock-favicon.png"', ('src="' + $image + '"')).Replace('<script src="statcollector.js"></script>', "<script>`n$scriptSource`n</script>") |
    Set-Content -LiteralPath $page -Encoding UTF8

# An ICO entry can hold the same PNG bytes used by the site's favicon.
$icon = Join-Path $dist 'deaddock.ico'
$writer = New-Object IO.BinaryWriter ([IO.File]::Create($icon))
try {
    $writer.Write([UInt16]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]1)
    $writer.Write([byte[]]@(32,32,0,0))
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]$png.Length)
    $writer.Write([UInt32]22)
    $writer.Write($png)
} finally { $writer.Dispose() }

$updateSource = Join-Path $PSScriptRoot 'AppUpdate.cs'
$helper = Join-Path $stage 'UpdateHelper.exe'
& $compiler /nologo /target:winexe /main:UpdateHelper /platform:x64 /codepage:65001 /optimize+ /r:System.Net.Http.dll /r:System.Web.Extensions.dll "/out:$helper" $updateSource
if ($LASTEXITCODE -ne 0) { throw 'Update helper build failed.' }
$exe = Join-Path $stage 'deaddockStatcollector.exe'
$core = Join-Path $stage $components['lib/net462/Microsoft.Web.WebView2.Core.dll']
$forms = Join-Path $stage $components['lib/net462/Microsoft.Web.WebView2.WinForms.dll']
$sources = @('Statcollector.cs', 'DeadlockApi.cs', 'EmbeddedPage.cs', 'HistorySnapshot.cs', 'ReleaseUpdates.cs', 'AppUpdate.cs', 'SteamCache.cs', 'SteamLaunchOptions.cs', 'GameFiles.cs', 'PageHistory.cs', 'LiveReplay.cs', 'SiteRecords.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
& $compiler /nologo /target:winexe /main:Statcollector /platform:x64 /codepage:65001 /optimize+ /r:System.Runtime.dll /r:System.Runtime.WindowsRuntime.dll "/r:$env:WINDIR/System32/WinMetadata/Windows.Foundation.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Globalization.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Graphics.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Media.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Storage.winmd" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Net.Http.dll /r:System.Web.Extensions.dll "/r:$core" "/r:$forms" "/resource:$page,Statcollector.html" "/win32icon:$icon" "/out:$exe" $sources
if ($LASTEXITCODE -ne 0) { throw 'Statcollector build failed.' }

$zip = Join-Path $dist 'deaddockStatcollector-Windows-x64.zip'
$package = @($exe, $helper) + @($components.Values | ForEach-Object { Join-Path $stage $_ })
$standalone = Join-Path $dist $StandaloneName
$resources = @($package | ForEach-Object { "/resource:$_,$(Split-Path -Leaf $_),private" })
$launcher = Join-Path $PSScriptRoot 'Launcher.cs'
& $compiler /nologo /target:winexe /main:Launcher /platform:x64 /codepage:65001 /optimize+ /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll "/win32icon:$icon" "/out:$standalone" $resources $launcher $updateSource
if ($LASTEXITCODE -ne 0) { throw 'Standalone Statcollector build failed.' }
$zipStream = [IO.File]::Create($zip)
$bundle = New-Object IO.Compression.ZipArchive ($zipStream, [IO.Compression.ZipArchiveMode]::Create)
try {
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($bundle, $standalone, 'deaddockStatcollector.exe') | Out-Null
} finally { $bundle.Dispose(); $zipStream.Dispose() }
Get-Item -LiteralPath $standalone, $zip
