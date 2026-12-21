using System.Text.Json;
using System.Text.Json.Serialization;
using GrayMoon.App.Repositories;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>
/// GrayMoon Desktop's report of the user-level skills on this computer: the reply of the bridge commands
/// <c>GetAgentIntegration</c> / <c>ManageAgentIntegration</c> and the argument of the hub method
/// <c>ReportAgentIntegration</c>. Duplicated in GrayMoon.Desktop (<c>AgentIntegrationStateMessage</c>) by design.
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
    public const string ReportMethod = "ReportAgentIntegration";
}

/// <summary>
/// Which user-level skill folders GrayMoon Desktop reports as installed and current on this computer: the
/// replacement a legacy Workspace copy needs before <see cref="WorkspaceAgentSkillsService.MigrateAsync"/> retires it.
/// Machine state, kept in the App database (<c>AgentIntegration.ReplacedTargets</c>), never in a Workspace or
/// <c>graymoon.json</c>. Only the target ids of <see cref="AgentSkillBundle.Projections"/> are kept, so a report
/// can never name anything else. <see cref="Changed"/> is raised when the set changes, which starts a migration pass.
/// </summary>
public sealed class AgentIntegrationStateStore(IServiceScopeFactory scopeFactory, ILogger<AgentIntegrationStateStore> logger)
{
    internal const string SettingKey = "AgentIntegration.ReplacedTargets";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlySet<string>? _replaced;

    /// <summary>Raised after the set of installed user-level folders changed; on the caller's thread.</summary>
    public event Action<IReadOnlySet<string>>? Changed;

    /// <summary>The ids of the user-level folders installed and current here (Desktop target ids).</summary>
    public async Task<IReadOnlySet<string>> GetReplacedTargetsAsync(CancellationToken cancellationToken = default)
    {
        if (_replaced is { } cached)
            return cached;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_replaced is null)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var stored = await scope.ServiceProvider.GetRequiredService<AppSettingRepository>().GetValueAsync(SettingKey);
                _replaced = Parse(stored);
            }

            return _replaced;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Takes Desktop's report. A report without a usable package changes nothing.</summary>
    public async Task ReportAsync(AgentIntegrationWireState? state, CancellationToken cancellationToken = default)
    {
        if (state is null || state.PackageVersion is null)
            return;
        var known = AgentSkillBundle.Projections.Select(p => p.ReplacedBy).ToHashSet(StringComparer.Ordinal);
        var replaced = state.Targets
            .Where(t => known.Contains(t.Id) && t.Status == AgentIntegrationStatus.Current)
            .Select(t => t.Id)
            .ToHashSet(StringComparer.Ordinal);

        IReadOnlySet<string> before;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_replaced is null)
            {
                await using var readScope = scopeFactory.CreateAsyncScope();
                _replaced = Parse(await readScope.ServiceProvider.GetRequiredService<AppSettingRepository>().GetValueAsync(SettingKey));
            }

            before = _replaced;
            if (before.SetEquals(replaced))
                return;
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AppSettingRepository>()
                .SetValueAsync(SettingKey, JsonSerializer.Serialize(replaced.Order(StringComparer.Ordinal)));
            _replaced = replaced;
        }
        finally
        {
            _gate.Release();
        }

        logger.LogInformation("User-level GrayMoon skills on this computer: {Targets}", replaced.Count == 0 ? "none" : string.Join(", ", replaced.Order(StringComparer.Ordinal)));
        Changed?.Invoke(replaced);
    }

    private static IReadOnlySet<string> Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var known = AgentSkillBundle.Projections.Select(p => p.ReplacedBy).ToHashSet(StringComparer.Ordinal);
            return (JsonSerializer.Deserialize<string[]>(stored) ?? []).Where(known.Contains).ToHashSet(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }
}
