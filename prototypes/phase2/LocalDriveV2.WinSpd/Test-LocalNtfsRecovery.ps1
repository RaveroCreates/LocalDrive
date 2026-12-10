# Exercises only the already-verified disposable WinSpd NTFS volume.
param([switch]$KeepMounted, [switch]$RemountOnly)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$cache = Join-Path $root '.pi\research-cache'
$previous = Get-Content -LiteralPath (Join-Path $cache 'winspd-ntfs-live.json') -Raw | ConvertFrom-Json
if ($previous.drive -ne 'PASS') { throw 'Initial disposable NTFS check must pass first' }
$dotnet = Join-Path $cache 'dotnet-10.0.405\dotnet.exe'
$app = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\LocalDriveV2.WinSpd.dll'
$proof = Get-Content -LiteralPath (Join-Path $previous.run 'host.jsonl') -TotalCount 1 | ConvertFrom-Json
$id = [Guid]$proof.volumeId
$tag = 'LDV2-' + $id.ToString('N').Substring(0,10)
$arena = Join-Path $previous.run 'arena'
if ($previous.run -ne (Join-Path $cache $tag) -or $previous.friendlyName -ne "WinSpd $tag" -or $proof.productId -ne $tag) { throw 'Unexpected disposable test identity' }
$env:Path = (Join-Path ${env:ProgramFiles(x86)} 'WinSpd\sys') + ';' + $env:Path
$report = Join-Path $cache 'winspd-ntfs-recovery.json'
$result = [ordered]@{ nativeAcl='NOT RUN'; preallocation='NOT RUN'; randomWrite='NOT RUN'; localRemount='NOT RUN'; cacheBeforeBytes=$previous.allocatedBytes }
$pin = $null
Add-Type -Namespace LocalDriveVerification -Name NtfsProbe -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)]
public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, System.IntPtr security, uint creation, uint flags, System.IntPtr templateFile);
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true)]
public static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code, System.IntPtr i, uint il, System.IntPtr o, uint ol, out uint bytes, System.IntPtr overlapped);
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true)]
public static extern bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle handle);
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true)]
public static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int kind, out Standard info, uint size);
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public struct Standard { public long AllocationSize; public long EndOfFile; public uint NumberOfLinks; public byte DeletePending; public byte Directory; }
'@
function Get-TestDisk {
    $matches = @(Get-Disk | Where-Object { $_.FriendlyName -eq "WinSpd $tag" -and $_.Size -eq $previous.logicalBytes -and $_.UniqueId -like "*$id*" -and !$_.IsBoot -and !$_.IsSystem })
    if ($matches.Count -ne 1) { throw 'Disposable WinSpd disk identity does not match' }
    return $matches[0]
}
function Get-TestPartition($disk) {
    $matches = @(Get-Partition -DiskNumber $disk.Number | Where-Object { $_.Type -eq 'Basic' -and !$_.IsBoot -and !$_.IsSystem -and $_.Guid })
    if ($matches.Count -ne 1) { throw 'Expected exactly one basic partition on the disposable disk' }
    return $matches[0]
}
function Get-Checksum([byte[]]$bytes) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-','') } finally { $hash.Dispose() }
}
try {
    $disk = Get-TestDisk
    $part = Get-TestPartition $disk
    $partGuid = $part.Guid
    $volume = Get-Volume -Partition $part
    $drive = "$($volume.DriveLetter):\"
    if ($volume.FileSystem -ne 'NTFS' -or $drive -ne $previous.letter) { throw 'Drive mapping or NTFS identity changed' }
    if (!$KeepMounted) {
        $owned = Get-CimInstance Win32_Process -Filter "ProcessId = $($previous.hostPid)"
        if (!$owned -or $owned.ExecutablePath -ne $dotnet -or !$owned.CommandLine.Contains($app) -or !$owned.CommandLine.Contains($arena) -or !$owned.CommandLine.Contains($id.ToString())) { throw 'Recorded WinSpd host no longer belongs to this run' }
        $hostProcess = Get-Process -Id $previous.hostPid
    }

    $randomFile = Join-Path $drive ('random-' + $id.ToString('N') + '.bin')
    if ($RemountOnly) {
        if ($KeepMounted) { throw 'RemountOnly and KeepMounted cannot be combined' }
        $checks = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
        if ($checks.nativeAcl -ne 'PASS' -or $checks.preallocation -ne 'PASS' -or $checks.randomWrite -ne 'PASS' -or
            !$checks.randomSha256 -or (Get-FileHash -LiteralPath $randomFile).Hash -ne $checks.randomSha256) { throw 'Recorded local fixture checks did not verify' }
        foreach ($entry in $checks.PSObject.Properties) { $result[$entry.Name] = $entry.Value }
        $randomHash = $checks.randomSha256
    } else {
    $result.nativeAcl = 'FAIL'
    $aclFile = Join-Path $drive ('acl-' + $id.ToString('N') + '.bin')
    $f = [IO.FileStream]::new($aclFile,[IO.FileMode]::CreateNew)
    try { $f.WriteByte(65); $f.Flush($true) } finally { $f.Dispose() }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $savedAcl = Get-Acl -LiteralPath $aclFile
    $testAcl = Get-Acl -LiteralPath $aclFile
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,[Security.AccessControl.FileSystemRights]::ReadData,[Security.AccessControl.AccessControlType]::Deny)
    $testAcl.AddAccessRule($rule)
    $denied = $false
    try {
        Set-Acl -LiteralPath $aclFile -AclObject $testAcl
        try { $null = [IO.File]::ReadAllBytes($aclFile) } catch { if ($_.Exception.GetBaseException() -is [UnauthorizedAccessException]) { $denied = $true } else { throw } }
    } finally { Set-Acl -LiteralPath $aclFile -AclObject $savedAcl }
    if (!$denied -or [IO.File]::ReadAllBytes($aclFile)[0] -ne 65) { throw 'NTFS did not enforce and release the fixture read-deny rule' }
    $result.nativeAcl = 'PASS'

    $result.preallocation = 'FAIL'
    $expected = New-Object byte[] (8 * 1024 * 1024)
    $block = New-Object byte[] 4096
    $rand = [Random]::new(52)
    $stream = [IO.FileStream]::new($randomFile,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
    try {
        $stream.SetLength($expected.Length)
        $stream.Flush($true)
        $allocation = New-Object LocalDriveVerification.NtfsProbe+Standard
        if (![LocalDriveVerification.NtfsProbe]::GetFileInformationByHandleEx($stream.SafeFileHandle,1,[ref]$allocation,24) -or
            $allocation.AllocationSize -lt $expected.Length -or $allocation.EndOfFile -ne $expected.Length) { throw 'Windows did not report the requested NTFS file allocation' }
        $result.preallocation = 'PASS'
        $result.preallocatedBytes = $allocation.AllocationSize
        $result.randomWrite = 'FAIL'
        $total = [Diagnostics.Stopwatch]::StartNew()
        for ($i=0; $i -lt 16; $i++) {
            $offset = 4096 * $rand.Next(0,2048)
            $rand.NextBytes($block)
            [Array]::Copy($block,0,$expected,$offset,$block.Length)
            $stream.Position = $offset
            $stream.Write($block,0,$block.Length)
            $stream.Flush($true)
        }
        $result.randomWriteMilliseconds = [Math]::Round($total.Elapsed.TotalMilliseconds,2)
        $result.randomWrites = 16
    } finally { $stream.Dispose() }
    $randomHash = Get-Checksum $expected
    if ((Get-FileHash -LiteralPath $randomFile).Hash -ne $randomHash) { throw 'Random write checksum differed' }
    $result.randomWrite = 'PASS'
    $result.randomSha256 = $randomHash
    }
    if ($KeepMounted) { return }

    $result.localRemount = 'FAIL'
    $confirmDisk = Get-TestDisk
    $confirmPart = Get-TestPartition $confirmDisk
    if ($confirmDisk.UniqueId -ne $disk.UniqueId -or $confirmDisk.Path -ne $disk.Path -or $confirmPart.Guid -ne $partGuid -or $confirmPart.DriveLetter -ne $part.DriveLetter) { throw 'Device identity changed before dismount' }
    $devicePath = "\\.\$($part.DriveLetter):"
    $pin = [LocalDriveVerification.NtfsProbe]::CreateFile($devicePath,3221225472,3,[IntPtr]::Zero,3,0,[IntPtr]::Zero)
    if ($pin.IsInvalid) { throw "Volume handle unavailable, Win32 $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
    $count = [uint32]0
    if (![LocalDriveVerification.NtfsProbe]::DeviceIoControl($pin,0x00090018,[IntPtr]::Zero,0,[IntPtr]::Zero,0,[ref]$count,[IntPtr]::Zero)) { throw 'Cannot exclusively lock the disposable volume; it was not dismounted' }
    if (![LocalDriveVerification.NtfsProbe]::FlushFileBuffers($pin)) { throw 'Volume flush failed; host was left running' }
    if (![LocalDriveVerification.NtfsProbe]::DeviceIoControl($pin,0x00090020,[IntPtr]::Zero,0,[IntPtr]::Zero,0,[ref]$count,[IntPtr]::Zero)) { throw 'Volume dismount failed; host was left running' }
    $hostProcess.Kill()
    if (!$hostProcess.WaitForExit(5000)) { throw 'Owned V2 host did not exit after dismount' }
    $pin.Dispose(); $pin = $null
    Start-Sleep -Milliseconds 800
    $reopen = Start-Process -FilePath $dotnet -ArgumentList @($app,'open',$arena,$id.ToString(),$previous.logicalBytes,$previous.configuredCacheBytes) `
        -RedirectStandardOutput (Join-Path $previous.run 'reopen.jsonl') -RedirectStandardError (Join-Path $previous.run 'reopen.err') -PassThru
    $after = $null
    for ($i=0; $i -lt 25 -and !$reopen.HasExited; $i++) {
        try { $after = Get-TestDisk; $newPart = Get-TestPartition $after; break } catch { Start-Sleep -Milliseconds 500 }
    }
    if (!$after -or !$newPart -or $reopen.HasExited) { throw 'Windows did not detect the reopened WinSpd partition' }
    if ($newPart.Guid -ne $partGuid) { throw 'Reopened partition GUID did not match' }
    if (!$newPart.DriveLetter) { Add-PartitionAccessPath -InputObject $newPart -AssignDriveLetter; $newPart = Get-TestPartition (Get-TestDisk) }
    $newVolume = Get-Volume -Partition $newPart
    if ($newVolume.FileSystem -ne 'NTFS' -or !$newVolume.DriveLetter) { throw 'Reopened partition is not an accessible NTFS drive' }
    $newDrive = "$($newVolume.DriveLetter):\"
    $newFile = Join-Path $newDrive (Split-Path -Leaf $randomFile)
    $originalFile = Join-Path $newDrive ('write-check-' + $id.ToString('N') + '.bin')
    if ((Get-FileHash -LiteralPath $newFile).Hash -ne $randomHash -or (Get-FileHash -LiteralPath $originalFile).Hash -ne $previous.sha256) {
        throw 'NTFS file hashes failed after reopening the arena and WinSpd device'
    }
    $result.localRemount = 'PASS'
    $result.randomSha256 = $randomHash
    $result.cacheAfterBytes = (Get-Content -LiteralPath (Join-Path $previous.run 'reopen.jsonl') -TotalCount 1 | ConvertFrom-Json).allocated
    $result.letter = $newDrive
    $result.hostPid = $reopen.Id
} catch {
    $result.failure = $_.Exception.Message
    exit 1
} finally {
    if ($pin) { $pin.Dispose() }
    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $report -Encoding UTF8
}
