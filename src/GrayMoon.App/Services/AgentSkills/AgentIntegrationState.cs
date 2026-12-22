using System.Text.Json.Serialization;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>
/// GrayMoon Desktop's report of the user-level skills on this computer: the reply of the bridge commands
/// <c>GetAgentIntegration</c> / <c>ManageAgentIntegration</c>. Duplicated in GrayMoon.Desktop (<c>AgentIntegrationStateMessage</c>) by design.
/// </summary>
public sealed class AgentIntegrationWireState
{
    [JsonPropertyName("packageVersion")] public string? PackageVersion { get; set; }
    [JsonPropertyName("mcpContract")] public int McpContract { get; set; }
    [JsonPropertyName("packageError")] public string? PackageError { get; set; }
    [JsonPropertyName("targets")] public List<AgentIntegrationWireTarget> Targets { get; set; } = [];
    [JsonPropertyName("checkedAt")] public DateTimeOffset CheckedAt { get; set; }
}

public sealed class AgentIntegrationWireTarget
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("folder")] public string Folder { get; set; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
    [JsonPropertyName("installedVersion")] public string? InstalledVersion { get; set; }
    [JsonPropertyName("restartRequired")] public bool RestartRequired { get; set; }
    [JsonPropertyName("notices")] public List<string> Notices { get; set; } = [];
    [JsonPropertyName("clients")] public List<AgentIntegrationWireClient> Clients { get; set; } = [];
}

public sealed class AgentIntegrationWireClient
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("detected")] public bool Detected { get; set; }
    [JsonPropertyName("supported")] public bool Supported { get; set; }
}

/// <summary>The status strings of a target (GrayMoon.Desktop <c>AgentTargetStatus</c>).</summary>
public static class AgentIntegrationStatus
{
    public const string NotInstalled = "NotInstalled";
    public const string Current = "Current";
    public const string UpdateAvailable = "UpdateAvailable";
    public const string Incompatible = "Incompatible";
    public const string Modified = "Modified";
    public const string Failed = "Failed";
}

/// <summary>The <c>/hubs/desktop</c> names of the agent integration (GrayMoon.Desktop <c>AgentIntegrationHub</c>).</summary>
public static class AgentIntegrationHub
{
    public const string ContractEvent = "AgentSkillsContract";
}
