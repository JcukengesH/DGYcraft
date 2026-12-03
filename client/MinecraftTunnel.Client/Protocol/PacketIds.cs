namespace MinecraftTunnel.Client.Protocol;

/// <summary>
/// Packet identifiers for the supported Minecraft 1.20.1 (protocol 763) subset.
/// Source: official protocol tables, see PROTOCOL.md A.4–A.6.
/// </summary>
public static class PacketIds
{
    // Handshake state
    public const int Handshake = 0x00;

    // Login state (clientbound)
    public const int LoginDisconnect = 0x00;
    public const int LoginEncryptionRequest = 0x01;
    public const int LoginSuccess = 0x02;
    public const int LoginSetCompression = 0x03;
    public const int LoginPluginRequest = 0x04;

    // Login state (serverbound)
    public const int LoginStart = 0x00;
    public const int LoginPluginResponse = 0x02;

    // Play state (clientbound)
    public const int PlayCustomPayload = 0x17;
    public const int PlayDisconnect = 0x1A;
    public const int PlayKeepAlive = 0x23;
    public const int PlayPosition = 0x3C;

    // Play state (serverbound)
    public const int PlayTeleportConfirm = 0x00;
    public const int PlayCustomPayloadSend = 0x0D;
    public const int PlayKeepAliveSend = 0x12;

    public const int ProtocolVersion = 763;

    // Handshake next state (empirically confirmed on Paper 1.20.1-196:
    // 1 = STATUS, 2 = LOGIN, 3 = TRANSFER)
    public const int NextStateStatus = 1;
    public const int NextStateLogin = 2;
}

/// <summary>Connection state machine positions (PROTOCOL.md A.2).</summary>
public enum ConnectionState
{
    Closed,
    Handshake,
    Login,
    Play,
}
