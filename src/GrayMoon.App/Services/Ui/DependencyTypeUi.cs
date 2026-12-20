using System.Text.RegularExpressions;
using GrayMoon.App.Models;

namespace GrayMoon.App.Services.Ui;

/// <summary>Texts and color classes of the Dependencies page.</summary>
public static partial class DependencyTypeUi
{
    /// <summary>Color class from <c>wwwroot/css/dependency-types.css</c>.</summary>
    public static string CssClass(ProjectType? type) => type switch
    {
        ProjectType.Service => "dep-type--service",
        ProjectType.Package => "dep-type--package",
        ProjectType.Library => "dep-type--library",
        ProjectType.Executable => "dep-type--executable",
        ProjectType.Test => "dep-type--test",
        _ => "dep-type--other"
    };

    /// <summary>"Package | Level 2".</summary>
    public static string Describe(RepositoryDependencyNode node)
    {
        var type = node.RepositoryType?.ToString() ?? "Repository";
        if (node.IsWorkspaceRepository)
            return $"{type} | Workspace repository";
        return node.DependencyLevel is { } level ? $"{type} | Level {level}" : $"{type} | No level";
    }

    public static string Tooltip(RepositoryDependencyNode node) => $"{node.RepositoryName} ({Describe(node)})";

    /// <summary>"Orders.Api -> Common.Http 2.4.0". A dependency that only tests hold is easy to remove, so tests are marked.</summary>
    public static string Describe(RepositoryDependencyCause cause)
    {
        switch (cause.Kind)
        {
            case RepositoryDependencyCauseKind.VersionFile:
                return $"Version file {cause.DependentName}";
            case RepositoryDependencyCauseKind.Custom:
                return "Custom dependency";
        }

        var text = $"{cause.DependentName} -> {cause.ReferencedName}";
        if (!string.IsNullOrWhiteSpace(cause.Version))
            text += $" {cause.Version}";
        return cause.IsTest ? $"{text} (test)" : text;
    }

    /// <summary>A name cut where a line may end: after a separator and between PascalCase words.</summary>
    public static string[] BreakableParts(string name) => BreakPoint().Split(name);

    [GeneratedRegex(@"(?<=[._\-/])(?=[^._\-/])|(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex BreakPoint();
}
