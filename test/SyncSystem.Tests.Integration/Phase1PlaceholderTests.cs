using Xunit;
using Xunit.Abstractions;
using SyncSystem.Tests.Integration.Framework;

namespace SyncSystem.Tests.Integration;

public sealed class Phase1PlaceholderTests
{
    private readonly ITestOutputHelper _output;

    public Phase1PlaceholderTests(ITestOutputHelper output) => _output = output;

    [Fact]
    [Trait("Phase", "1")]
    public void Phase1_Infrastructure_BuildVerified() => Assert.True(true);

    [Fact]
    [Trait("Phase", "1")]
    public async Task Phase1Workspace_CreateAndDispose_Works()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        Assert.True(Directory.Exists(ws.Fs.NasRoot),    "NAS root should be created");
        Assert.True(Directory.Exists(ws.Fs.SourceRoot), "Source root should be created");
    }
}
