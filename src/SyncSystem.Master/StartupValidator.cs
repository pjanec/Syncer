namespace SyncSystem.Master;

public static class StartupValidator
{
    public static void ValidateConfiguration(IConfiguration config)
    {
        var nasRoot = config["Nas:Root"];
        if (string.IsNullOrWhiteSpace(nasRoot))
            throw new InvalidOperationException("Nas:Root must be configured and non-empty.");

        if (!Path.IsPathRooted(nasRoot))
            throw new InvalidOperationException($"Nas:Root must be an absolute path. Got: '{nasRoot}'");

        var snapshotPath = config["Snapshot:Path"];
        if (!string.IsNullOrWhiteSpace(snapshotPath) && !Path.IsPathRooted(snapshotPath))
            throw new InvalidOperationException($"Snapshot:Path must be an absolute path. Got: '{snapshotPath}'");

        var logsRoot = config["Paths:LogsRoot"];
        if (!string.IsNullOrWhiteSpace(logsRoot) && !Path.IsPathRooted(logsRoot))
            throw new InvalidOperationException($"Paths:LogsRoot must be an absolute path. Got: '{logsRoot}'");
    }
}
