using System.Text.Json.Serialization;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>What the person asked for in one context. The names are stored in the browser (<c>activity-state.js</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChangesPageIntent>))]
public enum ChangesPageIntent
{
    /// <summary>Activity, the default.</summary>
    Auto,

    /// <summary>The person asked for the list of the working changes, and it stays until the person asks for the map.</summary>
    ExplicitWorking,

    /// <summary>Stored by earlier versions. It is read as <see cref="Auto"/> and never written.</summary>
    ExplicitActivity,
}

/// <summary>What the page shows.</summary>
public enum ChangesPageView
{
    Historical,
    Activity,
    Working,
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
/// Activity is shown unless the person chose the list. Changes of the working files move nothing: the switch in the header has
/// their number.
/// <code>
/// Event                         Auto (Activity)                 ExplicitWorking (Working)       Historical
/// new edit, new commit          stays                           stays                           stays
/// Toggle                        ExplicitWorking                 Auto                            ignored
/// ReviewMoment                  Historical                      ignored                         stays
/// BackToActivity                ignored                         ignored                         Activity, the intent stays
/// ToWorkingChanges              ignored                         ignored                         ExplicitWorking
/// RemoveContext                 the page switches the context   the same                        stays; the page switches after the person left it
/// SwitchContext                 the intent of the other context, never Historical: only a person or a removed context switches
/// </code>
/// No event ever leaves Historical, only the person does.
/// </remarks>
public sealed record ChangesPageMode
{
    private ChangesPageMode(ChangesPageIntent intent) => Intent = intent;

    public ChangesPageIntent Intent { get; private init; }
    public bool IsHistorical { get; private init; }
    public bool IsContextRemoved { get; private init; }

    /// <summary>Goes up when the view or the context changes.</summary>
    private int Epoch { get; init; }

    /// <summary>Two pages count their epochs on their own, so a number alone could be right by chance.</summary>
    private object Lineage { get; init; } = new();

    public ChangesPageView View => IsHistorical ? ChangesPageView.Historical
        : Intent == ChangesPageIntent.ExplicitWorking ? ChangesPageView.Working : ChangesPageView.Activity;

    /// <summary>The context is gone and the person does not read its history: the page selects another one.</summary>
    public bool MustSwitchContext => IsContextRemoved && !IsHistorical;

    /// <summary>For a new page. One that is there changes with the methods below and keeps the last mode.</summary>
    /// <param name="intent">What is stored for the context; everything but <see cref="ChangesPageIntent.ExplicitWorking"/> counts as Auto.</param>
    public static ChangesPageMode For(ChangesPageIntent intent = ChangesPageIntent.Auto) =>
        new(intent == ChangesPageIntent.ExplicitWorking ? intent : ChangesPageIntent.Auto);

    /// <summary>
    /// The page shows another context. What was started in the one before does not carry over. This leaves Historical, so the
    /// page calls it when the person chose another context, and by itself only when <see cref="MustSwitchContext"/> says so.
    /// </summary>
    public ChangesPageMode SwitchContext(ChangesPageIntent intent = ChangesPageIntent.Auto) =>
        For(intent) with { Epoch = Epoch + 1, Lineage = Lineage };

    /// <summary>The Activity button in the header.</summary>
    public ChangesPageMode Toggle() => View switch
    {
        ChangesPageView.Working => To(this with { Intent = ChangesPageIntent.Auto }),
        ChangesPageView.Activity => To(this with { Intent = ChangesPageIntent.ExplicitWorking }),
        _ => this,
    };

    /// <summary>"Review" in the panel, Enter on the map, or a merged commit in the details. Only from Activity.</summary>
    public ChangesPageMode ReviewMoment() => View == ChangesPageView.Activity ? To(this with { IsHistorical = true }) : this;

    /// <summary>Back to the same moment.</summary>
    public ChangesPageMode BackToActivity() => !IsHistorical ? this : To(this with { IsHistorical = false });

    /// <summary>The Activity button in the history.</summary>
    public ChangesPageMode ToWorkingChanges() => !IsHistorical ? this : To(this with { IsHistorical = false, Intent = ChangesPageIntent.ExplicitWorking });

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

    private ChangesPageMode To(ChangesPageMode next) => next.View == View ? next : next with { Epoch = Epoch + 1 };
}
