using GrayMoon.App.Services.Mcp;

namespace GrayMoon.App.Tests.Agents;

/// <summary>Changes one half of a grant's access and keeps the other, for tests of what each half does.</summary>
internal static class McpGrantStoreTestExtensions
{
    public static async Task<McpAccessChange> SetCapabilitiesAsync(this McpGrantStore grants, int grantId, McpCapabilities capabilities) =>
        await grants.SetAccessAsync(grantId, capabilities, (await FindAsync(grants, grantId))?.MaxCapabilities);

    public static async Task<McpAccessChange> SetCeilingAsync(this McpGrantStore grants, int grantId, McpCapabilities? maxCapabilities) =>
        await grants.SetAccessAsync(grantId, (await FindAsync(grants, grantId))?.Capabilities ?? McpCapabilities.Read, maxCapabilities);

    private static async Task<McpGrantSummary?> FindAsync(McpGrantStore grants, int grantId) =>
        (await grants.ListActiveAsync()).FirstOrDefault(g => g.GrantId == grantId);
}
