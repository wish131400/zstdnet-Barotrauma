using System.Buffers.Binary;
using ZstdSharp;

namespace ZstdNet.Core;

// Only the canonical SyncIds + EntityPosition layout is packed. Entity bodies are opaque.
internal static class PositionFrame
{
    // The low three bits of FE are a reserved Deflate block type.
    internal const ushort Plain = 0x36fe;
    internal const ushort Dictionary = 0xb6fe;
    internal const int HeaderSize = 5;
    private const int WideIds = 14;
    private const int FullHeader = 15;
    private const int MaxPrefix = 14;
    private const int PointerOffset = 13;
    private const int FirstRecord = 22;
    private const int EntrySize = 5;
    private static ReadOnlySpan<byte> SyncEntry => [0x80, 32, 0, 0, 0];
    private static ReadOnlySpan<byte> CommonPrefix => [0x80, 0, 0, 0, 0];

    internal static int Pack(ReadOnlySpan<byte> raw, Span<byte> packed)
    {
        if (raw[0] != 3) return 0;
        int bits = BinaryPrimitives.ReadInt32LittleEndian(raw[PointerOffset..]);
        if (bits < (FirstRecord - PointerOffset) * 8 || bits % 8 != 0) return 0;
        int table = PointerOffset + bits / 8;
        if (table > raw.Length - 2) return 0;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(raw[table..]);
        if (count < 2 || table + 2 + count * EntrySize != raw.Length ||
            !raw[(table + 2)..].StartsWith(SyncEntry)) return 0;

        int read = FirstRecord, write = 0;
        for (int index = table + 2 + EntrySize; index < raw.Length; index += EntrySize)
        {
            if (read >= table || raw[index] != 0x84 ||
                BinaryPrimitives.ReadInt32LittleEndian(raw[(index + 1)..]) != (read - PointerOffset) * 8) return 0;
            int size = raw[read++];
            if (size is < 7 or >= 128 || read + size > table) return 0;
            bool common = raw[read..].StartsWith(CommonPrefix);
            packed[write++] = (byte)(size | (common ? 128 : 0));
            int skip = common ? CommonPrefix.Length : 0;
            raw.Slice(read + skip, size - skip).CopyTo(packed[write..]);
            write += size - skip;
            read += size;
        }
        return read == table ? write : 0;
    }

