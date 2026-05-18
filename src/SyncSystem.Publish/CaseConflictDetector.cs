namespace SyncSystem.Publish;

/// <summary>
/// Detects case-conflict collisions in a directory.
/// On Windows, the file system is case-insensitive in lookup but case-preserving in display.
/// The publish pipeline refuses to create <c>Foo</c> if <c>foo</c> already exists (and vice-versa).
/// </summary>
public static class CaseConflictDetector
{
    /// <summary>
    /// Checks whether <paramref name="parentDir"/> already contains an entry whose name
    /// differs from <paramref name="newName"/> only in casing.
    /// </summary>
    /// <param name="parentDir">Absolute path of the directory to inspect.</param>
    /// <param name="newName">Proposed entry name (file or sub-directory).</param>
    /// <returns>
    /// The existing entry name that conflicts, or <see langword="null"/> if there is no conflict.
    /// </returns>
    public static string? FindConflict(string parentDir, string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        if (!Directory.Exists(parentDir))
            return null;

        foreach (var entry in Directory.GetFileSystemEntries(parentDir))
        {
            var entryName = Path.GetFileName(entry);

            // Exact match is fine — it's the same item.
            if (string.Equals(entryName, newName, StringComparison.Ordinal))
                continue;

            // Case-insensitive match but ordinal-different → conflict.
            if (string.Equals(entryName, newName, StringComparison.OrdinalIgnoreCase))
                return entryName;
        }

        return null;
    }
}
