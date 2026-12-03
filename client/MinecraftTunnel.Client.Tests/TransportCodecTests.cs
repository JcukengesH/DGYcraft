using System.Buffers.Binary;
using MinecraftTunnel.Client.Transport;
using Xunit;

namespace MinecraftTunnel.Client.Tests;

public class TransportCodecTests
{
    private const int Max = 16384;

    private static byte[] MakePayload(int len, byte seed = 7)
    {
        var p = new byte[len];
        for (int i = 0; i < len; i++)
        {
            p[i] = (byte)(i + seed);
        }
        return p;
    }

    [Fact]
    public void HeaderLayoutBigEndian()
    {
        byte[] header = TransportCodec.BuildHeader(MessageType.Data, 0x01020304, 0x0A0B0C0D);
        Assert.Equal("4D544E50" + "01" + "05" + "01020304" + "0A0B0C0D",
            Convert.ToHexString(header));
    }

    [Fact]
    public void EncodeDecodeRoundTrip()
    {
        byte[] payload = MakePayload(64);
        byte[] wire = TransportCodec.Encode(MessageType.Hello, 42, payload, Max);
        var m = TransportCodec.DecodeOne(wire, 0, wire.Length, Max);
        Assert.NotNull(m);
        Assert.Equal(MessageType.Hello, m!.Type);
        Assert.Equal(42u, m.Sequence);
        Assert.Equal(payload, m.Payload);
    }

    [Fact]
    public void MaxSequenceRoundTrip()
    {
        byte[] wire = TransportCodec.Encode(MessageType.Data, uint.MaxValue, MakePayload(32), Max);
        var m = TransportCodec.DecodeOne(wire, 0, wire.Length, Max)!;
        Assert.Equal(uint.MaxValue, m.Sequence);
    }

    [Fact]
    public void BadMagicRejected()
    {
        byte[] wire = TransportCodec.Encode(MessageType.Hello, 1, MakePayload(32), Max);
        wire[2] = (byte)'X';
        var ex = Assert.Throws<TransportProtocolException>(() =>
            TransportCodec.DecodeOne(wire, 0, wire.Length, Max));
        Assert.Equal(ErrorCode.InvalidFormat, ex.ErrorCode);
        Assert.True(ex.FatalStream);
    }

    [Fact]
    public void BadVersionRejected()
    {
        byte[] wire = TransportCodec.Encode(MessageType.Hello, 1, MakePayload(32), Max);
        wire[4] = 9;
        var ex = Assert.Throws<TransportProtocolException>(() =>
            TransportCodec.DecodeOne(wire, 0, wire.Length, Max));
        Assert.Equal(ErrorCode.ProtocolVersion, ex.ErrorCode);
    }

    [Fact]
    public void UnknownTypeRejected()
    {
        byte[] wire = TransportCodec.Encode(MessageType.Hello, 1, MakePayload(32), Max);
        wire[5] = 0x42;
        var ex = Assert.Throws<TransportProtocolException>(() =>
            TransportCodec.DecodeOne(wire, 0, wire.Length, Max));
        Assert.Equal(ErrorCode.UnknownType, ex.ErrorCode);
    }

    [Fact]
    public void OversizedDeclaredLengthRejected()
    {
        byte[] wire = TransportCodec.Encode(MessageType.Ping, 1, MakePayload(32), Max);
        BinaryPrimitives.WriteUInt32BigEndian(wire.AsSpan(10), 99999);
        var ex = Assert.Throws<TransportProtocolException>(() =>
            TransportCodec.DecodeOne(wire, 0, wire.Length, Max));
        Assert.Equal(ErrorCode.PayloadTooLarge, ex.ErrorCode);
    }

    [Fact]
    public void TruncatedIncomplete()
    {
        byte[] wire = TransportCodec.Encode(MessageType.Data, 1, MakePayload(100), Max);
        Assert.Null(TransportCodec.DecodeOne(wire[..^5], 0, wire.Length - 5, Max));
        Assert.Null(TransportCodec.DecodeOne(wire[..5], 0, 5, Max));
    }

    [Fact]
    public void EncodeRejectsOversizePayload()
    {
        Assert.Throws<TransportProtocolException>(() =>
            TransportCodec.Encode(MessageType.Data, 1, MakePayload(Max), Max));
    }

    [Fact]
    public void PayloadBodyTagSplit()
    {
        var body = new byte[] { 1, 2, 3 };
        var tag = MakePayload(32, seed: 9);
        var payload = new byte[35];
        body.CopyTo(payload, 0);
        tag.CopyTo(payload, 3);
        byte[] wire = TransportCodec.Encode(MessageType.Ping, 1, payload, Max);
        var m = TransportCodec.DecodeOne(wire, 0, wire.Length, Max)!;
        Assert.Equal(body, m.PayloadBody);
        Assert.Equal(tag, m.AuthTag);
    }
}

public class StreamParserTests
{
    private const int Max = 16384;

    private static byte[] Wire(MessageType t, uint seq, int payloadLen)
    {
        var payload = new byte[payloadLen];
        new Random((int)seq).NextBytes(payload);
        return TransportCodec.Encode(t, seq, payload, Max);
    }

    [Fact]
    public void SeveralMessagesOneFeed()
    {
        var parser = new StreamParser(Max);
        var all = Wire(MessageType.Ping, 1, 40)
            .Concat(Wire(MessageType.Ping, 2, 40))
            .Concat(Wire(MessageType.Data, 3, 200))
            .ToArray();
        var outList = parser.Feed(all);
        Assert.Equal(3, outList.Count);
        Assert.Equal(new uint[] { 1, 2, 3 }, outList.Select(m => m.Sequence).ToArray());
        Assert.False(parser.HasPending);
    }

    [Fact]
    public void ByteByByteFeed()
    {
        var parser = new StreamParser(Max);
        var all = Wire(MessageType.Hello, 1, 64).Concat(Wire(MessageType.Data, 2, 500)).ToArray();
        int total = 0;
        foreach (byte b in all)
        {
            total += parser.Feed(new[] { b }).Count;
        }
        Assert.Equal(2, total);
    }

    [Fact]
    public void GarbageFatal()
    {
        var parser = new StreamParser(Max);
        var ex = Assert.Throws<TransportProtocolException>(() =>
            parser.Feed(Enumerable.Range(0, 20).Select(i => (byte)i).ToArray()));
        Assert.Equal(ErrorCode.InvalidFormat, ex.ErrorCode);
    }

    [Fact]
    public void PendingAcrossFeeds()
    {
        var parser = new StreamParser(Max);
        byte[] wire = Wire(MessageType.Data, 9, 1000);
        Assert.Empty(parser.Feed(wire[..7]));
        Assert.True(parser.HasPending);
        Assert.Equal(7, parser.PendingBytes);
        var rest = parser.Feed(wire[7..]);
        Assert.Single(rest);
        Assert.Equal(9u, rest[0].Sequence);
    }

    [Fact]
    public void ResetClearsState()
    {
        var parser = new StreamParser(Max);
        byte[] wire = Wire(MessageType.Data, 9, 1000);
        parser.Feed(wire[..10]);
        parser.Reset();
        Assert.False(parser.HasPending);
    }
}
