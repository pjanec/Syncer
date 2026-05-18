using System.Security.Cryptography;
using SyncSystem.Manifest;
using Xunit;

namespace SyncSystem.Manifest.Tests;

public sealed class HashFormatTests
{
    // ── Format ────────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Format_ZeroBytes_ProducesLowercaseHexWithSha256Prefix()
    {
        var input  = new byte[32]; // all zeros
        var result = HashFormat.Format(input);

        Assert.StartsWith("sha256:", result, StringComparison.Ordinal);
        Assert.Equal(7 + 64, result.Length);
        Assert.True(result[7..].All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Format_KnownInput_ProducesExpectedHash()
    {
        // SHA-256("") = e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855
        var hashBytes = SHA256.HashData(Array.Empty<byte>());
        var result    = HashFormat.Format(hashBytes);

        Assert.Equal(
            "sha256:e3b0c44298fc1c149afbf4c8996fb924" +
            "27ae41e4649b934ca495991b7852b855",
            result);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Format_ThrowsArgumentException_ForWrongLength()
    {
        Assert.Throws<ArgumentException>(() => HashFormat.Format(new byte[31]));
        Assert.Throws<ArgumentException>(() => HashFormat.Format(new byte[33]));
    }

    // ── IsValid ───────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void IsValid_ReturnsTrue_ForValidLowercaseHash()
    {
        var hashBytes = SHA256.HashData("hello"u8.ToArray());
        var hash      = HashFormat.Format(hashBytes);
        Assert.True(HashFormat.IsValid(hash));
    }

    [Theory]
    [Trait("Phase", "1")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256:")]
    [InlineData("SHA256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("sha256:E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855")]
    [InlineData("sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b85")]   // 63 hex chars
    public void IsValid_ReturnsFalse_ForInvalidInput(string? input)
    {
        Assert.False(HashFormat.IsValid(input));
    }

    // ── HexToBytes / round-trip ────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void HexToBytes_RoundTrips_WithFormat()
    {
        var original   = SHA256.HashData("round-trip test"u8.ToArray());
        var formatted  = HashFormat.Format(original);
        var backToBytes = HashFormat.HexToBytes(formatted);

        Assert.Equal(original, backToBytes);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void HexToBytes_ThrowsArgumentException_ForInvalidInput()
    {
        Assert.Throws<ArgumentException>(() => HashFormat.HexToBytes("notahash"));
        Assert.Throws<ArgumentException>(() => HashFormat.HexToBytes("sha256:ZZZZ"));
    }

    // ── ComputeAndFormat ──────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void ComputeAndFormat_MatchesManualCompute()
    {
        var data   = "syncer test"u8.ToArray();
        var manual = "sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        Assert.Equal(manual, HashFormat.ComputeAndFormat(data));
    }
}
