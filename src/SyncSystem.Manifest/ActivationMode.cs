namespace SyncSystem.Manifest;

/// <summary>Defines how an agent activates a bundle on a target node.</summary>
public enum ActivationMode
{
    /// <summary>Agent unpacks the zip and atomically swaps a directory symlink/junction.</summary>
    AtomicDirectorySwap,

    /// <summary>Agent writes the file directly to <c>targetPath</c>, replacing the current file.</summary>
    InPlace,

    /// <summary>Like <see cref="AtomicDirectorySwap"/> but the agent waits for a safe-window signal first.</summary>
    CooperativeHotSwap
}
