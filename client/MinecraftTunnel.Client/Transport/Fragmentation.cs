using System.Buffers.Binary;

namespace MinecraftTunnel.Client.Transport;

/// <summary>
/// DATA fragmentation (PROTOCOL.md B.7) — mirror of the Java Fragmenter /
/// FragmentReassembler.
/// </summary>
public sealed class Fragmenter
{
    public readonly record struct Fragment(int MessageId, int FragmentIndex, int FragmentCount, byte[] Body);

    private readonly int _maxFragmentBody;

    public Fragmenter(int maxFragmentBody)
    {
        if (maxFragmentBody <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFragmentBody));
        }
        _maxFragmentBody = maxFragmentBody;
    }

    public List<Fragment> Split(int messageId, byte[] data)
    {
        if (data.Length == 0)
        {
            return [new Fragment(messageId, 0, 1, data)];
        }
        int count = (data.Length + _maxFragmentBody - 1) / _maxFragmentBody;
        var list = new List<Fragment>(count);
        for (int i = 0; i < count; i++)
        {
            int from = i * _maxFragmentBody;
            int len = Math.Min(_maxFragmentBody, data.Length - from);
            var body = new byte[len];
            Array.Copy(data, from, body, 0, len);
            list.Add(new Fragment(messageId, i, count, body));
        }
        return list;
    }

    public static byte[] BuildEnvelope(Fragment f)
    {
        var env = new byte[12 + f.Body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(env.AsSpan(0, 4), (uint)f.MessageId);
        BinaryPrimitives.WriteUInt32BigEndian(env.AsSpan(4, 4), (uint)f.FragmentIndex);
        BinaryPrimitives.WriteUInt32BigEndian(env.AsSpan(8, 4), (uint)f.FragmentCount);
        f.Body.CopyTo(env.AsSpan(12));
        return env;
    }
}

/// <summary>Reassembles DATA fragments; mirror of the Java FragmentReassembler.</summary>
public sealed class FragmentReassembler
{
    public const int EnvelopeHeader = 12;

    public readonly record struct Envelope(int MessageId, int FragmentIndex, int FragmentCount, byte[] Body);

    private sealed class Pending(int count, long deadline)
    {
        public int Count { get; } = count;
        public byte[][] Parts { get; } = new byte[count][];
        public long Deadline { get; } = deadline;
        public int Received { get; set; }
        public int TotalBytes { get; set; }
    }

    private readonly Dictionary<int, Pending> _pending = new();
    private readonly int _maxReassembled;
    private readonly int _maxPendingMessages;
    private readonly long _timeoutMillis;

    public FragmentReassembler(int maxReassembled, int maxPendingMessages, long timeoutMillis)
    {
        _maxReassembled = maxReassembled;
        _maxPendingMessages = maxPendingMessages;
        _timeoutMillis = timeoutMillis;
    }

    public static Envelope ParseEnvelope(ReadOnlySpan<byte> body)
    {
        if (body.Length < EnvelopeHeader)
        {
            throw new TransportProtocolException(ErrorCode.FragmentError, "DATA envelope too short");
        }
        uint id = BinaryPrimitives.ReadUInt32BigEndian(body);
        uint index = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(body[8..]);
        if (id == 0 || id > 0x7FFF_FFFF)
        {
            throw new TransportProtocolException(ErrorCode.FragmentError, $"invalid message id {id}");
        }
        if (count == 0 || count > 0x7FFF_FFFF)
        {
            throw new TransportProtocolException(ErrorCode.FragmentError, $"invalid fragment count {count}");
        }
        if (index >= count)
        {
            throw new TransportProtocolException(ErrorCode.FragmentError,
                $"fragment index {index} >= count {count}");
        }
        if (body.Length == EnvelopeHeader && count > 1)
        {
            throw new TransportProtocolException(ErrorCode.FragmentError, "empty body in multi-fragment message");
        }
        return new Envelope((int)id, (int)index, (int)count, body[EnvelopeHeader..].ToArray());
    }

    public byte[]? Add(Envelope frag, long nowMillis)
    {
        if (!_pending.TryGetValue(frag.MessageId, out var p))
        {
            if (_pending.Count >= _maxPendingMessages)
            {
                throw new TransportProtocolException(ErrorCode.FragmentError,
                    $"too many pending reassemblies (limit {_maxPendingMessages})");
            }
            if (frag.FragmentCount > _maxReassembled)
            {
                throw new TransportProtocolException(ErrorCode.FragmentError,
                    $"fragment count {frag.FragmentCount} exceeds message limit");
            }
            p = new Pending(frag.FragmentCount, nowMillis + _timeoutMillis);
            _pending[frag.MessageId] = p;
        }
        else if (p.Count != frag.FragmentCount)
        {
            _pending.Remove(frag.MessageId);
            throw new TransportProtocolException(ErrorCode.FragmentError,
                $"inconsistent fragment count for message {frag.MessageId}");
        }

        if (p.Parts[frag.FragmentIndex] is not null)
        {
            return null; // duplicate
        }
        if ((long)p.TotalBytes + frag.Body.Length > _maxReassembled)
        {
            _pending.Remove(frag.MessageId);
            throw new TransportProtocolException(ErrorCode.FragmentError,
                $"reassembled message exceeds {_maxReassembled} bytes");
        }

        p.Parts[frag.FragmentIndex] = frag.Body;
        p.Received++;
        p.TotalBytes += frag.Body.Length;
        if (p.Received < p.Count)
        {
            return null;
        }

        _pending.Remove(frag.MessageId);
        var outBytes = new byte[p.TotalBytes];
        int off = 0;
        foreach (byte[] part in p.Parts)
        {
            part.CopyTo(outBytes, off);
            off += part.Length;
        }
        return outBytes;
    }

    public List<int> EvictExpired(long nowMillis)
    {
        var expired = new List<int>();
        foreach (var (id, p) in _pending)
        {
            if (p.Deadline <= nowMillis)
            {
                expired.Add(id);
            }
        }
        foreach (int id in expired)
        {
            _pending.Remove(id);
        }
        return expired;
    }

    public int PendingCount => _pending.Count;
    public void Reset() => _pending.Clear();
}
