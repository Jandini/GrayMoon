namespace GrayMoon.App.Components.Changes;

/// <summary>What the page showed when a person started something that changes files, the index or commits.</summary>
public sealed record ChangesMutationStart
{
    internal ChangesMutationStart(bool isAllowed, object lineage, int epoch) => (IsAllowed, Lineage, Epoch) = (isAllowed, lineage, epoch);

    /// <summary>
    /// Whether it may run. The click decides: a commit started at Now that waits for its AI message is still
    /// made after the person went to another stop.
    /// </summary>
    public bool IsAllowed { get; }

    /// <summary>The page object it was started on: every state that came from the same <see cref="ChangesPageState.New"/>.</summary>
    internal object Lineage { get; }

    internal int Epoch { get; }
}
