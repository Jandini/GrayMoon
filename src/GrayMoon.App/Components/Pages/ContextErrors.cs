using GrayMoon.App.Models;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// What went wrong in one context of the Repositories page: per repository, per level, and for all of it. The page keeps one
/// for every context it worked in, so a job writes to the context it ran in, whichever the page shows when it ends.
/// </summary>
internal sealed class ContextErrors
{
    private readonly Dictionary<int, string> _repositories = [];
    private readonly Dictionary<int, RepositorySsoPresentation> _sso = [];
    private readonly Dictionary<int, string> _levels = [];
    private readonly Dictionary<int, string> _hooks = [];

    /// <summary>What is about no single repository or level.</summary>
    public string? General { get; private set; }

    public bool Any => _repositories.Count > 0 || _sso.Count > 0 || _levels.Count > 0 || _hooks.Count > 0 || General is not null;

    public IReadOnlyDictionary<int, RepositorySsoPresentation> Sso => _sso;

    public IReadOnlyDictionary<int, string> Levels => _levels;

    public IReadOnlyDictionary<int, string> Repositories => _repositories;

    public string? OfRepository(int repositoryId) => Append(_repositories.GetValueOrDefault(repositoryId), _hooks.GetValueOrDefault(repositoryId));

    public void AddRepository(int repositoryId, string? message)
    {
        if (Append(_repositories.GetValueOrDefault(repositoryId), message) is { } text)
            _repositories[repositoryId] = text;
    }

    /// <summary>What the last hook sync said of a repository; without a message it went well. What a job reported stays.</summary>
    public void SetHook(int repositoryId, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            _hooks.Remove(repositoryId);
        else
            _hooks[repositoryId] = message.Trim();
    }

    public void AddLevel(int level, string? message)
    {
        if (Append(_levels.GetValueOrDefault(level), message) is { } text)
            _levels[level] = text;
    }

    public void AddGeneral(string? message) => General = Append(General, message);

    /// <summary>What a sync says of a repository replaces what was known about it.</summary>
    public void ApplySync(int repositoryId, RepoGitVersionInfo info)
    {
        _hooks.Remove(repositoryId);
        RepositorySyncAlert.Apply(_repositories, _sso, repositoryId, info);
    }

    public void ClearRepository(int repositoryId)
    {
        _repositories.Remove(repositoryId);
        _hooks.Remove(repositoryId);
        _sso.Remove(repositoryId);
    }

    public void Clear()
    {
        _repositories.Clear();
        _hooks.Clear();
        _sso.Clear();
        _levels.Clear();
        General = null;
    }

    internal static string? Append(string? existing, string? incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming))
            return existing;
        var trimmed = incoming.Trim();
        if (string.IsNullOrWhiteSpace(existing))
            return trimmed;
        return existing.Contains(trimmed, StringComparison.Ordinal) ? existing : existing + "\n" + trimmed;
    }
}
