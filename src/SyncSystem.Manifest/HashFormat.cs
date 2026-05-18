using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SyncSystem.Manifest;

/// <summary>
/// Helpers for the <c>sha256:&lt;64 hex chars&gt;</c> hash format used throughout the manifest.
/// </summary>
public static class HashFormat
{
    private static readonly Regex ValidHashRegex = new(
        @"^sha256:[0-9a-f]{64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Formats a 32-byte SHA-256 digest as <c>sha256:&lt;lowercase hex&gt;</c>.
    /// </summary>
    /// <param name="hashBytes">Raw 32-byte digest.</param>
    /// <returns>The formatted string, e.g. <c>sha256:a3f5b9c7...</c>.</returns>
    public static string Format(byte[] hashBytes)
    {
        if (hashBytes is null) throw new ArgumentNullException(nameof(hashBytes));
        if (hashBytes.Length != Sha256ByteLength)
            throw new ArgumentException(
                $"Expected {Sha256ByteLength} bytes but got {hashBytes.Length}.", nameof(hashBytes));

        return Sha256Prefix + Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    /// <summary>
    /// Parses the hex portion of a <c>sha256:...</c> string back to raw bytes.
    /// </summary>
    /// <param name="formattedHash">A string in the form <c>sha256:&lt;64 hex chars&gt;</c>.</param>
    /// <returns>The 32 raw digest bytes.</returns>
    public static byte[] HexToBytes(string formattedHash)
    {
        if (formattedHash is null) throw new ArgumentNullException(nameof(formattedHash));
        if (!IsValid(formattedHash))
            throw new ArgumentException(
                $"Expected format 'sha256:<64 hex chars>' but got: '{formattedHash}'.",
                nameof(formattedHash));

        return Convert.FromHexString(formattedHash.AsSpan(Sha256Prefix.Length));
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="hash"/> matches the expected format.
    /// </summary>
    public static bool IsValid(string? hash) =>
        hash is not null && ValidHashRegex.IsMatch(hash);

    /// <summary>Computes SHA-256 over <paramref name="data"/> and returns a formatted hash string.</summary>
    public static string ComputeAndFormat(byte[] data)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        return Format(SHA256.HashData(data));
    }

    private const string Sha256Prefix = "sha256:";
    private const int Sha256ByteLength = 32;
}
