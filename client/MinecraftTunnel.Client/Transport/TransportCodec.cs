using System.Buffers.Binary;

namespace MinecraftTunnel.Client.Transport;

/// <summary>
/// MTN wire codec, mirror of the Java server implementation (PROTOCOL.md B.1).
/// Header: Magic "MTNP"(4) | Version(1) | Type(1) | Seq(4) | PayloadLen(4), BE.
/// </summary>
public static class TransportCodec
{
    public const int HeaderSize = 14;
    public const int AuthTagSize = 32;
    public static readonly byte[] Magic = "MTNP"u8.ToArray();
    public const byte ProtocolVersion = 0x01;

    /// <summary>One decoded MTN message (payload retains the Auth Tag).</summary>
    public sealed class DecodedMessage
    {
        public required MessageType Type { get; init; }
        public required uint Sequence { get; init; }
        public required byte[] Payload { get; init; }
        /// <summary>Exact 14 header bytes (needed for HMAC).</summary>
        public required byte[] Header { get; init; }

        public byte[]? PayloadBody =>
            Payload.Length >= AuthTagSize ? Payload[..^AuthTagSize] : null;

        public byte[]? AuthTag =>
            Payload.Length >= AuthTagSize ? Payload[^AuthTagSize..] : null;

        public override string ToString() => $"MTN{{Type={(byte)Type:X2} seq={Sequence} len={Payload.Length}}}";
    }

    public static byte[] BuildHeader(MessageType type, uint sequence, int payloadLength)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        header[4] = ProtocolVersion;
        header[5] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(6, 4), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(10, 4), (uint)payloadLength);
        return header;
    }

    public static byte[] Encode(MessageType type, uint sequence, byte[] payload, int maxMessageSize)
    {
        if (payload.Length > maxMessageSize - HeaderSize)
        {
            throw new TransportProtocolException(ErrorCode.PayloadTooLarge,
                $"payload {payload.Length} exceeds limit");
        }
        var header = BuildHeader(type, sequence, payload.Length);
        var wire = new byte[header.Length + payload.Length];
        header.CopyTo(wire, 0);
        payload.CopyTo(wire, header.Length);
        return wire;
    }

    /// <summary>
    /// Decodes one message from buf[offset..]. Result null = incomplete data.
    /// Throws TransportProtocolException for structural violations.
    /// </summary>
    public static DecodedMessage? DecodeOne(ReadOnlySpan<byte> buf, int offset, int length, int maxMessageSize)
    {
        if (length < HeaderSize)
        {
            return null;
        }
        for (int i = 0; i < Magic.Length; i++)
        {
            if (buf[offset + i] != Magic[i])
            {
                throw new TransportProtocolException(ErrorCode.InvalidFormat,
                    $"bad magic at offset {offset}");
            }
        }
        int version = buf[offset + 4];
        if (version != ProtocolVersion)
        {
            throw new TransportProtocolException(ErrorCode.ProtocolVersion,
                $"unsupported protocol version {version}");
        }
        byte typeCode = buf[offset + 5];
        if (!Enum.IsDefined(typeof(MessageType), typeCode))
        {
            throw new TransportProtocolException(ErrorCode.UnknownType,
                $"unknown message type 0x{typeCode:X2}");
        }
        uint sequence = BinaryPrimitives.ReadUInt32BigEndian(buf[(offset + 6)..]);
        uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(buf[(offset + 10)..]);
        if (payloadLen > (uint)(maxMessageSize - HeaderSize))
        {
            throw new TransportProtocolException(ErrorCode.PayloadTooLarge,
                $"declared payload length {payloadLen} exceeds limit");
        }
        if (length < HeaderSize + (int)payloadLen)
        {
            return null; // incomplete
        }

        var header = buf.Slice(offset, HeaderSize).ToArray();
        var payload = buf.Slice(offset + HeaderSize, (int)payloadLen).ToArray();
        return new DecodedMessage
        {
            Type = (MessageType)typeCode,
            Sequence = sequence,
            Payload = payload,
            Header = header,
        };
    }
}

/// <summary>
/// Incremental MTN stream parser (PROTOCOL.md B.4) — mirror of the Java
/// StreamParser. Handles several messages per Custom Payload and messages
/// split across payloads.
/// </summary>
public sealed class StreamParser
{
    private readonly int _maxMessageSize;
    private readonly byte[] _partial;
    private int _partialLen;

    public StreamParser(int maxMessageSize)
    {
        if (maxMessageSize < TransportCodec.HeaderSize + TransportCodec.AuthTagSize + 1)
        {
            throw new ArgumentException("maxMessageSize too small", nameof(maxMessageSize));
        }
        _maxMessageSize = maxMessageSize;
        _partial = new byte[maxMessageSize];
    }

    public List<TransportCodec.DecodedMessage> Feed(ReadOnlySpan<byte> data)
    {
        var outList = new List<TransportCodec.DecodedMessage>();
        int off = 0;
        bool progress = true;
        while (progress)
        {
            progress = false;
            if (_partialLen > 0)
            {
                int need = BytesNeededForPartial();
                if (need == 0)
                {
                    var m = TransportCodec.DecodeOne(_partial, 0, _partialLen, _maxMessageSize)!;
                    outList.Add(m);
                    _partialLen = 0;
                    progress = true;
                    continue;
                }
                if (off >= data.Length)
                {
                    break;
                }
                int take = Math.Min(data.Length - off, need);
                data.Slice(off, take).CopyTo(_partial.AsSpan(_partialLen));
                _partialLen += take;
                off += take;
                progress = true;
                continue;
            }

            if (off < data.Length)
            {
                var m = TransportCodec.DecodeOne(data, off, data.Length - off, _maxMessageSize);
                if (m is not null)
                {
                    outList.Add(m);
                    off += TransportCodec.HeaderSize + m.Payload.Length;
                    progress = true;
                }
                else
                {
                    data[off..].CopyTo(_partial.AsSpan(0));
                    _partialLen = data.Length - off;
                    off = data.Length;
                }
            }
        }
        return outList;
    }

    private int BytesNeededForPartial()
    {
        if (_partialLen < TransportCodec.HeaderSize)
        {
            return TransportCodec.HeaderSize - _partialLen;
        }
        var m = TransportCodec.DecodeOne(_partial, 0, _partialLen, _maxMessageSize);
        if (m is not null)
        {
            return 0;
        }
        uint total = (uint)TransportCodec.HeaderSize +
                     BinaryPrimitives.ReadUInt32BigEndian(_partial.AsSpan(10, 4));
        return (int)total - _partialLen;
    }

    public bool HasPending => _partialLen > 0;
    public int PendingBytes => _partialLen;

    public void Reset() => _partialLen = 0;
}
