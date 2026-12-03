using System.Buffers.Binary;
using MinecraftTunnel.Client.Logging;

namespace MinecraftTunnel.Client.Transport;

/// <summary>
/// Client-side MTN session (PROTOCOL.md B.3–B.7): HELLO/ACK with PSK auth,
/// tagged PING/PONG with RTT measurement, fragmented DATA transfer, replay
/// and tag checks, statistics. Thread-safe enough for one inbound pump +
/// sequential user commands (all mutation under a lock).
/// </summary>
public sealed class TransportClient
{
    public enum TransportState
    {
        NotConnected,
        AwaitingAck,
        Established,
        Closed,
    }

    private readonly Func<string, byte[], Task> _sendPayload;
    private readonly byte[] _psk;
    private readonly int _maxMessageSize;
    private readonly int _maxFragmentBody;
    private readonly int _maxReassembled;
    private readonly TimeSpan _helloTimeout;
    private readonly TimeSpan _pingTimeout;
    private readonly ConsoleLogger _log;

    private readonly object _gate = new();
    private readonly StreamParser _inbound;
    private readonly FragmentReassembler _reassembler;

    private uint _nextC2sSeq = 1;
    private uint _lastS2cSeq;
    private byte[]? _clientNonce;
    private byte[]? _serverNonce;
    private AuthCrypto.DirectionKeys _keys;
    private int _nextClientMessageId = 1;
    private uint _nextPingId;
    private readonly Dictionary<uint, TaskCompletionSource<TimeSpan>> _pendingPings = new();
    private TaskCompletionSource<bool>? _helloAckTcs;

    public TransportState State { get; private set; } = TransportState.NotConnected;
    public string Channel { get; }

    // events
    public event Action<byte[]>? DataReceived;
    public event Action<uint, string>? TransportErrorReceived;
    public event Action<string?>? TransportClosed;

