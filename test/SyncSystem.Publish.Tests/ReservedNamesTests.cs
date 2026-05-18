using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class ReservedNamesTests
{
    [Theory]
    [Trait("Phase", "1")]
    [InlineData("_draft")]
    [InlineData("_publishing")]
    [InlineData("_trash")]
    [InlineData("_session.json")]
    [InlineData("published.json")]
    [InlineData("manifest.json")]
    [InlineData("manifests")]
    [InlineData("versions")]
    [InlineData("latest.json")]
    [InlineData("recordings")]
    [InlineData("bundles")]
    public void Enforce_RejectsAllReservedNames(string name)
    {
        var error = ReservedNames.Enforce(name);
        Assert.NotNull(error);
        Assert.Contains(name, error, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Phase", "1")]
    [InlineData("TerrainTextures")]
    [InlineData("my-bundle")]
    [InlineData("v1.2.3")]
    [InlineData("production")]
    public void Enforce_AcceptsNonReservedNames(string name)
    {
        Assert.Null(ReservedNames.Enforce(name));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void All_ContainsExpectedCount()
    {
        // 11 reserved names per doc/phase1_design.md §3.5
        Assert.Equal(11, ReservedNames.All.Count);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Enforce_IsCaseSensitive_DraftUppercase_IsNotReserved()
    {
        // '_Draft' (uppercase D) should NOT be reserved — comparison is ordinal (case-sensitive).
        Assert.Null(ReservedNames.Enforce("_Draft"));
    }
}
