namespace GrayMoon.Application.Workspaces;

/// <summary>What <see cref="IWorkspaceRepositoryOperations.AddRepositoriesAsync"/> did: the ids it linked, the ids already linked, or why it changed nothing.</summary>
public sealed record AddRepositoriesResult(
    IReadOnlyList<int> Added,
    IReadOnlyList<int> AlreadyMember,
    string? Refusal = null)
{
    public bool Success => Refusal is null;

    public static AddRepositoriesResult Refused(string refusal) => new([], [], refusal);

    /// <summary>The repositories were added, but something after it did not work (this computer's read only default, or a shared file). Null otherwise.</summary>
    public string? Warning { get; init; }
}
