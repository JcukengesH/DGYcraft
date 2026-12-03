using System.Text;

namespace MinecraftTunnel.Client.Protocol;

/// <summary>
/// Growable writer for Minecraft packet bodies (VarInt/String primitives,
/// Big Endian numerics).
/// </summary>
public sealed class PacketBuffer
{
    private byte[] _data = new byte[256];
    private int _length;

    public int Length => _length;
    public ReadOnlySpan<byte> WrittenSpan => _data.AsSpan(0, _length);
    public ReadOnlyMemory<byte> WrittenMemory => _data.AsMemory(0, _length);

    public PacketBuffer WriteVarInt(int value)
    {
        Span<byte> tmp = stackalloc byte[VarInt.MaxBytes];
        int n = VarInt.Write(tmp, value);
        WriteRaw(tmp[..n]);
        return this;
    }

    public PacketBuffer WriteU8(byte value)
    {
        WriteRaw(stackalloc[] { value });
        return this;
    }

    public PacketBuffer WriteU16BE(ushort value)
    {
        Span<byte> tmp = stackalloc byte[2];
        tmp[0] = (byte)(value >> 8);
        tmp[1] = (byte)value;
        WriteRaw(tmp);
        return this;
    }

    public PacketBuffer WriteU32BE(uint value)
    {
        Span<byte> tmp = stackalloc byte[4];
        VarInt.WriteBigEndian32(tmp, value);
        WriteRaw(tmp);
        return this;
    }

    public PacketBuffer WriteI64BE(long value)
    {
        Span<byte> tmp = stackalloc byte[8];
        for (int i = 0; i < 8; i++)
        {
            tmp[i] = (byte)(value >> (8 * (7 - i)));
        }
        WriteRaw(tmp);
        return this;
    }

    public PacketBuffer WriteString(string value)
    {
        int byteLen = Encoding.UTF8.GetMaxByteCount(value.Length);
        Span<byte> tmp = byteLen <= 1024 ? stackalloc byte[byteLen] : new byte[byteLen];
        int n = Encoding.UTF8.GetBytes(value, tmp);
        WriteVarInt(n);
        WriteRaw(tmp[..n]);
        return this;
    }

    public PacketBuffer WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteRaw(value);
        return this;
    }

    /// <summary>Byte-array prefixed with VarInt length (Login Start property arrays are skipped elsewhere).</summary>
    public PacketBuffer WriteVarBytes(ReadOnlySpan<byte> value)
    {
        WriteVarInt(value.Length);
        WriteRaw(value);
        return this;
    }

    public byte[] ToArray()
    {
        var result = new byte[_length];
        Array.Copy(_data, result, _length);
        return result;
    }

    private void WriteRaw(ReadOnlySpan<byte> src)
    {
        EnsureCapacity(_length + src.Length);
        src.CopyTo(_data.AsSpan(_length));
        _length += src.Length;
    }

    private void EnsureCapacity(int capacity)
    {
        if (capacity <= _data.Length)
        {
            return;
        }
        int size = _data.Length;
        while (size < capacity)
        {
            size *= 2;
        }
        Array.Resize(ref _data, size);
    }
}
