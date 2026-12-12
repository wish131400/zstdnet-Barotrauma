using System.Diagnostics;

namespace ZstdNet.Core;

public sealed class TrafficCounters
{
    private readonly object gate = new();
    private long rawBytes, processedBytes, codecTicks, codecCalls;

    public void Record(int raw, int processed, long? ticks)
    {
        lock (gate)
        {
            rawBytes += raw;
            processedBytes += processed;
            if (ticks.HasValue)
            {
                codecTicks += ticks.Value;
                codecCalls++;
            }
        }
    }

    public TrafficSnapshot Take()
    {
        lock (gate)
        {
            var sample = new TrafficSnapshot(rawBytes, processedBytes, codecTicks, codecCalls);
            rawBytes = processedBytes = codecTicks = codecCalls = 0;
            return sample;
        }
    }
}

public readonly record struct TrafficSnapshot(long RawBytes, long ProcessedBytes, long CodecTicks, long CodecCalls)
{
    public double SavingPercent => RawBytes == 0 ? 0 : (RawBytes - ProcessedBytes) * 100.0 / RawBytes;
    public double AverageMicroseconds => CodecCalls == 0 ? 0 : CodecTicks * 1_000_000.0 / Stopwatch.Frequency / CodecCalls;

    public static TrafficSnapshot operator +(TrafficSnapshot a, TrafficSnapshot b) => new(
        a.RawBytes + b.RawBytes, a.ProcessedBytes + b.ProcessedBytes,
        a.CodecTicks + b.CodecTicks, a.CodecCalls + b.CodecCalls);
}
