using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MinecraftTunnel.Client.Configuration;
using MinecraftTunnel.Client.Logging;
using MinecraftTunnel.Client.Network;
using MinecraftTunnel.Client.Protocol;
using MinecraftTunnel.Client.Transport;

namespace MinecraftTunnel.Client;

/// <summary>
/// Orchestrates one Minecraft connection + MTN transport session and the
/// operations the console REPL exposes.
/// </summary>
public sealed class TunnelApp : IAsyncDisposable
{
    private readonly AppConfig _config;
    private readonly ConsoleLogger _log;
    private readonly object _gate = new();

    private MinecraftConnection? _mc;
    private TransportClient? _transport;
    private byte[]? _expectedEcho;

    public TunnelApp(AppConfig config, ConsoleLogger log)
    {
        _config = config;
        _log = log;
    }

    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _mc?.State == ConnectionState.Play &&
                       _transport?.State == TransportClient.TransportState.Established;
            }
        }
    }

    public TransportClient? Transport
    {
        get
        {
            lock (_gate)
            {
                return _transport;
            }
        }
    }

    /// <summary>Full connect: TCP → handshake → login → transport HELLO/ACK.</summary>
    public async Task<bool> ConnectAsync(CancellationToken ct)
    {
        if (_config.Psk is null || _config.Psk.Length is < 16 or > 64)
        {
            _log.Error("No transport secret configured. Set \"pskBase64\" in client.json, " +
                       "or MTN_PSK / MTN_SECRET_FILE env var (base64, 16..64 bytes). " +
                       "The server prints its secret location on first start (plugins/MinecraftTunnel/secret.key).");
            return false;
        }

        await CleanupAsync(quiet: true).ConfigureAwait(false);

        var mc = new MinecraftConnection(_log);
        var transport = new TransportClient(
            (channel, data) => mc.SendCustomPayloadAsync(channel, data, ct),
            _config.Psk,
            _config.Channel,
            _config.MaxMessageSize,
            _config.MaxFragmentBody,
            _config.MaxReassembledSize,
            TimeSpan.FromMilliseconds(_config.HelloTimeoutMs),
            TimeSpan.FromMilliseconds(_config.PingTimeoutMs),
            _log);

        mc.CustomPayloadReceived += (channel, data) => transport.OnCustomPayload(channel, data);
        mc.ConnectionClosed += reason => OnConnectionClosed(mc, reason);
        transport.DataReceived += OnDataReceived;
        transport.TransportErrorReceived += (code, text) =>
            _log.Warn($"transport error {ErrorCode.Name(code)}: {text}");
        transport.TransportClosed += reason =>
            _log.Warn("transport closed: " + (reason ?? "connection lost"));

        lock (_gate)
        {
            _mc = mc;
            _transport = transport;
        }

        try
        {
            await mc.ConnectAsync(_config.Host, _config.Port, _config.Username,
                TimeSpan.FromMilliseconds(_config.ConnectTimeoutMs), ct).ConfigureAwait(false);
            _log.Ok("Minecraft handshake completed");
            _log.Ok("Login successful");

            // The server flips its own connection to PLAY slightly after
            // Login Success; wait for the first inbound play packet so MTN
            // payloads are never decoded as login packets ("Bad packet id").
            try
            {
                await mc.PlayReadyTask.WaitAsync(TimeSpan.FromSeconds(3))
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.Debug("no play packet yet — attempting transport anyway");
            }

            // Paper only forwards server -> client payloads on channels the
            // client announced via minecraft:register (PROTOCOL.md A.6.1).
            await mc.RegisterChannelsAsync(ct, _config.Channel).ConfigureAwait(false);

            _log.Info($"opening transport channel {_config.Channel} ...");
            bool established = await transport.StartAsync(ct).ConfigureAwait(false);
            if (!established)
            {
                _log.Error("transport handshake failed (no valid HELLO_ACK)");
                // A transport we could not authenticate is useless; drop the game
                // connection too instead of idling in Play forever.
                await CleanupAsync(quiet: true).ConfigureAwait(false);
                return false;
            }
            _log.Ok("Transport channel initialized");
            _log.Ok("HELLO_ACK received — authenticated transport session");
            return true;
        }
        catch (MinecraftLoginException e)
        {
            _log.Error("login failed: " + e.Message);
            await CleanupAsync(quiet: true).ConfigureAwait(false);
            return false;
        }
        catch (SocketException e)
        {
            _log.Error($"TCP connect failed: {e.Message}");
            await CleanupAsync(quiet: true).ConfigureAwait(false);
            return false;
        }
        catch (TimeoutException e)
        {
            _log.Error(e.Message);
            await CleanupAsync(quiet: true).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException)
        {
            await CleanupAsync(quiet: true).ConfigureAwait(false);
            return false;
        }
    }

    public async Task<TimeSpan> PingAsync(CancellationToken ct)
    {
        var t = Transport ?? throw new InvalidOperationException("not connected");
        return await t.PingAsync(ct).ConfigureAwait(false);
    }

    public async Task SendTextAsync(string text, CancellationToken ct)
    {
        var t = Transport ?? throw new InvalidOperationException("not connected");
        byte[] data = Encoding.UTF8.GetBytes(text);
        ExpectEcho(data);
        await t.SendDataAsync(data, ct).ConfigureAwait(false);
        _log.Info($"sent {data.Length} bytes of text, waiting for echo ...");
    }

    public async Task SendFileAsync(string path, CancellationToken ct)
    {
        var t = Transport ?? throw new InvalidOperationException("not connected");
        byte[] data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        if (data.Length > t.MaxLogicalMessageSize)
        {
            _log.Error($"file is {data.Length} B, transport accepts at most " +
                       $"{t.MaxLogicalMessageSize} B per logical message (config: max-reassembled)");
            return;
        }
        ExpectEcho(data);
        await t.SendDataAsync(data, ct).ConfigureAwait(false);
        _log.Info($"sent file {Path.GetFileName(path)} ({data.Length} bytes), waiting for echo ...");
    }

    public async Task SendGeneratedAsync(int size, CancellationToken ct)
    {
        var t = Transport ?? throw new InvalidOperationException("not connected");
        byte[] data = new byte[size];
        Random.Shared.NextBytes(data);
        data[0] = (byte)'X';
        ExpectEcho(data);
        await t.SendDataAsync(data, ct).ConfigureAwait(false);
        _log.Info($"sent {size} random bytes, waiting for echo ...");
    }

    public async Task DisconnectAsync()
    {
        TransportClient? t;
        MinecraftConnection? mc;
        lock (_gate)
        {
            t = _transport;
            mc = _mc;
        }
        if (t?.State == TransportClient.TransportState.Established)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await t.SendDisconnectAsync("client bye-bye", cts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                _log.Debug("graceful DISCONNECT not confirmed: " + e.Message);
            }
        }
        if (mc is not null)
        {
            await mc.CloseAsync().ConfigureAwait(false);
        }
    }

    public void PrintStatus()
    {
        MinecraftConnection? mc;
        TransportClient? t;
        lock (_gate)
        {
            mc = _mc;
            t = _transport;
        }
        string state = (mc?.State, t?.State) switch
        {
            (ConnectionState.Play, TransportClient.TransportState.Established) => "CONNECTED",
            (ConnectionState.Play, TransportClient.TransportState.AwaitingAck) => "LOGIN OK, AWAITING HELLO_ACK",
            (ConnectionState.Play, TransportClient.TransportState.Closed) => "GAME ONLINE, TRANSPORT CLOSED",
            (ConnectionState.Play, null) => "GAME ONLINE, NO TRANSPORT",
            (ConnectionState.Login, _) => "LOGGING IN",
            (ConnectionState.Handshake, _) => "HANDSHAKING",
            _ => "DISCONNECTED",
        };
        _log.Raw($"Status: {state}", state == "CONNECTED" ? ConsoleColor.Green : ConsoleColor.Yellow);
        if (t is not null)
        {
            string latency = t.PingCount > 0 && !double.IsInfinity(t.MinPingMs)
                ? $"Latency: {t.LastPingMs:F0} ms (min {t.MinPingMs:F0}, avg {t.AvgPingMs:F0}, max {t.MaxPingMs:F0}, n={t.PingCount})"
                : "Latency: (run 'ping')";
            _log.Raw(latency);
        }
    }

    public void PrintStats()
    {
        MinecraftConnection? mc;
        TransportClient? t;
        lock (_gate)
        {
            mc = _mc;
            t = _transport;
        }
        _log.Raw($"server:            {_config.Host}:{_config.Port} user={_config.Username}");
        _log.Raw($"game connection:   {mc?.State.ToString() ?? "-"}"
                 + (mc is { CompressionNegotiated: true }
                     ? $" (zlib, threshold {mc.CompressionThreshold})"
                     : ""));
        _log.Raw($"transport:         {t?.State.ToString() ?? "-"}");
        if (t is not null)
        {
            _log.Raw($"  c2s:             {t.MessagesSent} msgs / {t.BytesSent} B, DATA msgs {t.DataMessagesSent}");
            _log.Raw($"  s2c:             {t.MessagesReceived} msgs / {t.BytesReceived} B, DATA msgs {t.DataMessagesReceived}");
            _log.Raw($"  RTT:             {t.LastPingMs:F0} ms (min {Fmt(t.MinPingMs)}, avg {Fmt(t.AvgPingMs)}, max {Fmt(t.MaxPingMs)}, n={t.PingCount})");
            if (t.EstablishedAt is { } up)
            {
                _log.Raw($"  session uptime:  {DateTimeOffset.UtcNow - up:hh\\:mm\\:ss}");
            }
        }
    }

    private static string Fmt(double ms) => double.IsInfinity(ms) ? "—" : $"{ms:F0} ms";

    private void OnConnectionClosed(MinecraftConnection mc, string? reason)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_mc, mc))
            {
                return; // stale
            }
        }
        Transport?.MarkConnectionLost();
        _log.Error("connection lost: " + (reason ?? "closed by local request"));
        _log.Info("use 'reconnect' to establish a new session");
    }

    private void OnDataReceived(byte[] data)
    {
        byte[]? expected = Interlocked.Exchange(ref _expectedEcho, null);
        if (expected is not null)
        {
            string got = Convert.ToHexString(SHA256.HashData(data))[..16];
            string want = Convert.ToHexString(SHA256.HashData(expected))[..16];
            if (got == want && data.Length == expected.Length)
            {
                _log.Ok($"echo VERIFIED byte-exact: {data.Length} B, sha256={got}");
            }
            else
            {
                _log.Error($"echo MISMATCH: sent {expected.Length} B (sha256={want}), " +
                           $"got {data.Length} B (sha256={got})");
            }
        }

        if (LooksLikeText(data, out string? text))
        {
            _log.Raw("<== echo text: " + text!, ConsoleColor.Cyan);
        }
        else
        {
            string head = Convert.ToHexString(data.AsSpan(0, Math.Min(32, data.Length)));
            _log.Raw($"<== echo binary: {data.Length} bytes [hex: {head}{(data.Length > 32 ? "..." : "")}]",
                ConsoleColor.Cyan);
        }
    }

    /// <summary>Remember the last thing we sent so the echo can be verified.</summary>
    private void ExpectEcho(byte[] data) => Interlocked.Exchange(ref _expectedEcho, data);

    /// <summary>Printable-UTF-8 heuristic so echoes of text messages look like text.</summary>
    internal static bool LooksLikeText(byte[] data, out string? text)
    {
        text = null;
        if (data.Length == 0 || data.Length > 4096)
        {
            return false;
        }
        try
        {
            string candidate = Encoding.UTF8.GetString(data);
            foreach (char c in candidate)
            {
                if (char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
                {
                    return false;
                }
            }
            text = candidate;
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private async Task CleanupAsync(bool quiet)
    {
        MinecraftConnection? mc;
        lock (_gate)
        {
            mc = _mc;
            _mc = null;
            _transport = null;
        }
        if (mc is not null)
        {
            try
            {
                await mc.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (!quiet)
            {
                _log.Debug("cleanup: " + e.Message);
            }
            catch
            {
                // quiet cleanup swallows
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        await CleanupAsync(quiet: true).ConfigureAwait(false);
    }
}
