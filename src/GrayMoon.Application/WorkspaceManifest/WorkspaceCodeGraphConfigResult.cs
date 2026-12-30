namespace GrayMoon.Application.WorkspaceManifest;

/// <summary>Result of <see cref="IWorkspaceManifestService.WriteCodeGraphConfigAsync"/>.</summary>
/// <param name="Error">Why <c>codegraph.json</c> was not written, or null.</param>
/// <param name="DefinitionProblem">
/// Set with <paramref name="Error"/> when the reason is the Workspace definition of the checkout: why it could not be read.
/// Then nothing says which repositories belong into an index.
/// </param>
public sealed record WorkspaceCodeGraphConfigResult(string? Error = null, string? DefinitionProblem = null)
{
    public bool Success => Error is null;
}
