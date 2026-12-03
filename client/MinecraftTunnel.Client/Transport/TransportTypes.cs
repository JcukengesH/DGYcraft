namespace MinecraftTunnel.Client.Transport;

/// <summary>MTN message types (PROTOCOL.md B.2).</summary>
public enum MessageType : byte
{
    Hello = 0x01,
    HelloAck = 0x02,
    Ping = 0x03,
    Pong = 0x04,
    Data = 0x05,
    Error = 0x06,
    Disconnect = 0x07,
}

/// <summary>MTN error codes (PROTOCOL.md B.8).</summary>
public static class ErrorCode
{
    public const uint ProtocolVersion = 0x01;
    public const uint InvalidFormat = 0x02;
    public const uint PayloadTooLarge = 0x03;
    public const uint AuthFailed = 0x04;
    public const uint BadSequence = 0x05;
    public const uint RateLimited = 0x06;
    public const uint NotAuthenticated = 0x07;
    public const uint UnknownType = 0x08;
    public const uint FragmentError = 0x09;
    public const uint Internal = 0x0A;

    public static string Name(uint code) => code switch
    {
        ProtocolVersion => "PROTOCOL_VERSION",
        InvalidFormat => "INVALID_FORMAT",
        PayloadTooLarge => "PAYLOAD_TOO_LARGE",
        AuthFailed => "AUTH_FAILED",
        BadSequence => "BAD_SEQUENCE",
        RateLimited => "RATE_LIMITED",
        NotAuthenticated => "NOT_AUTHENTICATED",
        UnknownType => "UNKNOWN_TYPE",
        FragmentError => "FRAGMENT_ERROR",
        Internal => "INTERNAL",
        _ => $"UNKNOWN(0x{code:X2})",
    };
}

/// <summary>Transport-level protocol failure.</summary>
public sealed class TransportProtocolException : Exception
{
    public uint ErrorCode { get; }
    public bool FatalStream { get; }

    public TransportProtocolException(uint errorCode, string message, bool fatalStream = true)
        : base(message)
    {
        ErrorCode = errorCode;
        FatalStream = fatalStream;
    }
}
