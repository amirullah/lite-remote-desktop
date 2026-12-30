using System.Security.Cryptography;
using System.Text;

namespace RemoteDesktop.Shared.Security;

/// <summary>
/// Time-based one-time passwords (RFC 6238: HMAC-SHA1, 30 s steps, 6 digits) — the codes shown by
/// Google Authenticator, Microsoft Authenticator, Authy, etc. Used as the host's optional second factor.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public const int StepSeconds = 30;

    /// <summary>New random 160-bit secret, Base32 (what authenticator apps expect).</summary>
    public static string NewSecret() => Base32Encode(RandomNumberGenerator.GetBytes(20));

    /// <summary>otpauth:// URI for a QR code / "add account" link.</summary>
    public static string ProvisioningUri(string secretBase32, string account, string issuer = "LiteRemote")
        => $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}" +
           $"?secret={secretBase32}&issuer={Uri.EscapeDataString(issuer)}&digits={Digits}&period={StepSeconds}";

    public static long StepAt(DateTimeOffset t) => t.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(byte[] key, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        for (int i = 7; i >= 0; i--) { counter[i] = (byte)(step & 0xFF); step >>= 8; }
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(key, counter, hash);
        int o = hash[19] & 0x0F;
        int bin = ((hash[o] & 0x7F) << 24) | (hash[o + 1] << 16) | (hash[o + 2] << 8) | hash[o + 3];
        return (bin % 1_000_000).ToString("D6");
    }

    /// <summary>
    /// Check <paramref name="code"/> against the current step ±1 (clock drift). <paramref name="lastUsedStep"/>
    /// blocks replaying a code already accepted; on success it is updated to the matched step.
    /// </summary>
    public static bool Verify(string secretBase32, string? code, DateTimeOffset now, ref long lastUsedStep)
        => Check(secretBase32, code, now, ref lastUsedStep) == TotpResult.Ok;

    /// <summary>Like <see cref="Verify"/> but tells a wrong code apart from a correct one that was
    /// already used (so the user can be told to wait for the next code).</summary>
    public static TotpResult Check(string secretBase32, string? code, DateTimeOffset now, ref long lastUsedStep)
    {
        if (string.IsNullOrWhiteSpace(code)) return TotpResult.Invalid;
        code = code.Replace(" ", "").Trim();
        if (code.Length != Digits || !code.All(char.IsAsciiDigit)) return TotpResult.Invalid;
        byte[] key;
        try { key = Base32Decode(secretBase32); } catch (FormatException) { return TotpResult.Invalid; }
        long step = StepAt(now);
        var given = Encoding.ASCII.GetBytes(code);
        bool reused = false;
        for (long s = step - 1; s <= step + 1; s++)
        {
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, s)), given)) continue;
            if (s <= lastUsedStep) { reused = true; continue; }
            lastUsedStep = s;
            return TotpResult.Ok;
        }
        return reused ? TotpResult.Reused : TotpResult.Invalid;
    }

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Base32Encode(byte[] data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] Base32Decode(string s)
    {
        s = s.Trim().TrimEnd('=').Replace(" ", "").ToUpperInvariant();
        var bytes = new List<byte>(s.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (char c in s)
        {
            int v = Alphabet.IndexOf(c);
            if (v < 0) throw new FormatException("Bukan Base32.");
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return bytes.ToArray();
    }
}

public enum TotpResult { Ok, Invalid, Reused }
