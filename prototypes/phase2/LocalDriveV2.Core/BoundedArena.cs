using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LocalDriveV2.Core;

public sealed record BoundedArenaOptions(string DirectoryPath, long BudgetBytes, long LogicalCapacityBytes, int ChunkBytes)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(DirectoryPath) || BudgetBytes <= 0 || LogicalCapacityBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(DirectoryPath));
        if (ChunkBytes is not (262144 or 1048576 or 4194304 or 16777216))
            throw new ArgumentOutOfRangeException(nameof(ChunkBytes));
    }
}

public sealed record BoundedArenaLayout(long FileBytes, long FixedBytes, long SlotCount, int ChunkBytes, long LogicalCapacityBytes)
{
    public long DataBytes => checked(SlotCount * ChunkBytes);
}

public sealed record WindowsFileAllocation(long FileLength, long AllocatedBytes, bool IsSparse, bool IsCompressed, string FileSystem);

public sealed class BoundedArena : IAsyncDisposable
{
    internal const int HeaderBytes = 4096;
    internal const int SuperblockBytes = 4096;
    internal const int WalEpochBytes = 1024 * 1024;
    internal const int CheckpointBankBytes = 1024 * 1024;
    private const int ProgressBytes = 1024 * 1024;
    private const int MaxChunkBytes = 16 * 1024 * 1024;
    private const int HeaderVersion = 1;
    private static readonly byte[] Magic = "LDV2ARENA"u8.ToArray();
    private readonly FileStream _file;
    private readonly long _budgetBytes;

    private BoundedArena(string directory, BoundedArenaLayout layout, FileStream file, WindowsFileAllocation allocation, long budgetBytes)
    {
        DirectoryPath = directory; Layout = layout; _file = file; Allocation = allocation; _budgetBytes = budgetBytes;
    }

    public string DirectoryPath { get; }
    public BoundedArenaLayout Layout { get; }
    public WindowsFileAllocation Allocation { get; private set; }
    public string FilePath => Path.Combine(DirectoryPath, "arena.bin");

