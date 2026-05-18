namespace SyncSystem.Publish;

/// <summary>
/// Verifies that two paths reside on the same volume.
/// <see cref="System.IO.Directory.Move"/> is only atomic when source and destination
/// are on the same volume; this checker enforces that prerequisite.
/// </summary>
public static class NasVolumeChecker
{
    /// <summary>
    /// Returns an error string if <paramref name="path1"/> and <paramref name="path2"/>
    /// do not share the same path root (drive letter or UNC share); otherwise <see langword="null"/>.
    /// </summary>
    /// <param name="path1">First path to compare.</param>
    /// <param name="path2">Second path to compare.</param>
    /// <returns>
    /// A non-null error message when the roots differ;
    /// <see langword="null"/> when both paths are on the same volume.
    /// </returns>
    public static string? CheckSameVolume(string path1, string path2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path1);
        ArgumentException.ThrowIfNullOrWhiteSpace(path2);

        var root1 = Path.GetPathRoot(path1) ?? string.Empty;
        var root2 = Path.GetPathRoot(path2) ?? string.Empty;

        if (!string.Equals(root1, root2, StringComparison.OrdinalIgnoreCase))
        {
            return $"Paths are on different volumes: '{root1}' vs '{root2}'. " +
                   "Directory.Move requires both paths to be on the same volume.";
        }

        return null;
    }
}
