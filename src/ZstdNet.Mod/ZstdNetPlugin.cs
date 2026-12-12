using System.Diagnostics;
using System.Reflection;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using HarmonyLib;
using ZstdNet.Core;

namespace ZstdNet;

public sealed class ZstdNetPlugin : IBarotraumaPlugin
{
    private enum Header { Hello, Ack }

    [NetworkSerialize]
    public readonly record struct Capability(byte Version, int Nonce) : INetSerializableStruct;

    private TransportPatches? transport;
    private IGameNetwork? networking;
    private StatisticsSettings settings;
    private long sampleStart;
#if CLIENT
    private TrafficOverlay? overlay;
    private PropertyInfo? clientPeer;
    private long nextConnectionCheck;
#else
    private long lastHits, lastMerged, lastMergedBytes;
#endif

    public void Init()
    {
        TransportPatches? patches = null;
        try
        {
            // Resolve services from the plugin assembly so their registrations are removed on unload.
            var harmony = PluginServiceProvider.GetService<IHarmonyProvider>().GetHarmony();
            networking = PluginServiceProvider.GetService<IGameNetwork>();
            networking.RegisterNetworkHeaders<Header>();
            settings = StatisticsSettings.Load();
            patches = new TransportPatches(harmony) { MeasureTraffic = settings.Enabled };
#if SERVER
            patches.AdaptiveRetries = settings.AdaptiveRetries;
#endif
            patches.Install();
#if CLIENT
            clientPeer = AccessTools.Property(typeof(GameClient), "ClientPeer")
                ?? throw new MissingMemberException("GameClient.ClientPeer");
            networking.RegisterHandler<Header, Capability>(Header.Ack, ReceiveAck);
            if (settings.Enabled) overlay = TrafficOverlay.Install(harmony);
#else
            networking.RegisterHandler<Header, Capability>(Header.Hello, ReceiveHello);
#endif
            transport = patches;
            PluginServiceProvider.GetService<ISimpleHookService>()
                .RegisterHook<PluginOnPostUpdateDelegate>(OnUpdate);
            sampleStart = Stopwatch.GetTimestamp();
            Console.WriteLine($"[ZstdNet] Compression ready. Level {TransportPatches.Level}, protocol {PacketCodec.ProtocolVersion}.");
        }
        catch (Exception error)
        {
            patches?.Dispose();
            transport = null;
            Console.WriteLine($"[ZstdNet] Disabled during plugin initialization: {error}");
        }
    }

    public void OnContentLoaded() { }

#if CLIENT
    private void CheckConnection()
    {
        var client = GameMain.Client;
        if (transport == null || networking == null || GetConnection(client) is not { } conn) return;

        var state = transport.State(conn);
        if (state.CanEncode || client?.MyClient == null) return;

        if (!state.CanDecode)
        {
            // The first unreliable update from the server can overtake the reliable ACK.
            state.Nonce = Random.Shared.Next(1, int.MaxValue);
            state.CanDecode = true;
        }
        else
        {
            // Retry only after successful downstream decoding proves the peer uses ZstdNet.
            // Keep the nonce so a delayed ACK can still complete this connection's handshake.
            if (!state.ReceivedCompressed || state.HelloAttempts >= 4 ||
                Stopwatch.GetElapsedTime(state.LastHandshake).TotalSeconds < (1 << state.HelloAttempts)) return;
        }
        state.LastHandshake = Stopwatch.GetTimestamp();
        state.HelloAttempts++;
        networking.Send(Header.Hello, new Capability(PacketCodec.ProtocolVersion, state.Nonce));
        Console.WriteLine($"[ZstdNet] Sent protocol {PacketCodec.ProtocolVersion} hello (attempt {state.HelloAttempts}).");
    }

    private NetworkConnection? GetConnection(GameClient? client) =>
        client == null ? null : TransportPatches.ResolveConnection(clientPeer?.GetValue(client));

