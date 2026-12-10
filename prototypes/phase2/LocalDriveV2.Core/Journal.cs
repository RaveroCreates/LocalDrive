using System.Buffers.Binary;
namespace LocalDriveV2.Core;

internal static class Journal
{
    private const uint Magic = 0x3244564A;
    internal const int MaxMutations = 4096;
    internal const int MaxPayloadBytes = 2 * 1024 * 1024;
    private static uint Crc32(byte[] data) { uint crc = 0xFFFFFFFF; foreach (var b in data) { crc ^= b; for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1)); } return ~crc; }
    public static byte[] Encode(ulong sequence, IReadOnlyList<object> mutations)
    {
        if (mutations.Count > MaxMutations) throw new StoreCapacityException("Transaction mutation count exceeds limit");
        using var body = new MemoryStream();
        using (var w = new BinaryWriter(body, System.Text.Encoding.UTF8, true)) { w.Write(sequence); w.Write(mutations.Count); foreach (var mutation in mutations) WriteMutation(w, mutation); }
        var payload = body.ToArray();
        if (payload.Length > MaxPayloadBytes) throw new StoreCapacityException("Transaction frame exceeds limit");
        var record = new byte[16 + payload.Length]; BinaryPrimitives.WriteUInt32LittleEndian(record, Magic); BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), payload.Length); BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), Crc32(payload)); payload.CopyTo(record, 16); return record;
    }

    public static IEnumerable<(ulong Sequence, List<object> Mutations)> Read(Stream stream)
    {
        var header = new byte[16];
        while (true)
        {
            var start = stream.Position; var got = ReadAtMost(stream, header);
            if (got == 0) yield break;
            if (got != header.Length) { TruncateTail(stream, start); yield break; }
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic) throw new StoreIntegrityException("Invalid journal header");
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (length < 12 || length > MaxPayloadBytes) throw new StoreIntegrityException("Invalid journal frame length");
            var expected = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)); var payload = new byte[length];
            if (ReadAtMost(stream, payload) != length) { TruncateTail(stream, start); yield break; }
            if (Crc32(payload) != expected) throw new StoreIntegrityException("Journal checksum mismatch");
            yield return ParsePayload(payload);

        }
    }
    private static (ulong Sequence, List<object> Mutations) ParsePayload(byte[] payload)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(payload), System.Text.Encoding.UTF8);
            var sequence = r.ReadUInt64(); var count = r.ReadInt32();
            if (count < 0 || count > MaxMutations) throw new StoreIntegrityException("Invalid journal mutation count");
            var mutations = new List<object>(count); for (var i = 0; i < count; i++) mutations.Add(ReadMutation(r));
            if (r.BaseStream.Position != r.BaseStream.Length) throw new StoreIntegrityException("Trailing journal payload");
            return (sequence, mutations);
        }
        catch (EndOfStreamException ex) { throw new StoreIntegrityException($"Malformed journal payload: {ex.Message}"); }
    }
    private static int ReadAtMost(Stream stream, byte[] buffer) { var total = 0; while (total < buffer.Length) { var n = stream.Read(buffer, total, buffer.Length - total); if (n == 0) break; total += n; } return total; }
    private static void TruncateTail(Stream stream, long position) { if (!stream.CanWrite) throw new StoreIntegrityException("Incomplete journal tail"); stream.SetLength(position); if (stream is FileStream file) file.Flush(true); else stream.Flush(); }
    private static void WriteMutation(BinaryWriter w, object mutation) { switch (mutation) { case WriteExtent x: w.Write((byte)1); w.Write(x.StreamId.ToByteArray()); w.Write(x.Offset); w.Write(x.Data.Length); w.Write(x.Data); break; case ResizeStream x: w.Write((byte)2); w.Write(x.StreamId.ToByteArray()); w.Write(x.Length); break; case DiscardExtent x: w.Write((byte)3); w.Write(x.StreamId.ToByteArray()); w.Write(x.Offset); w.Write(x.Length); break; case PutMetadata x: w.Write((byte)4); w.Write(x.Key); w.Write(x.Value.Length); w.Write(x.Value); break; case DeleteMetadata x: w.Write((byte)5); w.Write(x.Key); break; default: throw new ArgumentException("Unknown mutation", nameof(mutation)); } }
    private static object ReadMutation(BinaryReader r)
    {
        var type = r.ReadByte();
        if (type is >= 1 and <= 3) { var id = new Guid(r.ReadBytes(16)); if (type == 1) { var offset = r.ReadInt64(); var length = r.ReadInt32(); if (length < 0) throw new StoreIntegrityException("Invalid extent length"); return new WriteExtent(id, offset, r.ReadBytes(length)); } if (type == 2) return new ResizeStream(id, r.ReadInt64()); return new DiscardExtent(id, r.ReadInt64(), r.ReadInt64()); }
        if (type == 4) { var key = r.ReadString(); var length = r.ReadInt32(); if (length < 0) throw new StoreIntegrityException("Invalid metadata length"); return new PutMetadata(key, r.ReadBytes(length)); }
        if (type == 5) return new DeleteMetadata(r.ReadString());
        throw new StoreIntegrityException("Unknown journal mutation");
    }
}
