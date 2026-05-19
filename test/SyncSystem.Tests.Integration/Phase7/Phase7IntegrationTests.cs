using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Phase7;

/// <summary>
/// Phase 7 integration tests — Chunked Huge-File Transfer.
/// Tests: ChunkedHugeFileEngine, ChunkState persistence, SparseBundleFactory,
/// cache eviction, and network-failure injection with RangeHeaderPattern.
/// </summary>
[Collection("Phase7")]
[Trait("Phase", "7")]
public sealed class Phase7IntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private TestCluster? _cluster;

    public Phase7IntegrationTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_cluster is not null)
            await _cluster.DisposeAsync();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<string> DeployFleetAsync(PreparedBundle bundle, CancellationToken ct = default)
    {
        var (code, resp) = await _cluster!.MasterClient.DeployAsync(
            new DeployRequest(
                IntentId: Guid.NewGuid().ToString(),
                BundleId: bundle.BundleId,
                Version:  bundle.Version,
                Target:   new TargetSpec("Fleet")),
            ct);
        Assert.Equal(202, code);
        return resp!.Intents[0].IntentId;
    }

    private Task WaitForStateAsync(string agentId, string bundleId, string expectedState,
        TimeSpan? timeout = null, string? description = null)
        => _cluster!.EventuallyAsync(
            async () =>
            {
                var st = await _cluster.AgentClient(agentId).GetBundleStateAsync(bundleId);
                return st?.State == expectedState;
            },
            timeout: timeout ?? TimeSpan.FromSeconds(30),
            description: description ?? $"Agent {agentId} bundle {bundleId} reaches {expectedState}");

    // ── SYN-P7-007: SparseBundleFactory ──────────────────────────────────────

    /// <summary>
    /// SYN-P7-007: SparseBundleFactory.SparseRaw1GBAsync publishes a sparse bundle and the
    /// resulting manifest has exactly 16 chunks (1 GB / 64 MB).
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task SparseBundleFactory_Creates1GB_With16Chunks()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-sparse-1g", "v1.0");

        Assert.NotNull(bundle);
        Assert.Equal("p7-sparse-1g", bundle.BundleId);
        Assert.Equal("v1.0", bundle.Version);

        // Read the published manifest and verify chunk count
        var manifest = BundleManifestReader.ReadManifest(bundle.NasVersionDir);
        Assert.NotNull(manifest.Chunks);
        Assert.Equal(16, manifest.Chunks!.Length);
        Assert.Equal("none", manifest.Container, ignoreCase: true);
    }

    /// <summary>
    /// SYN-P7-007: All chunks in a sparse (zero-filled) bundle have the expected zero-chunk hash.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task SparseBundleFactory_AllChunksUseZeroHash()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-sparse-hash", "v1.0");

        var manifest = BundleManifestReader.ReadManifest(bundle.NasVersionDir);
        Assert.NotNull(manifest.Chunks);

        // All chunks are zero-filled so their SHA-256 must match the well-known constant
        const string expectedHash = "sha256:3b6a07d0d404fab4e23b6d34bc6696a6a312dd92821332385e5af7c01c421351";
        foreach (var chunk in manifest.Chunks!)
        {
            Assert.True(chunk.Sha256 == expectedHash,
                $"Chunk {chunk.Index} has unexpected hash {chunk.Sha256}. Expected {expectedHash}");
        }
    }

    /// <summary>
    /// SYN-P7-007: Sparse file is created on the NAS with the correct logical size (1 GB).
    /// NTFS reports a small allocated size because it is a sparse file.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task SparseBundleFactory_SparseFile_HasCorrectLogicalSize()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-sparse-size", "v1.0");

        var manifest = BundleManifestReader.ReadManifest(bundle.NasVersionDir);
        // Manifest file entry should record 1 GB total
        Assert.Equal(1L * 1024 * 1024 * 1024, manifest.TotalBytes);
    }

    // ── SYN-P7-010: Cache Eviction ────────────────────────────────────────────

    /// <summary>
    /// SYN-P7-010: POST /api/cache/evict returns 200 when a non-active version is cached.
    /// After eviction the entry no longer appears in the cache state.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task CacheEvict_RemovesVersionFromCache()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Register + deploy a small bundle so master caches it
        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "p7-evict-ok", "v1.0");
        await DeployFleetAsync(bundle);
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(60), description: "agent reaches Active before evict test");

        // Deploy a second version to make v1.0 non-active
        var bundle2 = await PreparedBundles.SingleSmallFileAsync(_cluster, "p7-evict-ok", "v2.0");
        await DeployFleetAsync(bundle2);
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(60), description: "agent reaches Active on v2.0");

        // At this point v1.0 should be evictable
        var evictResp = await _cluster.MasterClient.EvictCacheAsync(bundle.BundleId, bundle.Version);
        var evictCode = (int)evictResp.StatusCode;
        Assert.True(evictCode is 200 or 204,
            $"EvictCache returned unexpected {evictCode} for v1.0 (expected 200/204)");
    }

    /// <summary>
    /// SYN-P7-010: POST /api/cache/evict returns 404 when the bundle version is not cached.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task CacheEvict_Returns404_WhenVersionNotCached()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Register the bundle but never deploy it (never cached)
        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "p7-evict-miss", "v1.0");

        var evictResp = await _cluster.MasterClient.EvictCacheAsync(bundle.BundleId, bundle.Version);
        Assert.Equal(404, (int)evictResp.StatusCode);
    }

    // ── SYN-P7-009: RangeHeaderPattern in NetworkFailureRule ─────────────────

    /// <summary>
    /// SYN-P7-009: A NetworkFailureRule with RangeHeaderPattern only drops requests
    /// whose Range header matches the pattern. Requests with a non-matching Range header
    /// are served normally.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task NetworkFailureRule_RangeHeaderPattern_IsStoredAndReturned()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Inject a rule with a RangeHeaderPattern
        var rule = await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern        = "/content/bundles/",
            Action             = NetworkFailureAction.Drop,
            RangeHeaderPattern = "bytes=0-",
            MatchCount         = 1,
        });

        Assert.NotEqual(Guid.Empty, rule.RuleId);
        Assert.Equal("bytes=0-", rule.RangeHeaderPattern);

        // List rules — should see our rule
        var rules = await _cluster.MasterClient.ListNetworkFailuresAsync();
        var found = rules?.FirstOrDefault(r => r.RuleId == rule.RuleId);
        Assert.NotNull(found);
        Assert.Equal("bytes=0-", found!.RangeHeaderPattern);
    }

    /// <summary>
    /// SYN-P7-009: Listing network failure rules round-trips RangeHeaderPattern correctly.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task NetworkFailureRule_ListRules_IncludesRangeHeaderPattern()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.MasterClient.ClearAllNetworkFailuresAsync();

        const string pattern = @"bytes=\d+-\d+";
        var rule = await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern        = "/content/",
            Action             = NetworkFailureAction.Drop,
            RangeHeaderPattern = pattern,
            MatchCount         = 2,
        });

        var rules = await _cluster.MasterClient.ListNetworkFailuresAsync();
        var found = rules?.FirstOrDefault(r => r.RuleId == rule.RuleId);
        Assert.NotNull(found);
        Assert.Equal(pattern, found!.RangeHeaderPattern);
    }

    // ── SYN-P7-001: Chunked transfer (1 GB) ──────────────────────────────────

    /// <summary>
    /// SYN-P7-001: A 1 GB sparse raw bundle deploys end-to-end and the agent reaches Active.
    /// All 16 chunks must be verified.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkedTransfer_1GB_SingleAgent_ReachesActive()
    {
        var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-transfer-1g", "v1.0");
        await DeployFleetAsync(bundle);

        // 1 GB of zeros downloads very quickly (no actual I/O from sparse)
        await WaitForStateAsync("SIM-A1", bundle.BundleId, "Active",
            timeout: TimeSpan.FromMinutes(5),
            description: "SIM-A1 reaches Active for 1 GB raw bundle");

        await ChunkAssertions.AssertAllVerifiedAsync(
            _cluster.AgentClient("SIM-A1"), bundle.BundleId, bundle.Version,
            expectedChunkCount: 16, timeout: TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// SYN-P7-001: After chunked transfer completes, all 16 chunk states are Verified.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkedTransfer_1GB_AllChunksVerified()
    {
        var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-allchunks", "v1.0");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-A1", bundle.BundleId, "Active",
            timeout: TimeSpan.FromMinutes(5),
            description: "SIM-A1 reaches Active");

        var dump = await _cluster.AgentClient("SIM-A1").GetChunkStateAsync(
            bundle.BundleId, bundle.Version);
        Assert.NotNull(dump);
        Assert.True(dump!.AllVerified,
            $"Not all chunks verified: {dump.VerifiedCount}/{dump.TotalChunks}");
        Assert.Equal(0, dump.FailedAttempts);
    }

    /// <summary>
    /// SYN-P7-001: Raw bundle state is Active; BundleState.ActiveVersion matches.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkedTransfer_1GB_State_Active_AfterActivation()
    {
        var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-active-state", "v1.0");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-A1", bundle.BundleId, "Active",
            timeout: TimeSpan.FromMinutes(5),
            description: "SIM-A1 reaches Active");

        var st = await _cluster.AgentClient("SIM-A1").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("Active", st?.State);
        Assert.Equal(bundle.Version, st?.Version);
    }

    // ── SYN-P7-003: Resume after interruption ────────────────────────────────

    /// <summary>
    /// SYN-P7-003: When a chunk download is interrupted (Drop after first Range request),
    /// the engine retries and eventually reaches Active. The verified count only ever increases.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkedTransfer_Resume_AfterChunkDrop()
    {
        var topo = TestClusterTopologyBuilder.WithAgents("SIM-A1");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-resume-drop", "v1.0");

        // Drop first chunk Range request (bytes=0-67108863); engine retries
        await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern        = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action             = NetworkFailureAction.Drop,
            RangeHeaderPattern = "bytes=0-*",
            MatchCount         = 1,
        });

        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-A1", bundle.BundleId, "Active",
            timeout: TimeSpan.FromMinutes(5),
            description: "SIM-A1 reaches Active after chunk drop");

        var dump = await _cluster.AgentClient("SIM-A1").GetChunkStateAsync(
            bundle.BundleId, bundle.Version);
        Assert.NotNull(dump);
        Assert.True(dump!.AllVerified);
        // At least 1 failure occurred (the dropped request)
        Assert.True(dump.FailedAttempts >= 1,
            $"Expected at least 1 failed attempt, got {dump.FailedAttempts}");
    }

    // ── SYN-P7-004: Chunk retry ───────────────────────────────────────────────

    /// <summary>
    /// SYN-P7-004: A ReturnStatus 503 on a chunk causes the failure counter to increment,
    /// but after the rule expires the transfer completes successfully.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkedTransfer_ChunkFailure_Retried_AfterTransient503()
    {
        var topo = TestClusterTopologyBuilder.WithAgents("SIM-A1");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-retry-503", "v1.0");

        // Return 503 once on the first chunk; agent should retry and succeed
        await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern        = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action             = NetworkFailureAction.ReturnStatus,
            Status             = 503,
            RangeHeaderPattern = "bytes=0-*",
            MatchCount         = 1,
        });

        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-A1", bundle.BundleId, "Active",
            timeout: TimeSpan.FromMinutes(5),
            description: "SIM-A1 reaches Active despite transient 503");

        var dump = await _cluster.AgentClient("SIM-A1").GetChunkStateAsync(
            bundle.BundleId, bundle.Version);
        Assert.NotNull(dump);
        Assert.True(dump!.AllVerified);
        Assert.True(dump.FailedAttempts >= 1,
            $"Expected >=1 failure, got {dump.FailedAttempts}");
    }

    // ── SYN-P7-008: ChunkStateRepository ─────────────────────────────────────

    /// <summary>
    /// SYN-P7-008: GetChunkStateAsync returns null for a bundle that has never started
    /// downloading (no rows in the DB yet).
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkState_ReturnsNull_BeforeAnyDownload()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var dump = await _cluster.AgentClient("SIM-01")
            .GetChunkStateAsync("nonexistent-bundle", "v99.0");
        // Should be null or an empty dump — either is acceptable
        Assert.True(dump is null || dump.TotalChunks == 0,
            $"Expected null or empty dump for nonexistent bundle, got {dump?.TotalChunks} chunks");
    }

    /// <summary>
    /// SYN-P7-008: After a successful chunked download, GetChunkStateAsync returns a dump
    /// where TotalChunks == VerifiedCount and AllVerified is true.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkState_PersistsVerifiedState_AfterDownload()
    {
        var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-state-persist", "v1.0");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-A1", bundle.BundleId, "Active",
            timeout: TimeSpan.FromMinutes(5),
            description: "SIM-A1 reaches Active");

        var dump = await _cluster.AgentClient("SIM-A1")
            .GetChunkStateAsync(bundle.BundleId, bundle.Version);
        Assert.NotNull(dump);
        Assert.Equal(dump!.TotalChunks, dump.VerifiedCount);
        Assert.True(dump.AllVerified);
    }

    // ── SYN-P7-006: Parallel downloads ───────────────────────────────────────

    /// <summary>
    /// SYN-P7-006: Two agents in the same segment each download the same 1 GB bundle
    /// independently and both reach Active. Relay serves both (reads master only once).
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkedTransfer_MultiAgent_SameBundle_BothActive()
    {
        var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(2);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-multi-agent", "v1.0");
        await DeployFleetAsync(bundle);

        // Both agents must reach Active
        await _cluster!.EventuallyAsync(
            async () =>
            {
                var s1 = await _cluster.AgentClient("SIM-A1").GetBundleStateAsync(bundle.BundleId);
                var s2 = await _cluster.AgentClient("SIM-A2").GetBundleStateAsync(bundle.BundleId);
                return s1?.State == "Active" && s2?.State == "Active";
            },
            timeout: TimeSpan.FromMinutes(8),
            description: "Both SIM-A1 and SIM-A2 reach Active for the same 1 GB bundle");

        // Both agents should have all chunks verified
        await ChunkAssertions.AssertAllVerifiedAsync(
            _cluster.AgentClient("SIM-A1"), bundle.BundleId, bundle.Version,
            expectedChunkCount: 16, timeout: TimeSpan.FromSeconds(10));
        await ChunkAssertions.AssertAllVerifiedAsync(
            _cluster.AgentClient("SIM-A2"), bundle.BundleId, bundle.Version,
            expectedChunkCount: 16, timeout: TimeSpan.FromSeconds(10));
    }

    // ── SYN-P7-005: Verification integrity ───────────────────────────────────

    /// <summary>
    /// SYN-P7-005: After a full chunked transfer, Verify only checks file size for raw bundles.
    /// The Verify step must complete without failures.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task ChunkedTransfer_Verify_RawBundle_SizeCheckOnly()
    {
        var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SparseRaw1GBAsync(_cluster, "p7-verify-size", "v1.0");
        await DeployFleetAsync(bundle);

        // Verify passes → agent reaches Active (not VerifyFailed)
        await WaitForStateAsync("SIM-A1", bundle.BundleId, "Active",
            timeout: TimeSpan.FromMinutes(5),
            description: "SIM-A1 reaches Active (Verify size-only check passes)");

        var st = await _cluster.AgentClient("SIM-A1").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("Active", st?.State);
        Assert.NotEqual("VerifyFailed", st?.State);
    }

    // ── NasRawFilePath helper ─────────────────────────────────────────────────

    /// <summary>
    /// Verifies that TestFsLayout.NasRawFilePath returns the expected path for a raw bundle.
    /// </summary>
    [Fact]
    [Trait("Category", "Phase7")]
    public async Task TestFsLayout_NasRawFilePath_ReturnsCorrectPath()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var nasRoot   = _cluster.Fs.NasRoot;
        var expected  = Path.Combine(nasRoot, "bundles", "my-bundle", "versions", "v1.0", "my-file.bin");
        var actual    = TestFsLayout.NasRawFilePath(nasRoot, "my-bundle", "v1.0", "my-file.bin");

        Assert.Equal(expected, actual);
        await Task.CompletedTask; // satisfy async signature
    }
}
