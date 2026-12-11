using System.Collections.Concurrent;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// Limits failed MCP authentications per source address: after <see cref="MaxFailures"/> failures within
/// <see cref="Window"/>, every request from that source is refused until the window that started with the first
/// failure has passed. A 256-bit token cannot be guessed; this keeps a misconfigured client from hammering the
/// database and makes a probe visible in the log. Bounded: entries whose window has passed are dropped.
/// </summary>
public sealed class McpFailedAttemptLimiter(TimeProvider timeProvider)
{
    public const int MaxFailures = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const int MaxTrackedSources = 1024;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed record Entry(DateTimeOffset WindowStart, int Failures);

    /// <summary>The time left until <paramref name="source"/> may try again, or null when it is not blocked.</summary>
    public TimeSpan? RetryAfter(string source)
    {
        var now = timeProvider.GetUtcNow();
        if (!_entries.TryGetValue(source, out var entry))
            return null;
        var ends = entry.WindowStart + Window;
        if (now >= ends)
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(source, entry));
            return null;
        }

        return entry.Failures >= MaxFailures ? ends - now : null;
    }

    public void RecordFailure(string source)
    {
        var now = timeProvider.GetUtcNow();
        if (_entries.Count >= MaxTrackedSources)
            Prune(now);

        _entries.AddOrUpdate(
            source,
            _ => new Entry(now, 1),
            (_, existing) => now >= existing.WindowStart + Window
                ? new Entry(now, 1)
                : existing with { Failures = existing.Failures + 1 });
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var pair in _entries)
        {
            if (now >= pair.Value.WindowStart + Window)
                _entries.TryRemove(pair);
        }
    }
}
