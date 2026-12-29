using GrayMoon.Application.Features;

namespace GrayMoon.App.Components.Features;

/// <summary>Pure label / selectable mapping for the Feature selector (C3).</summary>
internal static class FeatureSelectorPresentation
{
    /// <param name="isStructurallyBusy">
    /// Whether an operation holds the Workspace of the Feature: it tells a creation of chosen repositories that runs from what a
    /// failed one left.
    /// </param>
    public static string? FriendlyLabel(string? lifecycleState, bool isRemoveIncomplete, bool isStructurallyBusy)
    {
        if (string.IsNullOrWhiteSpace(lifecycleState)
            || string.Equals(lifecycleState, "Ready", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(lifecycleState, "Creating", StringComparison.OrdinalIgnoreCase))
            return "Setting up...";

        if (string.Equals(lifecycleState, "CreatingScoped", StringComparison.OrdinalIgnoreCase))
            return isStructurallyBusy ? "Setting up..." : "Not created";

        if (string.Equals(lifecycleState, "Removing", StringComparison.OrdinalIgnoreCase))
            return "Removing...";

        if (string.Equals(lifecycleState, "NeedsRepair", StringComparison.OrdinalIgnoreCase))
            return isRemoveIncomplete ? "Removal incomplete" : "Needs attention";

        return lifecycleState;
    }

    public static string? FriendlyLabel(WorkspaceFeatureContextInfo option, bool isStructurallyBusy) =>
        option.IsSpecialWorkspace ? null : FriendlyLabel(option.LifecycleState, option.IsRemoveIncomplete, isStructurallyBusy);

    public static bool CanSelect(WorkspaceFeatureContextInfo option) =>
        option.IsSpecialWorkspace
        || string.Equals(option.LifecycleState, "Ready", StringComparison.OrdinalIgnoreCase)
        || string.Equals(option.LifecycleState, "NeedsRepair", StringComparison.OrdinalIgnoreCase);

    public static bool ShowRemoveAction(WorkspaceFeatureContextInfo option) =>
        !option.IsSpecialWorkspace
        // "Creating" is intentionally still removable (unlike "Removing", which already has its own
        // remove in flight): a Feature can get stuck at "Creating" forever if the create operation was
        // aborted or crashed before it reached NeedsRepair/Ready, and it is not selectable in that state
        // (see CanSelect) - Remove is the only way out of that state from the selector.
        && !string.Equals(option.LifecycleState, "Removing", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Edit... always has one divider above it. When Open in... is shown, a second divider sits above Open in...,
    /// so the two items are separated. When Open in... is absent that second divider is not drawn.
    /// </summary>
    public static FeatureSelectorTrailingDividers TrailingDividers(bool openInShown) =>
        new(BeforeOpenIn: openInShown, BeforeEdit: true);

    public static bool IsReadOnlyContext(WorkspaceFeatureContextInfo? option) =>
        option is not null
        && !option.IsSpecialWorkspace
        && string.Equals(option.LifecycleState, "NeedsRepair", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The context menu's trailing dividers. <see cref="BeforeEdit"/> is always set.</summary>
internal readonly record struct FeatureSelectorTrailingDividers(bool BeforeOpenIn, bool BeforeEdit)
{
    public int Count => (BeforeOpenIn ? 1 : 0) + (BeforeEdit ? 1 : 0);
}
