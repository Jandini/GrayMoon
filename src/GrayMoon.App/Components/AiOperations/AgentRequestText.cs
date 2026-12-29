using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Components.AiOperations;

/// <summary>The words the Agents page, the request tiles, the corner cards and the Windows notification share.</summary>
internal static class AgentRequestText
{
    public static string Title(OperationApproval approval) => IntentName(approval.Intent);

    /// <summary>Merge Workspace for the main checkouts' pull requests, Merge Feature for a Feature's.</summary>
    public static string Title(MergeAuthorization authorization, AiOperationsView view) =>
        authorization.OnlyRemovesFeature ? "Remove Feature"
            : view.ContextNames.TryGetValue(authorization.ContextId, out var name) && name == AiOperationsView.WorkspaceContextName ? "Merge Workspace"
            : "Merge Feature";

    public static string Title(WorkAuthorization asked) => AllowsPush(asked) ? "Commit and push in a Feature" : "Commit in a Feature";

    public static bool AllowsPush(WorkAuthorization asked) => (asked.Capabilities & McpCapabilities.RemotePush) != 0;

    /// <summary>The longest a name is in a corner card or a Windows notification, which holds 255 characters in all.</summary>
    private const int NameLimit = 60;

    /// <summary>
    /// A name as one line of at most <see cref="NameLimit"/> characters. An agent chooses a Feature's name, and a valid one may
    /// hold a Unicode line separator or a character that turns the reading direction, and be 100 characters long.
    /// </summary>
    public static string OneLine(string name)
    {
        var line = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            switch (char.GetUnicodeCategory(c))
            {
                case System.Globalization.UnicodeCategory.Format:
                    break;
                case System.Globalization.UnicodeCategory.Control:
                case System.Globalization.UnicodeCategory.LineSeparator:
                case System.Globalization.UnicodeCategory.ParagraphSeparator:
                    line.Append(' ');
                    break;
                default:
                    line.Append(c);
                    break;
            }
        }

        if (line.Length <= NameLimit)
            return line.ToString();
        line.Length = NameLimit - 3;
        if (char.IsHighSurrogate(line[^1]))
            line.Length--;
        return line.Append("...").ToString();
    }

    /// <summary>The Workspace and the Feature, each as <see cref="OneLine"/>.</summary>
    public static string PlaceLine(AiOperationsView view, int workspaceId, int? contextId)
    {
        var (workspace, context) = view.ScopeNames(workspaceId, contextId);
        return context is null ? OneLine(workspace) : $"{OneLine(workspace)} / {OneLine(context)}";
    }

    public static string ContextHref(OperationScope scope) =>
        scope.ContextId is { } contextId ? $"workspaces/{scope.WorkspaceId}/changes?context={contextId.Value}" : $"workspaces/{scope.WorkspaceId}";

    /// <summary>Time of day for today, else the date and time; the full value is in the title.</summary>
    public static string ShortTime(DateTime utc) => ShortLocal(Local(utc));

    public static string ShortTime(DateTimeOffset value) => ShortLocal(value.ToLocalTime().DateTime);

    public static string FullTime(DateTime utc) => Local(utc).ToString("F");

    public static string FullTime(DateTimeOffset value) => value.ToLocalTime().ToString("F");

    private static DateTime Local(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

    private static string ShortLocal(DateTime local) =>
        local.Date == DateTime.Now.Date ? local.ToString("t") : local.ToString("MMM d, t");

    public static string IntentName(string intent) => intent switch
    {
        "workspace.refresh" => "Refresh",
        "workspace.pull" => "Pull",
        "workspace.update" => "Update dependencies",
        "workspace.update-push" => "Update and Push",
        "workspace.prepare" => "Prepare Workspace",
        "workspace.push" => "Push",
        "repository.add" => "Add repositories",
        "changes.stage" => "Stage",
        "changes.unstage" => "Unstage",
        "changes.commit" => "Commit",
        "changes.commit-push" => "Commit and push",
        "workspace.restore" => "Restore",
        "workspace.return-to-default" => "Return to default",
        "pull-request.create" => "Create pull request",
        "pull-request.merge" => "Merge pull request",
        "feature.create" => "Create Feature",
        "feature.add-repositories" => "Add repositories to Feature",
        "feature.repair" => "Repair Feature",
        "feature.remove" => "Remove Feature",
        "merge.run" => "Merge pull requests in dependency order",
        _ => intent,
    };
}
