namespace SyncSystem.Publish;

/// <summary>
/// Test-only helper that throws <see cref="PublishAbortedException"/> at a specified pipeline point.
/// The method always exists, but only throws in <c>TESTING_ENABLED</c> builds.
/// </summary>
public static class FailureInjection
{
    /// <summary>
    /// Throws <see cref="PublishAbortedException"/> when <paramref name="current"/> equals
    /// <paramref name="requested"/> and the build defines <c>TESTING_ENABLED</c>.
    /// </summary>
    /// <param name="current">The pipeline point that has just been reached.</param>
    /// <param name="requested">The point at which a failure should be injected, or <see langword="null"/> to skip.</param>
    public static void ThrowIfRequested(PublishFailurePoint current, PublishFailurePoint? requested)
    {
#if TESTING_ENABLED
        if (requested == current)
            throw new PublishAbortedException($"Deliberate failure at {current}");
#endif
    }
}