    private void ReceiveAck(Capability message)
    {
        if (transport == null || GetConnection(GameMain.Client) is not { } conn ||
            message.Version != PacketCodec.ProtocolVersion) return;

        var state = transport.State(conn);
        if (!state.CanDecode || state.CanEncode || state.Nonce != message.Nonce) return;
        state.CanEncode = true;
        Console.WriteLine("[ZstdNet] Compression negotiated with server.");
    }
#else
    private void ReceiveHello(Capability message, Client client)
    {
        if (transport == null || networking == null || client.Connection is not { } conn ||
            !TransportPatches.SupportsConnection(conn) || message.Version != PacketCodec.ProtocolVersion ||
            message.Nonce <= 0) return;

        var state = transport.State(conn);
        if (state.CanEncode && Stopwatch.GetElapsedTime(state.LastHandshake).TotalSeconds < 1) return;

        bool repeat = state.CanEncode;
        if (conn.GetType().Name == "LidgrenConnection") state.Recipient = client;
        state.LastHandshake = Stopwatch.GetTimestamp();
        state.CanDecode = true;
        networking.SendToClient(client, Header.Ack, message);
        state.CanEncode = true;
        Console.WriteLine(repeat ? $"[ZstdNet] Re-sent compression ACK to {client.Name}." :
            $"[ZstdNet] Compression negotiated with {client.Name} (v{message.Version}).");
    }
#endif

    private void OnUpdate(float deltaTime)
    {
        if (transport == null) return;
        long now = Stopwatch.GetTimestamp();
#if CLIENT
        // Joining via -connect can finish before the plugin is initialized.
        if (now >= nextConnectionCheck)
        {
            nextConnectionCheck = now + Stopwatch.Frequency / 2;
            CheckConnection();
        }
        if (overlay == null) return;
        overlay.UpdateInput();
        var peer = GameMain.Client is { } client ? clientPeer?.GetValue(client) : null;
        var connection = TransportPatches.ResolveConnection(peer);
        bool p2p = peer?.GetType().Name == "P2POwnerPeer" || connection?.GetType().Name == "SteamP2PConnection";
        if (overlay.SetConnection(connection, p2p))
        {
            transport.Outgoing.Take();
            transport.Incoming.Take();
            sampleStart = now;
        }
        if (connection == null) return;
#endif
        if (!settings.Enabled || now - sampleStart < settings.IntervalSeconds * Stopwatch.Frequency) return;
        double seconds = Stopwatch.GetElapsedTime(sampleStart, now).TotalSeconds;
        sampleStart = now;
        var sent = transport.Outgoing.Take();
        var received = transport.Incoming.Take();
#if CLIENT
        var state = transport.State(connection);
        overlay.Refresh(sent, received, seconds, state.CanEncode, state.ReceivedCompressed);
#else
        long hits = transport.CachedEvents;
        long merged = Interlocked.Read(ref transport.MergedFinalizes);
        long mergedBytes = Interlocked.Read(ref transport.MergedFinalizeBytes);
        var retries = transport.TakeEventRetries();
        string Rate(TrafficSnapshot s) => $"{s.RawBytes / seconds:F0} -> {s.ProcessedBytes / seconds:F0} B/s ({s.SavingPercent:F1}% saved)";
        Console.WriteLine($"[ZstdNet] {seconds:F1}s payload | TX {Rate(sent)} | RX {Rate(received)} | total {Rate(sent + received)} | " +
            $"encode {sent.AverageMicroseconds:F2} us/msg, decode {received.AverageMicroseconds:F2} us/msg | " +
            $"cache hits {hits - lastHits}, merged {merged - lastMerged} ({mergedBytes - lastMergedBytes} B) | " +
            $"event repeats {retries.Count} ({retries.Bytes} B), skipped {retries.Skipped} ({retries.SkippedBytes} B), adaptive={transport.AdaptiveRetries}");
        (lastHits, lastMerged, lastMergedBytes) = (hits, merged, mergedBytes);
#endif
    }

    public void Dispose()
    {
#if CLIENT
        overlay?.Dispose();
        overlay = null;
#endif
        transport?.Dispose();
        transport = null;
        networking = null;
    }
}
