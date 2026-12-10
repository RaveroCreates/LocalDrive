# This check formats only a fresh, uniquely identified disk exposed by the owned V2 process.
param([switch]$Resume)
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this check in an elevated PowerShell.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$cache = Join-Path $root '.pi\research-cache'
$dotnet = Join-Path $cache 'dotnet-10.0.405\dotnet.exe'
$app = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\LocalDriveV2.WinSpd.dll'
$winSpd = Join-Path ${env:ProgramFiles(x86)} 'WinSpd\sys'
$env:Path = $winSpd + ';' + $env:Path
$report = Join-Path $cache 'winspd-ntfs-live.json'
$logical = 1073741824
$budget = 134217728
if ($Resume) {
    $previous = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
    if ($previous.diskDetected -ne 'PASS' -or $previous.ntfs -ne 'FAIL' -or !$previous.hostPid -or $previous.logicalBytes -ne $logical) {
        throw 'No matching unfinished disposable disk check to resume'
    }
    $oldDir = Split-Path -Leaf $previous.run
    if ($oldDir -notmatch '^LDV2-[0-9a-f]{10}$' -or $previous.run -ne (Join-Path $cache $oldDir)) { throw 'Unexpected resume path' }
    $hostInfo = Get-Content -LiteralPath (Join-Path $previous.run 'host.jsonl') -TotalCount 1 | ConvertFrom-Json
    $volume = [guid]$hostInfo.volumeId
} else { $volume = New-Guid }
$product = 'LDV2-' + $volume.ToString('N').Substring(0,10)
$label = 'V2-' + $volume.ToString('N').Substring(0,8)
$run = Join-Path $cache $product
if ($Resume) {
    if ($run -ne $previous.run -or $hostInfo.productId -ne $product -or $hostInfo.logical -ne $logical -or $hostInfo.budget -ne $budget) { throw 'Host identity does not match the recorded run' }
} else { New-Item -ItemType Directory -Path $run | Out-Null }
$arena = Join-Path $run 'arena'
$result = [ordered]@{ diskDetected='FAIL'; ntfs='NOT RUN'; drive='NOT RUN'; logicalBytes=$logical; configuredCacheBytes=$budget; run=$run }
$pin = $null
$diskProcess = $null
$identity = $null
Add-Type -Namespace LocalDriveVerification -Name DiskHandle -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)]
public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, System.IntPtr security, uint creation, uint flags, System.IntPtr templateFile);
'@

function Assert-CurrentDisk {
    $diskProcess.Refresh()
    if ($diskProcess.HasExited -or $diskProcess.StartTime -ne $processStart -or $pin.IsInvalid -or $pin.IsClosed) { throw 'Owned disk host or device handle is no longer live' }
    $same = @(Get-Disk -UniqueId $identity.UniqueId)
    if ($same.Count -ne 1 -or $same[0].Path -ne $identity.Path -or $same[0].Number -ne $identity.Number -or
        $same[0].FriendlyName -ne $identity.FriendlyName -or $same[0].Size -ne $logical -or $same[0].IsBoot -or $same[0].IsSystem) {
        throw 'WinSpd device identity changed; no destructive action is safe'
    }
    return $same[0]
}

