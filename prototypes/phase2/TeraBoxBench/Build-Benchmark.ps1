$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$cache = Join-Path $root '.pi\research-cache'
$pin = '56bf13885494819bc801302ddf881279bdac7262'
$source = Join-Path $cache "rclone-extra\rclone-extra-$pin"
$lock = Get-Content -LiteralPath (Join-Path $root 'prototypes\phase2\Provider\dependencies.lock.json') -Raw | ConvertFrom-Json
foreach ($pair in @(@('go.mod','go.mod'),@('COPYING','COPYING'),@('terabox.go','backend/terabox/terabox.go'),@('terabox-api.go','backend/terabox/api.go'),@('terabox-util.go','backend/terabox/util.go'))) {
    $file = Join-Path $source $pair[1]
    if (!(Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $lock.sourceHashes.($pair[0])) { throw "Pinned backend mismatch: $($pair[0])" }
}
$out = Join-Path $cache 'terabox-benchmark'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$overlay = Join-Path $out 'overlay.json'
$virtual = Join-Path $source 'backend\terabox\benchmark_bridge.go'
[IO.File]::WriteAllText($overlay, (@{ Replace = @{ $virtual = (Join-Path $PSScriptRoot 'backend_bridge.go.txt') } } | ConvertTo-Json -Depth 4))
$modfile = Join-Path $out 'benchmark.mod'
$sum = Join-Path $out 'benchmark.sum'
$module = 'module localdrivev2/terabox-benchmark', 'go 1.26.0', 'require github.com/rclone/rclone v0.0.0', ('replace github.com/rclone/rclone => "' + $source.Replace('\','/') + '"')
[IO.File]::WriteAllLines($modfile, $module)
Copy-Item -LiteralPath (Join-Path $source 'go.sum') -Destination $sum -Force
Push-Location $PSScriptRoot
try {
    & go test -count=1 -mod=mod "-modfile=$modfile" "-overlay=$overlay" .
    if ($LASTEXITCODE -ne 0) { throw "Benchmark tests failed: $LASTEXITCODE" }
    & go build -mod=mod "-modfile=$modfile" "-overlay=$overlay" -trimpath -o (Join-Path $out 'terabox-benchmark.exe') .
    if ($LASTEXITCODE -ne 0) { throw "Benchmark build failed: $LASTEXITCODE" }
} finally { Pop-Location }
