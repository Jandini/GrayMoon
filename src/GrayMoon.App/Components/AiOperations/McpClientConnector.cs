using GrayMoon.App.Services.Mcp;

namespace GrayMoon.App.Components.AiOperations;

/// <summary>One AI client as the pages show it.</summary>
/// <param name="Ready">The client's own configuration names GrayMoon and its token is one GrayMoon accepts.</param>
/// <param name="Problem">Why it is not known or not possible; null when nothing failed.</param>
public sealed record McpClientConnection(McpClientInfo Client, bool Detected, bool Registered, bool Ready, McpGrantSummary? Grant, string? Problem)
{
    /// <summary>A new token was just made: programs that are open still have the old one, or none.</summary>
    public bool NewToken { get; init; }
}

/// <summary>
/// Connects an AI client to GrayMoon for the Windows user: a grant with its token in the client's variable, and GrayMoon in
/// the client's own configuration. <see cref="McpClientConnection.Ready"/> comes from what is on the computer, so a page
/// never says a client can use GrayMoon when it cannot see it. Creates grants, so it belongs to the UI like
/// <see cref="AiOperationsControls"/> (<c>HumanOnlyDecisionConventionTests</c>).
/// </summary>
public sealed class McpClientConnector(IMcpDesktop desktop, McpGrantStore grants)
{
    public async Task<IReadOnlyList<McpClientConnection>> GetAsync(CancellationToken cancellationToken = default) =>
        await ToConnectionsAsync(await desktop.ManageClientsAsync("get"), cancellationToken);

    /// <summary>Does what is missing: a token GrayMoon accepts, then the entry in the client. Nothing when both are there.</summary>
    public async Task<McpClientConnection> ConnectAsync(McpClientInfo client, CancellationToken cancellationToken = default)
    {
        var current = await GetOneAsync(client, await desktop.ManageClientsAsync("get"), cancellationToken);
        if (current.Ready || current.Problem is not null)
            return current;

        var newToken = !current.HasToken;
        if (newToken)
        {
            // A replaced token keeps what the client was allowed to do, and what it may ask for.
            var replaced = current.Connection.Grant;
            var preset = McpCapabilityPresets.Recommended;
            var (grant, token) = await grants.CreateAsync(
                client.Id, replaced?.Capabilities ?? preset.Capabilities, cancellationToken, replaced is null ? preset.MaxCapabilities : replaced.MaxCapabilities);
            if (await desktop.SetAsync(client.TokenVariable, token) is { } tokenError)
            {
                // The client can never read this token, so the grant is of no use.
                await grants.RevokeAsync(grant.GrantId, cancellationToken);
                return current.Connection with { Grant = null, Problem = tokenError };
            }
        }

        var reply = await desktop.ManageClientsAsync("register", client.Id);
        var after = (await GetOneAsync(client, reply, cancellationToken)).Connection;
        return after.Ready || after.Problem is not null
            ? after with { NewToken = newToken }
            : after with { Problem = reply.Error ?? $"GrayMoon was added to {client.DisplayName}, but the token could not be confirmed." };
    }

    /// <summary>Removes GrayMoon from the client's configuration. Returns why it failed, or null.</summary>
    public async Task<string?> RemoveAsync(McpClientInfo client) => (await desktop.ManageClientsAsync("remove", client.Id)).Error;

    private sealed record Current(McpClientConnection Connection, bool HasToken)
    {
        public bool Ready => Connection.Ready;
        public string? Problem => Connection.Problem;

        public static implicit operator McpClientConnection(Current current) => current.Connection;
    }

    private async Task<Current> GetOneAsync(McpClientInfo client, McpClientsReply reply, CancellationToken cancellationToken)
    {
        var grant = (await grants.ListActiveAsync(cancellationToken)).FirstOrDefault(g => g.ClientId == client.Id);
        if (reply.Clients?.FirstOrDefault(c => c.Id == client.Id) is not { } state)
            return new Current(new McpClientConnection(client, false, false, false, grant, reply.Error ?? "GrayMoon Desktop did not say."), false);

        var hasToken = grant is not null && state.TokenHash is { } hash && await grants.IsActiveTokenHashAsync(client.Id, hash, cancellationToken);
        return new Current(new McpClientConnection(client, state.Detected, state.Registered, state.Registered && hasToken, grant, state.Problem), hasToken);
    }

    private async Task<IReadOnlyList<McpClientConnection>> ToConnectionsAsync(McpClientsReply reply, CancellationToken cancellationToken)
    {
        var connections = new List<McpClientConnection>();
        foreach (var client in McpClients.All)
            connections.Add(await GetOneAsync(client, reply, cancellationToken));
        return connections;
    }
}
