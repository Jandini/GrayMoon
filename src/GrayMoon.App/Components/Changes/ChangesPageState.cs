using GrayMoon.App.Services.BranchActivity;

namespace GrayMoon.App.Components.Changes;

/// <summary>
/// What the Changes page shows of the selected context: where the timeline is, which side panel and header there are, and the map or a file on the right.
/// Immutable: every method returns the state after the event, and the page keeps the last one on its dispatcher.
/// </summary>
/// <remarks>
/// The stop says what the panel lists. The person says what is on the right and how the page is divided, and none of these choices changes another one.
/// Only another context closes the file.
/// </remarks>
public sealed record ChangesPageState
{
    private static readonly ChangesStop TowardNow = new(IsNow: true, IsArrived: false, IsPlaying: false, Moment: null);

    private ChangesPageState()
    {
    }

    /// <summary>For a new page. One that is there changes with the methods below and keeps the last state.</summary>
    public static ChangesPageState New() => new();

    /// <summary>Now until the map says something else.</summary>
    public ChangesStop Stop { get; private init; } = TowardNow;

    public bool IsPanelShown { get; init; } = true;

    /// <summary>The page header is hidden.</summary>
    public bool IsFullPage { get; init; }

    /// <summary>The viewer is shown in the place of the map.</summary>
    public bool IsFileShown { get; private init; }

    /// <summary>The file that the viewer shows, or showed last: the map leads back to it.</summary>
    public ViewerFile? File { get; private init; }

    public bool IsContextRemoved { get; private init; }

    /// <summary>Goes up when what a question was about is not shown any more: another context, or the person left Now.</summary>
    private int Epoch { get; init; }

    /// <summary>Two pages count their epochs on their own, so a number alone could be right by chance.</summary>
    private object Lineage { get; init; } = new();

    /// <summary>The context is gone and the person does not read a commit of it: the page selects another one.</summary>
    public bool MustSwitchContext => IsContextRemoved && Stop.IsNow;

    /// <summary>The page has a step for the key. Without one it is for the map.</summary>
    public bool HasEscape => IsFileShown || IsFullPage;

    public ChangesPageState GoTo(ChangesStop stop) =>
        stop == Stop ? this : this with { Stop = stop, Epoch = stop.IsNow == Stop.IsNow ? Epoch : Epoch + 1 };

    /// <summary>The page shows another context. Nothing of the one before is shown, and nothing that was asked in it can be answered. The division of the page stays.</summary>
    public ChangesPageState SwitchContext() =>
        this with { Stop = TowardNow, File = null, IsFileShown = false, IsContextRemoved = false, Epoch = Epoch + 1 };

    public ChangesPageState RemoveContext() => IsContextRemoved ? this : this with { IsContextRemoved = true, Epoch = Epoch + 1 };

    public ChangesPageState Open(ViewerFile file) => IsFileShown && File == file ? this : this with { File = file, IsFileShown = true };

    /// <summary>The map, or the file that was open last. Without one it stays at the map.</summary>
    public ChangesPageState ShowFile(bool isShown) => IsFileShown == (isShown && File is not null) ? this : this with { IsFileShown = isShown };

    /// <summary>One press of the key. Dialogs, what the viewer has open, a drag on the map and the search box come before, and the map after it. The panel is no step.</summary>
    public ChangesPageState Escape() => IsFileShown ? ShowFile(false) : IsFullPage ? this with { IsFullPage = false } : this;

    /// <summary>
    /// The first thing a click that starts a mutation asks, before the first await. Toward Now counts too: neither the first story nor commits that arrive
    /// take the files away.
    /// </summary>
    public ChangesMutationStart StartMutation() => new(Stop.IsNow && !IsContextRemoved, Lineage, Epoch);

    /// <summary>The answer to a question that was asked for this mutation. False when the person left Now or the context since, even when the page is back.</summary>
    public bool MayConfirm(ChangesMutationStart start) => start.IsAllowed && start.Lineage == Lineage && start.Epoch == Epoch;
}
