using System.Buffers.Binary;

namespace ZstdNet.Core;

// One window per negotiated Lidgren connection. All timestamps are monotonic milliseconds.
public sealed class EventRetryWindow
{
    public enum Decision { Send, Repeat, Skip }

    // Four packets per server update. Eviction simply lets an older retry through.
    private const int Slots = 16;
    private const int MaxRetryGap = 150;
    private readonly byte[] bodies = new byte[Slots * PacketCodec.MaximumPayload];
    private readonly Entry[] entries = new Entry[Slots];
    private int next;
    private long lastUpdate = -1;
    private double interval = 60, jitter = 15;
    private float roundTime;

    private struct Entry
    {
        internal int Length;
        internal ushort Ack;
        internal long LastSend;
        internal int Sends;
        internal bool Skipped;
    }

    public void ObserveUpdate(long now)
    {
        long gap = now - lastUpdate;
        // A loading stall should not train the normal feedback interval.
        if (lastUpdate >= 0 && gap is > 0 and <= 250)
        {
            jitter += (Math.Abs(gap - interval) - jitter) / 4;
            interval += (gap - interval) / 8;
        }
        lastUpdate = now;
    }

    private Span<byte> Body(int slot) => bodies.AsSpan(slot * PacketCodec.MaximumPayload, entries[slot].Length);

    public Decision Inspect(ReadOnlySpan<byte> raw, long now, ushort ack, ushort pingMs, bool allowSkip, out int slot)
    {
        slot = -1;
        if (!EventFrame.IsMessage(raw)) return Decision.Send;
        float duration = BinaryPrimitives.ReadSingleLittleEndian(raw[9..]);
        if (!float.IsFinite(duration) || duration < roundTime || BinaryPrimitives.ReadSingleLittleEndian(raw[5..]) != 0)
        {
            Array.Clear(entries);
            roundTime = 0;
            return Decision.Send;
        }
        roundTime = duration;
        // Include the event IDs, payload, segment kind and table. Only the clock fields vary.
        var body = raw[13..];
        for (int i = 0; i < Slots; i++)
        {
            if (!body.SequenceEqual(Body(i))) continue;
            slot = i;
            ref var entry = ref entries[i];
            long age = now - entry.LastSend;
            if (age is < 0 or > 500) return Decision.Send;
            // The client discards out-of-order events. Always retransmit the first missing ID.
            // Initial sync has two extra UInt16 fields before the first event ID.
            int offset = raw[^5] == 0x86 ? 21 : 17;
            ushort first = BinaryPrimitives.ReadUInt16LittleEndian(raw[offset..]);
            ushort distance = unchecked((ushort)(first - ack));
            double silenceThreshold = Math.Clamp(interval + 2 * jitter + pingMs * 0.5, 150, 300);
            if (!allowSkip || distance is <= 1 or >= 32768 || entry.Sends < 3 || entry.Skipped ||
                ack != entry.Ack || age is < 40 or > MaxRetryGap ||
                lastUpdate < 0 || lastUpdate >= entry.LastSend || now - lastUpdate < silenceThreshold ||
                now - lastUpdate > 500) return Decision.Repeat;

            entry.Skipped = true;
            return Decision.Skip;
        }
        slot = next;
        next = (next + 1) % Slots;
        return Decision.Send;
    }

    public void Complete(int slot, ReadOnlySpan<byte> raw, long now, ushort ack, bool repeat, bool accepted)
    {
        if (slot < 0) return;
        var body = raw[13..];
        ref var entry = ref entries[slot];
        // A nested or concurrent send may have reused the slot before the postfix ran.
        if (repeat && !body.SequenceEqual(Body(slot))) return;
        if (!accepted)
        {
            entry = default;
            return;
        }
        if (!repeat)
        {
            entry = new Entry { Length = body.Length };
            body.CopyTo(Body(slot));
        }
        else if (now - entry.LastSend > MaxRetryGap)
        {
            entry.Sends = 0;
        }
        entry.Sends++;
        entry.LastSend = now;
        entry.Ack = ack;
    }
}
