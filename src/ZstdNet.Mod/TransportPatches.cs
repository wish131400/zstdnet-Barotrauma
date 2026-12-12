#nullable enable
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
#if CLIENT
using System.Collections.Immutable;
#endif
#if SERVER
using Lidgren.Network;
#endif
using ZstdNet.Core;

namespace ZstdNet;

internal sealed class TransportPatches : IDisposable
{
    private readonly Harmony harmony;
#if CLIENT
    internal const int Level = PacketCodec.UpstreamLevel;
    private const int MinimumSize = PacketCodec.MinimumPayload;
    private readonly PacketCodec codec = new(Level);
#else
    internal const int Level = PacketCodec.DownstreamLevel;
    private const int MinimumSize = PacketCodec.MinimumPositionPayload;
    private readonly PacketCodec codec = new(Level, sendPositions: true);
#endif
    private readonly ConditionalWeakTable<NetworkConnection, PeerState> peers = new();
    private static TransportPatches? current;
    private const int P2PSinglePacketLimit = 1100;
    private bool p2pEnabled;
#if CLIENT
    private static PropertyInfo? serverConnectionProperty;
#endif
    private static FieldInfo? decompressionTime;
    private static Type? malformedDataException;
    private struct SendScope
    {
        internal IWriteMessage? Message;
        internal bool CanCompress;
        internal bool IsP2P;
        internal int RawBytes, ProcessedBytes;
        internal long? CodecTicks;
#if SERVER
        internal bool EncodedEvent;
        internal int EventSlot;
        internal bool Repeat;
        internal ushort EventAck;
#endif
    }

    [ThreadStatic] private static SendScope scope;
    private bool enabled;
    internal bool MeasureTraffic { get; set; }
    internal TrafficCounters Outgoing { get; } = new();
    internal TrafficCounters Incoming { get; } = new();
#if SERVER
    internal long CachedEvents => codec.EventCacheHits;
    internal long MergedFinalizes;
    internal long MergedFinalizeBytes;
    internal bool AdaptiveRetries { get; set; }
    private readonly object retryLock = new();
    private (long Count, long Bytes, long Skipped, long SkippedBytes) retries;

    internal (long Count, long Bytes, long Skipped, long SkippedBytes) TakeEventRetries()
    {
        lock (retryLock)
        {
            var sample = retries;
            retries = default;
            return sample;
        }
    }
#endif

    internal TransportPatches(Harmony harmony) => this.harmony = harmony;

    internal sealed class PeerState
    {
        internal volatile bool CanDecode;
        internal volatile bool CanEncode;
        internal long LastHandshake;
#if CLIENT
        internal int Nonce;
        internal volatile bool ReceivedCompressed;
        internal int HelloAttempts;
#else
        internal byte[]? LastFinalize;
        internal long FinalizeTime;
        internal Client? Recipient;
        internal EventRetryWindow? Retries;
#endif
    }

    internal PeerState State(NetworkConnection connection) => peers.GetValue(connection, static _ => new PeerState());

    internal static bool SupportsConnection(NetworkConnection connection)
    {
        var type = connection.GetType().Name;
        if (type == "LidgrenConnection") return true;
        if (current?.p2pEnabled != true || type != "SteamP2PConnection") return false;
#if SERVER
        // The host's local pipe also carries copies of relayed messages.
        return !ReferenceEquals(connection, GameMain.Server?.OwnerConnection);
#else
        return true;
#endif
    }

#if CLIENT
    internal static NetworkConnection? ResolveConnection(object? peer)
    {
        if (peer?.GetType().Name is not ("LidgrenClientPeer" or "P2PClientPeer")) return null;
        var connection = serverConnectionProperty?.GetValue(peer) as NetworkConnection;
        return connection != null && SupportsConnection(connection) ? connection : null;
    }
#endif

