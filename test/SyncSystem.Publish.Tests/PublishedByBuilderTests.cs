using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class PublishedByBuilderTests : IDisposable
{
    private readonly string? _previousEnvValue;

    public PublishedByBuilderTests()
    {
        _previousEnvValue = Environment.GetEnvironmentVariable(PublishedByBuilder.EnvVarName);
    }

    public void Dispose()
    {
        // Restore env var to its state before the test.
        if (_previousEnvValue is null)
            Environment.SetEnvironmentVariable(PublishedByBuilder.EnvVarName, null);
        else
            Environment.SetEnvironmentVariable(PublishedByBuilder.EnvVarName, _previousEnvValue);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Build_ReturnsProcessNameAtHostname_WhenEnvVarNotSet()
    {
        Environment.SetEnvironmentVariable(PublishedByBuilder.EnvVarName, null);

        var result = PublishedByBuilder.Build();

        Assert.Contains("@", result, StringComparison.Ordinal);
        Assert.Contains(Environment.MachineName, result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Build_ReturnsEnvVarValue_WhenEnvVarIsSet()
    {
        const string overrideValue = "ci-agent@build-server";
        Environment.SetEnvironmentVariable(PublishedByBuilder.EnvVarName, overrideValue);

        var result = PublishedByBuilder.Build();

        Assert.Equal(overrideValue, result);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Build_IgnoresEnvVar_WhenEnvVarIsWhitespace()
    {
        Environment.SetEnvironmentVariable(PublishedByBuilder.EnvVarName, "   ");

        var result = PublishedByBuilder.Build();

        // Falls back to process@hostname format when env var is whitespace-only.
        Assert.Contains("@", result, StringComparison.Ordinal);
        Assert.NotEqual("   ", result);
    }
}
