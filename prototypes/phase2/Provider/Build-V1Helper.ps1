$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$cache = Join-Path $root '.pi\research-cache'
$pin = '56bf13885494819bc801302ddf881279bdac7262'
$source = Join-Path $cache "rclone-extra\rclone-extra-$pin"
$lock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'dependencies.lock.json') -Raw | ConvertFrom-Json
$sourceFiles = @{
    'go.mod' = 'go.mod'; 'COPYING' = 'COPYING'; 'terabox.go' = 'backend/terabox/terabox.go';
    'terabox-api.go' = 'backend/terabox/api.go'; 'terabox-util.go' = 'backend/terabox/util.go'
}
foreach ($name in $sourceFiles.Keys) {
    $path = Join-Path $source $sourceFiles[$name]
    if (!(Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $lock.sourceHashes.$name) {
        throw "Pinned source missing or changed: $name. See Provider/README.md."
    }
}
$overlay = Join-Path $cache 'terabox-v1-overlay.json'
$modfile = Join-Path $cache 'terabox-v1.mod'
$sum = Join-Path $cache 'terabox-v1.sum'
$virtual = Join-Path $source 'backend\terabox\localdrive_verify.go'
$files = @{ Replace = @{ $virtual = (Join-Path $PSScriptRoot 'v1_login_overlay.go.txt') } }
[IO.File]::WriteAllText($overlay, ($files | ConvertTo-Json -Depth 4))
$module = 'module localdrivev2/terabox-helper', 'go 1.26.0', 'require github.com/rclone/rclone v0.0.0', ('replace github.com/rclone/rclone => "' + $source.Replace('\','/') + '"')
[IO.File]::WriteAllLines($modfile, $module)
Copy-Item -LiteralPath (Join-Path $source 'go.sum') -Destination $sum -Force
Push-Location $PSScriptRoot
try {
    & go build -mod=mod "-modfile=$modfile" "-overlay=$overlay" -tags v1backend -trimpath -o (Join-Path $cache 'terabox-helper-v1-flow.exe') .
    if ($LASTEXITCODE -ne 0) { throw "Pinned-backend helper build failed: $LASTEXITCODE" }
} finally { Pop-Location }