    internal void Install()
    {
        WarmCodec();

        var assembly = typeof(WriteOnlyMessage).Assembly;
#if CLIENT
        var peerType = assembly.GetType("Barotrauma.Networking.LidgrenClientPeer", throwOnError: true)!;
        serverConnectionProperty = AccessTools.Property(peerType, "ServerConnection")
            ?? throw new MissingMemberException("ServerConnection");
        var p2pType = assembly.GetType("Barotrauma.Networking.P2PClientPeer");
        var signature = new[] { typeof(IWriteMessage), typeof(DeliveryMethod), typeof(bool) };
#else
        var peerType = assembly.GetType("Barotrauma.Networking.LidgrenServerPeer", throwOnError: true)!;
        var p2pType = assembly.GetType("Barotrauma.Networking.P2PServerPeer");
        var signature = new[] { typeof(IWriteMessage), typeof(NetworkConnection), typeof(DeliveryMethod), typeof(bool) };
#endif
        var send = AccessTools.DeclaredMethod(peerType, "Send", signature);
        var prepare = AccessTools.DeclaredMethod(typeof(WriteOnlyMessage), "PrepareForSending",
            new[] { typeof(bool), typeof(bool).MakeByRefType(), typeof(int).MakeByRefType() });
        var readType = assembly.GetType("Barotrauma.Networking.ReadOnlyMessage", throwOnError: true)!;
        var read = AccessTools.DeclaredConstructor(readType,
            new[] { typeof(byte[]), typeof(bool), typeof(int), typeof(int), typeof(NetworkConnection) });
        decompressionTime = AccessTools.Field(readType, "<DecompressionTime>k__BackingField");
        malformedDataException = AccessTools.TypeByName("Barotrauma.Networking.MalformedDataException")
            ?? AccessTools.TypeByName("Barotrauma.MalformedDataException");
        if (send == null || prepare == null || read == null || decompressionTime == null ||
            malformedDataException?.GetConstructor(new[] { typeof(string), typeof(Exception) }) == null)
            throw new NotSupportedException("Game networking methods differ from the supported version.");

        current = this;
        try
        {
            harmony.Patch(send, prefix: Patch(nameof(SendPrefix)), finalizer: Patch(nameof(SendFinalizer)));
            harmony.Patch(prepare, prefix: Patch(nameof(PrepareLarge), Priority.Last), postfix: Patch(nameof(PreparePostfix), Priority.Last));
            harmony.Patch(read, prefix: Patch(nameof(ReadPrefix)), postfix: Patch(nameof(ReadPostfix)));
            try
            {
                var p2pSend = p2pType?.GetMethod("Send", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public,
                    null, signature, null) ?? throw new MissingMethodException("P2P Send");
                harmony.Patch(p2pSend, prefix: Patch(nameof(SendPrefix)), finalizer: Patch(nameof(SendFinalizer)));
                p2pEnabled = true;
#if CLIENT
                if (MeasureTraffic) InstallFragmentCounter(assembly);
#endif
            }
            catch (Exception error)
            {
                Console.WriteLine($"[ZstdNet] P2P compression unavailable: {error.Message}");
            }
#if SERVER
            InstallSendFilter(peerType);
#endif
            enabled = true;
        }
        catch
        {
            harmony.UnpatchSelf();
            current = null;
            throw;
        }
    }

#if CLIENT
    // P2P reassembly returns raw bytes directly and skips the ReadOnlyMessage constructor.
    private void InstallFragmentCounter(Assembly assembly)
    {
        try
        {
            var type = assembly.GetType("Barotrauma.Networking.MessageDefragmenter", throwOnError: true)!;
            var process = AccessTools.DeclaredMethod(type, "ProcessIncomingFragment");
            if (process?.ReturnType == typeof(Option<ImmutableArray<byte>>))
                harmony.Patch(process, postfix: Patch(nameof(CountReassembled)));
        }
        catch (Exception error)
        {
            Console.WriteLine($"[ZstdNet] P2P fragment statistics unavailable: {error.Message}");
        }
    }

    private static void CountReassembled(Option<ImmutableArray<byte>> __result)
    {
        if (current is { enabled: true, MeasureTraffic: true } instance && __result.TryUnwrap(out var data))
            instance.Incoming.Record(data.Length, data.Length, null);
    }
#endif

#if SERVER
    private void InstallSendFilter(Type peerType)
    {
        var forward = AccessTools.DeclaredMethod(peerType, "ForwardToLidgren",
            new[] { typeof(IWriteMessage), typeof(NetworkConnection), typeof(DeliveryMethod) });
        if (forward?.ReturnType != typeof(NetSendResult)) return;
        try
        {
            harmony.Patch(forward, prefix: Patch(nameof(ForwardPrefix), Priority.Last),
                postfix: Patch(nameof(ForwardPostfix), Priority.Last));
        }
        catch (Exception error)
        {
            Console.WriteLine($"[ZstdNet] Send filter unavailable: {error.Message}");
        }
    }

    private static bool HasExclusiveSendPatch(MethodBase method)
    {
        var patches = Harmony.GetPatchInfo(method);
        return patches != null && patches.Prefixes.Count == 1 && patches.Postfixes.Count == 1 &&
            patches.Transpilers.Count == 0 && patches.Finalizers.Count == 0;
    }

