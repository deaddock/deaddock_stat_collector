param([switch]$Ui, [string]$StandaloneName = 'deaddockStatcollector.exe')
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build.ps1') -StandaloneName $StandaloneName | Out-Null
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$stage = Join-Path $PSScriptRoot 'dist\app'
$core = Join-Path $stage 'Microsoft.Web.WebView2.Core.dll'
$forms = Join-Path $stage 'Microsoft.Web.WebView2.WinForms.dll'
$runner = Join-Path $stage 'Smoke.exe'
$sources = @('Statcollector.cs', 'SteamCache.cs', 'SteamLaunchOptions.cs', 'GameFiles.cs', 'PageHistory.cs', 'LiveReplay.cs', 'SiteRecords.cs', 'DeadlockApi.cs', 'EmbeddedPage.cs', 'HistorySnapshot.cs', 'ReleaseUpdates.cs', 'AppUpdate.cs', 'tests\Smoke.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
& $compiler /nologo /target:exe /platform:x64 /main:Smoke /r:System.Runtime.dll /r:System.Runtime.WindowsRuntime.dll "/r:$env:WINDIR/System32/WinMetadata/Windows.Foundation.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Globalization.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Graphics.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Media.winmd" "/r:$env:WINDIR/System32/WinMetadata/Windows.Storage.winmd" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Net.Http.dll /r:System.Web.Extensions.dll "/r:$core" "/r:$forms" "/out:$runner" $sources
if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
& $runner
if ($LASTEXITCODE -ne 0) { throw 'Statcollector smoke tests failed.' }
$updateTests = Join-Path $stage 'UpdateTests.exe'
& $compiler /nologo /codepage:65001 /main:UpdateTests /r:System.Net.Http.dll /r:System.Web.Extensions.dll "/out:$updateTests" (Join-Path $PSScriptRoot 'AppUpdate.cs') (Join-Path $PSScriptRoot 'tests\UpdateTests.cs')
if ($LASTEXITCODE -ne 0) { throw 'Update tests build failed.' }
& $updateTests
if ($LASTEXITCODE -ne 0) { throw 'Update tests failed.' }
if ($Ui) {
    $uiRunner = Join-Path $stage 'UiSmoke.exe'
    $uiSource = Join-Path $PSScriptRoot 'tests\UiSmoke.cs'
    $pageSource = Join-Path $PSScriptRoot 'EmbeddedPage.cs'
    & $compiler /nologo /target:exe /platform:x64 /codepage:65001 /r:System.Drawing.dll /r:System.Windows.Forms.dll "/r:$core" "/r:$forms" "/out:$uiRunner" $uiSource $pageSource
    if ($LASTEXITCODE -ne 0) { throw 'UI test build failed.' }
    $dist = Join-Path $PSScriptRoot 'dist'
    & $uiRunner (Join-Path $dist 'embedded.html') (Join-Path $dist ('ui-test-profile-' + [Guid]::NewGuid().ToString('N')))
    if ($LASTEXITCODE -ne 0) { throw 'WebView2 smoke tests failed.' }
}
