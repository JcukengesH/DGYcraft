using System.Text;
using MinecraftTunnel.Client.Logging;
using MinecraftTunnel.Client.Transport;
using Xunit;

namespace MinecraftTunnel.Client.Tests;

/// <summary>
/// TransportClient state-machine tests against a scripted fake server:
/// HELLO/HELLO_ACK handshake, key agreement, protected DATA round-trip and the
/// pre-auth ERROR fast-fail (PROTOCOL.md B.6, B.7, B.8).
/// </summary>
public class TransportClientTests
{
    private const string Channel = "minecrafttunnel:transport";
    private const int MaxMessage = 16384;
    private const int MaxFragment = 8192;
    private const int MaxReassembled = 1024 * 1024;

    private static readonly byte[] Psk =
        Convert.FromBase64String("dGVzdC1zZWNyZXQtMzItYnl0ZXMtMTIzNDU2Nzg5MA==");
    private static readonly byte[] OtherPsk =
        Convert.FromBase64String("ZGlmZmVyZW50LXNlY3JldC1mb3ItdGVzdC0xMjM0NTY3OA==");

    /// <summary>Collects everything the client puts on the wire.</summary>
    private sealed class FakeServer
    {
        private readonly List<byte[]> _sent = new();

        public Task SendAsync(string channel, byte[] data)
        {
            Assert.Equal(Channel, channel);
            lock (_sent)
            {
                _sent.Add(data);
            }
            return Task.CompletedTask;
        }

        public byte[][] Sent
        {
            get { lock (_sent) return _sent.ToArray(); }
        }

        public byte[] ConcatAll()
        {
            var all = new List<byte>();
            foreach (byte[] p in Sent) all.AddRange(p);
            return all.ToArray();
        }
    }

    private static TransportClient NewClient(FakeServer server, TimeSpan helloTimeout)
    {
        var log = new ConsoleLogger { Verbosity = ConsoleLogger.Level.Info };
        return new TransportClient(server.SendAsync, Psk, Channel, MaxMessage, MaxFragment,
            MaxReassembled, helloTimeout, TimeSpan.FromSeconds(5), log);
    }

    private static (TransportCodec.DecodedMessage Hello, byte[] ClientNonce) BuildHello(
        FakeServer server)
    {
        for (int i = 0; i < 2000 && server.Sent.Length == 0; i++) Thread.Sleep(1);
        Assert.NotEmpty(server.Sent);
        byte[] raw = server.ConcatAll();
        var hello = TransportCodec.DecodeOne(raw, 0, raw.Length, MaxMessage)
                    ?? throw new InvalidOperationException("HELLO not decodable");
        Assert.Equal(MessageType.Hello, hello.Type);
        Assert.Equal(AuthCrypto.DeriveKeyId(Psk), hello.Payload[..AuthCrypto.KeyIdLen]);
        byte[] clientNonce = hello.Payload[
            AuthCrypto.KeyIdLen..(AuthCrypto.KeyIdLen + AuthCrypto.NonceLen)];
        return (hello, clientNonce);
    }

    private static byte[] BuildHelloAck(byte[] psk, byte[] clientNonce, byte[] serverNonce, uint seq)
    {
        byte[] body = AuthCrypto.Concat(serverNonce, clientNonce);
        byte[] header = TransportCodec.BuildHeader(MessageType.HelloAck, seq,
            body.Length + TransportCodec.AuthTagSize);
        byte[] tag = AuthCrypto.HelloAckTag(psk, header, serverNonce, clientNonce);
        return TransportCodec.Encode(MessageType.HelloAck, seq, AuthCrypto.Concat(body, tag), MaxMessage);
    }

    private static byte[] BuildTaggedData(AuthCrypto.DirectionKeys keys, byte[] body, uint seq)
    {
        byte[] header = TransportCodec.BuildHeader(MessageType.Data, seq,
            body.Length + TransportCodec.AuthTagSize);
        byte[] tag = AuthCrypto.MessageTag(keys.ServerToClient, header, body);
        return TransportCodec.Encode(MessageType.Data, seq, AuthCrypto.Concat(body, tag), MaxMessage);
    }

    private static async Task<(TransportClient Client, FakeServer Server, byte[] ClientNonce,
        AuthCrypto.DirectionKeys Keys)> EstablishedAsync(byte[]? serverNonce = null)
    {
        var server = new FakeServer();
        var client = NewClient(server, TimeSpan.FromSeconds(10));
        Task<bool> start = client.StartAsync(CancellationToken.None);
        (_, byte[] clientNonce) = BuildHello(server);
        byte[] sNonce = serverNonce ?? AuthCrypto.RandomBytes(AuthCrypto.NonceLen);
        client.OnCustomPayload(Channel, BuildHelloAck(Psk, clientNonce, sNonce, 1));
        Assert.True(await start);
        return (client, server, clientNonce, AuthCrypto.DeriveDirectionKeys(Psk, clientNonce, sNonce));
    }

    [Fact]
    public async Task Handshake_establishes_session_with_matching_key_id()
    {
        var (client, _, _, _) = await EstablishedAsync();
        Assert.Equal(TransportClient.TransportState.Established, client.State);
    }

