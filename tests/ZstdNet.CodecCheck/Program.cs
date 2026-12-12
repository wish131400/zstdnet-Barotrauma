using System.Diagnostics;
using System.IO.Compression;
using ZstdNet.Core;

using var codec = new PacketCodec();
var rng = new Random(1740);
var compressedPackets = new List<(byte[] Original, byte[] Encoded)>();

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static int VanillaSize(byte[] raw)
{
    if (raw.Length <= 1000) return raw.Length;
    using var output = new MemoryStream();
    using (var stream = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)) stream.Write(raw);
    return Math.Min(raw.Length, checked((int)output.Length));
}

static byte[] StateLikePacket(Random rng, int size)
{
    // Synthetic repeated entity records: identifier, flags, state and a few changing fields.
    var packet = new byte[size];
    for (int i = 0; i < packet.Length; i++)
    {
        int field = i % 16;
        packet[i] = field < 4 ? (byte)(field + 1) : field < 8 ? (byte)rng.Next(48) : (byte)0;
    }
    return packet;
}

foreach (int size in new[] { 0, 127, 128, 255, 256, 512, 800, 1000, 1001, 1170, 1171 })
{
    byte[] original = StateLikePacket(rng, size);
    int baseline = VanillaSize(original);
    bool applied = codec.TryCompress(original, baseline, out byte[]? encoded);
    Check(applied == (size is >= 128 and <= 1000), $"Unexpected compression decision at {size} bytes.");
    if (!applied) continue;
    Check(encoded!.Length <= baseline - PacketCodec.MinimumSaving, "Minimum savings violated.");
    Check(PacketCodec.IsZstd(encoded), "Frame magic missing.");
    Check(codec.Decompress(encoded).AsSpan().SequenceEqual(original), "Round trip mismatch.");
    compressedPackets.Add((original, encoded));
}

Check(compressedPackets.Count >= 3, "Expected independent Zstd frames.");
foreach (var packet in compressedPackets.Where((_, i) => i != 1).Reverse())
    Check(codec.Decompress(packet.Encoded).AsSpan().SequenceEqual(packet.Original), "Loss or reordering affected later frames.");

using var downstream = new PacketCodec(PacketCodec.DownstreamLevel, sendPositions: true);
downstream.WarmDictionaries();
codec.WarmDictionaries();
static byte[] PositionPacket(Random rng, int count, int size, bool noisy)
{
    int table = 22 + count * (1 + size);
    var data = new byte[table + 2 + 5 * (count + 1)];
    if (noisy) rng.NextBytes(data);
    data[0] = 3;
    BitConverter.TryWriteBytes(data.AsSpan(13), (table - 13) * 8);
    BitConverter.TryWriteBytes(data.AsSpan(table), (ushort)(count + 1));
    data[table + 2] = 128;
    BitConverter.TryWriteBytes(data.AsSpan(table + 3), 32);
    for (int i = 0; i < count; i++)
    {
        int offset = 22 + i * (1 + size);
        int entry = table + 7 + 5 * i;
        data[offset] = (byte)size;
        data[offset + 1] = (byte)(i % 3 == 2 ? 129 : 128);
        data.AsSpan(offset + 2, 4).Clear();
        data[entry] = 132;
        BitConverter.TryWriteBytes(data.AsSpan(entry + 1), (offset - 13) * 8);
    }
    return data;
}

