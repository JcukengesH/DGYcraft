using System.Security.Cryptography;

namespace MinecraftTunnel.Client.Transport;

/// <summary>
/// MTN authentication primitives — exact mirror of the server's
/// com.minecrafttunnel.server.crypto.TransportCrypto (PROTOCOL.md B.6).
/// Validated against shared test vectors (protocol/test-vectors.json).
/// </summary>
public static class AuthCrypto
{
    public const int HashLen = 32;
    public const int NonceLen = 16;
    public const int KeyIdLen = 16;

    private static readonly byte[] KeyIdInfo = "MTN/KeyId"u8.ToArray();
    private static readonly byte[] InfoC2S = "MTN/v1/c2s"u8.ToArray();
    private static readonly byte[] InfoS2C = "MTN/v1/s2c"u8.ToArray();

    public static byte[] HmacSha256(byte[] key, params byte[][] parts)
    {
        if (key.Length == 0)
        {
            throw new ArgumentException("empty HMAC key");
        }
        using var hmac = new HMACSHA256(key);
        foreach (byte[] part in parts)
        {
            hmac.TransformBlock(part, 0, part.Length, null, 0);
        }
        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return hmac.Hash!;
    }

    public static byte[] HkdfExtract(byte[] salt, byte[] ikm) => HmacSha256(salt, ikm);

    public static byte[] HkdfExpand(byte[] prk, byte[] info)
    {
        byte[] withCounter = new byte[info.Length + 1];
        info.CopyTo(withCounter, 0);
        withCounter[^1] = 0x01;
        return HmacSha256(prk, withCounter);
    }

    public static byte[] DeriveKeyId(byte[] psk) => HmacSha256(psk, KeyIdInfo)[..KeyIdLen];

    public readonly record struct DirectionKeys(byte[] ClientToServer, byte[] ServerToClient);

    public static DirectionKeys DeriveDirectionKeys(byte[] psk, byte[] clientNonce, byte[] serverNonce)
    {
        byte[] salt = Concat(clientNonce, serverNonce);
        byte[] prk = HkdfExtract(salt, psk);
        return new DirectionKeys(HkdfExpand(prk, InfoC2S), HkdfExpand(prk, InfoS2C));
    }

    public static byte[] HelloTag(byte[] psk, byte[] header, byte[] keyId, byte[] clientNonce)
        => HmacSha256(psk, header, keyId, clientNonce);

    public static byte[] HelloAckTag(byte[] psk, byte[] header, byte[] serverNonce, byte[] clientNonce)
        => HmacSha256(psk, header, serverNonce, clientNonce);

    public static byte[] MessageTag(byte[] directionKey, byte[] header, byte[] payloadBody)
        => HmacSha256(directionKey, header, payloadBody);

    /// <summary>Constant-time comparison (CryptographicOperations.FixedTimeEquals).</summary>
    public static bool FixedEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        => a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);

    public static byte[] Concat(params byte[][] parts)
    {
        int len = parts.Sum(p => p.Length);
        byte[] outBytes = new byte[len];
        int off = 0;
        foreach (byte[] p in parts)
        {
            p.CopyTo(outBytes, off);
            off += p.Length;
        }
        return outBytes;
    }

    public static byte[] RandomBytes(int len)
    {
        byte[] b = RandomNumberGenerator.GetBytes(len);
        return b;
    }
}
