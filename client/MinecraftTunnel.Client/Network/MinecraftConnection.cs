using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MinecraftTunnel.Client.Logging;
using MinecraftTunnel.Client.Protocol;

namespace MinecraftTunnel.Client.Network;

/// <summary>
/// Minimal Minecraft Java Edition 1.20.1 client connection: TCP + framing +
/// Handshake + Login (offline servers) + Play-state housekeeping (Keep Alive,
/// teleport confirm, Custom Payload routing). See PROTOCOL.md A.*.
/// </summary>
public sealed class MinecraftConnection : IAsyncDisposable
{
    private readonly TcpClient _tcp = new() { NoDelay = true };
    private readonly FrameCodec _framing = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConsoleLogger _log;
    private CancellationTokenSource? _loopCts;
    private Task? _receiveLoop;
    private int _state; // ConnectionState ordinal
    private readonly TaskCompletionSource<bool> _playReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the server has sent its first Play-state packet
    /// (the connection flip on the server side may lag Login Success slightly).</summary>
    public Task PlayReadyTask => _playReady.Task;

    public ConnectionState State => (ConnectionState)Volatile.Read(ref _state);
    public Guid ServerUuid { get; private set; }
    public string ServerUsername { get; private set; } = "";
    public bool CompressionNegotiated => _framing.CompressionEnabled;
    public int? CompressionThreshold => _framing.CompressionThreshold;

    /// <summary>Raised for every Custom Payload on any channel with its raw body.</summary>
    public event Action<string, byte[]>? CustomPayloadReceived;

    /// <summary>Raised when the connection ends: null reason = clean TCP close, else server message.</summary>
    public event Action<string?>? ConnectionClosed;

    /// <summary>Raised for latency pings the server sends (clientbound 0x32 is absent in 1.20.1 subset; kept for completeness).</summary>
    public MinecraftConnection(ConsoleLogger log)
    {
        _log = log;
    }

    /// <summary>
    /// Establishes TCP + Minecraft Handshake + Login. Throws on any protocol
    /// failure — never fakes success.
    /// </summary>
    public async Task ConnectAsync(string host, int port, string username,
        TimeSpan connectTimeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(connectTimeout);

        var connectTask = _tcp.ConnectAsync(host, port, timeoutCts.Token);
        try
        {
            await connectTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"TCP connect to {host}:{port} timed out");
        }
        Volatile.Write(ref _state, (int)ConnectionState.Handshake);
        _log.Ok($"TCP connection established ({host}:{port})");

        Stream stream = _tcp.GetStream();
        _ = stream; // referenced via helper below

        // --- Handshake (A.4) ---
        var hs = new PacketBuffer()
            .WriteVarInt(PacketIds.Handshake)
            .WriteVarInt(PacketIds.ProtocolVersion)
            .WriteString(host)
            .WriteU16BE((ushort)port)
            .WriteVarInt(PacketIds.NextStateLogin);
        await WritePacketAsync(hs.ToArray(), ct).ConfigureAwait(false);
        _log.Ok("Minecraft handshake sent");

        // --- Login Start (A.5.1): username + absent UUID ---
        var login = new PacketBuffer()
            .WriteVarInt(PacketIds.LoginStart)
            .WriteString(username)
            .WriteU8(0); // UUID option: absent
        Volatile.Write(ref _state, (int)ConnectionState.Login);
        await WritePacketAsync(login.ToArray(), ct).ConfigureAwait(false);
        _log.Debug($"Login Start sent (username={username})");

        // --- Login response loop (A.5.2) ---
        bool gotSuccess = false;
        bool compressionSeen = _framing.CompressionEnabled;
        byte[]? firstPlayPacket = null;
        try
        {
            while (!gotSuccess)
            {
                byte[] packet = await _framing.ReadPacketAsync(stream, ct).ConfigureAwait(false);
                int id = VarInt.Read(packet);
                switch (id)
                {
                    case PacketIds.LoginDisconnect:
                        throw new MinecraftLoginException(
                            "server refused login: " + DescribeComponent(ReadStringAt(packet, VarInt.SizeOf(id))));
                    case PacketIds.LoginEncryptionRequest:
                        throw new MinecraftLoginException(
                            "server requested encryption (online-mode is on). This transport " +
                            "supports offline-mode servers only — PROTOCOL.md A.2.");
                    case PacketIds.LoginSetCompression:
                    {
                        int threshold = VarInt.Read(packet[VarInt.SizeOf(id)..]);
                        _framing.SetCompressionThreshold(threshold);
                        compressionSeen = true;
                        _log.Debug($"Set Compression threshold={threshold}");
                        break;
                    }
                    case PacketIds.LoginSuccess:
                    {
                        var (uuid, name) = ReadLoginSuccess(packet);
                        ServerUuid = uuid;
                        ServerUsername = name;
                        gotSuccess = true;
                        break;
                    }
                    case PacketIds.LoginPluginRequest:
                        await AnswerPluginRequest(packet, ct).ConfigureAwait(false);
                        break;
                    default:
                        // Only the documented login packets exist before success; anything
                        // else means our framing/state is out of sync — fail loudly.
                        throw new MinecraftLoginException(
                            $"unexpected packet 0x{id:X2} during login (state out of sync?). " +
                            $"packet({packet.Length}B)= {Convert.ToHexString(packet.AsSpan(0, Math.Min(24, packet.Length)))}");
                }
            }
        }
        catch (EndOfStreamException)
        {
            throw new MinecraftLoginException("connection closed by server during login");
        }
        _log.Ok($"Login successful (uuid={ServerUuid})");
        Volatile.Write(ref _state, (int)ConnectionState.Play);

