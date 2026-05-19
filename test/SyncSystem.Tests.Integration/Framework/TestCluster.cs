using System.Net.Http.Json;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>Main facade for a Phase 2 integration test cluster.</summary>
public sealed class TestCluster : IAsyncDisposable
{
    private static int _nextPort = 9000;

    public TestFsLayout          Fs           { get; }
    public MasterProcess         Master       { get; }
    public IReadOnlyList<AgentProcess> Agents { get; }
    /// <summary>Phase 5+: relay agent processes.</summary>
    public IReadOnlyList<AgentProcess> Relays { get; }
    /// <summary>Phase 5+: non-relay work agents (same as Agents when no relays).</summary>
    public IReadOnlyList<AgentProcess> WorkAgents => Agents;
    /// <summary>Phase 6+: FakeApp processes for cooperative safe-window tests.</summary>
    public IReadOnlyList<FakeAppProcess> FakeApps { get; }
    public TestMasterClient      MasterClient { get; }
    public string?               SiteConfigPath { get; private set; }
    public SiteConfigEditor?     SiteConfig { get; private set; }

    private readonly IReadOnlyDictionary<string, TestAgentClient> _agentClients;
    private readonly IReadOnlyDictionary<string, TestAgentClient> _relayClients;
    private readonly TestClusterTopology _topo;

    private TestCluster(TestFsLayout fs, MasterProcess master, IReadOnlyList<AgentProcess> agents,
                        IReadOnlyList<AgentProcess> relays, IReadOnlyList<FakeAppProcess> fakeApps,
                        TestClusterTopology topo)
    {
        Fs       = fs;
        Master   = master;
        Agents   = agents;
        Relays   = relays;
        FakeApps = fakeApps;
        _topo    = topo;

        MasterClient  = new TestMasterClient(master.BaseUrl);
        _agentClients = agents.ToDictionary(
            a => a.AgentId,
            a => new TestAgentClient(a.AgentId, a.TestApiBase));
        _relayClients = relays.ToDictionary(
            r => r.AgentId,
            r => new TestAgentClient(r.AgentId, r.TestApiBase));
    }

    /// <summary>Returns the FakeApp for the given logical node ID.</summary>
    public FakeAppHandle FakeApp(int logicalNodeId)
    {
        var app = FakeApps.FirstOrDefault(f => f.LogicalNodeId == logicalNodeId)
            ?? throw new InvalidOperationException($"No FakeApp for logicalNodeId={logicalNodeId}");
        // Find the agent hosting this logicalNodeId to determine DataRoot
        var agentId = AgentIdForLn(logicalNodeId);
        var dataRoot = agentId is not null ? Fs.AgentDataRoot(agentId) : "";
        return new FakeAppHandle(app.ApiBase, logicalNodeId, dataRoot);
    }

    /// <summary>Returns the AgentProcess hosting the given logicalNodeId.</summary>
    public AgentProcess AgentHostingLn(int logicalNodeId)
    {
        var agentId = AgentIdForLn(logicalNodeId)
            ?? throw new InvalidOperationException($"No agent found for logicalNodeId={logicalNodeId}");
        return Agents.First(a => a.AgentId == agentId);
    }

    private string? AgentIdForLn(int logicalNodeId)
    {
        // Look in topology's LogicalNodeAssignments (agentId → lnIds[])
        foreach (var (agentId, lnIds) in _topo.LogicalNodeAssignments)
        {
            if (lnIds.Contains(logicalNodeId)) return agentId;
        }
        // Fall back: single-agent case — if only one agent and no explicit assignments
        if (Agents.Count == 1) return Agents[0].AgentId;
        return null;
    }

    public TestAgentClient AgentClient(string agentId) =>
        _agentClients.TryGetValue(agentId, out var c) ? c : _relayClients[agentId];

    /// <summary>Returns the relay process for the given agentId.</summary>
    public AgentProcess Relay(string agentId) => Relays.First(r => r.AgentId == agentId);

