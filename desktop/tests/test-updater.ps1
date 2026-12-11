$ErrorActionPreference='Stop'
$desktop=Split-Path $PSScriptRoot -Parent
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$root=Join-Path $desktop ('dist\update-integration-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$helper=Join-Path $desktop 'dist\app\UpdateHelper.exe'
$empty=Join-Path $root 'empty'
[IO.File]::WriteAllText($empty,'fixture')
foreach($mode in @('OLD','NEW','FAIL','HANG')) {
    $child=Join-Path $root ($mode+'-child.exe')
    & $compiler /nologo /target:winexe "/define:$mode" "/out:$child" (Join-Path $PSScriptRoot 'UpdateFixture.cs')
    if($LASTEXITCODE -ne 0) {throw 'Fixture build failed'}
    $resources=@("/resource:$child,deaddockStatcollector.exe", "/resource:$helper,UpdateHelper.exe")
    foreach($name in @('Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll','WebView2-LICENSE.txt')) {
        $resources+="/resource:$empty,$name"
    }
    & $compiler /nologo /target:winexe /main:Launcher /r:System.Windows.Forms.dll /r:System.Net.Http.dll /r:System.Web.Extensions.dll "/out:$(Join-Path $root ($mode+'.exe'))" $resources (Join-Path $desktop 'Launcher.cs') (Join-Path $desktop 'AppUpdate.cs')
    if($LASTEXITCODE -ne 0) {throw 'Launcher fixture build failed'}
}
foreach($mode in @('NEW','FAIL','HANG')) {
    $case=Join-Path $root $mode
    New-Item -ItemType Directory -Path $case | Out-Null
    $transaction=Join-Path $case ('.deaddock-update-'+[guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $transaction | Out-Null
    $target=Join-Path $case 'collector.exe'
    Copy-Item -LiteralPath (Join-Path $root 'OLD.exe') -Destination $target
    Copy-Item -LiteralPath (Join-Path $root ($mode+'.exe')) -Destination (Join-Path $transaction 'new.exe')
    Copy-Item -LiteralPath $helper -Destination $transaction
    $oldHash=(Get-FileHash $target).Hash
    $newHash=(Get-FileHash (Join-Path $transaction 'new.exe')).Hash
    @{Target=$target;Hash=$newHash;Tag='v9999.0.0';Parent=0}|ConvertTo-Json|Set-Content (Join-Path $transaction 'job.json') -Encoding UTF8
    [IO.File]::WriteAllText((Join-Path $case 'trigger.txt'),$transaction)
    [IO.File]::WriteAllText((Join-Path $case 'settings-and-records.txt'),'unchanged')
    $info=New-Object Diagnostics.ProcessStartInfo $target
    $info.UseShellExecute=$false
    $info.CreateNoWindow=$true
    $info.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $info.EnvironmentVariables['DEADDOCK_TEST_ROOT']=$case
    $process=[Diagnostics.Process]::Start($info)
    if(-not $process.WaitForExit(10000)) {throw 'Original launcher did not exit'}
    $deadline=[datetime]::UtcNow.AddSeconds(80)
    $marker=Join-Path $case $(if($mode -eq 'NEW') {'new-started.txt'} else {'old-started.txt'})
    while([datetime]::UtcNow -lt $deadline -and ((Test-Path $transaction) -or -not (Test-Path $marker))) {Start-Sleep -Milliseconds 200}
    if(-not (Test-Path $marker)) {throw "$mode did not restart"}
    if(Test-Path $transaction) {throw "$mode temporary files were not cleaned"}
    $expected=if($mode -eq 'NEW') {$newHash} else {$oldHash}
    if((Get-FileHash $target).Hash -ne $expected) {throw "$mode wrong executable restored"}
    if([IO.File]::ReadAllText((Join-Path $case 'settings-and-records.txt')) -ne 'unchanged') {throw 'App data changed'}
    Write-Output "PASS real launcher/helper: $mode, restart, EXE hash, backup/temp cleanup, settings preservation"
}
Write-Output "Fixture artifacts: $root"
