using System.Text;
using RemoteDesktop.Shared.Security;
using Xunit;

namespace RemoteDesktop.Shared.Tests;

public class TotpTests
{
    // RFC 6238 Appendix B, SHA1 seed "12345678901234567890" (8-digit vectors truncated to the last 6).
    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    public void Rfc6238Vectors(long unix, string expected)
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(expected, Totp.Code(key, unix / 30));
    }

    [Fact]
    public void Base32RoundTrip()
    {
        var data = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.Base32Encode(data));
        Assert.Equal(data, Totp.Base32Decode("gezd gnbv gy3t qojq gezd gnbv gy3t qojq"));
    }

    [Fact]
    public void VerifyAcceptsDriftAndBlocksReplay()
    {
        var secret = Totp.NewSecret();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var key = Totp.Base32Decode(secret);
        long last = 0;
        string prev = Totp.Code(key, Totp.StepAt(now) - 1);
        Assert.True(Totp.Verify(secret, prev, now, ref last));            // 30 s clock drift
        Assert.False(Totp.Verify(secret, prev, now, ref last));           // replay rejected
        Assert.False(Totp.Verify(secret, "000000x", now, ref last));
        Assert.False(Totp.Verify(secret, Totp.Code(key, Totp.StepAt(now) + 5), now, ref last));
        Assert.Equal(TotpResult.Reused, Totp.Check(secret, prev, now, ref last));   // told apart from a guess
        Assert.Equal(TotpResult.Invalid, Totp.Check(secret, "123456" == prev ? "654321" : "123456", now, ref last));
    }
}
