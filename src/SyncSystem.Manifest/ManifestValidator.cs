using System.Text.RegularExpressions;

namespace SyncSystem.Manifest;

/// <summary>
/// Validates a <see cref="BundleManifest"/> against schema and semantic rules.
/// See <c>doc/phase1_design.md §7</c> for the full rule set.
/// </summary>
public static class ManifestValidator
{
    private static readonly Regex IdRegex = new(
        @"^[A-Za-z0-9_.\-]{1,128}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
    {
        "_draft", "_publishing", "_trash", "_session.json", "published.json",
        "manifest.json", "manifests", "versions", "latest.json", "recordings", "bundles"
    };

    /// <summary>
    /// Validates <paramref name="manifest"/> against all schema and semantic rules.
    /// </summary>
    /// <returns>A <see cref="ValidationResult"/> whose <c>IsValid</c> property reflects the outcome.</returns>
    public static ValidationResult Validate(BundleManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var errors = new List<string>();

        if (manifest.ManifestVersion != ManifestVersion)
            errors.Add($"Unsupported manifestVersion: {manifest.ManifestVersion}");

        if (!IsValidId(manifest.BundleId))
            errors.Add($"Invalid bundleId: '{manifest.BundleId}'");
        if (!IsValidId(manifest.Version))
            errors.Add($"Invalid version: '{manifest.Version}'");

        if (manifest.PublishedAt.Offset != TimeSpan.Zero)
            errors.Add("publishedAt must be UTC (offset must be +00:00)");

        if (!HashFormat.IsValid(manifest.GroupHash))
            errors.Add($"Invalid groupHash format: '{manifest.GroupHash}'");

        switch (manifest.Container)
        {
            case ContainerKind.Zip:
                ValidateZipVariant(manifest, errors);
                break;
            case ContainerKind.None:
                ValidateRawVariant(manifest, errors);
                break;
        }

        if (manifest.Activation.Mode == ActivationMode.InPlace &&
            manifest.Container == ContainerKind.Zip)
        {
            errors.Add("Activation mode 'in-place' is incompatible with zip container");
        }

        return new ValidationResult(errors);
    }

    // ── Private helpers ────────────────────────────────────────────────────────

    private static bool IsValidId(string id) =>
        id is not null
        && IdRegex.IsMatch(id)
        && !id.StartsWith(".", StringComparison.Ordinal)
        && !ReservedNames.Contains(id);

    private static void ValidateZipVariant(BundleManifest m, List<string> errors)
    {
        if (m.Archive is null)
            errors.Add("Zip container requires 'archive' field");
        if (m.Files is null || m.Files.Count == 0)
            errors.Add("Zip container requires non-empty 'files' array");
        if (m.File is not null)
            errors.Add("Zip container must not have 'file' field");
        if (m.Chunks is not null)
            errors.Add("Zip container must not have 'chunks' field");

        if (m.Files is not null && m.Files.Count != m.FileCount)
            errors.Add($"fileCount ({m.FileCount}) != files.length ({m.Files.Count})");

        if (m.Files is not null)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in m.Files)
            {
                if (f.RelativePath.Contains("..") || f.RelativePath.StartsWith('/'))
                    errors.Add($"Invalid relativePath: '{f.RelativePath}'");
                if (!paths.Add(f.RelativePath))
                    errors.Add($"Duplicate relativePath: '{f.RelativePath}'");
                if (!HashFormat.IsValid(f.Hash))
                    errors.Add($"Invalid hash for file '{f.RelativePath}': '{f.Hash}'");
            }
        }

        if (m.Archive is not null && !HashFormat.IsValid(m.Archive.Sha256))
            errors.Add($"Invalid archive.sha256: '{m.Archive.Sha256}'");

        if (m.Archive is not null && m.GroupHash != m.Archive.Sha256)
            errors.Add("groupHash must equal archive.sha256 for zip variant");
    }

    private static void ValidateRawVariant(BundleManifest m, List<string> errors)
    {
        if (m.File is null)
            errors.Add("Raw container requires 'file' field");
        if (m.Chunks is null || m.Chunks.Count == 0)
            errors.Add("Raw container requires non-empty 'chunks' array");
        if (m.Archive is not null)
            errors.Add("Raw container must not have 'archive' field");
        if (m.Files is not null)
            errors.Add("Raw container must not have 'files' field");
        if (m.FileCount != 1)
            errors.Add("Raw container requires fileCount == 1");

        if (m.Chunks is not null)
        {
            long expectedOffset = 0;
            for (var i = 0; i < m.Chunks.Count; i++)
            {
                var c = m.Chunks[i];
                if (c.Index != i)
                    errors.Add($"Chunk index mismatch at position {i}: expected {i}, got {c.Index}");
                if (c.Offset != expectedOffset)
                    errors.Add(
                        $"Chunk {i} offset mismatch: expected {expectedOffset}, got {c.Offset}");
                if (c.Size <= 0)
                    errors.Add($"Chunk {i} has non-positive size");
                if (!HashFormat.IsValid(c.Sha256))
                    errors.Add($"Invalid sha256 for chunk {i}: '{c.Sha256}'");
                expectedOffset += c.Size;
            }

            if (m.File is not null && expectedOffset != m.File.Size)
                errors.Add(
                    $"Sum of chunk sizes ({expectedOffset}) != file.size ({m.File.Size})");
        }
    }

    private const int ManifestVersion = 1;
}

/// <summary>Result of a <see cref="ManifestValidator.Validate"/> call.</summary>
/// <param name="Errors">List of validation error messages; empty when valid.</param>
public sealed record ValidationResult(IReadOnlyList<string> Errors)
{
    /// <summary>Returns <see langword="true"/> when there are no validation errors.</summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>Throws <see cref="InvalidOperationException"/> when <see cref="IsValid"/> is false.</summary>
    public void ThrowIfInvalid()
    {
        if (!IsValid)
            throw new InvalidOperationException(
                $"Manifest validation failed:{Environment.NewLine}" +
                string.Join(Environment.NewLine, Errors));
    }
}