var positions = new List<(byte[] Raw, byte[] Encoded)>();
foreach (var (count, size, noisy) in new[] { (1, 19, true), (3, 30, true), (7, 30, false), (7, 127, true) })
{
    var raw = PositionPacket(rng, count, size, noisy);
    Check(downstream.TryCompress(raw, raw.Length, out var frame) && PacketCodec.IsPosition(frame), "Missed position frame.");
    Check(frame!.Length <= raw.Length - PacketCodec.MinimumSaving, "Position savings violated.");
    positions.Add((raw, frame));
    var modified = (byte[])raw.Clone();
    modified[^1] ^= 1;
    downstream.TryCompress(modified, modified.Length, out var fallback);
    Check(fallback == null || PacketCodec.IsZstd(fallback) && codec.Decompress(fallback).AsSpan().SequenceEqual(modified), "Modified layout changed.");
    Check(!downstream.TryCompress(raw, frame.Length, out _), "Ignored a smaller baseline.");
}
Check(positions.Select(p => p.Encoded[1]).Distinct().Count() == 2, "Expected both position modes.");
// With common prefixes each record stores size - 4 bytes. Cover the 255/256-byte Zstd boundary.
foreach (var (count, size) in new[] { (3, 89), (4, 68), (8, 110) })
foreach (var (chat, eventId) in new[] { (0, 0), (1, 3), (2, 3), (4, 1), (65535, 65535) })
foreach (int extra in new[] { 0, 5, 21 })
{
    var raw = PositionPacket(rng, count, size, false);
    for (int i = 0; i < count; i++) raw[23 + i * (size + 1)] = 128;
    BitConverter.TryWriteBytes(raw.AsSpan(17), (ushort)chat);
    BitConverter.TryWriteBytes(raw.AsSpan(19), (ushort)eventId);
    if (extra != 0) raw[extra] = 1;
    Check(downstream.TryCompress(raw, raw.Length, out var frame) && frame![1] == 0xb6, "Missed compact block.");
    Check(codec.Decompress(frame!).AsSpan().SequenceEqual(raw), "Position header or size changed.");
}
foreach (var (raw, frame) in positions.AsEnumerable().Reverse())
{
    Check(codec.Decompress(frame).AsSpan().SequenceEqual(raw), "Position round trip failed.");
    var oversized = (byte[])frame.Clone();
    oversized[3] = 255;
    foreach (var bad in new[] { oversized, frame[..^1], frame[..4] })
    {
        try { codec.Decompress(bad); }
        catch (Exception error) when (error is InvalidDataException or ZstdSharp.ZstdException) { continue; }
        throw new InvalidOperationException("Invalid position frame accepted.");
    }
}
Console.WriteLine("Position layouts, both encodings and malformed frames: PASS");
foreach (var (sender, receiver) in new[] { (downstream, codec), (codec, downstream) })
{
    foreach (int size in new[] { 1001, 1170, 1171, 4783, 65535, 65536, PacketCodec.MaximumGameMessage })
    {
        var raw = new byte[size];
        raw[0] = 18;
        Check(sender.TryEncodeLarge(raw, out var large) && PacketCodec.IsLarge(large), "Large packet not compressed.");
        Check(receiver.Decompress(large!).AsSpan().SequenceEqual(raw), "Large round trip failed.");
    }
}
foreach (byte segment in new byte[] { 0x85, 0x86 })
{
    byte[] raw = new byte[1041];
    raw[0] = 3;
    BitConverter.TryWriteBytes(raw.AsSpan(13), (raw.Length - 20) * 8);
    raw[^7] = 1;
    raw[^5] = segment;
    raw[^4] = 32;
    Check(downstream.TryEncodeLarge(raw, out var frame) && PacketCodec.IsEventFrame(frame), "Event routing failed.");
    Check(codec.Decompress(frame!).AsSpan().SequenceEqual(raw), "Event round trip failed.");
    foreach (var bad in new[] { frame![..^1], frame[..6], frame[..2] })
    {
        try { codec.Decompress(bad); }
        catch (Exception error) when (error is InvalidDataException or ZstdSharp.ZstdException) { continue; }
        throw new InvalidOperationException("Truncated event frame accepted.");
    }
    raw[^1] = 1;
    Check(downstream.TryEncodeLarge(raw, out var generic) && !PacketCodec.IsEventFrame(generic) &&
        codec.Decompress(generic!).AsSpan().SequenceEqual(raw), "Nonstandard event did not use generic compression.");
}
var events = new List<(byte[] Raw, byte[] Frame)>();
foreach (int size in new[] { 50, 127, 128, 1000, 1001, 1170 })
{
    var raw = new byte[size];
    raw[0] = 3;
    BitConverter.TryWriteBytes(raw.AsSpan(13), (size - 20) * 8);
    raw[^7] = 1;
    raw[^4] = 32;
    raw[17] = 255;
    raw[18] = 255;
    for (int i = 0; i < 4; i++)
    {
        rng.NextBytes(raw.AsSpan(1, 12));
        raw[^5] = (byte)(0x85 + i % 2);
        raw[22] = (byte)(i / 2); // Change the body without changing its cache slot.
        long hits = downstream.EventCacheHits;
        bool applied = size > 1000 ? downstream.TryEncodeLarge(raw, out var frame) : downstream.TryCompress(raw, size, out frame);
        if (!applied && size == 50) continue;
        Check(applied && PacketCodec.IsEventFrame(frame), "Missing compact event.");
        Check(downstream.EventCacheHits == hits + i % 2, "False cache hit or missed repeat.");
        events.Add((raw.ToArray(), frame!));
        if (size <= 1000) Check(!downstream.TryCompress(raw, frame!.Length, out _), "Cached event exceeded baseline.");
    }
}
using (var fresh = new PacketCodec())
foreach (var (raw, frame) in events.AsEnumerable().Reverse())
{
    Check(fresh.Decompress(frame).AsSpan().SequenceEqual(raw), "Event timestamps or body mismatch.");
    try { downstream.Decompress(frame); }
    catch (InvalidDataException) { continue; }
    throw new InvalidOperationException("Server accepted a downstream event frame.");
}
Console.WriteLine("Event timestamps, cache collisions, initial sync, cold receiver and ordering: PASS");
var noise = new byte[70000];
rng.NextBytes(noise);
Check(!codec.TryEncodeLarge(noise, out _), "Oversize wire output should defer to the game.");
Check(codec.TryEncodeLarge(noise.AsSpan(0, 4096), out var unchanged) &&
    noise.AsSpan(0, 4096).SequenceEqual(unchanged), "Incompressible data changed.");
