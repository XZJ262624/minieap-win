[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\x64\PanelV33'), [switch]$IncludeTests)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$folder = New-Item -ItemType Directory -Force -Path $OutputDirectory
$output = Join-Path $folder.FullName 'NetworkPanel.exe'
$sources = 'Session.cs','LocalStatus.cs','Metrics.cs','History.cs','Devices.cs','Recovery.cs','Network.cs','Panel.cs','Pages.cs','Feed.cs','TrayLink.cs','Program.cs' |
    ForEach-Object { Join-Path $PSScriptRoot "NetworkPanel\$_" }
$options = '/nologo','/platform:x64','/optimize+','/codepage:65001','/r:Microsoft.CSharp.dll','/r:System.ServiceProcess.dll','/r:System.Web.Extensions.dll','/r:System.Windows.Forms.dll','/r:System.Management.dll'
& $compiler @options /target:exe "/out:$output" @sources
if ($LASTEXITCODE -ne 0) { throw 'NetworkPanel x64 build failed.' }
Write-Host "Built $output"

$tray = Join-Path $folder.FullName 'NetworkTray.exe'
$options += '/r:System.Drawing.dll'
$sources += 'TrayHealth.cs','TraySettings.cs','Tray.cs' | ForEach-Object { Join-Path $PSScriptRoot "NetworkPanel\$_" }
& $compiler @options /target:winexe /main:MiniEapPanel.TrayProgram "/out:$tray" @sources
if ($LASTEXITCODE) { throw 'NetworkTray x64 build failed.' }
Write-Host "Built $tray"

if ($IncludeTests) {
    $test = Join-Path $folder.FullName 'panel-tests.exe'
    & $compiler @options /target:exe /main:PanelTests "/out:$test" @sources "$PSScriptRoot\..\tests\panel_smoke.cs" "$PSScriptRoot\..\tests\tray_smoke.cs" "$PSScriptRoot\..\tests\panel33_smoke.cs"
    if ($LASTEXITCODE) { throw 'Could not compile panel tests.' }
}
