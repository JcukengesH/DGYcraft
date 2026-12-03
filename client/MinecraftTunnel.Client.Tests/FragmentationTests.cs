using System.Buffers.Binary;
using MinecraftTunnel.Client.Transport;
using Xunit;

namespace MinecraftTunnel.Client.Tests;

public class FragmentationTests
{
    [Fact]
    public void SplitBoundaries()
    {
        var f = new Fragmenter(10);
        Assert.Single(f.Split(1, new byte[0]));            // empty -> one fragment
        Assert.Single(f.Split(1, new byte[10]));           // exact fit
        Assert.Equal(2, f.Split(1, new byte[11]).Count);   // spill
        Assert.Equal(3, f.Split(1, new byte[21]).Count);
        var frags = f.Split(7, new byte[25]);
        Assert.Equal(new[] { 0, 1, 2 }, frags.Select(x => x.FragmentIndex));
        Assert.All(frags, x => Assert.Equal(3, x.FragmentCount));
        Assert.All(frags, x => Assert.Equal(7, x.MessageId));
        Assert.Equal(10, frags[0].Body.Length);
        Assert.Equal(5, frags[2].Body.Length);
    }

    [Fact]
    public void ReassemblyRoundTripOutOfOrder()
    {
        var data = new byte[1000];
        new Random(5).NextBytes(data);
        var fragmenter = new Fragmenter(120);
        var fragments = fragmenter.Split(42, data);
        var reassembler = new FragmentReassembler(1_048_576, 16, 30_000);

        byte[]? result = null;
        fragments.Reverse(); // in-place, worst case order
        foreach (var frag in fragments)
        {
            result = reassembler.Add(FragmentReassembler.ParseEnvelope(
                Fragmenter.BuildEnvelope(frag)), 1000);
        }
        Assert.Equal(data, result);
        Assert.Equal(0, reassembler.PendingCount);
    }

    [Fact]
    public void DuplicateFragmentsIgnored()
    {
        var fragmenter = new Fragmenter(10);
        var frags = fragmenter.Split(9, new byte[20]);
        var r = new FragmentReassembler(1_048_576, 16, 30_000);
        var e = FragmentReassembler.ParseEnvelope(Fragmenter.BuildEnvelope(frags[0]));
        Assert.Null(r.Add(e, 0));
        Assert.Null(r.Add(e, 0)); // duplicate
        Assert.Equal(1, r.PendingCount);
    }

    [Fact]
    public void InconsistentCountDropsPending()
    {
        var r = new FragmentReassembler(1_048_576, 16, 30_000);
        Assert.Null(r.Add(new FragmentReassembler.Envelope(5, 0, 3, new byte[4]), 0));
        var ex = Assert.Throws<TransportProtocolException>(() =>
            r.Add(new FragmentReassembler.Envelope(5, 1, 4, new byte[4]), 0));
        Assert.Equal(ErrorCode.FragmentError, ex.ErrorCode);
        Assert.Equal(0, r.PendingCount);
    }

    [Theory]
    [InlineData(0, 0, 1, 4)]  // message id 0
    [InlineData(1, 5, 5, 4)]  // index >= count
    [InlineData(1, 0, 0, 4)]  // count 0
    public void InvalidEnvelopesRejected(uint id, uint index, uint count, int bodyLen)
    {
        var env = new byte[12 + bodyLen];
        BinaryPrimitives.WriteUInt32BigEndian(env.AsSpan(0), id);
        BinaryPrimitives.WriteUInt32BigEndian(env.AsSpan(4), index);
        BinaryPrimitives.WriteUInt32BigEndian(env.AsSpan(8), count);
        Assert.Throws<TransportProtocolException>(() => FragmentReassembler.ParseEnvelope(env));
    }

    [Fact]
    public void TotalSizeLimitEnforced()
    {
        var r = new FragmentReassembler(100, 16, 30_000);
        // 90 bytes fit alone
        Assert.Null(r.Add(new FragmentReassembler.Envelope(3, 0, 2, new byte[90]), 0));
        // the second fragment would push the reassembled message over 100
        var ex = Assert.Throws<TransportProtocolException>(() =>
            r.Add(new FragmentReassembler.Envelope(3, 1, 2, new byte[90]), 0));
        Assert.Equal(ErrorCode.FragmentError, ex.ErrorCode);
    }

    [Fact]
    public void PendingLimitEnforced()
    {
        var r = new FragmentReassembler(1_048_576, 2, 30_000);
        Assert.Null(r.Add(new FragmentReassembler.Envelope(1, 0, 2, new byte[4]), 0));
        Assert.Null(r.Add(new FragmentReassembler.Envelope(2, 0, 2, new byte[4]), 0));
        Assert.Throws<TransportProtocolException>(() =>
            r.Add(new FragmentReassembler.Envelope(3, 0, 2, new byte[4]), 0));
    }

    [Fact]
    public void ExpirationEvicts()
    {
        var r = new FragmentReassembler(1_048_576, 16, 1000);
        r.Add(new FragmentReassembler.Envelope(11, 0, 2, new byte[4]), 0);
        Assert.Empty(r.EvictExpired(500));
        Assert.Equal([11], r.EvictExpired(1001));
        Assert.Equal(0, r.PendingCount);
    }

    [Fact]
    public void EmptySingleFragmentAllowed()
    {
        var fragmenter = new Fragmenter(100);
        var f = fragmenter.Split(4, []).Single();
        var env = FragmentReassembler.ParseEnvelope(Fragmenter.BuildEnvelope(f));
        Assert.Empty(env.Body);
        var r = new FragmentReassembler(100, 4, 1000);
        Assert.Empty(r.Add(env, 0) ?? new byte[0]);
    }
}

public class AuthCryptoTests
{
    [Fact]
    public void HmacMatchesKnownVector()
    {
        // RFC 4231 test case 2: key="Jefe", data="what do ya want for nothing?"
        byte[] mac = AuthCrypto.HmacSha256(
            "Jefe"u8.ToArray(),
            "what do ya want for nothing?"u8.ToArray());
        Assert.Equal("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843",
            Convert.ToHexString(mac).ToLowerInvariant());
    }

    [Fact]
    public void FixedEqualsHandlesLengthMismatch()
    {
        Assert.False(AuthCrypto.FixedEquals(new byte[31], new byte[32]));
        Assert.True(AuthCrypto.FixedEquals(new byte[32], new byte[32]));
    }

    [Fact]
    public void TagFlipDetected()
    {
        byte[] key = AuthCrypto.RandomBytes(32);
        byte[] header = [1, 2, 3];
        byte[] body = [4, 5, 6];
        byte[] tag = AuthCrypto.MessageTag(key, header, body);
        tag[^1] ^= 1;
        Assert.False(AuthCrypto.FixedEquals(AuthCrypto.MessageTag(key, header, body), tag));
    }
}
