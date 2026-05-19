namespace SyncSystem.Tests.Integration.Framework;

// ── Response DTOs for /api/safe-window endpoints ──────────────────────────────────────────────

public sealed class SafeWindowResponseDto
{
    public int LogicalNodeId { get; set; }
    public string BundleId   { get; set; } = "";
    public bool WindowOpen   { get; set; }
    public List<SafeWindowAgentResultDto> Results { get; set; } = [];
}

public sealed class SafeWindowAgentResultDto
{
    public string AgentId              { get; set; } = "";
    public bool AgentSwapEligible      { get; set; }
    public string? AgentSwapEligibleReason { get; set; }
    public bool SignalSent             { get; set; }
}

public sealed class SafeWindowPendingDto
{
    public int LogicalNodeId { get; set; }
    public string AgentId    { get; set; } = "";
    public List<PendingActivationDto> Pending { get; set; } = [];
}

public sealed class PendingActivationDto
{
    public string BundleId  { get; set; } = "";
    public string Version   { get; set; } = "";
    public string IntentId  { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SafeWindowStatusDto
{
    public List<WindowFlagDto> WindowFlags      { get; set; } = [];
    public List<AgentAwaitingDto> AgentsAwaiting { get; set; } = [];
}

public sealed class WindowFlagDto
{
    public int LogicalNodeId { get; set; }
    public string BundleId   { get; set; } = "";
    public bool Open         { get; set; }
}

public sealed class AgentAwaitingDto
{
    public string AgentId         { get; set; } = "";
    public List<string> BundleIds { get; set; } = [];
}
