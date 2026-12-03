using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinecraftTunnel.Client.Configuration;

/// <summary>
/// Client configuration. Precedence (later wins):
/// built-in defaults &lt; config file (client.json next to the exe or in
/// %LOCALAPPDATA%\MinecraftTunnel\) &lt; environment &lt; command line.
///
/// The transport secret is never compiled in: it comes from the config file
/// ("pskBase64") or MTN_PSK / MTN_SECRET_FILE environment variables.
/// </summary>
public sealed class AppConfig
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 25565;
    public string Username { get; set; } = "TunnelClient";
    public string Channel { get; set; } = "minecrafttunnel:transport";

    /// <summary>Base64 PSK. Not serialized back to disk by default.</summary>
    [JsonIgnore]
    public byte[]? Psk { get; set; }

    [JsonPropertyName("pskBase64")]
    public string? PskBase64
    {
        get => Psk is null ? null : Convert.ToBase64String(Psk);
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                Psk = Convert.FromBase64String(value.Trim());
            }
        }
    }

    public int ConnectTimeoutMs { get; set; } = 10000;
    public int HelloTimeoutMs { get; set; } = 10000;
    public int PingTimeoutMs { get; set; } = 5000;
    public int MaxMessageSize { get; set; } = 16384;
    public int MaxFragmentBody { get; set; } = 8192;
    public int MaxReassembledSize { get; set; } = 1024 * 1024;

    /// <summary>Loads config file values into a copy of the defaults (file is optional).</summary>
    public static AppConfig Load(IEnumerable<string> searchPaths)
    {
        var config = new AppConfig();
        foreach (var path in searchPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                using var stream = File.OpenRead(path);
                var file = JsonSerializer.Deserialize<AppConfig>(stream,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (file is not null)
                {
                    MergeInto(config, file);
                    config.ConfigFileUsed = path;
                    break;
                }
            }
            catch (Exception e) when (e is JsonException or IOException or FormatException)
            {
                Console.Error.WriteLine($"[!] cannot parse config {path}: {e.Message}");
            }
        }
        return config;
    }

    private static void MergeInto(AppConfig target, AppConfig source)
    {
        target.Host = source.Host;
        target.Port = source.Port;
        target.Username = source.Username;
        target.Channel = source.Channel;
        if (source.Psk is not null)
        {
            target.Psk = source.Psk;
        }
        target.ConnectTimeoutMs = source.ConnectTimeoutMs;
        target.HelloTimeoutMs = source.HelloTimeoutMs;
        target.PingTimeoutMs = source.PingTimeoutMs;
        target.MaxMessageSize = source.MaxMessageSize;
        target.MaxFragmentBody = source.MaxFragmentBody;
        target.MaxReassembledSize = source.MaxReassembledSize;
    }

    /// <summary>Env overrides: MTN_HOST, MTN_PORT, MTN_USER, MTN_PSK, MTN_SECRET_FILE.</summary>
    public void ApplyEnvironmentOverrides()
    {
        Host = Environment.GetEnvironmentVariable("MTN_HOST") ?? Host;
        if (int.TryParse(Environment.GetEnvironmentVariable("MTN_PORT"), out int port))
        {
            Port = port;
        }
        Username = Environment.GetEnvironmentVariable("MTN_USER") ?? Username;

        string? envSecret = Environment.GetEnvironmentVariable("MTN_PSK");
        if (!string.IsNullOrWhiteSpace(envSecret))
        {
            Psk = Convert.FromBase64String(envSecret.Trim());
        }
        string? secretFile = Environment.GetEnvironmentVariable("MTN_SECRET_FILE");
        if (!string.IsNullOrWhiteSpace(secretFile) && File.Exists(secretFile))
        {
            Psk = Convert.FromBase64String(File.ReadAllText(secretFile).Trim());
        }
    }

    public string? ConfigFileUsed { get; private set; }

    public static IEnumerable<string> DefaultSearchPaths()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "client.json");
        string? local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
        {
            yield return Path.Combine(local, "MinecraftTunnel", "client.json");
        }
    }
}
