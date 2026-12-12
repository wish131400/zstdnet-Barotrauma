using System.Buffers.Binary;
using ZstdSharp;

namespace ZstdNet.Core;

/// <summary>Independent Zstandard frames; a lost datagram cannot affect later messages.</summary>
public sealed class PacketCodec : IDisposable
{
    public const int ProtocolVersion = 6;
    public const int MinimumPositionPayload = 50;
    public const int MinimumPayload = 128;
    public const int MaximumEncodePayload = 1000;
    public const int MaximumPayload = 1170;
    public const int MaximumGameMessage = 10 * 1024 * 1024;
    public const int MaximumWireMessage = ushort.MaxValue;
    private const ushort LargeGeneric = 0x04fe;
    public const int MinimumSaving = 16;
    public const int DownstreamLevel = 2;
    public const int UpstreamLevel = 1;
    internal const uint ZstdMagic = 0xfd2fb528;
    private readonly uint positionDictionaryId;
    private readonly Compressor compressor;
    private readonly Decompressor decompressor = new();
    private readonly Compressor? positionEncoder;
    private readonly Decompressor positionDecoder = new();
    private readonly Compressor? eventEncoder;
    private readonly Decompressor? eventDecoder;
    private readonly EventFrame? eventCache;
    private readonly byte[] scratch = new byte[MaximumWireMessage];
    private readonly object encodeLock = new();
    private readonly object decodeLock = new();

    public long EventCacheHits => eventCache?.Hits ?? 0;

    public PacketCodec(int level = UpstreamLevel, bool sendPositions = false)
    {
        compressor = new Compressor(level);
        var dictionary = LoadDictionary("Positions.v3.dict");
        positionDictionaryId = BinaryPrimitives.ReadUInt32LittleEndian(dictionary.AsSpan(4));
        var events = LoadDictionary("Events.v4.dict");
        positionDecoder.LoadDictionary(dictionary);
        if (sendPositions)
        {
            positionEncoder = new Compressor(level);
            positionEncoder.LoadDictionary(dictionary);
            eventEncoder = new Compressor(level);
            eventEncoder.LoadDictionary(events);
            eventCache = new EventFrame();
        }
        else
        {
            eventDecoder = new Decompressor();
            eventDecoder.LoadDictionary(events);
        }
    }

