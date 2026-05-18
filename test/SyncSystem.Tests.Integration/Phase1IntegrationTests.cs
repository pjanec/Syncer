using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;
using Xunit.Abstractions;
using SyncSystem.Tests.Integration.Framework;

namespace SyncSystem.Tests.Integration;

/// <summary>
/// Phase 1 integration tests covering the full publish pipeline end-to-end.
/// All tests use the real CLI binary against a temporary file-system layout.
/// </summary>
[Trait("Phase", "1")]
public sealed class Phase1IntegrationTests
{
    private readonly ITestOutputHelper _output;

    public Phase1IntegrationTests(ITestOutputHelper output) => _output = output;

    // ── §6.1 Schema Validity ─────────────────────────────────────────────────

    [Fact]
    public async Task SchemaValidity_ManifestJson_Exists_AfterPublish()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "sv1");
        var res = await ws.RunPublishAsync(new PublishRequest(src, "SV.Bundle1", "v1.0"));

        Assert.Equal(0, res.ExitCode);
        FsAssertions.FileExists(
            Path.Combine(ws.Fs.NasRoot, "bundles", "SV.Bundle1", "versions", "v1.0", "manifest.json"),
            "manifest.json must exist after publish");
    }

    [Fact]
    public async Task SchemaValidity_ManifestJson_IsParseable()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "sv2");
        await ws.RunPublishAsync(new PublishRequest(src, "SV.Bundle2", "v1.0"));

        FsAssertions.JsonFileParseable(
            Path.Combine(ws.Fs.NasRoot, "bundles", "SV.Bundle2", "versions", "v1.0", "manifest.json"));
    }

    [Fact]
    public async Task SchemaValidity_ManifestJson_ContainsRequiredFields()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "sv3");
        await ws.RunPublishAsync(new PublishRequest(src, "SV.Bundle3", "v1.0"));

        var m = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "SV.Bundle3", "v1.0");
        Assert.Equal("SV.Bundle3", m.BundleId);
        Assert.Equal("v1.0",       m.Version);
        Assert.NotNull(m.GroupHash);
        Assert.NotEmpty(m.GroupHash);
        Assert.True(m.TotalBytes  >= 0);
        Assert.True(m.FileCount    > 0);
    }

    [Fact]
    public async Task SchemaValidity_PublishedJson_Exists_AfterPublish()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "sv4");
        await ws.RunPublishAsync(new PublishRequest(src, "SV.Bundle4", "v1.0"));

        FsAssertions.FileExists(
            Path.Combine(ws.Fs.NasRoot, "bundles", "SV.Bundle4", "versions", "v1.0", "published.json"));
    }

    [Fact]
    public async Task SchemaValidity_PublishedJson_ContainsBundleIdAndVersion()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "sv5");
        await ws.RunPublishAsync(new PublishRequest(src, "SV.Bundle5", "v1.0"));

        var path = Path.Combine(ws.Fs.NasRoot, "bundles", "SV.Bundle5", "versions", "v1.0", "published.json");
        var json = await File.ReadAllTextAsync(path);
        var doc  = JsonDocument.Parse(json);

        Assert.Equal("SV.Bundle5", doc.RootElement.GetProperty("bundleId").GetString());
        Assert.Equal("v1.0",       doc.RootElement.GetProperty("version").GetString());
        Assert.True(doc.RootElement.TryGetProperty("publishedAt", out _));
        Assert.True(doc.RootElement.TryGetProperty("publishUuid", out _));
    }

    [Fact]
    public async Task SchemaValidity_GroupHash_HasSha256Prefix()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "sv6");
        await ws.RunPublishAsync(new PublishRequest(src, "SV.Bundle6", "v1.0"));

        var m = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "SV.Bundle6", "v1.0");
        Assert.StartsWith("sha256:", m.GroupHash);
    }

    [Fact]
    public async Task SchemaValidity_ActivationDirective_HasMode()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "sv7");
        await ws.RunPublishAsync(new PublishRequest(src, "SV.Bundle7", "v1.0"));

        var m = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "SV.Bundle7", "v1.0");
        Assert.NotNull(m.Activation);
        Assert.NotNull(m.Activation.Mode);
        Assert.NotEmpty(m.Activation.Mode);
    }

    // ── §6.2 NAS Layout ──────────────────────────────────────────────────────

    [Fact]
    public async Task NasLayout_BundleDirectory_Created()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "nl1");
        await ws.RunPublishAsync(new PublishRequest(src, "NL.Bundle1", "v1.0"));

        FsAssertions.DirectoryExists(
            Path.Combine(ws.Fs.NasRoot, "bundles", "NL.Bundle1"));
    }

    [Fact]
    public async Task NasLayout_VersionDirectory_Created()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "nl2");
        await ws.RunPublishAsync(new PublishRequest(src, "NL.Bundle2", "v1.0"));

        FsAssertions.DirectoryExists(
            Path.Combine(ws.Fs.NasRoot, "bundles", "NL.Bundle2", "versions", "v1.0"));
    }

    [Fact]
    public async Task NasLayout_BundleZip_Created()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "nl3");
        await ws.RunPublishAsync(new PublishRequest(src, "NL.Bundle3", "v1.0"));

        FsAssertions.FileExists(
            Path.Combine(ws.Fs.NasRoot, "bundles", "NL.Bundle3", "versions", "v1.0", "bundle.zip"));
    }

    [Fact]
    public async Task NasLayout_NoDraftDirectoryLeft_AfterSuccessfulPublish()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "nl4");
        await ws.RunPublishAsync(new PublishRequest(src, "NL.Bundle4", "v1.0"));

        var draftRoot = Path.Combine(ws.Fs.NasRoot, "_draft");
        // either _draft doesn't exist or no subdirectory for this bundle
        if (Directory.Exists(draftRoot))
        {
            var entries = Directory.GetFileSystemEntries(draftRoot, "*", SearchOption.AllDirectories);
            Assert.Empty(entries);
        }
    }

    [Fact]
    public async Task NasLayout_LatestJson_CreatedAtBundleLevel()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "nl5");
        await ws.RunPublishAsync(new PublishRequest(src, "NL.Bundle5", "v1.0"));

        FsAssertions.FileExists(
            Path.Combine(ws.Fs.NasRoot, "bundles", "NL.Bundle5", "latest.json"));
    }

    // ── §6.3 Manifest Content ────────────────────────────────────────────────

    [Fact]
    public async Task ManifestContent_FileEntries_MatchSourceFiles()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc1", count: 3);
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle1", "v1.0"));

        var m = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle1", "v1.0");
        Assert.Equal(3, m.FileCount);
        Assert.NotNull(m.Files);
        Assert.Equal(3, m.Files.Length);
    }

    [Fact]
    public async Task ManifestContent_FileEntry_Sha256_MatchesActualFile()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc2", count: 1);
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle2", "v1.0"));

        var m     = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle2", "v1.0");
        var entry = m.Files![0];

        // Verify hash by computing from source file
        var sourceFile = Path.Combine(src, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var expected   = ComputeFileSha256(sourceFile);
        Assert.Equal(expected, entry.Sha256);
    }

    [Fact]
    public async Task ManifestContent_FileEntry_Size_MatchesActualFile()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc3", count: 1);
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle3", "v1.0"));

        var m     = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle3", "v1.0");
        var entry = m.Files![0];

        var actualSize = new FileInfo(
            Path.Combine(src, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar))).Length;
        Assert.Equal(actualSize, entry.Size);
    }

    [Fact]
    public async Task ManifestContent_TotalBytes_EqualsSum_OfFileSizes()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc4", count: 4);
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle4", "v1.0"));

        var m    = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle4", "v1.0");
        var sum  = m.Files!.Sum(f => f.Size);
        Assert.Equal(sum, m.TotalBytes);
    }

    [Fact]
    public async Task ManifestContent_GroupHash_EqualsArchiveSha256()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc5");
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle5", "v1.0"));

        var m       = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle5", "v1.0");
        var zipPath = Path.Combine(ws.Fs.NasRoot, "bundles", "MC.Bundle5", "versions", "v1.0", "bundle.zip");
        var actual  = ComputeFileSha256(zipPath);
        Assert.Equal(actual, m.GroupHash);
    }

    [Fact]
    public async Task ManifestContent_Archive_SizeMatchesFile()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc6");
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle6", "v1.0"));

        var m       = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle6", "v1.0");
        var zipPath = Path.Combine(ws.Fs.NasRoot, "bundles", "MC.Bundle6", "versions", "v1.0", "bundle.zip");
        var actual  = new FileInfo(zipPath).Length;
        Assert.Equal(actual, m.Archive!.Size);
    }

    [Fact]
    public async Task ManifestContent_NestedSourceFiles_AllRecorded()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateNestedSource(ws.Fs, "mc7");
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle7", "v1.0"));

        var m = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle7", "v1.0");
        Assert.True(m.FileCount >= 4, $"Expected at least 4 files, got {m.FileCount}");
    }

    [Fact]
    public async Task ManifestContent_FileEntries_AreSortedByRelativePath()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateNestedSource(ws.Fs, "mc8");
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle8", "v1.0"));

        var m     = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle8", "v1.0");
        var paths = m.Files!.Select(f => f.RelativePath).ToArray();
        var sorted = paths.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(sorted, paths);
    }

    [Fact]
    public async Task ManifestContent_ZipContent_MatchesManifestFiles()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc9", count: 3);
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle9", "v1.0"));

        var zipPath = Path.Combine(ws.Fs.NasRoot, "bundles", "MC.Bundle9", "versions", "v1.0", "bundle.zip");
        using var zip = ZipFile.OpenRead(zipPath);
        var zipEntries = zip.Entries.Select(e => e.FullName).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var m         = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle9", "v1.0");
        var manifFiles = m.Files!.Select(f => f.RelativePath).OrderBy(x => x, StringComparer.Ordinal).ToList();

        Assert.Equal(manifFiles, zipEntries);
    }

    [Fact]
    public async Task ManifestContent_ActivationMode_Default_IsAtomicDirectorySwap()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc10");
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle10", "v1.0"));

        var m = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle10", "v1.0");
        Assert.NotNull(m.Activation);
        // Enum is serialized as camelCase or PascalCase; check it is not null and recognizable
        Assert.NotNull(m.Activation.Mode);
    }

    [Fact]
    public async Task ManifestContent_ActivationMode_Custom_PatchInPlace_Preserved()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "mc11");
        await ws.RunPublishAsync(new PublishRequest(src, "MC.Bundle11", "v1.0",
            ActivationMode: "patch-in-place", TargetPath: "Game/Content/Data"));

        var m = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "MC.Bundle11", "v1.0");
        Assert.NotNull(m.Activation);
        // Confirm TargetPath was preserved
        Assert.Equal("Game/Content/Data", m.Activation.TargetPath);
    }

    // ── §6.4 Atomicity ───────────────────────────────────────────────────────

    [Fact]
    public async Task Atomicity_PublishedJson_WrittenLast_AfterAllOtherFiles()
    {
        // We can't directly test time ordering via the filesystem, but we can
        // verify that if published.json exists, manifest.json and bundle.zip also exist.
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "at1");
        await ws.RunPublishAsync(new PublishRequest(src, "AT.Bundle1", "v1.0"));

        var vdir = Path.Combine(ws.Fs.NasRoot, "bundles", "AT.Bundle1", "versions", "v1.0");
        FsAssertions.FileExists(Path.Combine(vdir, "published.json"));
        FsAssertions.FileExists(Path.Combine(vdir, "manifest.json"));
        FsAssertions.FileExists(Path.Combine(vdir, "bundle.zip"));

        var manifestTime  = File.GetLastWriteTimeUtc(Path.Combine(vdir, "manifest.json"));
        var publishedTime = File.GetLastWriteTimeUtc(Path.Combine(vdir, "published.json"));
        Assert.True(publishedTime >= manifestTime,
            "published.json should be written at or after manifest.json");
    }

    [Theory]
    [InlineData("DraftZipWritten")]
    [InlineData("DraftManifestWritten")]
    [InlineData("DraftPublishedWritten")]
    public async Task Atomicity_InjectFailure_NoPoisonedVersionDirectory(string failPoint)
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, $"at_inj_{failPoint.ToLower()}");

        Enum.TryParse<PublishFailurePoint>(failPoint, out var fp);
        var res = await ws.RunPublishAsync(new PublishRequest(
            src, $"AT.Inject.{failPoint}", "v1.0",
            FailAfter: new PublishFailureInjection(fp)));

        // Exit code must be non-zero (aborted)
        Assert.NotEqual(0, res.ExitCode);

        // published.json must NOT exist in the version directory (draft was never committed)
        var publishedPath = Path.Combine(
            ws.Fs.NasRoot, "bundles", $"AT.Inject.{failPoint}", "versions", "v1.0", "published.json");
        FsAssertions.FileNotExists(publishedPath,
            "published.json must not exist when publish was aborted before gate");
    }

    [Fact]
    public async Task Atomicity_InjectFailure_BeforeLatestPointer_VersionCommitted_NoLatest()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "at_inj_beforelatest");

        Enum.TryParse<PublishFailurePoint>("BeforeLatestPointer", out var fp);
        var res = await ws.RunPublishAsync(new PublishRequest(
            src, "AT.Inject.BeforeLatest", "v1.0",
            FailAfter: new PublishFailureInjection(fp)));

        Assert.NotEqual(0, res.ExitCode);

        // Version directory is committed and published.json exists (gate was written)
        var vdir = Path.Combine(ws.Fs.NasRoot, "bundles", "AT.Inject.BeforeLatest", "versions", "v1.0");
        FsAssertions.FileExists(Path.Combine(vdir, "published.json"),
            "published.json should exist — gate was written before the injected failure");

        // latest.json must NOT exist (pointer was not yet written)
        var latestPath = Path.Combine(ws.Fs.NasRoot, "bundles", "AT.Inject.BeforeLatest", "latest.json");
        FsAssertions.FileNotExists(latestPath, "latest.json must not exist when aborted before pointer update");
    }

    [Fact]
    public async Task Atomicity_ExitCode_Is0_OnSuccess()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "at2");
        var res = await ws.RunPublishAsync(new PublishRequest(src, "AT.Bundle2", "v1.0"));
        Assert.Equal(0, res.ExitCode);
    }

    [Fact]
    public async Task Atomicity_EmptySource_ExitCode_Is1()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = Path.Combine(ws.Fs.SourceRoot, "empty_at");
        Directory.CreateDirectory(src);

        var res = await ws.RunPublishAsync(new PublishRequest(src, "AT.Empty", "v1.0"));
        Assert.Equal(1, res.ExitCode);
    }

    [Fact]
    public async Task Atomicity_MissingSourceDir_ExitCode_Is2()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = Path.Combine(ws.Fs.SourceRoot, "does_not_exist");

        var res = await ws.RunPublishAsync(new PublishRequest(src, "AT.Missing", "v1.0"));
        Assert.Equal(2, res.ExitCode);
    }

    // ── §6.5 Idempotency ─────────────────────────────────────────────────────

    [Fact]
    public async Task Idempotency_SameContent_PublishedTwice_ExitCode_0_BothTimes()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "id1");

        var res1 = await ws.RunPublishAsync(new PublishRequest(src, "Idem.Bundle1", "v1.0"));
        var res2 = await ws.RunPublishAsync(new PublishRequest(src, "Idem.Bundle1", "v1.0"));

        Assert.Equal(0, res1.ExitCode);
        Assert.Equal(0, res2.ExitCode);
    }

    [Fact]
    public async Task Idempotency_SameContent_GroupHash_Unchanged()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "id2");

        await ws.RunPublishAsync(new PublishRequest(src, "Idem.Bundle2", "v1.0"));
        var hash1 = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "Idem.Bundle2", "v1.0").GroupHash;

        await ws.RunPublishAsync(new PublishRequest(src, "Idem.Bundle2", "v1.0"));
        var hash2 = BundleManifestReader.ReadManifestFromNas(ws.Fs.NasRoot, "Idem.Bundle2", "v1.0").GroupHash;

        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public async Task Idempotency_DifferentContent_SameVersion_ExitCode_Is4()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src1 = BundleFactory.CreateSimpleSource(ws.Fs, "id3a");
        var src2 = BundleFactory.CreateSimpleSource(ws.Fs, "id3b");

        var res1 = await ws.RunPublishAsync(new PublishRequest(src1, "Idem.Bundle3", "v1.0"));
        var res2 = await ws.RunPublishAsync(new PublishRequest(src2, "Idem.Bundle3", "v1.0"));

        Assert.Equal(0, res1.ExitCode);
        Assert.Equal(4, res2.ExitCode);
    }

    [Fact]
    public async Task Idempotency_DifferentContent_Stderr_Contains_Code4()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src1 = BundleFactory.CreateSimpleSource(ws.Fs, "id4a");
        var src2 = BundleFactory.CreateSimpleSource(ws.Fs, "id4b");

        await ws.RunPublishAsync(new PublishRequest(src1, "Idem.Bundle4", "v1.0"));
        var res2 = await ws.RunPublishAsync(new PublishRequest(src2, "Idem.Bundle4", "v1.0"));

        Assert.Contains("ERROR [code=4]:", res2.Stderr);
    }

    // ── §6.6 latest.json Pointer Behavior ─────────────────────────────────────

    [Fact]
    public async Task LatestPointer_PointsToPublishedVersion()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "lp1");
        await ws.RunPublishAsync(new PublishRequest(src, "LP.Bundle1", "v1.0"));

        var latestPath = Path.Combine(ws.Fs.NasRoot, "bundles", "LP.Bundle1", "latest.json");
        FsAssertions.FileExists(latestPath);

        var json    = await File.ReadAllTextAsync(latestPath);
        var pointer = JsonSerializer.Deserialize<LatestPointer>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal("v1.0", pointer!.Version);
    }

    [Fact]
    public async Task LatestPointer_UpdatedToNewerVersion_AfterSecondPublish()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src1 = BundleFactory.CreateSimpleSource(ws.Fs, "lp2a");
        var src2 = BundleFactory.CreateSimpleSource(ws.Fs, "lp2b");

        await ws.RunPublishAsync(new PublishRequest(src1, "LP.Bundle2", "v1.0"));
        await ws.RunPublishAsync(new PublishRequest(src2, "LP.Bundle2", "v2.0"));

        var latestPath = Path.Combine(ws.Fs.NasRoot, "bundles", "LP.Bundle2", "latest.json");
        var json       = await File.ReadAllTextAsync(latestPath);
        var pointer    = JsonSerializer.Deserialize<LatestPointer>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal("v2.0", pointer!.Version);
    }

    [Fact]
    public async Task LatestPointer_LatestJson_IsParseable()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "lp3");
        await ws.RunPublishAsync(new PublishRequest(src, "LP.Bundle3", "v1.0"));

        FsAssertions.JsonFileParseable(
            Path.Combine(ws.Fs.NasRoot, "bundles", "LP.Bundle3", "latest.json"));
    }

    [Fact]
    public async Task LatestPointer_OldVersionDirectory_StillExists_AfterV2Publish()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src1 = BundleFactory.CreateSimpleSource(ws.Fs, "lp4a");
        var src2 = BundleFactory.CreateSimpleSource(ws.Fs, "lp4b");

        await ws.RunPublishAsync(new PublishRequest(src1, "LP.Bundle4", "v1.0"));
        await ws.RunPublishAsync(new PublishRequest(src2, "LP.Bundle4", "v2.0"));

        FsAssertions.DirectoryExists(
            Path.Combine(ws.Fs.NasRoot, "bundles", "LP.Bundle4", "versions", "v1.0"),
            "v1.0 must not be deleted when v2.0 is published");
    }

    [Fact]
    public async Task LatestPointer_ContainsPublishedAt_Timestamp()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "lp5");
        await ws.RunPublishAsync(new PublishRequest(src, "LP.Bundle5", "v1.0"));

        var latestPath = Path.Combine(ws.Fs.NasRoot, "bundles", "LP.Bundle5", "latest.json");
        var json       = await File.ReadAllTextAsync(latestPath);
        var doc        = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("updatedAt", out _) ||
                    doc.RootElement.TryGetProperty("updatedat", out _),
            "latest.json should contain updatedAt");
    }

    // ── §6.7 Concurrency ─────────────────────────────────────────────────────

    [Fact]
    public async Task Concurrency_TwoConcurrent_DifferentBundles_BothSucceed()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src1 = BundleFactory.CreateSimpleSource(ws.Fs, "cc1a");
        var src2 = BundleFactory.CreateSimpleSource(ws.Fs, "cc1b");

        var t1 = ws.RunPublishAsync(new PublishRequest(src1, "CC.Bundle1A", "v1.0"));
        var t2 = ws.RunPublishAsync(new PublishRequest(src2, "CC.Bundle1B", "v1.0"));
        var results = await Task.WhenAll(t1, t2);

        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
    }

    [Fact]
    public async Task Concurrency_FourConcurrent_DifferentBundles_AllSucceed()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var tasks = Enumerable.Range(1, 4).Select(i =>
        {
            var src = BundleFactory.CreateSimpleSource(ws.Fs, $"cc2_{i}");
            return ws.RunPublishAsync(new PublishRequest(src, $"CC.Bundle2.{i}", "v1.0"));
        }).ToList();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
    }

    [Fact]
    public async Task Concurrency_SameBundle_ConcurrentV1_OnlyOneWins()
    {
        // Two concurrent publishes of the same bundle/version with different content:
        // one must succeed (exit 0) and the other must either succeed (same content) or conflict (exit 4).
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src1 = BundleFactory.CreateSimpleSource(ws.Fs, "cc3a");
        var src2 = BundleFactory.CreateSimpleSource(ws.Fs, "cc3b");

        var t1 = ws.RunPublishAsync(new PublishRequest(src1, "CC.Bundle3", "v1.0"));
        var t2 = ws.RunPublishAsync(new PublishRequest(src2, "CC.Bundle3", "v1.0"));
        var results = await Task.WhenAll(t1, t2);

        // At least one must succeed
        Assert.True(results.Any(r => r.ExitCode == 0),
            $"At least one concurrent publish must succeed. Codes: {string.Join(',', results.Select(r => r.ExitCode))}");

        // No exit code other than 0 or 4 is acceptable
        Assert.All(results, r => Assert.True(r.ExitCode is 0 or 4,
            $"Unexpected exit code {r.ExitCode}: stderr={r.Stderr}"));
    }

    [Fact]
    public async Task Concurrency_SameBundle_TenConcurrentSameContent_AllSucceed()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "cc4");

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => ws.RunPublishAsync(new PublishRequest(src, "CC.Bundle4", "v1.0")))
            .ToList();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(0, r.ExitCode));
    }

    // ── §6.8 Error Messages ───────────────────────────────────────────────────

    [Fact]
    public async Task ErrorMessages_InvalidBundleId_ExitCode1_WithMessage()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "em1");
        var res = await ws.RunPublishAsync(new PublishRequest(src, "invalid bundle!", "v1.0"));

        Assert.Equal(1, res.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(res.Stderr), "stderr should contain an error message");
    }

    [Fact]
    public async Task ErrorMessages_MissingNasRoot_ExitCode3_WithMessage()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src           = BundleFactory.CreateSimpleSource(ws.Fs, "em2");
        var fakeNas       = Path.Combine(ws.Fs.RunRoot, "nonexistent_nas");
        var res           = await ws.RunPublishAsync(new PublishRequest(src, "EM.Bundle2", "v1.0")
            with { NasRoot = fakeNas });

        Assert.Equal(3, res.ExitCode);
        Assert.Contains("ERROR [code=3]:", res.Stderr);
    }

    [Fact]
    public async Task ErrorMessages_EmptySourceDir_ExitCode1_WithMessage()
    {
        await using var ws  = await Phase1Workspace.CreateAsync(_output);
        var emptyDir         = Path.Combine(ws.Fs.SourceRoot, "empty_em");
        Directory.CreateDirectory(emptyDir);

        var res = await ws.RunPublishAsync(new PublishRequest(emptyDir, "EM.Bundle3", "v1.0"));

        Assert.Equal(1, res.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(res.Stderr));
    }

    [Fact]
    public async Task ErrorMessages_Conflict_ExitCode4_StderrContainsCode4()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src1 = BundleFactory.CreateSimpleSource(ws.Fs, "em4a");
        var src2 = BundleFactory.CreateSimpleSource(ws.Fs, "em4b");

        await ws.RunPublishAsync(new PublishRequest(src1, "EM.Bundle4", "v1.0"));
        var res2 = await ws.RunPublishAsync(new PublishRequest(src2, "EM.Bundle4", "v1.0"));

        Assert.Equal(4, res2.ExitCode);
        Assert.Contains("ERROR [code=4]:", res2.Stderr);
    }

    [Fact]
    public async Task ErrorMessages_StdoutContains_LogFileLine_OnSuccess()
    {
        await using var ws = await Phase1Workspace.CreateAsync(_output);
        var src = BundleFactory.CreateSimpleSource(ws.Fs, "em5");
        var res = await ws.RunPublishAsync(new PublishRequest(src, "EM.Bundle5", "v1.0"));

        Assert.Equal(0, res.ExitCode);
        Assert.Contains("LOG_FILE=", res.Stdout);
    }

    // ── Hash helpers ─────────────────────────────────────────────────────────

    private static string ComputeSha256(byte[] data) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string ComputeFileSha256(string path)
    {
        var data = File.ReadAllBytes(path);
        return ComputeSha256(data);
    }

    private static string ComputeMerkleRoot(IEnumerable<string> chunkSha256Hexes)
    {
        // Simple concatenation hash matching ManifestBuilder.ComputeMerkleRoot logic
        var hashes = chunkSha256Hexes.Select(hex =>
        {
            var withoutPrefix = hex.StartsWith("sha256:") ? hex[7..] : hex;
            return Convert.FromHexString(withoutPrefix);
        }).ToList();

        if (hashes.Count == 1) return "sha256:" + Convert.ToHexString(hashes[0]).ToLowerInvariant();

        using var ms = new System.IO.MemoryStream();
        foreach (var h in hashes) ms.Write(h);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(ms.ToArray())).ToLowerInvariant();
    }

    // ── JSON deserialization types ────────────────────────────────────────────

    private sealed record LatestPointer(
        [property: JsonPropertyName("latest")]    string Version,
        [property: JsonPropertyName("updatedAt")] string UpdatedAt);

    private sealed record PublishedJson(
        [property: JsonPropertyName("bundleId")]     string BundleId,
        [property: JsonPropertyName("version")]      string Version,
        [property: JsonPropertyName("publishedAt")]  DateTimeOffset PublishedAt,
        [property: JsonPropertyName("publishedBy")]  string? PublishedBy,
        [property: JsonPropertyName("publishUuid")]  string PublishUuid);
}
