using GrayMoon.App.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The installation-level MCP switch, off by default. Read on every <c>/mcp</c> request, so it is kept in memory and
/// loaded once at startup; <see cref="SetEnabledAsync"/> writes the setting and the memory copy together.
/// </summary>
public sealed class McpAccessState(IServiceScopeFactory scopeFactory)
{
    public const string EnabledSettingKey = "Mcp.Enabled";

    private volatile bool _enabled;

    public bool Enabled => _enabled;

    /// <summary>Raised after the switch changed. Subscribers remove their handler on dispose.</summary>
    public event Action? Changed;

    public async Task LoadAsync()
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<AppSettingRepository>();
        _enabled = await settings.GetBoolAsync(EnabledSettingKey, defaultValue: false);
    }

    public async Task SetEnabledAsync(bool enabled)
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<AppSettingRepository>();
            await settings.SetBoolAsync(EnabledSettingKey, enabled);
        }

        _enabled = enabled;
        Changed?.Invoke();
    }

    /// <summary>Test seam: sets the memory copy only.</summary>
    internal void SetForTest(bool enabled) => _enabled = enabled;
}
