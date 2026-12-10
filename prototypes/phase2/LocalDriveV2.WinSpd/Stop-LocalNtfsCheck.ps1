param([Parameter(Mandatory)][ValidatePattern('^LDV2-[a-f0-9]{10}$')][string]$Product,[switch]$Restored,[switch]$OnDemand,[switch]$Writable)
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run in an elevated Windows PowerShell.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$cache = Join-Path $root '.pi\research-cache'
$run = Join-Path $cache $Product
$info = Get-Content -LiteralPath (Join-Path $run 'host.jsonl') -TotalCount 1 | ConvertFrom-Json
$id = [guid]$info.volumeId
if (@(@($Restored,$OnDemand,$Writable) | Where-Object { $_ }).Count -gt 1) { throw 'Select one arena to dismount.' }
$arena = Join-Path $run $(if ($OnDemand) { 'on-demand-cache' } elseif ($Restored) { 'restored-arena' } elseif ($Writable) { 'writable-cache' } else { 'arena' })
$exe = Join-Path $cache 'dotnet-10.0.405\dotnet.exe'
$app = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\LocalDriveV2.WinSpd.dll'
if ($info.productId -ne $Product -or $Product -ne ('LDV2-' + $id.ToString('N').Substring(0,10))) { throw 'Invalid test run identity.' }
function Get-OwnedDisk {
    $disks = @(Get-Disk | Where-Object { $_.FriendlyName -eq "WinSpd $Product" -and $_.Size -eq $info.logical -and $_.UniqueId -like "*$id*" -and !$_.IsBoot -and !$_.IsSystem })
    if ($disks.Count -ne 1) { throw 'Expected exactly one matching disposable WinSpd disk.' }
    return $disks[0]
}
$hosts = @(Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" | Where-Object {
    $_.ExecutablePath -eq $exe -and $_.CommandLine -and $_.CommandLine.Contains($app) -and $_.CommandLine.Contains($arena) -and $_.CommandLine.Contains($id.ToString())
})
if ($hosts.Count -ne 1) { throw 'Expected exactly one owned V2 disk host.' }
$process = Get-Process -Id $hosts[0].ProcessId
$disk = Get-OwnedDisk
$parts = @(Get-Partition -DiskNumber $disk.Number | Where-Object { $_.Type -eq 'Basic' -and $_.Guid -and !$_.IsBoot -and !$_.IsSystem })
if ($parts.Count -ne 1) { throw 'Expected one disposable basic partition.' }
$part = $parts[0]
if ($Writable -and $part.IsOffline -and !$part.AccessPaths -and !$part.DriveLetter) {
    $current = Get-OwnedDisk
    $currentPartition = @(Get-Partition -DiskNumber $current.Number | Where-Object { $_.Guid -eq $part.Guid -and $_.IsOffline -and !$_.AccessPaths -and !$_.DriveLetter })
    if ($current.Path -ne $disk.Path -or $currentPartition.Count -ne 1 -or $process.HasExited) { throw 'Offline volume identity changed.' }
    $process.Kill()
    if (!$process.WaitForExit(5000)) { throw 'The offline host did not exit.' }
    "Stopped the already-offline disposable WinSpd disk ($Product); dirty arena preserved."
    return
}
$volume = Get-Volume -Partition $part
if (!$volume.DriveLetter -or $volume.FileSystem -ne 'NTFS' -or $volume.DriveLetter -ne $part.DriveLetter) { throw 'Expected a mounted disposable NTFS volume.' }
Add-Type -Namespace LocalDriveVerification -Name StopVolume -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)]
public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, System.IntPtr security, uint creation, uint flags, System.IntPtr template);
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true)]
public static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code, System.IntPtr i, uint il, System.IntPtr o, uint ol, out uint bytes, System.IntPtr overlapped);
[System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError=true)]
public static extern bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle handle);
'@
$access = if ($OnDemand) {
    if (!$disk.IsReadOnly -or !$hosts[0].CommandLine.Contains(' cloud-read ')) { throw 'Expected an owned read-only cloud host.' }
    [uint32]2147483648
} else { [uint32]3221225472 }
$handle = [LocalDriveVerification.StopVolume]::CreateFile("\\.\$($volume.DriveLetter):",$access,3,[IntPtr]::Zero,3,0,[IntPtr]::Zero)
try {
    if ($handle.IsInvalid) { throw "Unable to open the disposable volume: Win32 $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
    $current = Get-OwnedDisk
    $same = @(Get-Partition -DiskNumber $current.Number | Where-Object { $_.Guid -eq $part.Guid -and $_.DriveLetter -eq $part.DriveLetter -and !$_.IsBoot -and !$_.IsSystem })
    if ($disk.Path -ne $current.Path -or $disk.UniqueId -ne $current.UniqueId -or $same.Count -ne 1 -or $process.HasExited) { throw 'Volume identity changed.' }
    $bytes = [uint32]0
    if (![LocalDriveVerification.StopVolume]::DeviceIoControl($handle,0x90018,[IntPtr]::Zero,0,[IntPtr]::Zero,0,[ref]$bytes,[IntPtr]::Zero)) { throw 'Unable to lock disposable volume; host was not stopped.' }
    if (!$OnDemand -and ![LocalDriveVerification.StopVolume]::FlushFileBuffers($handle)) { throw 'Flush failed; host was not stopped.' }
    if (![LocalDriveVerification.StopVolume]::DeviceIoControl($handle,0x90020,[IntPtr]::Zero,0,[IntPtr]::Zero,0,[ref]$bytes,[IntPtr]::Zero)) { throw 'Dismount failed; host was not stopped.' }
    $process.Kill()
    if (!$process.WaitForExit(5000)) { throw 'Dismounted host did not exit.' }
    "Dismounted $($volume.DriveLetter): ($Product); local arena preserved."
} finally { $handle.Dispose(); $process.Dispose() }