    public Task EventuallyAsync(
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        string? description = null,
        CancellationToken ct = default)
        => EventualAssertions.EventuallyAsync(
            condition,
            timeout ?? TimeSpan.FromSeconds(30),
            description: description,
            onTimeoutCapture: async () => await MasterClient.GetDiagnosticBundleAsync(),
            ct: ct);

    public static async Task<TestCluster> StartAsync(
        TestClusterTopology topo,
        ITestOutputHelper output,
        CancellationToken ct = default)
    {
        var fs    = TestFsLayout.Create(TestFsLayout.GlobalTestRoot());
        fs.CreateAll();

        var masterPort = AllocatePort();
        var masterBaseUrl = $"http://127.0.0.1:{masterPort}";

        // Phase 5: allocate ports for relay agents upfront (needed for SiteConfigBuilder)
        var relayPorts = new Dictionary<string, int>();
        foreach (var rd in topo.RelayDefs)
            relayPorts[rd.AgentId] = AllocatePort();

        // Phase 3: write site-config.json if topology has segments or logical nodes
        string? siteConfigPath = null;
        if (topo.Segments.Length > 0 || topo.LogicalNodeAssignments.Count > 0 || topo.AgentIds.Length > 0)
        {
            siteConfigPath = Path.Combine(fs.RunRoot, "site-config.json");
            await SiteConfigBuilder.WriteToFileAsync(topo, siteConfigPath, fs.NasRoot, masterBaseUrl, relayPorts);
        }

        var master = MasterProcess.Create(fs, masterPort, topo, output, siteConfigPath);

        // Phase 5: create relay processes
        var relays = new List<AgentProcess>();
        foreach (var rd in topo.RelayDefs)
        {
            topo.RelayConfigOverrides.TryGetValue(rd.AgentId, out var relayExtra);
            relays.Add(AgentProcess.CreateRelay(rd.AgentId, fs, masterBaseUrl, relayPorts[rd.AgentId], output, relayExtra));
        }

        var agents = new List<AgentProcess>();
        var agentPorts = new Dictionary<string, int>();
        foreach (var agentId in topo.AgentIds)
        {
            var port = AllocatePort();
            agentPorts[agentId] = port;
            agents.Add(AgentProcess.Create(agentId, fs, masterBaseUrl, port, output, topo.AgentConfigOverrides));
        }

        var fakeApps = new List<FakeAppProcess>();
        foreach (var fad in topo.FakeAppDefs)
        {
            var port = AllocatePort();
            fakeApps.Add(FakeAppProcess.Create(fad.LogicalNodeId, masterBaseUrl, port, fs, output));
        }

        try
        {
            await master.StartAsync(ct);

            // Start relays before work-agents so relay cache is primed
            foreach (var relay in relays)
                await relay.StartAsync(ct);

            // Phase 5+: wait for relay agents to be Online in master BEFORE starting work agents
            // This ensures work agents receive DataSource.Kind="Relay" on their initial slice push
            using var relayWaitHttp = new System.Net.Http.HttpClient();
            foreach (var rd in topo.RelayDefs)
            {
                var deadline = DateTime.UtcNow + topo.StartupTimeout;
                bool relayOnline = false;
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var r = await relayWaitHttp.GetAsync($"{master.BaseUrl}/api/status", ct);
                        if (r.IsSuccessStatusCode)
                        {
                            var snap = await r.Content.ReadFromJsonAsync<SyncSystem.Contracts.FleetSnapshot>(ct);
                            var found = snap?.Agents.FirstOrDefault(a => a.AgentId == rd.AgentId);
                            if (found?.Presence == "Online") { relayOnline = true; break; }
                        }
                    }
                    catch { /* not ready */ }
                    await Task.Delay(200, ct);
                }
                if (!relayOnline)
                    throw new InvalidOperationException($"Relay {rd.AgentId} did not appear Online within timeout");
            }

            // Now start work agents (relay is known-Online so initial slice push will use relay URL)
            foreach (var agent in agents)
                await agent.StartAsync(ct);