Check(!codec.TryEncodeLarge(new byte[1000], out _) &&
    !codec.TryEncodeLarge(new byte[PacketCodec.MaximumGameMessage + 1], out _), "Large frame boundaries failed.");
Console.WriteLine("Large messages, event dictionary, wire limits and raw fallback: PASS");
using var legacy = new ZstdSharp.Compressor(1);
foreach (int size in new[] { 128, 192, 255, 256, 1000 })
{
    var data = StateLikePacket(rng, size);
    Check(downstream.TryCompress(data, size, out var frame), "Downstream compression failed.");
    Check(codec.Decompress(frame!).AsSpan().SequenceEqual(data), "Downstream round trip failed.");
}
foreach (int size in new[] { 127, 1001, 1170, 1171 })
{
    var data = StateLikePacket(rng, size);
    var frame = legacy.Wrap(data);
    try
    {
        var decoded = downstream.Decompress(frame);
        Check(size is 1001 or 1170 && decoded.AsSpan().SequenceEqual(data), "Unexpected legacy decode result.");
    }
    catch (InvalidDataException) when (size is 127 or 1171) { }
}

var randomData = new byte[1000];
rng.NextBytes(randomData);
Check(!codec.TryCompress(randomData, VanillaSize(randomData), out _), "Random data should keep vanilla encoding.");
Check(!codec.TryCompress(new byte[512], 10, out _), "A better vanilla result must win.");

Console.WriteLine("Round trip, boundaries, loss/reordering and fallback: PASS");
Console.WriteLine("Synthetic data only; results exclude game patches, network transport and frame scheduling.");
Console.WriteLine("kind,size,vanilla_bytes,zstd_bytes,saving%,encode_p50_us,encode_p95_us,decode_p95_us");
foreach (bool random in new[] { false, true })
foreach (int size in new[] { 128, 256, 512, 800, 1000 })
{
    const int samples = 3000;
    var input = Enumerable.Range(0, samples).Select(_ =>
    {
        if (!random) return StateLikePacket(rng, size);
        var bytes = new byte[size];
        rng.NextBytes(bytes);
        return bytes;
    }).ToArray();
    var baseline = input.Select(VanillaSize).ToArray();
    var encodeTimes = new double[samples];
    var decodeTimes = new List<double>();
    long origBytes = 0, sentBytes = 0;
    for (int i = 0; i < samples; i++)
    {
        long start = Stopwatch.GetTimestamp();
        bool applied = codec.TryCompress(input[i], baseline[i], out var encoded);
        encodeTimes[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        origBytes += baseline[i];
        sentBytes += applied ? encoded!.Length : baseline[i];
        if (!applied) continue;
        start = Stopwatch.GetTimestamp();
        var decoded = codec.Decompress(encoded!);
        decodeTimes.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        Check(decoded.AsSpan().SequenceEqual(input[i]), "Benchmark round trip mismatch.");
    }
    Array.Sort(encodeTimes);
    decodeTimes.Sort();
    double decode95 = decodeTimes.Count == 0 ? 0 : decodeTimes[(int)(decodeTimes.Count * .95)];
    Console.WriteLine(FormattableString.Invariant($"{(random ? "random" : "state-like")},{size},{origBytes},{sentBytes},{100.0 * (origBytes - sentBytes) / origBytes:F2},{encodeTimes[samples / 2]:F2},{encodeTimes[(int)(samples * .95)]:F2},{decode95:F2}"));
}
