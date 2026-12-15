using GrayMoon.App.Data;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Mcp;

/// <summary>What a directory is to GrayMoon: inside a context's folder (of a Workspace that is on or off), or not.</summary>
public enum McpPathMatchKind
{
    /// <summary>Inside the folder of a context whose Workspace is open to AI agents.</summary>
    Open,

    /// <summary>Inside the folder of a context whose Workspace is not open to AI agents. Nothing about it is named.</summary>
    Closed,

    /// <summary>Inside no context folder GrayMoon knows.</summary>
    None,

    /// <summary>Inside no folder that could be checked, and the folder of at least one context could not be resolved.</summary>
    Unknown,
}

/// <param name="WorkspaceId">Set for <see cref="McpPathMatchKind.Open"/> only.</param>
/// <param name="ContextId">Set for <see cref="McpPathMatchKind.Open"/> only.</param>
public sealed record McpPathMatch(McpPathMatchKind Kind, int? WorkspaceId = null, int? ContextId = null);

/// <summary>
/// Finds the Workspace and context an agent works in from its working directory: the context (the main checkouts or a
/// Feature) whose folder holds the directory, the deepest one when folders nest (a Feature's folder can sit under
/// another Workspace's root). Every Workspace is looked at, those not open to agents too, so a directory of a Workspace
/// that is off is answered as such and never mistaken for whichever Workspace is on; its name and ids are not given.
/// </summary>
public sealed class McpPathContexts(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceContextPathResolver paths,
    ILogger<McpPathContexts> logger)
{
    public async Task<McpPathMatch> FindAsync(string path, CancellationToken cancellationToken)
    {
        List<(int ContextId, int WorkspaceId, bool Open)> contexts;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            contexts = (await db.WorkspaceFeatureContexts.AsNoTracking()
                    .Select(c => new { c.WorkspaceFeatureContextId, c.WorkspaceId, c.Workspace!.McpEnabled })
                    .ToListAsync(cancellationToken))
                .Select(c => (c.WorkspaceFeatureContextId, c.WorkspaceId, c.McpEnabled))
                .ToList();
        }

        (int ContextId, int WorkspaceId, bool Open, int Depth)? best = null;
        var unresolved = 0;
        foreach (var (contextId, workspaceId, open) in contexts)
        {
            string root;
            try
            {
                root = await paths.GetContextRootAsync(new WorkspaceFeatureContextId(contextId), cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                // Counted, never skipped silently: without a match the answer is then Unknown, not None.
                unresolved++;
                logger.LogInformation(ex, "The folder of context {ContextId} could not be resolved for an MCP path lookup.", contextId);
                continue;
            }

            if (Contains(root, path) && (best is null || Depth(root) > best.Value.Depth))
                best = (contextId, workspaceId, open, Depth(root));
        }

        return best switch
        {
            { Open: true } b => new McpPathMatch(McpPathMatchKind.Open, b.WorkspaceId, b.ContextId),
            { } => new McpPathMatch(McpPathMatchKind.Closed),
            null => new McpPathMatch(unresolved > 0 ? McpPathMatchKind.Unknown : McpPathMatchKind.None),
        };
    }

    /// <summary>
    /// True when <paramref name="path"/> is <paramref name="root"/> or below it. Separators are equal, a trailing one is
    /// ignored, and a Windows path (a drive letter) compares without case.
    /// </summary>
    internal static bool Contains(string root, string path)
    {
        var r = Normalize(root);
        var p = Normalize(path);
        if (r.Length == 0 || p.Length == 0)
            return false;
        var comparison = IsWindows(r) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(p, r, comparison) || p.StartsWith(r + "/", comparison);
    }

    private static string Normalize(string path) => path.Trim().Replace('\\', '/').TrimEnd('/');

    private static bool IsWindows(string path) => path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]);

    private static int Depth(string root) => Normalize(root).Count(c => c == '/');
}