    private static byte[] LoadDictionary(string name)
    {
        using var stream = typeof(PacketCodec).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing dictionary {name}.");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    public static bool IsLarge(ReadOnlySpan<byte> frame) => frame.Length >= 6 &&
        BinaryPrimitives.ReadUInt16LittleEndian(frame) == LargeGeneric;

    public static bool IsEventFrame(ReadOnlySpan<byte> frame) => EventFrame.IsFrame(frame);

    // Called before the game's Deflate path. The wire limit applies to compressed bytes.
    public bool TryEncodeLarge(ReadOnlySpan<byte> raw, out byte[]? frame)
    {
        frame = null;
        if (raw.Length is <= MaximumEncodePayload or > MaximumGameMessage) return false;
        lock (encodeLock)
        {
            if (eventCache != null && EventFrame.IsMessage(raw))
            {
                frame = eventCache.Encode(raw, raw.Length - 1, eventEncoder!, scratch) ?? raw.ToArray();
                return true;
            }
            if (!compressor.TryWrap(raw, scratch.AsSpan(2), out int size)) return false;
            if (size + 2 >= raw.Length)
            {
                frame = raw.ToArray();
                return true;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(scratch, LargeGeneric);
            frame = scratch.AsSpan(0, size + 2).ToArray();
            return true;
        }
    }

    private byte[] DecodeLarge(ReadOnlySpan<byte> frame)
    {
        var data = frame[2..];
        if (frame.Length > MaximumWireMessage || !IsZstd(data))
            throw new InvalidDataException("Invalid large frame.");
        ulong length = Decompressor.GetDecompressedSize(data);
        if (length is <= MaximumEncodePayload or > MaximumGameMessage || length <= (ulong)frame.Length)
            throw new InvalidDataException("Invalid large message size.");
        var raw = new byte[(int)length];
        if (decompressor.Unwrap(data, raw) != raw.Length)
            throw new InvalidDataException("Invalid large message body.");
        return raw;
    }

    public void WarmPositions() => WarmDictionaries();

    public void WarmDictionaries()
    {
        // Exercise the same dictionary on both ends before the first in-game update.
        using var temporary = positionEncoder == null ? new PacketCodec(DownstreamLevel, sendPositions: true) : null;
        var sender = temporary ?? this;
        var probe = new byte[245];
        probe[0] = 3;
        const int table = 22 + 6 * 31;
        BinaryPrimitives.WriteInt32LittleEndian(probe.AsSpan(13), (table - 13) * 8);
        probe[table] = 7;
        probe[table + 2] = 0x80;
        probe[table + 3] = 32;
        for (int i = 0; i < 6; i++)
        {
            int offset = 22 + 31 * i;
            probe[offset] = 30;
            probe[offset + 1] = 0x80;
            probe[offset + 6] = (byte)i;
            int entry = table + 7 + 5 * i;
            probe[entry] = 0x84;
            BinaryPrimitives.WriteInt32LittleEndian(probe.AsSpan(entry + 1), (offset - 13) * 8);
        }
        if (!sender.TryCompress(probe, probe.Length, out var frame) ||
            BinaryPrimitives.ReadUInt16LittleEndian(frame) != PositionFrame.Dictionary ||
            !Decompress(frame).AsSpan().SequenceEqual(probe))
            throw new InvalidOperationException("Position codec self-check failed.");

        var events = new byte[MaximumPayload];
        events[0] = 3;
        BinaryPrimitives.WriteInt32LittleEndian(events.AsSpan(13), (events.Length - 20) * 8);
        events[^7] = 1;
        events[^5] = 0x85;
        events[^4] = 32;
        if (!sender.TryEncodeLarge(events, out var encoded) || !IsEventFrame(encoded))
            throw new InvalidOperationException("Event encoder self-check failed.");
        if (eventDecoder != null && !Decompress(encoded).AsSpan().SequenceEqual(events))
            throw new InvalidOperationException("Event decoder self-check failed.");
    }

    public static bool IsPosition(ReadOnlySpan<byte> frame) => frame.Length >= PositionFrame.HeaderSize &&
        BinaryPrimitives.ReadUInt16LittleEndian(frame) is PositionFrame.Plain or PositionFrame.Dictionary;

    public static bool IsZstd(ReadOnlySpan<byte> frame) =>
        frame.Length >= sizeof(uint) && BinaryPrimitives.ReadUInt32LittleEndian(frame) == ZstdMagic;

    /// <summary>Compare against the exact output the original game would have sent.</summary>
    public bool TryCompress(ReadOnlySpan<byte> raw, int vanillaLength, out byte[]? encoded)
    {
        encoded = null;
        if (raw.Length is < MinimumPositionPayload or > MaximumEncodePayload || vanillaLength < MinimumSaving)
            return false;

        lock (encodeLock)
        {
            int limit = Math.Min(vanillaLength, raw.Length) - MinimumSaving;
            if (positionEncoder != null && raw[0] == 3)
            {
                if (EventFrame.IsMessage(raw))
                {
                    encoded = eventCache!.Encode(raw, limit, eventEncoder!, scratch);
                    return encoded != null;
                }
                Span<byte> packed = stackalloc byte[MaximumEncodePayload];
                int length = PositionFrame.Pack(raw, packed);
                if (length > 0)
                {
                    encoded = PositionFrame.Encode(raw, packed[..length], limit, positionEncoder, positionDictionaryId, scratch);
                    return encoded != null;
                }
            }
            if (raw.Length < MinimumPayload) return false;
            int size = compressor.Wrap(raw, scratch);
            if (size > limit) return false;

            encoded = scratch.AsSpan(0, size).ToArray();
            return true;
        }
    }

    /// <summary>Only negotiated, bounded, independent frames are accepted.</summary>
    public byte[] Decompress(ReadOnlySpan<byte> frame)
    {
        lock (decodeLock)
        {
            if (eventDecoder != null && IsEventFrame(frame)) return EventFrame.Decode(frame, eventDecoder);
            if (IsLarge(frame)) return DecodeLarge(frame);
            if (frame.Length > MaximumPayload || (!IsZstd(frame) && !IsPosition(frame)))
                throw new InvalidDataException("Invalid ZstdNet frame.");
            if (IsPosition(frame)) return PositionFrame.Unpack(frame, positionDecoder, positionDictionaryId);
            ulong size = Decompressor.GetDecompressedSize(frame);
            if (size is < MinimumPayload or > MaximumPayload)
                throw new InvalidDataException("Invalid ZstdNet message length.");
            var decoded = new byte[(int)size];
            if (decompressor.Unwrap(frame, decoded) != decoded.Length)
                throw new InvalidDataException("Incomplete ZstdNet message.");
            return decoded;
        }
    }

    public void Dispose()
    {
        lock (encodeLock)
        {
            compressor.Dispose();
            positionEncoder?.Dispose();
            eventEncoder?.Dispose();
        }
        lock (decodeLock)
        {
            decompressor.Dispose();
            positionDecoder.Dispose();
            eventDecoder?.Dispose();
        }
    }
}
