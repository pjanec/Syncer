namespace SyncSystem.Manifest;

/// <summary>Describes how bundle data is packaged on the NAS.</summary>
public enum ContainerKind
{
    /// <summary>Bundle data is a single ZIP archive named <c>bundle.zip</c>.</summary>
    Zip,

    /// <summary>Bundle data is a single raw file; no ZIP container.</summary>
    None
}
