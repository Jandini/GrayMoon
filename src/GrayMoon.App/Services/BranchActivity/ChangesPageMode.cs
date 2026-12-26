using System.Text.Json.Serialization;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>What the person asked for in one context. The names are stored in the browser (<c>activity-state.js</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChangesPageIntent>))]
public enum ChangesPageIntent
{
    /// <summary>Working Changes while there are uncommitted changes, Activity while there are none.</summary>
    Auto,
    ExplicitWorking,
    ExplicitActivity,
}

/// <summary>What the page shows.</summary>
public enum ChangesPageView
{
    Historical,
    Activity,
    Working,
}

/// <summary>Whether the context has uncommitted changes, from the stored Git Changes projection.</summary>
public enum WorkingChangesState
{
    /// <summary>No repository is known to have changes, and at least one with a checkout has no scan without an error, or none has a checkout.</summary>
    Unknown,
    Clean,
    Changed,
}

/// <summary>What the page showed when a person started something that changes files, the index or commits.</summary>
public sealed record ChangesMutationStart
{
    internal ChangesMutationStart(bool isAllowed, object lineage, int epoch) => (IsAllowed, Lineage, Epoch) = (isAllowed, lineage, epoch);

    /// <summary>
    /// Whether it may run. The click decides: a commit started in Working Changes that waits for its AI message is still
    /// made after the person switched to the history.
    /// </summary>
    public bool IsAllowed { get; }

    /// <summary>The page object it was started on: every mode that came from the same <see cref="ChangesPageMode.For"/>.</summary>
    internal object Lineage { get; }

    internal int Epoch { get; }
}

/// <summary>
/// Which of its three views the Changes page shows for the selected context. Immutable: every method returns the mode after
/// the event, and the page keeps the last one on its dispatcher.
/// </summary>
/// <remarks>
/// The view follows from the intent: ExplicitWorking shows Working and ExplicitActivity shows Activity. Auto shows Activity
/// when the context is clean and Working when it has changes or nothing is known yet. A map that the person used stays in Auto
/// too, whatever changes, until the person closes it or the context changes.
/// <code>
/// Event                         Auto                                 ExplicitWorking      ExplicitActivity     Historical
/// SetChanges(Changed)           shows Working; a used map stays      stays                stays                stays (noted)
/// SetChanges(Clean)             shows Activity                       stays                stays                stays (noted)
/// SetChanges(Unknown)           keeps what was known                 stays                stays                stays
/// new edit                      is SetChanges(Changed)               stays                stays                stays
/// new commit                    no event of its own; SetChanges(Clean) when nothing else is changed             stays
/// Toggle, Working shown         ExplicitActivity; is UseMap          Auto when clean,     -                    ignored
///                                                                    else ExplicitActivity;
///                                                                    is UseMap
/// Toggle, Activity shown        ExplicitWorking                      -                    Auto when changed,   ignored
///                                                                                         else ExplicitWorking
/// UseMap                        Activity: the map is used now,       ignored              the map is used now  the map is used now
///                               ignored from Working
/// ReviewMoment                  Historical from Activity,            ignored              Historical           stays
///                               ignored from Working; is UseMap
/// BackToActivity                ignored                              ignored              ignored              Activity, the intent stays; the map is used
/// ToWorkingChanges              ignored                              ignored              ignored              Working: Auto when changed, else
///                                                                                                              ExplicitWorking
/// RemoveContext                 the page switches the context        the same             the same             stays; the page switches after the
///                                                                                                              person left it
/// SwitchContext                 the intent and changes of the other context, never Historical: only a person or a removed context switches
/// </code>
/// No event ever leaves Historical, only the person does.
/// </remarks>
public sealed record ChangesPageMode
{
    private ChangesPageMode(ChangesPageIntent intent, WorkingChangesState changes) => (Intent, Changes) = (intent, changes);

    public ChangesPageIntent Intent { get; private init; }
    public WorkingChangesState Changes { get; private init; }
    public bool IsHistorical { get; private init; }
    public bool IsContextRemoved { get; private init; }

    /// <summary>Auto keeps the map while this is so.</summary>
    private bool IsMapUsed { get; init; }

    /// <summary>Goes up when the view or the context changes.</summary>
    private int Epoch { get; init; }

    /// <summary>Two pages count their epochs on their own, so a number alone could be right by chance.</summary>
    private object Lineage { get; init; } = new();

    public ChangesPageView View => IsHistorical ? ChangesPageView.Historical : Intent switch
    {
        ChangesPageIntent.ExplicitWorking => ChangesPageView.Working,
        ChangesPageIntent.ExplicitActivity => ChangesPageView.Activity,
        _ => Changes == WorkingChangesState.Clean || IsMapUsed ? ChangesPageView.Activity : ChangesPageView.Working,
    };

