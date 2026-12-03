using System.Text;
using MinecraftTunnel.Client.Configuration;
using MinecraftTunnel.Client.Logging;
using MinecraftTunnel.Client.Transport;

namespace MinecraftTunnel.Client;

internal static class Program
{
    private static ConsoleLogger _log = new();
    private static TunnelApp? _app;
    private static readonly CancellationTokenSource MainCts = new();

    private static async Task<int> Main(string[] args)
    {
        // Paths and server messages can be non-ASCII; force UTF-8 so redirected
        // logs (integration transcripts) stay readable.
        try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { /* redirected/closed */ }

        var config = ParseArgs(args);
        if (config is null)
        {
            return 2; // usage error / help printed
        }

        PrintBanner(config);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _log.Warn("Ctrl+C: shutting down (sending transport DISCONNECT)...");
            MainCts.Cancel();
        };

        _app = new TunnelApp(config, _log);
        bool connected = await _app.ConnectAsync(MainCts.Token).ConfigureAwait(false);
        _app.PrintStatus();

        await ReplLoopAsync(config, connected).ConfigureAwait(false);
        return 0;
    }

    private static AppConfig? ParseArgs(string[] args)
    {
        var candidates = new List<string>(AppConfig.DefaultSearchPaths());
        var config = AppConfig.Load(candidates);

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next(string name)
            {
                if (i + 1 < args.Length)
                {
                    return args[++i];
                }
                Console.Error.WriteLine($"[-] missing value for {name}");
                return null;
            }

            switch (a)
            {
                case "--host":
                {
                    string? v = Next(a);
                    if (v is null) return null;
                    config.Host = v;
                    break;
                }
                case "--port":
                {
                    string? v = Next(a);
                    if (v is null || !int.TryParse(v, out int p) || p is < 1 or > 65535)
                    {
                        Console.Error.WriteLine("[-] invalid --port");
                        return null;
                    }
                    config.Port = p;
                    break;
                }
                case "--user":
                {
                    string? v = Next(a);
                    if (v is null) return null;
                    config.Username = v;
                    break;
                }
                case "--channel":
                {
                    string? v = Next(a);
                    if (v is null) return null;
                    config.Channel = v;
                    break;
                }
                case "--secret":
                {
                    string? v = Next(a);
                    if (v is null) return null;
                    try
                    {
                        config.Psk = Convert.FromBase64String(v);
                    }
                    catch (FormatException)
                    {
                        Console.Error.WriteLine("[-] --secret must be base64 (16..64 bytes decoded)");
                        return null;
                    }
                    break;
                }
                case "--secret-file":
                {
                    string? v = Next(a);
                    if (v is null || !File.Exists(v))
                    {
                        Console.Error.WriteLine("[-] secret file not found");
                        return null;
                    }
                    try
                    {
                        config.Psk = Convert.FromBase64String(File.ReadAllText(v).Trim());
                    }
                    catch (FormatException)
                    {
                        Console.Error.WriteLine("[-] secret file is not base64");
                        return null;
                    }
                    break;
                }
                case "--config":
                {
                    string? v = Next(a);
                    if (v is null || !File.Exists(v))
                    {
                        Console.Error.WriteLine("[-] config file not found");
                        return null;
                    }
                    var fromFile = AppConfig.Load([v]);
                    if (string.IsNullOrEmpty(config.ConfigFileUsed))
                    {
                        config = fromFile;
                    }
                    break;
                }
                case "--debug":
                    _log = new ConsoleLogger { Verbosity = ConsoleLogger.Level.Debug };
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine(
                        "MinecraftTunnel Client\n" +
                        "usage: MinecraftTunnel.Client [--host H] [--port P] [--user NAME]\n" +
                        "       [--secret BASE64 | --secret-file PATH] [--channel CH] [--config file.json] [--debug]\n" +
                        "config precedence: defaults < config file < env (MTN_HOST/MTN_PORT/MTN_USER/MTN_PSK/MTN_SECRET_FILE) < args");
                    Environment.Exit(0);
                    return null!;
                default:
                    Console.Error.WriteLine($"[-] unknown argument: {a}");
                    return null;
            }
        }

        config.ApplyEnvironmentOverrides();
        return config;
    }

    private static void PrintBanner(AppConfig config)
    {
        _log.Raw("====================================", ConsoleColor.Cyan);
        _log.Raw("       MINECRAFT TUNNEL CLIENT", ConsoleColor.Cyan);
        _log.Raw("====================================", ConsoleColor.Cyan);
        _log.Raw($"Server: {config.Host}:{config.Port}");
        _log.Raw($"Username: {config.Username}");
        _log.Raw($"Channel: {config.Channel}");
        if (config.ConfigFileUsed is not null)
        {
            _log.Raw($"Config: {config.ConfigFileUsed}");
        }
        _log.Raw($"Secret: {(config.Psk is not null ? $"configured ({config.Psk.Length} bytes)" : "NOT CONFIGURED")}");
        _log.Raw("");
    }

    private static async Task ReplLoopAsync(AppConfig config, bool connected)
    {
        PrintHelp();
        if (!connected)
        {
            _log.Warn("initial connect failed — fix the issue and use 'reconnect'");
        }

        while (!MainCts.IsCancellationRequested)
        {
            Console.Write("> ");
            string? line;
            try
            {
                line = await Console.In.ReadLineAsync(MainCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null)
            {
                break; // stdin closed
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                await ExecuteAsync(line, config).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                // One bad command (oversized sendfile, malformed argument, protocol
                // error) must never take the REPL down.
                _log.Error($"{e.GetType().Name}: {e.Message}");
                _app?.PrintStatus();
            }
        }

        _log.Info("bye");
        if (_app is not null)
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task ExecuteAsync(string line, AppConfig config)
    {
        if (_app is null)
        {
            return;
        }
        string[] parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].ToLowerInvariant();
        string arg = parts.Length > 1 ? parts[1] : "";

        try
        {
            switch (cmd)
            {
                case "help":
                    PrintHelp();
                    break;

                case "status":
                    _app.PrintStatus();
                    break;

                case "ping":
                {
                    if (!await RequireConnectedAsync()) return;
                    int count = int.TryParse(arg, out int n) && n is > 0 and <= 100 ? n : 1;
                    for (int i = 0; i < count; i++)
                    {
                        try
                        {
                            TimeSpan rtt = await _app.PingAsync(MainCts.Token).ConfigureAwait(false);
                            _log.Ok($"pong in {rtt.TotalMilliseconds:F0} ms");
                        }
                        catch (TimeoutException)
                        {
                            _log.Error("ping timed out (no PONG)");
                            break;
                        }
                        catch (InvalidOperationException e)
                        {
                            _log.Error(e.Message);
                            break;
                        }
                        if (i + 1 < count)
                        {
                            await Task.Delay(250, MainCts.Token).ConfigureAwait(false);
                        }
                    }
                    break;
                }

                case "send":
                {
                    if (!await RequireConnectedAsync()) return;
                    if (arg.Length == 0)
                    {
                        _log.Error("usage: send <message>");
                        break;
                    }
                    await _app.SendTextAsync(arg, MainCts.Token).ConfigureAwait(false);
                    break;
                }

                case "sendfile":
                {
                    if (!await RequireConnectedAsync()) return;
                    if (arg.Length == 0 || !File.Exists(arg))
                    {
                        _log.Error("usage: sendfile <path>");
                        break;
                    }
                    await _app.SendFileAsync(arg, MainCts.Token).ConfigureAwait(false);
                    break;
                }

                case "gensend":
                {
                    if (!await RequireConnectedAsync()) return;
                    if (!int.TryParse(arg, out int size) || size is < 1 or > 1_048_576)
                    {
                        _log.Error("usage: gensend <bytes 1..1048576>");
                        break;
                    }
                    await _app.SendGeneratedAsync(size, MainCts.Token).ConfigureAwait(false);
                    break;
                }

                case "stats":
                    _app.PrintStats();
                    break;

                case "reconnect":
                {
                    await _app.DisconnectAsync().ConfigureAwait(false);
                    _log.Info("reconnecting...");
                    bool ok = await _app.ConnectAsync(MainCts.Token).ConfigureAwait(false);
                    if (ok)
                    {
                        _app.PrintStatus();
                    }
                    break;
                }

                case "wait":
                {
                    if (!int.TryParse(arg, out int ms) || ms is < 0 or > 60000)
                    {
                        _log.Error("usage: wait <milliseconds 0..60000>");
                        break;
                    }
                    await Task.Delay(ms, MainCts.Token).ConfigureAwait(false);
                    break;
                }

                case "disconnect":
                    await _app.DisconnectAsync().ConfigureAwait(false);
                    _log.Info("disconnected");
                    break;

                case "connect":
                    if (await _app.ConnectAsync(MainCts.Token).ConfigureAwait(false))
                    {
                        _app.PrintStatus();
                    }
                    break;

                case "debug":
                    _log.Verbosity = _log.Verbosity >= ConsoleLogger.Level.Debug
                        ? ConsoleLogger.Level.Info
                        : ConsoleLogger.Level.Debug;
                    _log.Info("debug logging " + (_log.Verbosity >= ConsoleLogger.Level.Debug ? "ON" : "OFF"));
                    break;

                case "exit":
                case "quit":
                    await _app.DisposeAsync().ConfigureAwait(false);
                    Environment.Exit(0);
                    break;

                default:
                    _log.Error($"unknown command: {cmd} (try 'help')");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown requested mid-command
        }
        catch (IOException e)
        {
            _log.Error("network: " + e.Message);
        }
        catch (TransportProtocolException e)
        {
            _log.Error($"transport: {ErrorCode.Name(e.ErrorCode)}: {e.Message}");
        }
    }

    private static async Task<bool> RequireConnectedAsync()
    {
        if (_app is { IsConnected: true })
        {
            return true;
        }
        _log.Error("not connected — use 'connect' or 'reconnect'");
        return await Task.FromResult(false);
    }

    private static void PrintHelp()
    {
        _log.Raw("");
        _log.Raw("Commands:");
        _log.Raw("  ping [n]           measure transport RTT (n = repeat count)");
        _log.Raw("  send <message>     send text DATA message (server echoes it)");
        _log.Raw("  sendfile <path>    send binary file (fragmented automatically)");
        _log.Raw("  gensend <bytes>    send N random bytes (integration test)");
        _log.Raw("  status             connection status + latency");
        _log.Raw("  stats              traffic statistics");
        _log.Raw("  wait <ms>          pause (useful for scripted sessions)");
        _log.Raw("  connect            establish a new session");
        _log.Raw("  reconnect          disconnect and establish again");
        _log.Raw("  disconnect         close transport + TCP");
        _log.Raw("  debug              toggle debug logging");
        _log.Raw("  exit               graceful shutdown");
        _log.Raw("");
    }
}
