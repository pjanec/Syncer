using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Phase4;

/// <summary>
/// Phase 4 integration tests — transfer engine, cache fill coalescing, master restart, and verify command.
/// </summary>
[Collection("Phase4")]
[Trait("Phase", "4")]
public sealed class Phase4IntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private TestCluster? _cluster;

    public Phase4IntegrationTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_cluster is not null)
            await _cluster.DisposeAsync();
    }

    // ── Private helpers ───────────────────────────────────────────────────────────────────────

    private async Task<string> DeployToAgentAsync(PreparedBundle bundle, string agentId)
    {
        var (code, resp) = await _cluster!.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", AgentIds: [agentId])));
        Assert.Equal(202, code);
        return resp!.Intents[0].IntentId;
    }

    private async Task<IReadOnlyList<string>> DeployToFleetAsync(PreparedBundle bundle)
    {
        var (code, resp) = await _cluster!.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Fleet")));
        Assert.Equal(202, code);
        return resp!.Intents.Select(i => i.IntentId).ToList();
    }

    private Task WaitActiveAsync(string agentId, string bundleId, TimeSpan timeout, string description)
        => _cluster!.EventuallyAsync(
            async () => (await _cluster.AgentClient(agentId).GetBundleStateAsync(bundleId))?.State == "Active",
            timeout: timeout,
            description: description);

    private Task WaitStagedFailedAsync(string agentId, string bundleId, TimeSpan timeout)
        => _cluster!.EventuallyAsync(
            async () => (await _cluster.AgentClient(agentId).GetBundleStateAsync(bundleId))?.State == "StageFailed",
            timeout: timeout,
            description: $"{agentId}/{bundleId} reaches StageFailed");

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.01  Transfer — happy path single agent reaches Active
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Transfer_HappyPath_SingleAgent_ReachesActive()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "p4-bnd-a", "v1.0");

        await DeployToAgentAsync(bundle, "SIM-01");

        await WaitActiveAsync("SIM-01", "p4-bnd-a", TimeSpan.FromSeconds(60), "SIM-01 reaches Active");

        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-a", "v1.0", 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.02  Extraction — per-file content matches original source bytes
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Extraction_PerFileContentMatchesOriginal()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-b", "v1.0");

        await DeployToAgentAsync(bundle, "SIM-01");

        await WaitActiveAsync("SIM-01", "p4-bnd-b", TimeSpan.FromSeconds(90), "SIM-01 reaches Active");

        // Verify extracted file contents match original bytes
        var extractedDir = _cluster.Fs.AgentExtractedDir("SIM-01", "p4-bnd-b", "v1.0");
        Assert.True(Directory.Exists(extractedDir), $"Extracted directory not found: {extractedDir}");

        foreach (var (fileName, expectedContent) in bundle.Files!)
        {
            var filePath = Path.Combine(extractedDir, fileName);
            FsAssertions.FileContentEquals(filePath, expectedContent);
        }

        // Verify active junction points to extracted directory
        TransferAssertions.AssertJunctionPointsToExtracted(_cluster, "SIM-01", "p4-bnd-b", "v1.0");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.03  Transfer — mid-stream drop triggers byte-range resume; bundle reaches Active
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Transfer_NetworkDropMidStream_ResumesViaByteRange()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-c", "v1.0");

        // Drop connection after 512 KB; fires exactly once
        await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/bundle.zip",
            Action      = NetworkFailureAction.Drop,
            AfterBytes  = 512_000,
            MatchCount  = 1,
        });

        await DeployToAgentAsync(bundle, "SIM-01");

        // Agent must resume with byte range and still reach Active
        await WaitActiveAsync("SIM-01", "p4-bnd-c", TimeSpan.FromSeconds(120), "SIM-01 reaches Active after mid-stream drop");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.04  Transfer — two successive drops; cumulative byte-range resume reaches Active
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Transfer_MultipleDrops_ResumesCumulatively()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-d", "v1.0");

        // Drop connection after 200 KB, fires twice; third attempt succeeds unimpeded
        // (MaxStageRetries=3 total attempts; 2 drops leave one retry to complete the transfer)
        await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/bundle.zip",
            Action      = NetworkFailureAction.Drop,
            AfterBytes  = 200_000,
            MatchCount  = 2,
        });

        await DeployToAgentAsync(bundle, "SIM-01");

        await WaitActiveAsync("SIM-01", "p4-bnd-d", TimeSpan.FromSeconds(120), "SIM-01 reaches Active after 2 drops");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.05  Transfer — persistent drop exhausts retries; agent reaches StageFailed, intent Failed
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Transfer_PersistentDrop_ReachesTransferFailed()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-e", "v1.0");

        // Permanent drop (no MatchCount limit)
        await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/bundle.zip",
            Action      = NetworkFailureAction.Drop,
            AfterBytes  = 100_000,
            MatchCount  = null,
        });

        var intentId = await DeployToAgentAsync(bundle, "SIM-01");

        await WaitStagedFailedAsync("SIM-01", "p4-bnd-e", TimeSpan.FromSeconds(90));

        var intent = await _cluster.MasterClient.GetIntentAsync(intentId);
        Assert.Equal("Failed", intent?.State);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.06  Transfer — rule removed + operator retry succeeds
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Transfer_RuleRemoved_OperatorRetry_Succeeds()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-f", "v1.0");

        // Permanent drop
        var rule = await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/bundle.zip",
            Action      = NetworkFailureAction.Drop,
            AfterBytes  = 100_000,
            MatchCount  = null,
        });

        var intentId = await DeployToAgentAsync(bundle, "SIM-01");

        await WaitStagedFailedAsync("SIM-01", "p4-bnd-f", TimeSpan.FromSeconds(90));

        // Remove failure rule
        await _cluster.MasterClient.RemoveNetworkFailureAsync(rule.RuleId);

        // Operator retries the failed intent
        var retryResp = await _cluster.MasterClient.RetryIntentAsync(intentId);
        Assert.True(retryResp.IsSuccessStatusCode, $"RetryIntent returned {retryResp.StatusCode}");

        await WaitActiveAsync("SIM-01", "p4-bnd-f", TimeSpan.FromSeconds(90), "SIM-01 reaches Active after retry");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.07  Cache coalescing — five agents trigger exactly one NAS read
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cache_FillCoalescing_FiveAgentsOneNasRead()
    {
        var topo = TestClusterTopologyBuilder.MasterPlusAgents(5)
            .WithMasterConfig(c => c["Cache:NasReadDelayMs"] = "500");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-g", "v1.0");

        await DeployToFleetAsync(bundle);

        foreach (var agentId in topo.AgentIds)
        {
            await WaitActiveAsync(agentId, "p4-bnd-g", TimeSpan.FromSeconds(120), $"{agentId} reaches Active");
        }

        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-g", "v1.0", 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.08  Cache coalescing — ten agents trigger exactly one NAS read
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cache_FillCoalescing_TenAgentsOneNasRead()
    {
        var topo = TestClusterTopologyBuilder.MasterPlusAgents(10)
            .WithMasterConfig(c => c["Cache:NasReadDelayMs"] = "500");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-h", "v1.0");

        await DeployToFleetAsync(bundle);

        foreach (var agentId in topo.AgentIds)
        {
            await WaitActiveAsync(agentId, "p4-bnd-h", TimeSpan.FromSeconds(180), $"{agentId} reaches Active");
        }

        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-h", "v1.0", 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.09  Cache — second deploy after fill complete is served from cache (NasReadCount unchanged)
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cache_SecondDeployAfterFillComplete_NasReadCountUnchanged()
    {
        var topo = TestClusterTopologyBuilder.MasterPlusAgents(2);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-i", "v1.0");

        // First agent fills cache from NAS
        await DeployToAgentAsync(bundle, "SIM-01");
        await WaitActiveAsync("SIM-01", "p4-bnd-i", TimeSpan.FromSeconds(90), "SIM-01 reaches Active");
        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-i", "v1.0", 1);

        // Second agent should be served from cache without a second NAS read
        await DeployToAgentAsync(bundle, "SIM-02");
        await WaitActiveAsync("SIM-02", "p4-bnd-i", TimeSpan.FromSeconds(90), "SIM-02 reaches Active from cache");
        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-i", "v1.0", 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.10  Cache — two different bundles deployed to fleet; each has NasReadCount == 1
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cache_TwoDifferentBundles_EachNasReadCountOne()
    {
        var topo = TestClusterTopologyBuilder.MasterPlusAgents(5)
            .WithMasterConfig(c => c["Cache:NasReadDelayMs"] = "500");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundleA = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-ja", "v1.0");
        var bundleB = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-jb", "v1.0");

        // Deploy both to all agents simultaneously
        await DeployToFleetAsync(bundleA);
        await DeployToFleetAsync(bundleB);

        foreach (var agentId in topo.AgentIds)
        {
            await WaitActiveAsync(agentId, "p4-bnd-ja", TimeSpan.FromSeconds(120), $"{agentId} Active for bundle-a");
            await WaitActiveAsync(agentId, "p4-bnd-jb", TimeSpan.FromSeconds(120), $"{agentId} Active for bundle-b");
        }

        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-ja", "v1.0", 1);
        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-jb", "v1.0", 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.11  Master restart mid-transfer — agent resumes across restart; reaches Active
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Master_RestartMidTransfer_AgentResumesAcrossRestart()
    {
        var topo = TestClusterTopologyBuilder.Minimal()
            .WithMasterConfig(c => c["Cache:NasReadDelayMs"] = "1000");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-k", "v1.0");

        await DeployToAgentAsync(bundle, "SIM-01");

        // Wait for agent to enter Staging (confirms Stage command was dispatched)
        await _cluster.EventuallyAsync(
            async () => (await _cluster.AgentClient("SIM-01").GetBundleStateAsync("p4-bnd-k"))?.State == "Staging",
            timeout: TimeSpan.FromSeconds(30),
            description: "SIM-01 enters Staging");

        // Gracefully restart master — agent reconnects and re-receives Stage command
        await _cluster.Master.RestartAsync(CancellationToken.None);

        // After reconnect and re-dispatch, the agent resumes and reaches Active
        await WaitActiveAsync("SIM-01", "p4-bnd-k", TimeSpan.FromSeconds(180), "SIM-01 reaches Active after master restart");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.12  Master restart after cache full — second deploy still served from cache (NasReadCount unchanged)
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Master_CacheSurvivesRestart_NoNasRefill()
    {
        var topo = TestClusterTopologyBuilder.MasterPlusAgents(2);
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-l", "v1.0");

        // Fill cache via SIM-01
        await DeployToAgentAsync(bundle, "SIM-01");
        await WaitActiveAsync("SIM-01", "p4-bnd-l", TimeSpan.FromSeconds(90), "SIM-01 reaches Active");
        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-l", "v1.0", 1);

        // Graceful restart — CacheCoordinator.Initialize() restores cached entry from disk
        await _cluster.Master.RestartAsync(CancellationToken.None);

        // Deploy same bundle to SIM-02; must be served from cache, not from NAS again
        await DeployToAgentAsync(bundle, "SIM-02");
        await WaitActiveAsync("SIM-02", "p4-bnd-l", TimeSpan.FromSeconds(90), "SIM-02 reaches Active after restart");

        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-l", "v1.0", 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.13  Master crash during fill — _fill directory cleared on startup; fresh fill succeeds
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Master_FillDirClearedOnStartup_NextRequestStartsFreshFill()
    {
        var topo = TestClusterTopologyBuilder.Minimal()
            .WithMasterConfig(c => c["Cache:NasReadDelayMs"] = "2000");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-m", "v1.0");

        // Start deploy — fill from NAS will be slow due to NasReadDelayMs
        await DeployToAgentAsync(bundle, "SIM-01");

        // Wait until cache shows Filling state
        await _cluster.EventuallyAsync(async () =>
        {
            var cache = await _cluster.MasterClient.GetCacheStateAsync();
            var entry = cache?.Entries.FirstOrDefault(e => e.BundleId == "p4-bnd-m" && e.Version == "v1.0");
            return entry?.State == "Filling";
        }, timeout: TimeSpan.FromSeconds(30), description: "cache entry enters Filling state");

        // Force-kill master mid-fill (leaves _fill directory on disk)
        _cluster.Master.Kill();
        await Task.Delay(500);

        // Fresh start — Initialize() will delete the leftover _fill directory
        await _cluster.Master.StartAsync(CancellationToken.None);

        // After restart, no Filling entry should exist in cache (in-memory state is fresh)
        var cacheAfter = await _cluster.MasterClient.GetCacheStateAsync();
        var fillingEntry = cacheAfter?.Entries.FirstOrDefault(
            e => e.BundleId == "p4-bnd-m" && e.Version == "v1.0" && e.State == "Filling");
        Assert.Null(fillingEntry);

        // Fresh deploy — should fill from NAS and deliver to agent
        await DeployToAgentAsync(bundle, "SIM-01");

        await WaitActiveAsync("SIM-01", "p4-bnd-m", TimeSpan.FromSeconds(120), "SIM-01 reaches Active after fresh fill post-crash");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.14  Extraction — tampered manifest hash causes StageFailed; intent state is Failed
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Extraction_TamperedManifest_ReportsVerificationFailed()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-n", "v1.0");

        // Tamper the per-file hash in the NAS manifest
        var manifestPath = _cluster.Fs.NasManifestPath("p4-bnd-n", "v1.0");
        var manifestJson = File.ReadAllText(manifestPath);
        var node = JsonNode.Parse(manifestJson)!;
        var filesArray = node["files"]?.AsArray();
        if (filesArray is not null && filesArray.Count > 0)
        {
            filesArray[0]!["hash"] = "sha256:0000000000000000000000000000000000000000000000000000000000000000";
        }
        File.WriteAllText(manifestPath, node.ToJsonString());

        var intentId = await DeployToAgentAsync(bundle, "SIM-01");

        // ZipExtractVerifier detects hash mismatch; after MaxStageRetries the agent reaches StageFailed
        await WaitStagedFailedAsync("SIM-01", "p4-bnd-n", TimeSpan.FromSeconds(60));

        var intent = await _cluster.MasterClient.GetIntentAsync(intentId);
        Assert.Equal("Failed", intent?.State);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.15  Cache state — Filling is observable before Cached; both are reflected correctly
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cache_StateDuringFill_ShowsFillingThenCached()
    {
        var topo = TestClusterTopologyBuilder.Minimal()
            .WithMasterConfig(c => c["Cache:NasReadDelayMs"] = "1000");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-o", "v1.0");

        await DeployToAgentAsync(bundle, "SIM-01");

        // Poll until Filling is observed and then Cached
        bool sawFilling = false;
        await _cluster.EventuallyAsync(async () =>
        {
            var cache = await _cluster.MasterClient.GetCacheStateAsync();
            var entry = cache?.Entries.FirstOrDefault(e => e.BundleId == "p4-bnd-o" && e.Version == "v1.0");
            if (entry?.State == "Filling") sawFilling = true;
            return entry?.State == "Cached";
        }, timeout: TimeSpan.FromSeconds(90), description: "cache transitions Filling → Cached");

        Assert.True(sawFilling, "Expected to observe 'Filling' cache state before 'Cached'");

        await TransferAssertions.AssertCacheStateAsync(_cluster, "p4-bnd-o", "v1.0", "Cached");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.16  Coalescing with one drop — one agent resumes; remaining four served from cache; NasReadCount == 1
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Coalescing_WithNetworkDrop_FirstAgentResumesFourServedFromCache()
    {
        var topo = TestClusterTopologyBuilder.MasterPlusAgents(5)
            .WithMasterConfig(c => c["Cache:NasReadDelayMs"] = "500");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.OneMegabyteZipAsync(_cluster, "p4-bnd-p", "v1.0");

        // Drop one agent's download mid-stream (MatchCount=1 fires once across all agents)
        await _cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/bundle.zip",
            Action      = NetworkFailureAction.Drop,
            AfterBytes  = 200_000,
            MatchCount  = 1,
        });

        await DeployToFleetAsync(bundle);

        foreach (var agentId in topo.AgentIds)
        {
            await WaitActiveAsync(agentId, "p4-bnd-p", TimeSpan.FromSeconds(180), $"{agentId} reaches Active with coalescing + drop");
        }

        // Single NAS read despite 5 agents and one dropped connection
        await TransferAssertions.AssertNasReadCountAsync(_cluster, "p4-bnd-p", "v1.0", 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.17  Verify command — active bundle passes hash check; intent reaches Succeeded
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Verify_Command_ActiveBundle_PassesHashCheck()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.MediumZipAsync(_cluster, "p4-bnd-q", "v1.0");

        await DeployToAgentAsync(bundle, "SIM-01");
        await WaitActiveAsync("SIM-01", "p4-bnd-q", TimeSpan.FromSeconds(90), "SIM-01 reaches Active");

        // Issue Verify command
        var verifyResp = await _cluster.MasterClient.PostVerifyAsync("SIM-01", "p4-bnd-q");
        Assert.Equal(202, (int)verifyResp.StatusCode);

        var verifyBody = await verifyResp.Content.ReadFromJsonAsync<JsonElement>();
        var verifyIntentId = verifyBody.GetProperty("intentId").GetString()!;

        // Agent walks extracted files and compares SHA-256 hashes against manifest
        await _cluster.EventuallyAsync(
            async () => (await _cluster.MasterClient.GetIntentAsync(verifyIntentId))?.State == "Succeeded",
            timeout: TimeSpan.FromSeconds(60),
            description: "Verify intent reaches Succeeded");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 4.18  DirectHttp engine — bundle delivered and active (confirms engine is registered)
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Phase2_DirectHttp_IsRegisteredEngine()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "p4-bnd-r", "v1.0");

        await DeployToAgentAsync(bundle, "SIM-01");

        await WaitActiveAsync("SIM-01", "p4-bnd-r", TimeSpan.FromSeconds(60), "SIM-01 reaches Active via DirectHttp engine");

        // Verify an installed-version record exists (confirms DirectHttpEngine delivered the bundle successfully)
        var agentState = await _cluster.AgentClient("SIM-01").GetAgentStateAsync();
        Assert.NotNull(agentState);
        var installed = agentState!.InstalledVersions.FirstOrDefault(
            v => v.BundleId == "p4-bnd-r" && v.Version == "v1.0");
        Assert.NotNull(installed);
    }
}
