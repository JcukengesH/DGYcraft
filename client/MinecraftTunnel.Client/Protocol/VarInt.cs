using System.Buffers.Binary;

namespace MinecraftTunnel.Client.Protocol;

/// <summary>
/// Minecraft protocol VarInt (see PROTOCOL.md A.3): base-128 varint for a
/// signed 32-bit integer, little-endian group order, at most 5 bytes.
/// </summary>
public static class VarInt
{
    public const int MaxBytes = 5;
    public const int MaxValueBytes = 5;

    /// <summary>Number of bytes needed to encode the value.</summary>
    public static int SizeOf(uint value) => value switch
    {
        <= 0x7F => 1,
        <= 0x3FFF => 2,
        <= 0x1FFFFF => 3,
        <= 0x0FFFFFFF => 4,
        _ => 5,
    };

    public static int SizeOf(int value) => SizeOf(unchecked((uint)value));

    /// <summary>Writes the canonical encoding into <paramref name="dest"/>; returns bytes written.</summary>
    public static int Write(Span<byte> dest, int value)
    {
        uint v = unchecked((uint)value);
        int i = 0;
        while (v >= 0x80)
        {
            dest[i++] = (byte)(v | 0x80);
            v >>= 7;
        }
        dest[i++] = (byte)v;
        return i;
    }

    public static byte[] Encode(int value)
    {
        var bytes = new byte[MaxBytes];
        int n = Write(bytes.AsSpan(), value);
        Array.Resize(ref bytes, n);
        return bytes;
    }

    /// <summary>
    /// Decodes a VarInt from <paramref name="src"/>.
    /// </summary>
    /// <param name="bytesRead">Bytes consumed (0 when <paramref name="src"/> holds an incomplete value).</param>
    /// <returns>Decoded signed value, or null when more input is required.</returns>
    public static int? TryRead(ReadOnlySpan<byte> src, out int bytesRead)
    {
        int value = 0;
        int position = 0;
        while (true)
        {
            if (position >= MaxBytes)
            {
                throw new ProtocolFormatException("VarInt is longer than 5 bytes");
            }
            if (position >= src.Length)
            {
                bytesRead = 0;
                return null; // need more input
            }

            byte b = src[position];
            value |= (b & 0x7F) << (position * 7);
            position++;
            if ((b & 0x80) == 0)
            {
                bytesRead = position;
                return value;
            }
        }
    }

    /// <summary>Strict read of exactly one encoded value (throws if incomplete).</summary>
    public static int Read(ReadOnlySpan<byte> src)
    {
        var v = TryRead(src, out int n);
        return v ?? throw new ProtocolFormatException("incomplete VarInt");
    }

    public static uint ReadUnsigned(ReadOnlySpan<byte> src) => unchecked((uint)Read(src));

    /// <summary>Reads VarInt length + payload string (UTF-8) per PROTOCOL.md A.4.</summary>
    public static string ReadString(ReadOnlySpan<byte> src, out int bytesRead)
    {
        int? len = TryRead(src, out int head);
        if (len is null)
        {
            bytesRead = 0;
            return "";
        }
        if (len.Value < 0 || head + len.Value > src.Length)
        {
            bytesRead = 0;
            return "";
        }
        bytesRead = head + len.Value;
        return System.Text.Encoding.UTF8.GetString(src.Slice(head, len.Value));
    }

    public static void WriteBigEndian32(Span<byte> dest, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(dest, value);
}

/// <summary>Framing/protocol-level failure with enough context for diagnostics.</summary>
public class ProtocolFormatException : Exception
{
    public ProtocolFormatException(string message) : base(message) { }
}
