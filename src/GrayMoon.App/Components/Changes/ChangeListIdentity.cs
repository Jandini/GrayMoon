namespace GrayMoon.App.Components.Changes;

/// <summary>
/// The Workspace context that a list is about. Two stops of one context have the same one: the rows of the stop before stay until those of the next are
/// read. Another context empties the list at once.
/// </summary>
internal sealed record ChangeListIdentity(int WorkspaceId, int? ContextId);
