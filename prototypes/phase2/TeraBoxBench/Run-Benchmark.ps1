$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
& (Join-Path $PSScriptRoot 'Build-Benchmark.ps1')
if ($LASTEXITCODE -ne 0) { throw 'Benchmark helper build failed' }
$cache = Join-Path $root '.pi\research-cache\terabox-benchmark'
$app = Join-Path $cache 'auth-app'
New-Item -ItemType Directory -Force -Path $app | Out-Null
$dotnet = Join-Path $root '.pi\research-cache\dotnet-10.0.405\dotnet.exe'
& $dotnet build (Join-Path $PSScriptRoot 'AuthBridge.csproj') -c Release -o $app
if ($LASTEXITCODE -ne 0) { throw 'Private authentication bridge build failed' }
$out = Join-Path $root '.pi\research-cache\terabox-stress'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$process = Start-Process -FilePath $dotnet -ArgumentList @((Join-Path $app 'AuthBridge.dll'), (Join-Path $cache 'terabox-benchmark.exe'), $out) -PassThru
Write-Output "Authentication window PID: $($process.Id)"
Write-Output "Sanitized benchmark evidence directory: $out"