    public static async Task<BoundedArena> CreateAsync(BoundedArenaOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var layout = ComputeLayout(options);
        EnsureFreeSpace(options.DirectoryPath, options.BudgetBytes);
        ValidateDirectoryBeforeCreation(options.DirectoryPath);
        Directory.CreateDirectory(options.DirectoryPath);
        var path = Path.Combine(options.DirectoryPath, "arena.bin");
        // Keep failed creation artifacts for inspection rather than deleting a caller-provided path.
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            file.SetLength(layout.FileBytes);
            var zeros = new byte[Math.Min(1024 * 1024, options.ChunkBytes)];
            for (long offset = 0; offset < layout.FileBytes; offset += zeros.Length)
                await RandomAccess.WriteAsync(file.SafeFileHandle, zeros.AsMemory(0, (int)Math.Min(zeros.Length, layout.FileBytes - offset)), offset, cancellationToken);
            await WriteHeaderAsync(file, layout, cancellationToken);
            file.Flush(flushToDisk: true);
        }
        return await OpenAsync(options, cancellationToken);
    }

    public static async Task<BoundedArena> OpenAsync(BoundedArenaOptions options, CancellationToken cancellationToken = default)
    {
        options.Validate();
        var expected = ComputeLayout(options);
        ValidateDirectoryForOpen(options.DirectoryPath);
        var path = Path.Combine(options.DirectoryPath, "arena.bin");
        var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
        try
        {
            if (file.Length != expected.FileBytes) throw new IOException("Arena length does not match its declared layout.");
            var actual = await ReadHeaderAsync(file, cancellationToken);
            if (actual != expected) throw new IOException("Arena header does not match the requested capacity or geometry.");
            var allocation = WindowsAllocation.Query(path);
            VerifyAllocation(allocation, expected, options.BudgetBytes);
            return new BoundedArena(options.DirectoryPath, expected, file, allocation, options.BudgetBytes);
        }
        catch { await file.DisposeAsync(); throw; }
    }

    public async ValueTask WriteAtAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || offset > Layout.FileBytes || data.Length > Layout.FileBytes - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "Arena writes cannot increase EOF or cross the fixed arena boundary.");
        await RandomAccess.WriteAsync(_file.SafeFileHandle, data, offset, cancellationToken);
    }

    public WindowsFileAllocation RequeryAllocation()
    {
        Allocation = WindowsAllocation.Query(FilePath);
        VerifyAllocation(Allocation, Layout, _budgetBytes);
        return Allocation;
    }

    internal void WriteReserved(long offset, ReadOnlySpan<byte> source)
    {
        CheckRange(offset, source.Length);
        RandomAccess.Write(_file.SafeFileHandle, source, offset);
    }

    internal void ReadReserved(long offset, Span<byte> target)
    {
        CheckRange(offset, target.Length);
        while (!target.IsEmpty)
        {
            var read = RandomAccess.Read(_file.SafeFileHandle, target, offset);
            if (read == 0) throw new StoreIntegrityException("Unexpected EOF inside arena");
            offset += read;
            target = target[read..];
        }
    }

    private void CheckRange(long offset, int length)
    {
        if (offset < HeaderBytes || offset > Layout.FileBytes || length > Layout.FileBytes - offset)
            throw new ArgumentOutOfRangeException(nameof(offset));
    }

    internal void Flush() => _file.Flush(flushToDisk: true);

    public ValueTask DisposeAsync() => _file.DisposeAsync();

    public static BoundedArenaLayout ComputeLayout(BoundedArenaOptions options)
    {
        options.Validate();
        var fixedBytes = checked((long)HeaderBytes + 2 * SuperblockBytes + 2 * WalEpochBytes + 2 * CheckpointBankBytes + 2 * MaxChunkBytes + ProgressBytes);
        if (options.BudgetBytes < fixedBytes) throw new ArgumentOutOfRangeException(nameof(options.BudgetBytes), "Budget cannot hold required WAL, checkpoint, superblock and workspace regions.");
        var slots = (options.BudgetBytes - fixedBytes) / options.ChunkBytes;
        if (slots <= 0) throw new ArgumentOutOfRangeException(nameof(options.BudgetBytes), "Budget cannot hold a data slot.");
        var fileBytes = checked(fixedBytes + slots * options.ChunkBytes);
        return new BoundedArenaLayout(fileBytes, fixedBytes, slots, options.ChunkBytes, options.LogicalCapacityBytes);
    }

    private static async Task WriteHeaderAsync(FileStream file, BoundedArenaLayout layout, CancellationToken token)
    {
        var header = new byte[HeaderBytes]; Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), HeaderVersion);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), layout.FileBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), layout.FixedBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(40), layout.SlotCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(48), layout.ChunkBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(56), layout.LogicalCapacityBytes);
        await RandomAccess.WriteAsync(file.SafeFileHandle, header, 0, token);
    }

    private static async Task<BoundedArenaLayout> ReadHeaderAsync(FileStream file, CancellationToken token)
    {
        var header = new byte[HeaderBytes];
        var read = await RandomAccess.ReadAsync(file.SafeFileHandle, header, 0, token);
        if (read != HeaderBytes || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new IOException("Arena header is missing or invalid.");
        if (BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16)) != HeaderVersion) throw new IOException("Unsupported arena header version.");
        return new BoundedArenaLayout(BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24)), BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32)), BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(40)), BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(48)), BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(56)));
    }

    private static void VerifyAllocation(WindowsFileAllocation allocation, BoundedArenaLayout layout, long budgetBytes)
    {
        if (allocation.IsSparse || allocation.IsCompressed) throw new IOException("Arena must be NTFS non-sparse and non-compressed.");
        if (allocation.FileLength != layout.FileBytes || allocation.AllocatedBytes < layout.FileBytes || allocation.AllocatedBytes > budgetBytes)
            throw new IOException("Arena allocation does not cover its fixed file length within budget.");
        if (!string.Equals(allocation.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)) throw new IOException("Arena requires NTFS.");
    }

    private static void EnsureFreeSpace(string path, long budget)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Arena creation requires Windows NTFS.");
        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? throw new IOException("Cannot determine arena volume.");
        var drive = new DriveInfo(root);
        if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) throw new IOException("Arena requires NTFS.");
        var reserve = Math.Max(64L * 1024 * 1024, budget / 100 + (budget % 100 == 0 ? 0 : 1));
        if (drive.AvailableFreeSpace - reserve - 2L * 1024 * 1024 * 1024 < budget) throw new IOException("Insufficient free space for arena plus the required OS reserve.");
    }

    private static void ValidateDirectoryBeforeCreation(string path)
    {
        if (!Directory.Exists(path)) return;
        var files = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).Where(x => x != "arena.bin").ToArray();
        if (files.Length != 0 || File.Exists(Path.Combine(path, "arena.bin"))) throw new IOException("Arena directory is not a fresh owned path; unexpected sidecars are rejected (scope: direct entries only).");
    }
    private static void ValidateDirectoryForOpen(string path)
    {
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        var entries = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).ToArray();
        if (entries.Any(x => x != "arena.bin")) throw new IOException("Unexpected sidecars in the owned arena directory are rejected (scope: direct entries only).");
        if (!File.Exists(Path.Combine(path, "arena.bin"))) throw new FileNotFoundException("Owned arena file is missing.");
    }
}

internal static class WindowsAllocation
{
    public static WindowsFileAllocation Query(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Physical arena allocation evidence requires Windows NTFS.");
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandleEx(handle, FileInfoByHandleClass.FileStandardInfo, out var standard, (uint)Marshal.SizeOf<FileStandardInfo>())) throw new Win32Exception(Marshal.GetLastWin32Error());
        var attributes = File.GetAttributes(path);
        var root = Path.GetPathRoot(Path.GetFullPath(path))!;
        return new WindowsFileAllocation(standard.EndOfFile, standard.AllocationSize, attributes.HasFlag(FileAttributes.SparseFile), attributes.HasFlag(FileAttributes.Compressed), new DriveInfo(root).DriveFormat);
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle hFile, FileInfoByHandleClass infoClass, out FileStandardInfo info, uint size);
    private enum FileInfoByHandleClass { FileStandardInfo = 1 }
    [StructLayout(LayoutKind.Sequential)] private struct FileStandardInfo { public long AllocationSize; public long EndOfFile; public uint NumberOfLinks; public byte DeletePending; public byte Directory; }
}
