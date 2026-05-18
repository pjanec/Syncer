namespace SyncSystem.Publish;

/// <summary>
/// Points in the publish pipeline where a test-only deliberate failure can be injected.
/// Only has effect when the <c>TESTING_ENABLED</c> compile symbol is defined.
/// </summary>
public enum PublishFailurePoint
{
    /// <summary>After the ZIP archive has been written to the draft directory.</summary>
    DraftZipWritten,

    /// <summary>After <c>manifest.json</c> has been written to the draft directory.</summary>
    DraftManifestWritten,

    /// <summary>After the draft directory has been committed (moved to production).</summary>
    DraftPublishedWritten,

    /// <summary>After <c>published.json</c> (gate file) has been written; before <c>latest.json</c>.</summary>
    BeforeLatestPointer,

    /// <summary>After <c>latest.json</c> has been written.</summary>
    AfterLatestPointer,
}
