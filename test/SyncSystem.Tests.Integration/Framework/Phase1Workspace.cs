using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Full workspace for one test run: file system layout + CLI runner.
/// Implements IAsyncDisposable - callers should use <c>await using</c>.
/// </summary>
public sealed class Phase1Workspace : IAsyncDisposable
{
    public TestFsLayout Fs { get; }
    private readonly ITestOutputHelper? _output;

    private Phase1Workspace(TestFsLayout fs, ITestOutputHelper? output)
    {
        Fs      = fs;
        _output = output;
    }

    public static async Task<Phase1Workspace> CreateAsync(ITestOutputHelper? output = null)
    {
        var root = TestFsLayout.GlobalTestRoot();
        var fs   = TestFsLayout.Create(root);
        fs.CreateAll();

        var ws = new Phase1Workspace(fs, output);
        output?.WriteLine($"[Phase1Workspace] RunRoot={fs.RunRoot}");
        await Task.CompletedTask;
        return ws;
    }

    public Task<PublishResult> RunPublishAsync(
        PublishRequest request,
        CancellationToken ct = default)
    {
        // Default NasRoot to the workspace NAS if not supplied
        var req = request with { NasRoot = request.NasRoot ?? Fs.NasRoot };
        _output?.WriteLine($"[PublishCli] {req.BundleId} {req.Version} -> {req.NasRoot}");
        return Framework.PublishCli.RunAsync(req, ct);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Fs.DeleteAsync();
        }
        catch (Exception ex)
        {
            _output?.WriteLine($"[Phase1Workspace] Cleanup failed: {ex.Message}");
        }
    }
}
