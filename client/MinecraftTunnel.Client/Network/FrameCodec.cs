using System.Buffers;
using System.IO.Compression;

namespace MinecraftTunnel.Client.Network;

/// <summary>
/// Minecraft packet framing (PROTOCOL.md A.1): VarInt length prefix, optional
/// zlib compression once a Set Compression threshold was negotiated. Handles
/// arbitrary TCP segmentation — never assumes "one read = one packet".
/// </summary>
public sealed class FrameCodec
{
    public const int MaxPacketSize = 2097152; // 2 MiB, vanilla limit

    private int? _compressionThreshold; // null until negotiated

    public bool CompressionEnabled => _compressionThreshold >= 0;
    public int? CompressionThreshold => _CompressionThresholdPublic();
    private int? _CompressionThresholdPublic() => _compressionThreshold;

    public void SetCompressionThreshold(int threshold) => _compressionThreshold = threshold;

    /// <summary>Reads one frame from the stream and returns the packet bytes (ID varint + body).</summary>
    public async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        int length = await ReadVarIntAsync(stream, ct).ConfigureAwait(false);
        if (length < 0 || length > MaxPacketSize)
        {
            throw new Protocol.ProtocolFormatException($"frame length {length} out of range");
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        byte[] frame;
        try
        {
            await ReadExactlyAsync(stream, rented.AsMemory(0, length), ct).ConfigureAwait(false);
            if (_compressionThreshold is null or < 0)
            {
                frame = new byte[length];
                Array.Copy(rented, frame, length);
                return frame;
            }

            int dataSize = VarIntLikeTryRead(rented.AsSpan(0, length), out int header);
            if (dataSize == 0)
            {
                int payloadLen = length - header;
                frame = new byte[payloadLen];
                Array.Copy(rented, header, frame, 0, payloadLen);
                return frame;
            }
            if (dataSize > MaxPacketSize)
            {
                throw new Protocol.ProtocolFormatException(
                    $"declared decompressed size {dataSize} exceeds packet limit");
            }

            frame = new byte[dataSize];
            using var input = new MemoryStream(rented, header, length - header, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: false);
            int written = 0;
            while (written < dataSize)
            {
                int n = await zlib.ReadAsync(frame.AsMemory(written, dataSize - written), ct)
                    .ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                written += n;
            }
            if (written != dataSize)
            {
                throw new Protocol.ProtocolFormatException(
                    $"decompressed size mismatch: declared {dataSize}, got {written}");
            }
            return frame;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Framing and writes one packet (bytes must start with the packet ID varint).</summary>
    public async Task WritePacketAsync(Stream stream, byte[] packetBytes, CancellationToken ct)
    {
        byte[] body;
        if (_compressionThreshold is null or < 0)
        {
            body = packetBytes;
        }
        else
        {
            int threshold = _compressionThreshold.Value;
            if (packetBytes.Length < threshold)
            {
                using var ms = new MemoryStream(packetBytes.Length + VarIntLikeSize(0) + 1);
                WriteVarIntInline(ms, 0);
                ms.Write(packetBytes, 0, packetBytes.Length);
                body = ms.ToArray();
            }
            else
            {
                using var compressed = new MemoryStream();
                using (var zlib = new ZLibStream(compressed, CompressionMode.Compress, leaveOpen: true))
                {
                    await zlib.WriteAsync(packetBytes, ct).ConfigureAwait(false);
                }

                int compLen = (int)compressed.Length;
                if (compLen >= packetBytes.Length)
                {
                    using var ms = new MemoryStream(packetBytes.Length + VarIntLikeSize(0) + 1);
                    WriteVarIntInline(ms, 0);
                    ms.Write(packetBytes, 0, packetBytes.Length);
                    body = ms.ToArray();
                }
                else
                {
                    using var ms = new MemoryStream(compLen + VarIntLikeSize(packetBytes.Length) + 8);
                    WriteVarIntInline(ms, packetBytes.Length);
                    ms.Write(compressed.GetBuffer(), 0, compLen);
                    body = ms.ToArray();
                }
            }
        }

        var header = new byte[VarIntLikeSize(body.Length)];
        int n = Protocol.VarInt.Write(header, body.Length);
        var frame = new byte[n + body.Length];
        Array.Copy(header, 0, frame, 0, n);
        Array.Copy(body, 0, frame, n, body.Length);

        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads a VarInt byte-by-byte from the stream (frame headers are 1–5 bytes).</summary>
    public static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
    {
        int value = 0;
        for (int position = 0; position < Protocol.VarInt.MaxBytes; position++)
        {
            int b = await stream.ReadByteAsync(ct).ConfigureAwait(false);
            if (b < 0)
            {
                throw new EndOfStreamException("connection closed while reading VarInt");
            }

            value |= (b & 0x7F) << (position * 7);
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }
        throw new Protocol.ProtocolFormatException("VarInt longer than 5 bytes");
    }

    private static int VarIntLikeSize(int value) => Protocol.VarInt.SizeOf(value);

    private static void WriteVarIntInline(Stream stream, int value)
    {
        Span<byte> tmp = stackalloc byte[5];
        int n = Protocol.VarInt.Write(tmp, value);
        stream.Write(tmp[..n]);
    }

    private static int VarIntLikeTryRead(ReadOnlySpan<byte> src, out int bytesRead)
    {
        var v = Protocol.VarInt.TryRead(src, out bytesRead);
        if (v is null)
        {
            throw new Protocol.ProtocolFormatException("truncated compressed packet header");
        }
        return v.Value;
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new EndOfStreamException("connection closed mid-frame");
            }
            total += n;
        }
    }
}

internal static class StreamExtensions
{
    private static readonly byte[] One = new byte[1];

    /// <summary>Single-byte read; returns -1 on EOF.</summary>
    public static async Task<int> ReadByteAsync(this Stream stream, CancellationToken ct)
    {
        int n = await stream.ReadAsync(One.AsMemory(0, 1), ct).ConfigureAwait(false);
        return n == 0 ? -1 : One[0];
    }
}