    // Filter only negotiated game sends at the last step before Lidgren takes ownership.
    private static bool ForwardPrefix(IWriteMessage __0, NetworkConnection __1, DeliveryMethod __2,
        MethodBase __originalMethod, ref NetSendResult __result, out PeerState? __state)
    {
        __state = null;
        if (!scope.CanCompress || scope.Message is not { } raw ||
            !(scope.EncodedEvent && __2 == DeliveryMethod.Unreliable ||
              __2 == DeliveryMethod.Reliable && raw.Buffer[0] == (byte)ServerPacketHeader.STARTGAMEFINALIZE) ||
            current is not { enabled: true } instance || !instance.peers.TryGetValue(__1, out var peer) ||
            !peer.CanEncode || __0.LengthBytes is <= 0 or > PacketCodec.MaximumWireMessage) return true;
        lock (peer)
        {
            if (scope.EncodedEvent)
            {
                if (peer.Recipient is not { } client || !ReferenceEquals(client.Connection, __1) ||
                    (!instance.AdaptiveRetries && !instance.MeasureTraffic)) return true;
                var window = peer.Retries ??= new EventRetryWindow();
                scope.EventAck = client.LastRecvEntityEventID;
                var decision = window.Inspect(raw.Buffer.AsSpan(0, raw.LengthBytes), Environment.TickCount64,
                    scope.EventAck, client.Ping, instance.AdaptiveRetries, out scope.EventSlot);
                scope.Repeat = decision != EventRetryWindow.Decision.Send;
                bool skip = decision == EventRetryWindow.Decision.Skip && HasExclusiveSendPatch(__originalMethod);
                if (scope.Repeat && instance.MeasureTraffic)
                {
                    lock (instance.retryLock)
                    {
                        instance.retries.Count++;
                        instance.retries.Bytes += __0.LengthBytes;
                        if (skip)
                        {
                            instance.retries.Skipped++;
                            instance.retries.SkippedBytes += __0.LengthBytes;
                        }
                    }
                }
                if (skip)
                {
                    scope.ProcessedBytes = 0;
                    __result = NetSendResult.Queued;
                    return false;
                }
                __state = peer;
                return true;
            }
            if (!HasExclusiveSendPatch(__originalMethod)) return true;
            if (peer.LastFinalize != null && Stopwatch.GetElapsedTime(peer.FinalizeTime).TotalMilliseconds < 50 &&
                __0.Buffer.AsSpan(0, __0.LengthBytes).SequenceEqual(peer.LastFinalize))
            {
                Interlocked.Increment(ref instance.MergedFinalizes);
                Interlocked.Add(ref instance.MergedFinalizeBytes, __0.LengthBytes);
                scope.ProcessedBytes = 0;
                __result = NetSendResult.Queued;
                return false;
            }
            peer.LastFinalize = null;
        }
        __state = peer;
        return true;
    }

    private static void ForwardPostfix(IWriteMessage __0, NetSendResult __result, PeerState? __state, bool __runOriginal)
    {
        if (__state == null || !__runOriginal) return;
        bool accepted = __result is NetSendResult.Sent or NetSendResult.Queued;
        lock (__state)
        {
            if (scope.EncodedEvent && scope.Message is { } raw)
            {
                __state.Retries?.Complete(scope.EventSlot, raw.Buffer.AsSpan(0, raw.LengthBytes),
                    Environment.TickCount64, scope.EventAck, scope.Repeat, accepted);
                return;
            }
            if (!accepted) return;
            __state.LastFinalize = __0.Buffer.AsSpan(0, __0.LengthBytes).ToArray();
            __state.FinalizeTime = Stopwatch.GetTimestamp();
        }
    }
#endif

    private void WarmCodec()
    {
        codec.WarmDictionaries();
        // Exercise sequences and entropy coding before the first live message.
        var probe = new byte[PacketCodec.MaximumEncodePayload];
        var random = new Random(0);
        foreach (int size in new[] { PacketCodec.MinimumPayload, 256, 512, PacketCodec.MaximumEncodePayload })
        {
            var payload = probe.AsSpan(0, size);
            for (int sample = 0; sample < 32; sample++)
            {
                for (int i = 0; i < payload.Length; i++)
                {
                    int field = i % 16;
                    payload[i] = field < 4 ? (byte)(field + 1) : field < 8 ? (byte)random.Next(48) : (byte)0;
                }
                if (!TryEncode(payload, size, out var frame, out _) ||
                    !codec.Decompress(frame!).AsSpan().SequenceEqual(payload))
                    throw new InvalidOperationException("Zstd codec self-check failed.");
            }
        }
    }

