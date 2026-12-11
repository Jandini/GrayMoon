namespace GrayMoon.Application.Workspaces;

/// <summary>What <see cref="IWorkspaceRepositoryOperations.AddRepositoriesAsync"/> did: the ids it linked, the ids already linked, or why it changed nothing.</summary>
public sealed record AddRepositoriesResult(
    IReadOnlyList<int> Added,
    IReadOnlyList<int> AlreadyMember,
    string? Refusal = null)
{
    public bool Success => Refusal is null;

    public static AddRepositoriesResult Refused(string refusal) => new([], [], refusal);
}
