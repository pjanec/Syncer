namespace SyncSystem.Publish;

/// <summary>
/// Manages the two-phase draft staging area used for atomic publish operations.
/// <list type="number">
///   <item>Caller builds the draft in a temporary directory.</item>
///   <item><see cref="CommitAsync"/> atomically renames the draft to its final location.</item>
///   <item><see cref="CleanupDraftAsync"/> deletes the draft on failure.</item>
/// </list>
/// </summary>
public static class DraftStager
{
    /// <summary>
    /// Creates the draft version directory (and all parents) if it does not already exist.
    /// </summary>
    /// <param name="draftVersionDir">Full path of the draft directory to create.</param>
    public static Task CreateDraftDirAsync(string draftVersionDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftVersionDir);
        Directory.CreateDirectory(draftVersionDir);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Atomically renames <paramref name="draftDir"/> to <paramref name="targetDir"/>.
    /// Uses <see cref="Directory.Move"/> which is atomic when both paths are on the same volume.
    /// </summary>
    /// <param name="draftDir">Source (draft) directory path.</param>
    /// <param name="targetDir">Destination (final) directory path. Must not already exist.</param>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="draftDir"/> and <paramref name="targetDir"/> are on different volumes.</exception>
    /// <exception cref="IOException">Thrown when <paramref name="targetDir"/> already exists.</exception>
    public static Task CommitAsync(string draftDir, string targetDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDir);

        var volumeError = NasVolumeChecker.CheckSameVolume(draftDir, targetDir);
        if (volumeError is not null)
            throw new InvalidOperationException(volumeError);

        // Directory.Move on the same volume is an atomic rename.
        Directory.Move(draftDir, targetDir);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Deletes <paramref name="draftDir"/> and its contents if it exists.
    /// Safe to call even when the directory was never created (no-op).
    /// </summary>
    /// <param name="draftDir">Path of the draft directory to remove.</param>
    public static Task CleanupDraftAsync(string draftDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftDir);

        if (Directory.Exists(draftDir))
            Directory.Delete(draftDir, recursive: true);

        return Task.CompletedTask;
    }
}
