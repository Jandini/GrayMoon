using System.Globalization;
using System.Net;
using System.Security.Claims;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The gate in front of the MCP endpoint. For every request to <see cref="McpHosting.Path"/>, in this order:
/// MCP switched off answers 404 (the endpoint does not exist); a peer that is not loopback answers 403; a source
/// over the failed-attempt limit answers 429; a missing, unknown or revoked bearer token answers 401 with a bare
/// <c>WWW-Authenticate: Bearer</c> and no OAuth metadata. A request that passes carries the grant as its
/// <see cref="HttpContext.User"/>, which the SDK hands to every tool call of that request. The grant is resolved
/// from the database on every request, so a revoked token stops working at once, also inside a session.
/// <c>Origin</c> is checked earlier, by <see cref="Security.RequestSecurityMiddleware"/>.
/// </summary>
public sealed class McpAccessMiddleware(
    RequestDelegate next,
    McpAccessState accessState,
    McpGrantStore grantStore,
    McpFailedAttemptLimiter limiter,
    ILogger<McpAccessMiddleware> logger)
{
    public const string AuthenticationType = "GrayMoonMcpGrant";
    public const string GrantIdClaim = "graymoon:mcp-grant";
    public const string ClientIdClaim = "graymoon:mcp-client";
    public const string CapabilitiesClaim = "graymoon:mcp-capabilities";

    /// <summary>Present only when a person allowed the client more for one Feature at a time.</summary>
    public const string MaxCapabilitiesClaim = "graymoon:mcp-max-capabilities";

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(McpHosting.Path))
        {
            await next(context);
            return;
        }

        if (!accessState.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var remote = context.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (McpHosting.IsBelowProtocolFloor(context.Request.Headers["MCP-Protocol-Version"]))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var source = remote.ToString();
        if (limiter.RetryAfter(source) is { } wait)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return;
        }

        var token = McpToken.FromAuthorizationHeader(context.Request.Headers.Authorization.ToString());
        var caller = token is null ? null : await grantStore.AuthenticateAsync(token, context.RequestAborted);
        if (caller is null)
        {
            limiter.RecordFailure(source);
            logger.LogWarning("Refused an MCP request without a valid grant token ({Reason}).", token is null ? "no bearer token" : "unknown or revoked token");
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }

        context.User = ToPrincipal(caller);
        await next(context);
    }

    public static ClaimsPrincipal ToPrincipal(McpCaller caller) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "mcp-grant-" + caller.GrantId.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Name, caller.ClientId),
            new Claim(GrantIdClaim, caller.GrantId.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClientIdClaim, caller.ClientId),
            new Claim(CapabilitiesClaim, ((int)caller.Capabilities).ToString(CultureInfo.InvariantCulture)),
            .. caller.MaxCapabilities is { } max ? [new Claim(MaxCapabilitiesClaim, ((int)max).ToString(CultureInfo.InvariantCulture))] : Array.Empty<Claim>(),
        ], AuthenticationType));

    /// <summary>The caller a principal made by <see cref="ToPrincipal"/> carries, or null for any other principal.</summary>
    public static McpCaller? FromPrincipal(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not ClaimsIdentity { AuthenticationType: AuthenticationType } identity)
            return null;
        if (!int.TryParse(identity.FindFirst(GrantIdClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var grantId) ||
            !int.TryParse(identity.FindFirst(CapabilitiesClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var capabilities) ||
            identity.FindFirst(ClientIdClaim)?.Value is not { Length: > 0 } clientId)
            return null;
        // An unreadable ceiling adds nothing.
        var max = int.TryParse(identity.FindFirst(MaxCapabilitiesClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? (McpCapabilities?)value
            : null;
        return new McpCaller(grantId, clientId, (McpCapabilities)capabilities, max);
    }
}
