namespace SyncSystem.Agent;

public interface IActivator
{
    Task ActivateAsync(string bundleId, string version, string versionDir, string junctionPath, CancellationToken ct);
}

public sealed class DirectorySwapActivator : IActivator
{
    private readonly JunctionWriter _junctionWriter;
    private readonly AgentDb _db;
    private readonly ILogger<DirectorySwapActivator> _log;

    public DirectorySwapActivator(JunctionWriter junctionWriter, AgentDb db, ILogger<DirectorySwapActivator> log)
    {
        _junctionWriter = junctionWriter;
        _db = db;
        _log = log;
    }

    public async Task ActivateAsync(string bundleId, string version, string versionDir, string junctionPath, CancellationToken ct)
    {
        _log.LogInformation("Activating {BundleId}@{Version}: {VersionDir} -> {JunctionPath}", bundleId, version, versionDir, junctionPath);

        if (!Directory.Exists(versionDir))
            throw new DirectoryNotFoundException($"Version directory not found: {versionDir}");

        await _junctionWriter.RepointAsync(junctionPath, versionDir, ct);

        await _db.UpsertActivationHistoryAsync(bundleId, version, junctionPath, ct);

        _log.LogInformation("Activated {BundleId}@{Version} at {JunctionPath}", bundleId, version, junctionPath);
    }
}
