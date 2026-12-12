[CmdletBinding()]
param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\x64\Panel'))

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$folder = New-Item -ItemType Directory -Force -Path $OutputDirectory
$output = Join-Path $folder.FullName 'NetworkPanel.exe'
$sources = 'Session.cs','Network.cs','Panel.cs','Program.cs' | ForEach-Object { Join-Path $PSScriptRoot "NetworkPanel\$_" }
& $compiler /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 /r:Microsoft.CSharp.dll "/out:$output" @sources
if ($LASTEXITCODE -ne 0) { throw 'NetworkPanel x64 build failed.' }
Write-Host "Built $output"