        // --- Probe for a trailing Set Compression right after success (order varies) ---
        if (!compressionSeen)
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromMilliseconds(1000));
            try
            {
                byte[] packet = await _framing.ReadPacketAsync(stream, probeCts.Token)
                    .ConfigureAwait(false);
                int id = VarInt.Read(packet);
                if (id == PacketIds.LoginSetCompression)
                {
                    int threshold = VarInt.Read(packet[VarInt.SizeOf(id)..]);
                    _framing.SetCompressionThreshold(threshold);
                    _log.Debug($"Set Compression (post-success) threshold={threshold}");
                }
                else
                {
                    firstPlayPacket = packet; // a real play packet already arrived
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _log.Debug("no Set Compression observed; continuing without compression");
            }
            catch (EndOfStreamException)
            {
                throw new MinecraftLoginException("connection closed during login");
            }
        }
        _log.Ok($"Compression: {(_framing.CompressionEnabled ? $"zlib, threshold={_framing.CompressionThreshold}" : "none")}");

        _loopCts = new CancellationTokenSource();
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(stream, firstPlayPacket, _loopCts.Token));
    }

    private async Task ReceiveLoopAsync(Stream stream, byte[]? pendingPacket, CancellationToken ct)
    {
        string? closeReason = null;
        bool clean = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[] packet = pendingPacket ?? await _framing.ReadPacketAsync(stream, ct)
                    .ConfigureAwait(false);
                pendingPacket = null;

                int id = VarInt.Read(packet);
                int off = VarInt.SizeOf(id);
                _playReady.TrySetResult(true);
                if (id is not (PacketIds.PlayKeepAlive or PacketIds.PlayPosition
                        or PacketIds.PlayCustomPayload or PacketIds.PlayDisconnect))
                {
                    _log.Debug($"play inbound 0x{id:X2} ({packet.Length}B) ignored");
                }
                switch (id)
                {
                    case PacketIds.PlayKeepAlive: // A.6.1
                    {
                        long keepId = ReadI64BE(packet.AsSpan(off));
                        var reply = new PacketBuffer()
                            .WriteVarInt(PacketIds.PlayKeepAliveSend)
                            .WriteI64BE(keepId);
                        await WritePacketAsync(reply.ToArray(), ct).ConfigureAwait(false);
                        _log.Debug($"Keep Alive answered (id={keepId})");
                        break;
                    }
                    case PacketIds.PlayPosition: // A.6.1 — confirm teleports
                    {
                        // layout: f64 x, f64 y, f64 z, f32 yaw, f32 pitch, i8 flags, varint teleportId
                        int pos = off + 8 + 8 + 8 + 4 + 4 + 1;
                        int? teleportId = VarInt.TryRead(packet.AsSpan(pos), out int used);
                        if (teleportId is null)
                        {
                            throw new ProtocolFormatException("malformed Position packet");
                        }
                        var reply = new PacketBuffer()
                            .WriteVarInt(PacketIds.PlayTeleportConfirm)
                            .WriteVarInt(teleportId.Value);
                        await WritePacketAsync(reply.ToArray(), ct).ConfigureAwait(false);
                        _log.Debug($"Teleport confirmed (id={teleportId.Value})");
                        break;
                    }
                    case PacketIds.PlayCustomPayload: // A.6.1
                    {
                        string channel = ReadStringAt(packet, off);
                        int chanConsumed = StringBytesConsumed(packet.AsSpan(off));
                        byte[] data = packet[(off + chanConsumed)..];
                        CustomPayloadReceived?.Invoke(channel, data);
                        break;
                    }
                    case PacketIds.PlayDisconnect: // server kick with JSON reason
                    {
                        closeReason = DescribeComponent(ReadStringAt(packet, off));
                        _log.Warn($"server disconnect: {closeReason}");
                        return; // loop exits; ConnectionClosed raised in finally
                    }
                    default:
                        // Any other game packet is parsed away at frame level and ignored.
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            clean = true; // local CloseAsync()
        }
        catch (EndOfStreamException)
        {
            closeReason ??= "TCP connection closed by peer";
        }
        catch (IOException e)
        {
            closeReason ??= "network error: " + e.Message;
        }
        catch (ProtocolFormatException e)
        {
            closeReason = "protocol error: " + e.Message;
            _log.Error($"frame error: {e.Message}");
        }
        finally
        {
            Volatile.Write(ref _state, (int)ConnectionState.Closed);
            try
            {
                ConnectionClosed?.Invoke(closeReason ?? (clean ? null : "connection lost"));
            }
            catch
            {
                // event handler must never crash the loop
            }
        }
    }

    /// <summary>Custom payload send (serverbound 0x0D): channel + rest bytes.</summary>
    public async Task SendCustomPayloadAsync(string channel, byte[] data, CancellationToken ct)
    {
        if (State != ConnectionState.Play)
        {
            throw new InvalidOperationException($"cannot send payload in state {State}");
        }
        var buffer = new PacketBuffer()
            .WriteVarInt(PacketIds.PlayCustomPayloadSend)
            .WriteString(channel)
            .WriteBytes(data);
        await WritePacketAsync(buffer.ToArray(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Announces the channels this client accepts (serverbound 0x0D on
    /// "minecraft:register", payload = NUL-separated UTF-8 channel names).
    /// Paper drops server -> client payloads on channels the client never
    /// registered, so this MUST precede any transport traffic (PROTOCOL.md A.6.1).
    /// </summary>
    public async Task RegisterChannelsAsync(CancellationToken ct, params string[] channels)
    {
        if (State != ConnectionState.Play)
        {
            throw new InvalidOperationException($"cannot register channels in state {State}");
        }
        var payload = new List<byte>();
        foreach (string channel in channels)
        {
            payload.AddRange(Encoding.UTF8.GetBytes(channel));
            payload.Add(0x00);
        }
        var buffer = new PacketBuffer()
            .WriteVarInt(PacketIds.PlayCustomPayloadSend)
            .WriteString("minecraft:register")
            .WriteBytes(payload.ToArray());
        await WritePacketAsync(buffer.ToArray(), ct).ConfigureAwait(false);
        _log.Debug($"registered channel(s): {string.Join(", ", channels)}");
    }

    public async Task CloseAsync()
    {
        _loopCts?.Cancel();
        try
        {
            if (_receiveLoop is not null)
            {
                await _receiveLoop.ConfigureAwait(false);
            }
        }
        catch
        {
            // loop terminates by cancellation
        }
        Volatile.Write(ref _state, (int)ConnectionState.Closed);
        _tcp.Close();
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _tcp.Dispose();
        _writeLock.Dispose();
        _loopCts?.Dispose();
    }

    private async Task WritePacketAsync(byte[] packet, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _framing.WritePacketAsync(_tcp.GetStream(), packet, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task AnswerPluginRequest(byte[] packet, CancellationToken ct)
    {
        // login plugin request: varint id, String channel, rest data.
        // Response (per official tables): same varint id + Boolean success + rest data (empty).
        int off = VarInt.SizeOf(PacketIds.LoginPluginRequest);
        int messageId = VarInt.Read(packet.AsSpan(off));
        var reply = new PacketBuffer()
            .WriteVarInt(PacketIds.LoginPluginResponse)
            .WriteVarInt(messageId)
            .WriteU8(1); // success = true, empty payload
        await WritePacketAsync(reply.ToArray(), ct).ConfigureAwait(false);
        _log.Debug($"answered Login Plugin Request (message id {messageId})");
    }

    // --- field readers ---

    private (Guid uuid, string username) ReadLoginSuccess(byte[] packet)
    {
        int off = VarInt.SizeOf(PacketIds.LoginSuccess);
        // Mojang sends the UUID as 16 big-endian bytes (a/b/c as unsigned BE).
        Span<byte> u = packet.AsSpan(off, 16);
        var uuid = new Guid(
            unchecked((uint)((u[0] << 24) | (u[1] << 16) | (u[2] << 8) | u[3])),
            unchecked((ushort)((u[4] << 8) | u[5])),
            unchecked((ushort)((u[6] << 8) | u[7])),
            u[8], u[9], u[10], u[11], u[12], u[13], u[14], u[15]);
        off += 16;
        string username = ReadStringAt(packet, off);
        return (uuid, username);
    }

    private static string ReadStringAt(byte[] packet, int offset)
    {
        string s = VarInt.ReadString(packet.AsSpan(offset), out int consumed);
        if (consumed == 0)
        {
            throw new ProtocolFormatException("malformed String field");
        }
        return s;
    }

    private static int StringBytesConsumed(ReadOnlySpan<byte> span)
    {
        VarInt.ReadString(span, out int consumed);
        return consumed;
    }

    private static long ReadI64BE(ReadOnlySpan<byte> span)
    {
        long v = 0;
        for (int i = 0; i < 8; i++)
        {
            v = (v << 8) | span[i];
        }
        return v;
    }

    /// <summary>Best-effort flattening of a JSON text component for display.</summary>
    internal static string DescribeComponent(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "(no reason given)";
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.String)
            {
                return doc.RootElement.GetString()!;
            }
            if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            {
                return t.GetString()!;
            }
        }
        catch (JsonException)
        {
            if (!json.StartsWith('{'))
            {
                return json;
            }
        }
        return json;
    }
}

/// <summary>Login-phase rejection (disconnect packet, encryption requirement, etc.).</summary>
public class MinecraftLoginException : Exception
{
    public MinecraftLoginException(string message) : base(message) { }
}