            // Wait for all agents to appear Online in master status
            using var http = new System.Net.Http.HttpClient();
            foreach (var agentId in topo.AgentIds)
            {
                var deadline = DateTime.UtcNow + topo.StartupTimeout;
                bool agentOnline = false;
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var r = await http.GetAsync($"{master.BaseUrl}/api/status", ct);
                        if (r.IsSuccessStatusCode)
                        {
                            var snap = await r.Content.ReadFromJsonAsync<SyncSystem.Contracts.FleetSnapshot>(ct);
                            var found = snap?.Agents.FirstOrDefault(a => a.AgentId == agentId);
                            if (found?.Presence == "Online") { agentOnline = true; break; }
                        }
                    }
                    catch { /* not ready */ }
                    await Task.Delay(200, ct);
                }
                if (!agentOnline)
                    throw new InvalidOperationException($"Agent {agentId} did not appear Online within timeout");
            }

            var cluster = new TestCluster(fs, master, agents, relays, fakeApps, topo);
            cluster.SiteConfigPath = siteConfigPath;
            cluster.SiteConfig     = siteConfigPath is not null
                ? new SiteConfigEditor(siteConfigPath, cluster.MasterClient)
                : null;

            // Phase 3: apply initial group memberships
            foreach (var (agentId, groupId) in topo.InitialGroupMemberships)
            {
                await cluster.MasterClient.SetMembershipAsync(agentId, groupId, ct);
            }

            // Phase 6: start FakeApps after agents are online
            foreach (var fakeApp in fakeApps)
                await fakeApp.StartAsync(ct);

            return cluster;
        }
        catch
        {
            // Cleanup any partially-started processes so their ports are freed for subsequent tests
            foreach (var r in relays)
                try { await r.DisposeAsync(); } catch { }
            foreach (var a in agents)
                try { await a.DisposeAsync(); } catch { }
            foreach (var f in fakeApps)
                try { await f.DisposeAsync(); } catch { }
            try { await master.DisposeAsync(); } catch { }
            try { await fs.DeleteAsync(); } catch { }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Best-effort: clear any network failure rules left by the test
        try { await MasterClient.ClearAllNetworkFailuresAsync(); } catch { /* best-effort */ }

        foreach (var fakeApp in FakeApps)
        {
            try { await fakeApp.DisposeAsync(); } catch { /* best-effort */ }
        }
        foreach (var relay in Relays)
        {
            try { await relay.DisposeAsync(); } catch { /* best-effort */ }
        }
        foreach (var agent in Agents)
        {
            try { await agent.DisposeAsync(); } catch { /* best-effort */ }
        }
        try { await Master.DisposeAsync(); } catch { /* best-effort */ }

        foreach (var client in _agentClients.Values)
        {
            try { client.Dispose(); } catch { /* best-effort */ }
        }
        foreach (var client in _relayClients.Values)
        {
            try { client.Dispose(); } catch { /* best-effort */ }
        }
        try { MasterClient.Dispose(); } catch { /* best-effort */ }

        if (!_topo.PreserveArtifacts)
        {
            try { await Fs.DeleteAsync(); } catch { /* best-effort */ }
        }
    }

    private static int AllocatePort() => System.Threading.Interlocked.Add(ref _nextPort, 1);

    // ── Phase 10: time control helpers ──────────────────────────────────────

    /// <summary>Sets time on master (and all agents if propagate=true).</summary>
    public async Task SetTimeAsync(DateTimeOffset time, TimeDriftMode drift = TimeDriftMode.Frozen, bool propagate = true, CancellationToken ct = default)
    {
        var driftStr = drift == TimeDriftMode.Advancing ? "Advancing" : "Frozen";
        await MasterClient.SetTimeAsync(time, driftStr, ct);
        if (propagate)
        {
            foreach (var ac in _agentClients.Values)
                await ac.SetTimeAsync(time, driftStr, ct);
        }
    }

    public Task<DateTimeOffset?> GetMasterTimeAsync(CancellationToken ct = default)
        => MasterClient.GetTimeAsync(ct);

    public async Task AdvanceTimeAsync(TimeSpan delta, CancellationToken ct = default)
    {
        var now = await MasterClient.GetTimeAsync(ct) ?? DateTimeOffset.UtcNow;
        await SetTimeAsync(now + delta, TimeDriftMode.Frozen, propagate: true, ct);
    }
}