    [Fact]
    public async Task HelloAck_with_wrong_secret_tag_is_rejected()
    {
        var server = new FakeServer();
        var client = NewClient(server, TimeSpan.FromSeconds(10));
        Task<bool> start = client.StartAsync(CancellationToken.None);
        (_, byte[] clientNonce) = BuildHello(server);

        // Server nonce is fine, but the tag was computed with another PSK.
        byte[] forged = BuildHelloAck(OtherPsk, clientNonce,
            AuthCrypto.RandomBytes(AuthCrypto.NonceLen), 1);
        client.OnCustomPayload(Channel, forged);

        Assert.False(await start);
        Assert.NotEqual(TransportClient.TransportState.Established, client.State);
    }

    [Fact]
    public async Task HelloAck_that_echoes_wrong_client_nonce_is_rejected()
    {
        var server = new FakeServer();
        var client = NewClient(server, TimeSpan.FromSeconds(10));
        Task<bool> start = client.StartAsync(CancellationToken.None);
        (_, byte[] clientNonce) = BuildHello(server);

        byte[] otherNonce = AuthCrypto.RandomBytes(AuthCrypto.NonceLen);
        // Tag computed for the nonce we did NOT send.
        client.OnCustomPayload(Channel, BuildHelloAck(Psk, otherNonce,
            AuthCrypto.RandomBytes(AuthCrypto.NonceLen), 1));

        Assert.False(await start);
        Assert.NotEqual(clientNonce, otherNonce);
    }

    [Fact]
    public async Task PreAuth_error_fails_handshake_immediately_not_on_timeout()
    {
        var server = new FakeServer();
        var client = NewClient(server, TimeSpan.FromSeconds(30)); // deliberately long

        Task<bool> start = client.StartAsync(CancellationToken.None);
        BuildHello(server);

        uint authFailed = ErrorCode.AuthFailed; // PROTOCOL.md B.8
        byte[] errorBody = AuthCrypto.Concat(
            new[] { (byte)(authFailed >> 24), (byte)(authFailed >> 16),
                    (byte)(authFailed >> 8), (byte)authFailed },
            Encoding.UTF8.GetBytes("unknown key id"));
        byte[] error = TransportCodec.Encode(MessageType.Error, 1, errorBody, MaxMessage);

        uint? seenCode = null;
        client.TransportErrorReceived += (code, _) => seenCode = code;

        client.OnCustomPayload(Channel, error); // untagged pre-auth ERROR

        Assert.False(await start.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(authFailed, seenCode);
        Assert.Equal(TransportClient.TransportState.Closed, client.State);
    }

    [Fact]
    public async Task Data_messages_are_tagged_and_reassembled_both_directions()
    {
        var (client, server, _, keys) = await EstablishedAsync();
        server.Sent.Length.ToString(); // no-op, keeps the local readable

        byte[] payload = Encoding.UTF8.GetBytes("mtn data roundtrip");
        await client.SendDataAsync(payload, CancellationToken.None);

        byte[][] afterHello = server.Sent[1..];
        byte[] wire = afterHello.SelectMany(x => x).ToArray();
        var data = TransportCodec.DecodeOne(wire, 0, wire.Length, MaxMessage)
                   ?? throw new InvalidOperationException("DATA not decodable");
        Assert.Equal(MessageType.Data, data.Type);
        Assert.NotNull(data.PayloadBody);
        Assert.NotNull(data.AuthTag);
        Assert.Equal(AuthCrypto.MessageTag(keys.ClientToServer, data.Header, data.PayloadBody!),
            data.AuthTag);

        // Echo the same body back on the server->client key with a fresh sequence.
        byte[]? received = null;
        client.DataReceived += b => received = b;
        client.OnCustomPayload(Channel, BuildTaggedData(keys, data.PayloadBody!, seq: 2));
        Assert.Equal(payload, received);
    }

    [Fact]
    public async Task Data_with_invalid_tag_is_not_delivered()
    {
        var (client, server, _, _) = await EstablishedAsync();
        byte[] payload = "do not deliver me"u8.ToArray();
        await client.SendDataAsync(payload, CancellationToken.None);
        byte[] wire = server.Sent[1..].SelectMany(x => x).ToArray();
        var data = TransportCodec.DecodeOne(wire, 0, wire.Length, MaxMessage)!;

        bool delivered = false;
        client.DataReceived += _ => delivered = true;
        string? closed = null;
        client.TransportClosed += reason => closed = reason;

        // Correct shape, but the tag comes from a different key schedule.
        var foreign = AuthCrypto.DeriveDirectionKeys(OtherPsk,
            new byte[AuthCrypto.NonceLen], new byte[AuthCrypto.NonceLen]);
        byte[] header = TransportCodec.BuildHeader(MessageType.Data, 2,
            data.PayloadBody!.Length + TransportCodec.AuthTagSize);
        byte[] badTag = AuthCrypto.MessageTag(foreign.ServerToClient, header, data.PayloadBody);
        client.OnCustomPayload(Channel, TransportCodec.Encode(MessageType.Data, 2,
            AuthCrypto.Concat(data.PayloadBody, badTag), MaxMessage));

        Assert.False(delivered);
        Assert.NotNull(closed); // tag failure is a fatal stream error
    }

    [Fact]
    public async Task Oversized_logical_message_is_refused_before_sending()
    {
        var (client, server, _, _) = await EstablishedAsync();
        int before = server.Sent.Length;
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            client.SendDataAsync(new byte[client.MaxLogicalMessageSize + 1], CancellationToken.None));
        Assert.Equal(before, server.Sent.Length);
    }

    [Fact]
    public void MaxLogicalMessageSize_exposes_the_configured_cap()
    {
        var client = NewClient(new FakeServer(), TimeSpan.FromSeconds(5));
        Assert.Equal(MaxReassembled, client.MaxLogicalMessageSize);
    }
}
