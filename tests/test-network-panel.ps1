[CmdletBinding()]
param([string]$OutputDirectory, [switch]$ReusePacketFixture, [switch]$IncludeHandoff)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root '.local-validation\panel-test' }
$dir = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName

& (Join-Path $root 'windows\Build-NetworkPanel.ps1') -OutputDirectory $dir -IncludeTests
$packets = Join-Path $dir 'packets'
$driver = Join-Path $dir 'panel-console-driver.exe'
if (-not $ReusePacketFixture) {
    & (Join-Path $PSScriptRoot 'test-packets.ps1') -OutputDirectory $packets
    & cl.exe /nologo /TC /utf-8 /W4 /O2 /GS /MD "/Fo$dir\panel-driver.obj" "/Fe$driver" "$PSScriptRoot\launcher_console_driver.c" /link User32.lib
    if ($LASTEXITCODE) { throw 'Could not build panel console driver.' }
}
$test = Join-Path $dir 'panel-tests.exe'
& $test (Join-Path $packets 'packet-smoke.exe')
if ($LASTEXITCODE) { throw 'Panel integration failed.' }
& $test --tray-tests
if ($LASTEXITCODE) { throw 'Tray integration failed.' }
& $test --panel33
if ($LASTEXITCODE) { throw 'Panel V3.3 regression failed.' }
if ($IncludeHandoff) {
    foreach ($shell in @("$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe", (Get-Command pwsh.exe).Source)) {
        & $test --handoff $shell (Join-Path $root 'windows\Start-SCNUNET.ps1')
        if ($LASTEXITCODE) { throw 'Offline launcher handoff failed.' }
    }
}

$panel = Join-Path $dir 'NetworkPanel.exe'
foreach ($case in 'ok','offline','auth','failed','unknown','dns','web','403','ping','wake','proxy','shared','loss') {
    $frame = & $panel --demo $case --snapshot
    if ($LASTEXITCODE -or $frame.Count -lt 8 -or ($frame -join '').Contains('[C]')) { throw "Invalid demo frame: $case" }
}
Write-Host 'PASS: all thirteen demo snapshots, no production task, adapter or network used.'
foreach ($quit in 'Q','Ctrl+C') {
    & $driver --panel $panel $quit
    if ($LASTEXITCODE) { throw "Panel console failed: $quit" }
}

# Exercise both marker states on isolated copies and an inert command file.
foreach ($automatic in $false,$true) {
    $folder = (New-Item -ItemType Directory -Path (Join-Path $dir ([guid]::NewGuid().ToString('N')))).FullName
    $copy = Join-Path $folder 'Start-SCNUNET.ps1'
    Copy-Item -LiteralPath (Join-Path $root 'windows\Start-SCNUNET.ps1') -Destination $copy
    if ($automatic) { New-Item -ItemType File -Path (Join-Path $folder 'SCNUNET.autoconnect') | Out-Null }
    $stub = Join-Path $folder 'panel-launcher-fixture.cmd'
    Set-Content -LiteralPath $stub -Encoding ascii -Value '@echo FIXTURE_STARTED', '@exit /b 0'
    $conf = New-Item -ItemType File -Path (Join-Path $folder 'empty.conf')
    $result = 'N' | powershell.exe -NoProfile -ExecutionPolicy Bypass -File $copy -MiniEapPath $stub -ConfigPath $conf.FullName -PidFilePath "$folder\dummy.pid"
    if ($LASTEXITCODE -or (($result -join ' ').Contains('FIXTURE_STARTED') -ne $automatic)) { throw "Marker regression: $automatic" }
}
Write-Host 'PASS: isolated launcher, N skips without marker, marker skips prompt and runs stub.'
