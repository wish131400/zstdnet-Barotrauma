using System.Buffers.Binary;
using ZstdSharp;

namespace ZstdNet.Core;

// The server can reuse compressed bodies. Each datagram still carries its own timestamps and body.
internal sealed class EventFrame
{
    private const ushort Regular = 0x85fe;
    private const ushort Initial = 0x86fe;
    private const int HeaderSize = 14;
    private const int LayoutSize = 17 + 7;
    private const int Slots = 128;
    private readonly byte[] storage = new byte[Slots * 2 * PacketCodec.MaximumPayload];
    private readonly int[] lengths = new int[Slots];
    private readonly int[] compressedLengths = new int[Slots];
    internal long Hits { get; private set; }

    internal static bool IsFrame(ReadOnlySpan<byte> frame) => frame.Length >= 2 &&
        BinaryPrimitives.ReadUInt16LittleEndian(frame) is Regular or Initial;

    internal static bool IsMessage(ReadOnlySpan<byte> raw) =>
        raw.Length is >= PacketCodec.MinimumPositionPayload and <= PacketCodec.MaximumPayload && raw[0] == 3 &&
        BinaryPrimitives.ReadInt32LittleEndian(raw[13..]) == (raw.Length - 20) * 8 &&
        BinaryPrimitives.ReadUInt16LittleEndian(raw[^7..]) == 1 && raw[^5] is 0x85 or 0x86 &&
        BinaryPrimitives.ReadInt32LittleEndian(raw[^4..]) == 32;

    internal byte[]? Encode(ReadOnlySpan<byte> raw, int limit, Compressor encoder, Span<byte> scratch)
    {
        var body = raw[17..^7];
        int slot = (BinaryPrimitives.ReadUInt16LittleEndian(body) ^ body.Length) % Slots;
        var entry = storage.AsSpan(slot * 2 * PacketCodec.MaximumPayload, 2 * PacketCodec.MaximumPayload);
        var cached = entry[PacketCodec.MaximumPayload..];
        int size = compressedLengths[slot];
        if (lengths[slot] == body.Length && body.SequenceEqual(entry[..body.Length]))
        {
            Hits++;
        }
        else
        {
            size = encoder.Wrap(body, scratch);
            if (HeaderSize + size > limit) return null;
            body.CopyTo(entry);
            scratch[..size].CopyTo(cached);
            lengths[slot] = body.Length;
            compressedLengths[slot] = size;
        }
        if (HeaderSize + size > limit) return null;
        var frame = new byte[HeaderSize + size];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, raw[^5] == 0x85 ? Regular : Initial);
        raw[1..13].CopyTo(frame.AsSpan(2));
        cached[..size].CopyTo(frame.AsSpan(HeaderSize));
        return frame;
    }

    internal static byte[] Decode(ReadOnlySpan<byte> frame, Decompressor decoder)
    {
        if (frame.Length <= HeaderSize || frame.Length > PacketCodec.MaximumPayload ||
            !PacketCodec.IsZstd(frame[HeaderSize..])) throw new InvalidDataException("Invalid event frame.");
        var compressed = frame[HeaderSize..];
        ulong size = Decompressor.GetDecompressedSize(compressed);
        if (size is < PacketCodec.MinimumPositionPayload - LayoutSize or > PacketCodec.MaximumPayload - LayoutSize)
            throw new InvalidDataException("Invalid event body length.");
        int length = (int)size + LayoutSize;
        int saving = length > PacketCodec.MaximumEncodePayload ? 1 : PacketCodec.MinimumSaving;
        if (frame.Length > length - saving) throw new InvalidDataException("Oversized event frame.");
        var raw = new byte[length];
        raw[0] = 3;
        frame[2..HeaderSize].CopyTo(raw.AsSpan(1));
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(13), (length - 20) * 8);
        if (decoder.Unwrap(compressed, raw.AsSpan(17, (int)size)) != (int)size)
            throw new InvalidDataException("Incomplete event body.");
        raw[^7] = 1;
        raw[^5] = frame[1];
        raw[^4] = 32;
        return raw;
    }
}