    // stats
    /// <summary>Largest logical (pre-fragmentation) message this transport accepts.</summary>
    public int MaxLogicalMessageSize => _maxReassembled;
    public long MessagesSent { get; private set; }
    public long MessagesReceived { get; private set; }
    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }
    public long DataMessagesSent { get; private set; }
    public long DataMessagesReceived { get; private set; }
    public double LastPingMs { get; private set; } = -1;
    public double MinPingMs { get; private set; } = double.PositiveInfinity;
    public double MaxPingMs { get; private set; }
    public double AvgPingMs { get; private set; }
    public int PingCount { get; private set; }
    public DateTimeOffset? EstablishedAt { get; private set; }

    public TransportClient(
        Func<string, byte[], Task> sendPayload,
        byte[] psk,
        string channel,
        int maxMessageSize,
        int maxFragmentBody,
        int maxReassembled,
        TimeSpan helloTimeout,
        TimeSpan pingTimeout,
        ConsoleLogger log)
    {
        _sendPayload = sendPayload;
        _psk = psk;
        Channel = channel;
        _maxMessageSize = maxMessageSize;
        _maxFragmentBody = maxFragmentBody;
        _maxReassembled = maxReassembled;
        _helloTimeout = helloTimeout;
        _pingTimeout = pingTimeout;
        _log = log;
        _inbound = new StreamParser(maxMessageSize);
        _reassembler = new FragmentReassembler(maxReassembled, 16, 30_000);
    }

    /// <summary>Starts the transport: sends HELLO, waits for a verified HELLO_ACK.</summary>
    public async Task<bool> StartAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (State != TransportState.NotConnected && State != TransportState.Closed)
            {
                throw new InvalidOperationException($"transport in state {State}");
            }
            State = TransportState.AwaitingAck;
            _clientNonce = AuthCrypto.RandomBytes(AuthCrypto.NonceLen);
            _helloAckTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        byte[] keyId = AuthCrypto.DeriveKeyId(_psk);
        uint helloSeq = NextSeq();
        byte[] helloBody = AuthCrypto.Concat(keyId, _clientNonce);
        byte[] helloHeader = TransportCodec.BuildHeader(MessageType.Hello, helloSeq,
            helloBody.Length + TransportCodec.AuthTagSize);
        byte[] helloTag = AuthCrypto.HelloTag(_psk, helloHeader, keyId, _clientNonce);
        byte[] hello = TransportCodec.Encode(MessageType.Hello, helloSeq,
            AuthCrypto.Concat(helloBody, helloTag), _maxMessageSize);

        await SendRawAsync(hello, ct).ConfigureAwait(false);
        _log.Debug($"HELLO sent (seq={helloSeq}, keyId={Convert.ToHexString(keyId, 0, 4)}...)");

        var done = await Task.WhenAny(_helloAckTcs.Task, Task.Delay(_helloTimeout, ct))
            .ConfigureAwait(false);
        if (done != _helloAckTcs.Task)
        {
            _log.Error("HELLO_ACK timeout — server plugin not responding on channel");
            return false;
        }
        bool acked = await _helloAckTcs.Task.ConfigureAwait(false);
        if (!acked)
        {
            _log.Error("server rejected the transport handshake (see transport error above)");
        }
        return acked;
    }

    /// <summary>Inbound Custom Payload pump. Safe to wire directly from the connection event.</summary>
    public void OnCustomPayload(string channel, byte[] data)
    {
        if (!channel.Equals(Channel, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        List<TransportCodec.DecodedMessage> messages;
        lock (_gate)
        {
            MessagesReceived++;
            BytesReceived += data.Length;
            try
            {
                messages = _inbound.Feed(data);
            }
            catch (TransportProtocolException e)
            {
                _log.Error($"transport stream error: {e.Message}");
                _inbound.Reset();
                RaiseClosed("fatal stream error: " + e.Message);
                return;
            }
        }

        foreach (var msg in messages)
        {
            HandleMessage(msg);
        }
    }

    private void HandleMessage(TransportCodec.DecodedMessage msg)
    {
        try
        {
            switch (msg.Type)
            {
                case MessageType.HelloAck:
                    HandleHelloAck(msg);
                    break;
                case MessageType.Pong:
                    HandleProtected(msg, ExpectPong);
                    break;
                case MessageType.Data:
                    HandleProtected(msg, ExpectData);
                    break;
                case MessageType.Error:
                    HandleProtected(msg, ExpectError, allowUntaggedPreAuth: true);
                    break;
                case MessageType.Disconnect:
                    HandleProtected(msg, ExpectDisconnect);
                    break;
                case MessageType.Ping:
                    _log.Warn("unexpected server-originated PING ignored");
                    break;
                default:
                    _log.Warn($"unknown inbound MTN type 0x{(byte)msg.Type:X2} ignored");
                    break;
            }
        }
        catch (TransportProtocolException e)
        {
            _log.Error($"MTN {msg.Type}: {e.Message}");
            if (e.FatalStream)
            {
                lock (_gate)
                {
                    _inbound.Reset();
                }
                RaiseClosed("protocol violation: " + e.Message);
            }
        }
    }

    private void HandleHelloAck(TransportCodec.DecodedMessage msg)
    {
        TaskCompletionSource<bool> tcs;
        lock (_gate)
        {
            if (State != TransportState.AwaitingAck)
            {
                _log.Warn("HELLO_ACK outside handshake — ignored");
                return;
            }
            tcs = _helloAckTcs!;
        }

        byte[] body = msg.PayloadBody
            ?? throw new TransportProtocolException(ErrorCode.InvalidFormat, "HELLO_ACK too short");
        if (body.Length != 32 || msg.AuthTag is null)
        {
            tcs.TrySetResult(false);
            throw new TransportProtocolException(ErrorCode.InvalidFormat, "bad HELLO_ACK length");
        }
        byte[] serverNonce = body[..16];
        byte[] echoedClientNonce = body[16..];
        if (!AuthCrypto.FixedEquals(echoedClientNonce, _clientNonce!))
        {
            tcs.TrySetResult(false);
            throw new TransportProtocolException(ErrorCode.AuthFailed,
                "HELLO_ACK did not echo our client nonce");
        }
        byte[] expected = AuthCrypto.HelloAckTag(_psk, msg.Header, serverNonce, _clientNonce!);
        if (!AuthCrypto.FixedEquals(expected, msg.AuthTag!))
        {
            tcs.TrySetResult(false);
            throw new TransportProtocolException(ErrorCode.AuthFailed,
                "server HELLO_ACK tag invalid — wrong PSK or tampering");
        }

        lock (_gate)
        {
            _serverNonce = serverNonce;
            _keys = AuthCrypto.DeriveDirectionKeys(_psk, _clientNonce!, serverNonce);
            State = TransportState.Established;
            EstablishedAt = DateTimeOffset.UtcNow;
            _lastS2cSeq = msg.Sequence;
        }
        _log.Debug($"HELLO_ACK verified (seq={msg.Sequence})");
        tcs.TrySetResult(true);
    }

    /// <summary>
    /// All post-handshake inbound messages must carry a valid s2c tag and a
    /// strictly increasing sequence (replay protection, B.5/B.6).
    /// </summary>
    private void HandleProtected(TransportCodec.DecodedMessage msg,
        Action<TransportCodec.DecodedMessage, byte[]> onBody,
        bool allowUntaggedPreAuth = false)
    {
        bool established;
        lock (_gate)
        {
            established = State == TransportState.Established;
        }

        if (!established)
        {
            if (allowUntaggedPreAuth && msg.Type == MessageType.Error)
            {
                var (code, text) = ParseErrorBody(msg.Payload); // diagnostic only
                _log.Warn($"server transport error (pre-auth): {ErrorCode.Name(code)}: {text}");
                TransportErrorReceived?.Invoke(code, text);
                // The server rejected us before authentication (wrong secret,
                // unknown key id, bad HELLO): stop waiting for HELLO_ACK now
                // instead of burning the whole timeout.
                lock (_gate)
                {
                    if (State == TransportState.AwaitingAck)
                    {
                        State = TransportState.Closed;
                    }
                    _helloAckTcs?.TrySetResult(false);
                }
                return;
            }
            _log.Warn($"{msg.Type} received before handshake completed — dropped");
            return;
        }

        byte[]? body = msg.PayloadBody;
        byte[]? tag = msg.AuthTag;
        if (body is null || tag is null)
        {
            throw new TransportProtocolException(ErrorCode.AuthFailed,
                $"{msg.Type} without Auth Tag on established session", true);
        }
        byte[] expected = AuthCrypto.MessageTag(_keys.ServerToClient, msg.Header, body);
        if (!AuthCrypto.FixedEquals(expected, tag))
        {
            throw new TransportProtocolException(ErrorCode.AuthFailed,
                $"{msg.Type} failed tag verification", true);
        }

        lock (_gate)
        {
            if (msg.Sequence <= _lastS2cSeq)
            {
                throw new TransportProtocolException(ErrorCode.BadSequence,
                    $"{msg.Type} sequence regression ({msg.Sequence} <= {_lastS2cSeq})", false);
            }
            _lastS2cSeq = msg.Sequence;
        }

        onBody(msg, body);
    }

    private void ExpectPong(TransportCodec.DecodedMessage msg, byte[] body)
    {
        if (body.Length < 4)
        {
            _log.Warn("PONG without correlation id ignored");
            return;
        }
        uint id = BinaryPrimitives.ReadUInt32BigEndian(body);
        TaskCompletionSource<TimeSpan>? tcs;
        lock (_gate)
        {
            _pendingPings.TryGetValue(id, out tcs);
            _pendingPings.Remove(id);
        }
        if (tcs is null)
        {
            _log.Debug("PONG for unknown id — ignored");
            return;
        }
        double ms = 0;
        if (body.Length >= 12)
        {
            int startTicks = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(4));
            int nowTicks = Environment.TickCount;
            ms = nowTicks - startTicks;
        }
        lock (_gate)
        {
            LastPingMs = ms;
            MinPingMs = Math.Min(MinPingMs, ms);
            MaxPingMs = Math.Max(MaxPingMs, ms);
            AvgPingMs = (AvgPingMs * PingCount + ms) / (PingCount + 1);
            PingCount++;
        }
        tcs.TrySetResult(TimeSpan.FromMilliseconds(ms));
    }

    private void ExpectData(TransportCodec.DecodedMessage msg, byte[] body)
    {
        var env = FragmentReassembler.ParseEnvelope(body);
        byte[]? complete = _reassembler.Add(env, Environment.TickCount64);
        if (complete is not null)
        {
            lock (_gate)
            {
                DataMessagesReceived++;
            }
            DataReceived?.Invoke(complete);
        }
    }

    private void ExpectError(TransportCodec.DecodedMessage msg, byte[] body)
    {
        var (code, text) = ParseErrorBody(body);
        _log.Warn($"server transport error: {ErrorCode.Name(code)}: {text}");
        TransportErrorReceived?.Invoke(code, text);
        if (code is ErrorCode.AuthFailed or ErrorCode.BadSequence or ErrorCode.InvalidFormat
            or ErrorCode.PayloadTooLarge or ErrorCode.ProtocolVersion)
        {
            RaiseClosed($"server closed transport session: {ErrorCode.Name(code)}");
        }
    }

    private void ExpectDisconnect(TransportCodec.DecodedMessage msg, byte[] body)
    {
        var (_, text) = ParseErrorBody(body);
        _log.Warn("server sent transport DISCONNECT: " + (text.Length > 0 ? text : "(no reason)"));
        RaiseClosed("server disconnected transport");
    }

    // --- outbound ---

    public async Task<TimeSpan> PingAsync(CancellationToken ct)
    {
        EnsureEstablished();
        uint id;
        TaskCompletionSource<TimeSpan> tcs;
        lock (_gate)
        {
            id = ++_nextPingId;
            tcs = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingPings[id] = tcs;
        }

        byte[] body = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0), id);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(4), Environment.TickCount);
        body[8] = 0xDE; body[9] = 0xAD; body[10] = 0xBE; body[11] = 0xEF;

        await SendProtectedAsync(MessageType.Ping, body, ct).ConfigureAwait(false);

        var done = await Task.WhenAny(tcs.Task, Task.Delay(_pingTimeout, ct)).ConfigureAwait(false);
        lock (_gate)
        {
            _pendingPings.Remove(id);
        }
        if (done != tcs.Task)
        {
            throw new TimeoutException($"PONG timeout after {_pingTimeout.TotalMilliseconds:0} ms");
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>Sends one logical message, fragmenting transparently.</summary>
    public async Task SendDataAsync(byte[] logicalMessage, CancellationToken ct)
    {
        EnsureEstablished();
        if (logicalMessage.Length > _maxReassembled)
        {
            throw new ArgumentException($"message {logicalMessage.Length} > {_maxReassembled} limit");
        }
        int messageId;
        lock (_gate)
        {
            messageId = _nextClientMessageId;
            _nextClientMessageId = (_nextClientMessageId & 0x7FFF_FFFF) + 1;
        }
        var fragmenter = new Fragmenter(_maxFragmentBody);
        foreach (var f in fragmenter.Split(messageId, logicalMessage))
        {
            await SendProtectedAsync(MessageType.Data, Fragmenter.BuildEnvelope(f), ct)
                .ConfigureAwait(false);
        }
        lock (_gate)
        {
            DataMessagesSent++;
        }
    }

    public async Task SendDisconnectAsync(string reason, CancellationToken ct)
    {
        if (State != TransportState.Established)
        {
            return;
        }
        byte[] body = BuildErrorBody(0, reason);
        try
        {
            await SendProtectedAsync(MessageType.Disconnect, body, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            _log.Debug("DISCONNECT not delivered (socket already gone)");
        }
        finally
        {
            lock (_gate)
            {
                State = TransportState.Closed;
            }
        }
    }

    private async Task SendProtectedAsync(MessageType type, byte[] body, CancellationToken ct)
    {
        uint seq = NextSeq();
        byte[] header = TransportCodec.BuildHeader(type, seq, body.Length + TransportCodec.AuthTagSize);
        byte[] tag = AuthCrypto.MessageTag(_keys.ClientToServer, header, body);
        byte[] wire = TransportCodec.Encode(type, seq, AuthCrypto.Concat(body, tag), _maxMessageSize);
        await SendRawAsync(wire, ct).ConfigureAwait(false);
    }

    private async Task SendRawAsync(byte[] wire, CancellationToken ct)
    {
        await _sendPayload(Channel, wire).ConfigureAwait(false);
        lock (_gate)
        {
            MessagesSent++;
            BytesSent += wire.Length;
        }
    }

    private uint NextSeq()
    {
        lock (_gate)
        {
            if (_nextC2sSeq == 0)
            {
                throw new TransportProtocolException(ErrorCode.BadSequence,
                    "sequence space exhausted — reconnect required", true);
            }
            return _nextC2sSeq++;
        }
    }

    private void EnsureEstablished()
    {
        lock (_gate)
        {
            if (State != TransportState.Established)
            {
                throw new InvalidOperationException($"transport not established (state: {State})");
            }
        }
    }

    private static (uint code, string text) ParseErrorBody(byte[] body)
    {
        if (body.Length < 4)
        {
            return (0, "");
        }
        uint code = BinaryPrimitives.ReadUInt32BigEndian(body);
        string text = System.Text.Encoding.UTF8.GetString(body, 4, body.Length - 4);
        return (code, text);
    }

    private static byte[] BuildErrorBody(uint code, string text)
    {
        byte[] textBytes = System.Text.Encoding.UTF8.GetBytes(text);
        byte[] body = new byte[4 + textBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(0), code);
        textBytes.CopyTo(body.AsSpan(4));
        return body;
    }

    private void RaiseClosed(string? reason)
    {
        lock (_gate)
        {
            if (State == TransportState.Closed)
            {
                return;
            }
            State = TransportState.Closed;
            foreach (var tcs in _pendingPings.Values)
            {
                tcs.TrySetException(new IOException("transport closed"));
            }
            _pendingPings.Clear();
            _helloAckTcs?.TrySetResult(false);
        }
        TransportClosed?.Invoke(reason);
    }

    public void MarkConnectionLost() => RaiseClosed("connection lost");
}

file static class TransportCodecExtensions
{
    public static bool authTagMissing(this TransportCodec.DecodedMessage m) => m.AuthTag is null;
}
