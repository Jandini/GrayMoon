using System.Net;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// A waiting call stays open because GrayMoon writes progress messages on the response of that same POST. Read raw, without
/// the SDK client: that one would also take a message that came on another stream, which keeps no call open.
/// </summary>
public sealed class McpProgressTests
{
    [Theory]
    [InlineData("2025-11-25")]
    [InlineData(McpRawCalls.Newest)]
    public async Task A_waiting_call_gets_progress_messages_on_its_own_response_before_the_answer(string protocol)
    {
        await using var server = await McpTestServer.StartAsync();
        var (grant, token) = await server.Grants.CreateAsync("claude", McpCapabilities.Default, maxCapabilities: McpCaller.Elevatable);
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("example");
        var store = server.Services.GetRequiredService<WorkAuthorizationStore>();
        var id = (await store.RequestAsync(grant.GrantId, workspaceId, new WorkspaceFeatureContextId(contextId), McpCaller.Elevatable, null, null)).Authorization.AuthorizationId;
        using var http = server.CreateHttpClient();
        var session = await McpRawCalls.InitializeAsync(server, http, token, protocol);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var response = await http.SendAsync(McpRawCalls.ToolCall(server, token, protocol, session, "gm_authorization",
            new { action = "get", authorizationId = id, waitMs = McpCallWait.MaxWaitMs }), HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}");
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));

        var first = await McpRawCalls.NextAsync(reader, deadline.Token);
        Assert.Equal("notifications/progress", first.GetProperty("method").GetString());
        Assert.Equal("token-1", first.GetProperty("params").GetProperty("progressToken").GetString());

        while (server.Clock.NextTimerDelay is null || server.Clock.NextTimerDelay > McpCallWait.ProgressInterval)
            await Task.Delay(5, deadline.Token);
        server.Clock.Advance(McpCallWait.ProgressInterval);
        var second = await McpRawCalls.NextAsync(reader, deadline.Token);
        Assert.Equal("notifications/progress", second.GetProperty("method").GetString());
        Assert.True(second.GetProperty("params").GetProperty("progress").GetDouble() > first.GetProperty("params").GetProperty("progress").GetDouble());

        Assert.True(await store.ApproveAsync(id, TimeSpan.FromHours(1)));
        var answer = await McpRawCalls.NextAsync(reader, deadline.Token);
        Assert.Contains("approved", answer.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }
}
