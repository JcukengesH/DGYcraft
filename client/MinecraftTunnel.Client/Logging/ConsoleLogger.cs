namespace MinecraftTunnel.Client.Logging;

/// <summary>
/// Console logger with the visual language of the reference UI:
/// [+] ok, [!] warn, [-] error, [i] info, [#] debug.
/// Timestamped when verbose/debug modes are on.
/// </summary>
public sealed class ConsoleLogger
{
    public enum Level
    {
        Quiet = 0,
        Info = 1,
        Debug = 2,
    }

    public Level Verbosity { get; set; } = Level.Info;

    public void Ok(string message) => Line("[+]", message, ConsoleColor.Green);

    public void Info(string message)
    {
        if (Verbosity >= Level.Info)
        {
            Line("[i]", message, ConsoleColor.Gray);
        }
    }

    public void Warn(string message) => Line("[!]", message, ConsoleColor.Yellow);

    public void Error(string message) => Line("[-]", message, ConsoleColor.Red);

    public void Debug(string message)
    {
        if (Verbosity >= Level.Debug)
        {
            Line("[#]", $"{DateTime.Now:HH:mm:ss.fff} {message}", ConsoleColor.DarkGray);
        }
    }

    public void Raw(string message, ConsoleColor color = ConsoleColor.White)
    {
        lock (Console.Out)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.WriteLine(message);
            Console.ForegroundColor = prev;
        }
    }

    private void Line(string prefix, string message, ConsoleColor color)
    {
        lock (Console.Out)
        {
            var prev = Console.ForegroundColor;
            Console.ForegroundColor = color;
            Console.Write(prefix);
            Console.ForegroundColor = prev;
            Console.WriteLine(' ' + message);
        }
    }
}