    /// <summary>The context is gone and the person does not read its history: the page selects another one.</summary>
    public bool MustSwitchContext => IsContextRemoved && !IsHistorical;

    /// <summary>For a new page. One that is there changes with the methods below and keeps the last mode.</summary>
    /// <param name="intent">What is stored for the context; an unknown value counts as Auto.</param>
    public static ChangesPageMode For(ChangesPageIntent intent = ChangesPageIntent.Auto, WorkingChangesState changes = WorkingChangesState.Unknown) =>
        new(Enum.IsDefined(intent) ? intent : ChangesPageIntent.Auto, changes);

    /// <summary>
    /// The page shows another context. What was started in the one before does not carry over. This leaves Historical, so the
    /// page calls it when the person chose another context, and by itself only when <see cref="MustSwitchContext"/> says so.
    /// </summary>
    public ChangesPageMode SwitchContext(ChangesPageIntent intent = ChangesPageIntent.Auto, WorkingChangesState changes = WorkingChangesState.Unknown) =>
        For(intent, changes) with { Epoch = Epoch + 1, Lineage = Lineage };

    /// <summary>The stored projection was read. Unknown says nothing new about a context that was known.</summary>
    public ChangesPageMode SetChanges(WorkingChangesState changes) =>
        changes == WorkingChangesState.Unknown ? this : To(this with { Changes = changes });

    /// <summary>The Activity button in the header.</summary>
    public ChangesPageMode Toggle() => View switch
    {
        ChangesPageView.Working => To(this with { Intent = Choose(ChangesPageView.Activity), IsMapUsed = true }),
        ChangesPageView.Activity => To(this with { Intent = Choose(ChangesPageView.Working), IsMapUsed = false }),
        _ => this,
    };

    /// <summary>
    /// The person did something with the map on purpose. New changes do not close it from now on, until the person does or the
    /// context changes. This is not stored: the next visit decides by the stored intent.
    /// </summary>
    public ChangesPageMode UseMap() => View == ChangesPageView.Working || IsMapUsed ? this : this with { IsMapUsed = true };

    /// <summary>"Review" in the panel, Enter on the map, or a merged commit in the details. Only from Activity.</summary>
    public ChangesPageMode ReviewMoment() => View == ChangesPageView.Activity ? To(this with { IsHistorical = true, IsMapUsed = true }) : this;

    /// <summary>Back to the same moment, also when there are changes by now: the review was a use of the map.</summary>
    public ChangesPageMode BackToActivity() => !IsHistorical ? this : To(this with { IsHistorical = false });

    /// <summary>The Activity button in the history.</summary>
    public ChangesPageMode ToWorkingChanges() => !IsHistorical ? this : To(this with { IsHistorical = false, Intent = Choose(ChangesPageView.Working), IsMapUsed = false });

    /// <summary>The Feature was removed.</summary>
    public ChangesPageMode RemoveContext() => IsContextRemoved ? this : this with { IsContextRemoved = true, Epoch = Epoch + 1 };

    /// <summary>
    /// The first thing a click that starts a mutation asks, before the first await. The page's own <c>StartMutation</c> starts
    /// nothing that is not <see cref="ChangesMutationStart.IsAllowed"/>, and keeps the result for <see cref="MayConfirm"/>.
    /// </summary>
    public ChangesMutationStart StartMutation() => new(View == ChangesPageView.Working && !IsContextRemoved, Lineage, Epoch);

    /// <summary>
    /// The answer to a question that was asked for this mutation. False when the page showed anything else since, even when
    /// it is back: what the person confirms is what the page showed when it asked.
    /// </summary>
    public bool MayConfirm(ChangesMutationStart start) => start.IsAllowed && start.Lineage == Lineage && start.Epoch == Epoch;

    /// <summary>Auto when it would show the view now, so that the page follows the changes again; the view itself otherwise.</summary>
    private ChangesPageIntent Choose(ChangesPageView view) => (view, Changes) switch
    {
        (ChangesPageView.Activity, WorkingChangesState.Clean) or (ChangesPageView.Working, WorkingChangesState.Changed) => ChangesPageIntent.Auto,
        (ChangesPageView.Activity, _) => ChangesPageIntent.ExplicitActivity,
        _ => ChangesPageIntent.ExplicitWorking,
    };

    private ChangesPageMode To(ChangesPageMode next) => next.View == View ? next : next with { Epoch = Epoch + 1 };
}