try {
    if ($Resume) {
        $diskProcess = Get-Process -Id $previous.hostPid
        $owned = Get-CimInstance Win32_Process -Filter "ProcessId = $($diskProcess.Id)"
        if ($owned.ExecutablePath -ne $dotnet -or !$owned.CommandLine.Contains($app) -or !$owned.CommandLine.Contains($arena) -or !$owned.CommandLine.Contains($volume.ToString())) {
            throw 'Recorded host process is not the original disposable disk owner'
        }
        $before = @()
    } else {
        $before = @(Get-Disk | ForEach-Object UniqueId)
        $diskProcess = Start-Process -FilePath $dotnet -ArgumentList @($app,'create',$arena,$volume.ToString(),$logical,$budget) `
            -RedirectStandardOutput (Join-Path $run 'host.jsonl') -RedirectStandardError (Join-Path $run 'host.err') -PassThru
    }
    $processStart = $diskProcess.StartTime
    $disks = @()
    for ($i=0; $i -lt 20 -and !$diskProcess.HasExited; $i++) {
        $disks = @(Get-Disk | Where-Object { $_.FriendlyName -eq "WinSpd $product" -and $_.Size -eq $logical -and $_.UniqueId -and $_.UniqueId -notin $before -and !$_.IsBoot -and !$_.IsSystem })
        if ($disks.Count) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($disks.Count -ne 1) {
        if ($diskProcess.HasExited) { throw "Engine host exited $($diskProcess.ExitCode): $(Get-Content -LiteralPath (Join-Path $run 'host.err') -Raw)" }
        throw 'Windows did not expose one disk with the new WinSpd product ID and exact capacity'
    }
    $identity = $disks[0]
    $result.diskDetected = 'PASS'
    $result.friendlyName = $identity.FriendlyName
    $result.hostPid = $diskProcess.Id
    $result.allocatedBytes = (Get-Content -LiteralPath (Join-Path $run 'host.jsonl') -TotalCount 1 | ConvertFrom-Json).allocated
    if (!$identity.Path -or $identity.UniqueId -notlike "*$volume*" -or (!$Resume -and ($identity.PartitionStyle -ne 'RAW' -or $identity.NumberOfPartitions -ne 0))) {
        throw 'Expected a fresh owned disk with matching volume GUID and device interface path; refuse formatting'
    }
    $pin = [LocalDriveVerification.DiskHandle]::CreateFile($identity.Path, 0, 7, [IntPtr]::Zero, 3, 0, [IntPtr]::Zero)
    if ($pin.IsInvalid) { throw "Could not retain the disk device handle (Win32 $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))" }
    $current = Assert-CurrentDisk
    $result.ntfs = 'FAIL'
    if (!$Resume) {
        if ($current.PartitionStyle -ne 'RAW' -or $current.NumberOfPartitions -ne 0) { throw 'Disk is no longer freshly RAW' }
        Initialize-Disk -InputObject $current -PartitionStyle GPT -Confirm:$false | Out-Null
        $current = Assert-CurrentDisk
        if ($current.PartitionStyle -ne 'GPT') { throw 'GPT initialization did not verify' }
        $partition = New-Partition -DiskPath $current.Path -UseMaximumSize -AssignDriveLetter
        $current = Assert-CurrentDisk
    }
    # Read-only lookup by the validated disk number; all destructive operations use the pinned path or partition object.
    $parts = @(Get-Partition -DiskNumber $current.Number | Where-Object Type -eq 'Basic')
    if ($parts.Count -ne 1 -or !$parts[0].UniqueId -or $parts[0].IsBoot -or $parts[0].IsSystem -or !$parts[0].DriveLetter -or
        (!$Resume -and ($parts[0].UniqueId -ne $partition.UniqueId -or $parts[0].DriveLetter -ne $partition.DriveLetter))) {
        throw 'New partition did not revalidate against the same disposable disk'
    }
    $partition = $parts[0]
    $observedVolume = Get-Volume -Partition $partition
    if ($Resume -and $observedVolume.FileSystem -eq 'NTFS') {
        # Windows or the operator may have formatted this exact test partition already.
        $formatted = $observedVolume
        $result.formatEvidence = 'Existing NTFS observed on the owned test partition; not reformatted'
    } else {
        if ($observedVolume.FileSystem -and $observedVolume.FileSystem -notin @('RAW','Unknown')) { throw 'Refusing to format a partition that already has a filesystem' }
        $null = Assert-CurrentDisk
        $formatted = Format-Volume -Partition $partition -FileSystem NTFS -NewFileSystemLabel $label -AllocationUnitSize 4096 -NoTrim -Confirm:$false
        if ($formatted.FileSystemLabel -ne $label) { throw 'Fresh NTFS volume label did not match the test run' }
        $result.formatEvidence = 'Native Windows Format-Volume succeeded'
    }
    $null = Assert-CurrentDisk
    if ($formatted.FileSystem -ne 'NTFS' -or $formatted.DriveLetter -ne $partition.DriveLetter) { throw 'NTFS result did not match the intended partition' }
    $result.ntfs = 'PASS'
    $result.drive = 'FAIL'
    $drive = "$($partition.DriveLetter):\"
    $result.letter = $drive
    $fixture = Join-Path $drive ("write-check-" + $volume.ToString('N') + '.bin')
    $bytes = New-Object byte[] (1024 * 1024)
    [Random]::new(417).NextBytes($bytes)
    $expected = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)).Replace('-','')
    $time = [Diagnostics.Stopwatch]::StartNew()
    $stream = [IO.FileStream]::new($fixture,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    $result.writeMilliseconds = [Math]::Round($time.Elapsed.TotalMilliseconds,2)
    $time.Restart()
    $actual = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash
    $result.readAndHashMilliseconds = [Math]::Round($time.Elapsed.TotalMilliseconds,2)
    if ($actual -ne $expected) { throw 'Mounted file checksum did not match' }
    $result.drive = 'PASS'
    $result.verifiedBytes = $bytes.Length
    $result.sha256 = $actual
} catch {
    $result.failure = $_.Exception.Message
    exit 1
} finally {
    if ($pin) { $pin.Dispose() }
    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $report -Encoding UTF8
}