    private static int GetMode(ReadOnlySpan<byte> raw)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(raw[5..]) != 0 || raw[21] != 0) return FullHeader;
        int chat = BinaryPrimitives.ReadUInt16LittleEndian(raw[17..]);
        int events = BinaryPrimitives.ReadUInt16LittleEndian(raw[19..]);
        return chat < 4 ? Math.Min(WideIds, chat + 4 * events) : WideIds;
    }

    private static int MetadataSize(int mode) => mode switch { FullHeader => 17, WideIds => 12, _ => 8 };

    // Single-segment Zstd frame with a four-byte dictionary ID and one final compressed block.
    // Check every omitted byte on send so a different compressor layout falls back to plain records.
    private static int WritePrefix(Span<byte> prefix, uint dictionaryId, int packedSize, int blockSize)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, PacketCodec.ZstdMagic);
        prefix[4] = packedSize < 256 ? (byte)0x23 : (byte)0x63;
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[5..], dictionaryId);
        int index = 9;
        if (packedSize < 256) prefix[index++] = (byte)packedSize;
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(prefix[index..], (ushort)(packedSize - 256));
            index += 2;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(prefix[index..], (ushort)((blockSize << 3) | 5));
        prefix[index + 2] = 0;
        return index + 3;
    }

    internal static byte[]? Encode(ReadOnlySpan<byte> raw, ReadOnlySpan<byte> packed, int limit,
        Compressor encoder, uint dictionaryId, Span<byte> scratch)
    {
        int mode = GetMode(raw);
        int offset = HeaderSize + MetadataSize(mode);
        int size = encoder.Wrap(packed, scratch);
        int blockSize = size - (packed.Length < 256 ? 13 : 14);
        Span<byte> prefix = stackalloc byte[MaxPrefix];
        int skip = WritePrefix(prefix, dictionaryId, packed.Length, blockSize);
        bool compressed = blockSize > 0 && blockSize < packed.Length && scratch[..skip].SequenceEqual(prefix[..skip]);
        ReadOnlySpan<byte> body = compressed ? scratch.Slice(skip, blockSize) : packed;
        if (offset + body.Length > limit) return null;

        var frame = new byte[offset + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, compressed ? Dictionary : Plain);
        // Three bytes contain two 10-bit lengths and the four-bit SyncIds mode.
        int lengths = raw.Length | (packed.Length << 10) | (mode << 20);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), (ushort)lengths);
        frame[4] = (byte)(lengths >> 16);
        var metadata = frame.AsSpan(HeaderSize);
        raw[1..5].CopyTo(metadata);
        raw[9..13].CopyTo(metadata[4..]);
        if (mode >= WideIds) raw[17..21].CopyTo(metadata[8..]);
        if (mode == FullHeader)
        {
            raw[5..9].CopyTo(metadata[12..]);
            metadata[16] = raw[21];
        }
        body.CopyTo(frame.AsSpan(offset));
        return frame;
    }

    internal static byte[] Unpack(ReadOnlySpan<byte> frame, Decompressor decoder, uint dictionaryId)
    {
        int lengths = BinaryPrimitives.ReadUInt16LittleEndian(frame[2..]) | (frame[4] << 16);
        int length = lengths & 1023;
        int packedSize = (lengths >> 10) & 1023;
        int mode = lengths >> 20;
        int offset = HeaderSize + MetadataSize(mode);
        if (length is < PacketCodec.MinimumPositionPayload or > PacketCodec.MaximumEncodePayload ||
            packedSize == 0 || packedSize >= length || frame.Length <= offset ||
            frame.Length > length - PacketCodec.MinimumSaving) throw InvalidFrame();
        scoped ReadOnlySpan<byte> packed = frame[offset..];
        Span<byte> buffer = stackalloc byte[PacketCodec.MaximumEncodePayload];
        if (BinaryPrimitives.ReadUInt16LittleEndian(frame) == Dictionary)
        {
            if (packed.Length >= packedSize) throw InvalidFrame();
            Span<byte> zstd = stackalloc byte[PacketCodec.MaximumEncodePayload + MaxPrefix];
            int prefix = WritePrefix(zstd, dictionaryId, packedSize, packed.Length);
            packed.CopyTo(zstd[prefix..]);
            int actual = decoder.Unwrap(zstd[..(prefix + packed.Length)], buffer[..packedSize]);
            packed = buffer[..actual];
        }
        if (packed.Length != packedSize) throw InvalidFrame();

        // Validate the complete record list before allocating the reconstructed game message.
        int table = FirstRecord, count = 1;
        for (int index = 0; index < packed.Length;)
        {
            int code = packed[index++];
            int size = code & 127;
            int stored = size - (code >= 128 ? CommonPrefix.Length : 0);
            if (size < 7 || index + stored > packed.Length) throw InvalidFrame();
            index += stored;
            table += 1 + size;
            count++;
        }
        if (table + 2 + count * EntrySize != length) throw InvalidFrame();
        var result = new byte[length];
        Span<byte> raw = result;
        raw[0] = 3;
        var metadata = frame[HeaderSize..offset];
        metadata[..4].CopyTo(raw[1..]);
        metadata[4..8].CopyTo(raw[9..]);
        if (mode < WideIds)
        {
            raw[17] = (byte)(mode & 3);
            raw[19] = (byte)(mode >> 2);
        }
        else metadata[8..12].CopyTo(raw[17..]);
        if (mode == FullHeader)
        {
            metadata[12..16].CopyTo(raw[5..]);
            raw[21] = metadata[16];
        }
        BinaryPrimitives.WriteInt32LittleEndian(raw[PointerOffset..], (table - PointerOffset) * 8);
        BinaryPrimitives.WriteUInt16LittleEndian(raw[table..], (ushort)count);
        SyncEntry.CopyTo(raw[(table + 2)..]);
        int entry = table + 2 + EntrySize, write = FirstRecord, read = 0;
        while (read < packed.Length)
        {
            raw[entry] = 0x84;
            BinaryPrimitives.WriteInt32LittleEndian(raw[(entry + 1)..], (write - PointerOffset) * 8);
            entry += EntrySize;
            int code = packed[read++];
            int size = code & 127;
            raw[write++] = (byte)size;
            if (code >= 128)
            {
                CommonPrefix.CopyTo(raw[write..]);
                write += CommonPrefix.Length;
                size -= CommonPrefix.Length;
            }
            packed.Slice(read, size).CopyTo(raw[write..]);
            read += size;
            write += size;
        }
        return result;
    }

    private static InvalidDataException InvalidFrame() => new("Invalid position frame.");
}
