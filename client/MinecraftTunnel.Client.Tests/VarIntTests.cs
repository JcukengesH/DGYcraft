using MinecraftTunnel.Client.Protocol;
using Xunit;

namespace MinecraftTunnel.Client.Tests;

public class VarIntTests
{
    [Theory]
    [InlineData(0, "00")]
    [InlineData(1, "01")]
    [InlineData(127, "7f")]
    [InlineData(128, "8001")]
    [InlineData(255, "ff01")]
    [InlineData(2097151, "ffff7f")]
    [InlineData(2147483647, "ffffffff07")]
    [InlineData(-1, "ffffffff0f")]
    [InlineData(-2147483648, "8080808008")]
    public void CanonicalEncoding(int value, string hexExpected)
    {
        Assert.Equal(hexExpected, Convert.ToHexString(VarInt.Encode(value)).ToLowerInvariant());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(25565)]
    [InlineData(763)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    public void RoundTrip(int value)
    {
        var bytes = VarInt.Encode(value);
        Assert.NotNull(bytes);
        int? decoded = VarInt.TryRead(bytes, out int n);
        Assert.Equal(value, decoded!.Value);
        Assert.Equal(bytes.Length, n);
    }

    [Fact]
    public void SizeMatchesEncoding()
    {
        for (int i = 0; i < 100000; i += 977)
        {
            var enc = VarInt.Encode(i);
            Assert.Equal(enc.Length, VarInt.SizeOf(i));
        }
    }

    [Fact]
    public void IncompleteReadReturnsNull()
    {
        byte[] truncated = [0x80]; // continuation bit set, no more bytes
        Assert.Null(VarInt.TryRead(truncated, out int n));
        Assert.Equal(0, n);
    }

    [Fact]
    public void OverlongReadThrows()
    {
        byte[] sixBytes = [0x80, 0x80, 0x80, 0x80, 0x80, 0x01];
        Assert.Throws<ProtocolFormatException>(() => VarInt.TryRead(sixBytes, out _));
    }

    [Fact]
    public void StringReadRoundTrip()
    {
        var buffer = new PacketBuffer().WriteString("Привет MTN");
        string s = VarInt.ReadString(buffer.WrittenSpan, out int consumed);
        Assert.Equal("Привет MTN", s);
        Assert.Equal(buffer.Length, consumed);
    }

    [Fact]
    public void StringReadIncompleteReturnsEmpty()
    {
        var buffer = new PacketBuffer().WriteString("hello world");
        var span = buffer.WrittenSpan[..(buffer.Length - 3)];
        string s = VarInt.ReadString(span, out int consumed);
        Assert.Equal("", s);
        Assert.Equal(0, consumed);
    }
}