    private bool TryEncode(ReadOnlySpan<byte> raw, int baseline, out byte[]? encoded, out long elapsed)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            return codec.TryCompress(raw, baseline, out encoded);
        }
        catch (Exception)
        {
            encoded = null;
            return false;
        }
        finally { elapsed = Stopwatch.GetTimestamp() - start; }
    }

    private static HarmonyMethod Patch(string name, int priority = Priority.Normal) =>
        new(AccessTools.DeclaredMethod(typeof(TransportPatches), name)) { priority = priority };

#if CLIENT
    private static void SendPrefix(object __instance, IWriteMessage __0, bool __2, out SendScope __state)
    {
        EnterScope(__0, __2, ResolveConnection(__instance), out __state);
    }
#else
    private static void SendPrefix(IWriteMessage __0, NetworkConnection __1, bool __3, out SendScope __state)
    {
        EnterScope(__0, __3, __1, out __state);
    }
#endif

    private static void EnterScope(IWriteMessage message, bool allowCompression, NetworkConnection? connection,
        out SendScope previous)
    {
        previous = scope;
        scope = default;
        if (current is not { enabled: true } instance || connection == null || message.LengthBytes <= 0 ||
            !SupportsConnection(connection))
            return;
        scope.Message = message;
        scope.IsP2P = connection.GetType().Name == "SteamP2PConnection";
        // The game fragments the original buffer, not the result of PrepareForSending.
        if (scope.IsP2P && message.LengthBytes > P2PSinglePacketLimit) return;
        if (!allowCompression || message.LengthBytes > PacketCodec.MaximumGameMessage) return;
#if SERVER
        // Even a short finalize reply needs a send scope for reliable duplicate detection.
        if (message.LengthBytes < MinimumSize && message.Buffer[0] != (byte)ServerPacketHeader.STARTGAMEFINALIZE) return;
#else
        if (message.LengthBytes < MinimumSize) return;
#endif
        if (!instance.peers.TryGetValue(connection, out var state) || !state.CanEncode) return;

        // Large messages already opt into compression via the game's compressPastThreshold flag.
        if (message.LengthBytes > PacketCodec.MaximumEncodePayload)
        {
            scope.CanCompress = true;
            return;
        }
        // Only add compression to small lobby and in-game updates.
#if CLIENT
        var header = (ClientPacketHeader)message.Buffer[0];
        if (header is not (ClientPacketHeader.UPDATE_INGAME or ClientPacketHeader.UPDATE_LOBBY)) return;
#else
        var header = (ServerPacketHeader)message.Buffer[0];
        if (header is not (ServerPacketHeader.UPDATE_INGAME or ServerPacketHeader.UPDATE_LOBBY or ServerPacketHeader.STARTGAMEFINALIZE)) return;
#endif
        scope.CanCompress = true;
    }

    private static void SendFinalizer(SendScope __state)
    {
        // The forward filter can merge a reply after PrepareForSending has returned.
        if (scope.RawBytes > 0 && current is { MeasureTraffic: true } instance)
            instance.Outgoing.Record(scope.RawBytes, scope.ProcessedBytes, scope.CodecTicks);
        scope = __state;
    }

    private static bool PrepareLarge(WriteOnlyMessage __instance, bool __0, ref bool __1, ref int __2,
        ref byte[] __result, MethodBase __originalMethod)
    {
        if (current is not { enabled: true } instance || !__0 || !scope.CanCompress || !ReferenceEquals(scope.Message, __instance) ||
            __instance.LengthBytes <= PacketCodec.MaximumEncodePayload) return true;

        // Defer to other mods that modify the compression method, including late-loaded patches.
        var patches = Harmony.GetPatchInfo(__originalMethod);
        if (patches == null || patches.Prefixes.Count != 1 || patches.Postfixes.Count != 1 ||
            patches.Transpilers.Count != 0) return true;
        int length = __instance.LengthBytes;
        long start = Stopwatch.GetTimestamp();
        byte[]? result;
        try
        {
            if (!instance.codec.TryEncodeLarge(__instance.Buffer.AsSpan(0, length), out result) || result == null)
                return true;
        }
        catch (Exception) { return true; }
        __result = result;
        __2 = result.Length;
        __1 = result.Length < length;
        scope.CodecTicks = Stopwatch.GetTimestamp() - start;
        return false;
    }

    private static void PreparePostfix(WriteOnlyMessage __instance, bool __0, ref bool __1, ref int __2, ref byte[] __result)
    {
        if (current is not { enabled: true } instance || !ReferenceEquals(scope.Message, __instance)) return;
        scope.RawBytes = __instance.LengthBytes;
        scope.ProcessedBytes = scope.IsP2P && __2 > P2PSinglePacketLimit ? scope.RawBytes : __2;
#if SERVER
        if (scope.CodecTicks.HasValue && __1 && PacketCodec.IsEventFrame(__result)) scope.EncodedEvent = true;
#endif
        if (!__0 || !scope.CanCompress) return;
        // Respect an earlier patch that transformed or replaced the game's payload.
        int baseline = __2;
        int rawLength = __instance.LengthBytes;
        if (rawLength > PacketCodec.MaximumEncodePayload) return;
#if SERVER
        if (__instance.Buffer[0] == (byte)ServerPacketHeader.STARTGAMEFINALIZE) return;
#endif
        if (__1 || baseline != rawLength || __result == null || __result.Length != baseline ||
            !__result.AsSpan().SequenceEqual(__instance.Buffer.AsSpan(0, rawLength))) return;
        bool changed = instance.TryEncode(__result, baseline, out var encoded, out var elapsed);
        if (changed && encoded != null)
        {
            __result = encoded;
            __1 = true;
            __2 = encoded.Length;
#if SERVER
            scope.EncodedEvent = PacketCodec.IsEventFrame(encoded);
#endif
        }
        scope.ProcessedBytes = __2;
        scope.CodecTicks = elapsed;
    }

    private static void ReadPrefix(ref byte[] __0, ref bool __1, ref int __2, ref int __3, NetworkConnection __4,
        out (int Bytes, long Start, long? CodecTicks) __state)
    {
        __state = default;
        if (current is not { enabled: true } instance || __4 == null || !SupportsConnection(__4)) return;
        __state.Bytes = __3;
        if (!__1 || __2 < 0 || __3 < 4 || __2 > __0.Length - __3 ||
            !instance.peers.TryGetValue(__4, out var state) || !state.CanDecode)
            return;

        var frame = __0.AsSpan(__2, __3);
#if CLIENT
        if (!PacketCodec.IsZstd(frame) && !PacketCodec.IsPosition(frame) && !PacketCodec.IsLarge(frame) &&
            !PacketCodec.IsEventFrame(frame)) return;
#else
        if (!PacketCodec.IsZstd(frame) && !PacketCodec.IsLarge(frame)) return;
#endif
        __state.Start = Stopwatch.GetTimestamp();
        byte[] decoded;
        try { decoded = instance.codec.Decompress(frame); }
        catch (Exception e)
        {
            throw (Exception)Activator.CreateInstance(malformedDataException!, "Invalid ZstdNet network message.", e)!;
        }
        __state.CodecTicks = Stopwatch.GetTimestamp() - __state.Start;
#if CLIENT
        if (!state.CanEncode) state.ReceivedCompressed = true;
#endif
        __0 = decoded;
        __1 = false;
        __2 = 0;
        __3 = decoded.Length;
    }

    private static void ReadPostfix(IReadMessage __instance, (int Bytes, long Start, long? CodecTicks) __state)
    {
        if (__state.Bytes <= 0 || current is not { enabled: true } instance) return;
        if (__state.Start != 0)
            decompressionTime!.SetValue(__instance, Stopwatch.GetElapsedTime(__state.Start));
#if SERVER
        if ((instance.AdaptiveRetries || instance.MeasureTraffic) && __instance.LengthBytes > 0 &&
            __instance.Buffer[0] == (byte)ClientPacketHeader.UPDATE_INGAME &&
            __instance.Sender is { } sender && instance.peers.TryGetValue(sender, out var peer) && peer.Recipient != null)
        {
            lock (peer) (peer.Retries ??= new EventRetryWindow()).ObserveUpdate(Environment.TickCount64);
        }
#endif
        if (instance.MeasureTraffic)
            instance.Incoming.Record(__instance.LengthBytes, __state.Bytes, __state.CodecTicks);
    }

    public void Dispose()
    {
        enabled = false;
        harmony.UnpatchSelf();
        if (ReferenceEquals(current, this)) current = null;
        codec.Dispose();
    }
}
