using System.Collections.Concurrent;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Tests;

/// <summary>Records call counts and concurrency for <see cref="GitStatusRefreshCoordinator"/> tests
/// without touching a real git repository.</summary>
public sealed class FakeRepositoryGitChangesService : IRepositoryGitChangesService
{
    private int _activeCalls;
    private int _maxConcurrentCalls;
    private readonly ConcurrentDictionary<string, int> _activeCallsPerRepo = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _maxConcurrentCallsPerRepo = new(StringComparer.OrdinalIgnoreCase);

    public int CallCount;
    public TimeSpan Delay = TimeSpan.FromMilliseconds(50);

    /// <summary>True: every scan ends with a failure that is worth a retry.</summary>
    public bool Fails;

    public string ErrorCode = "Simulated";

    /// <summary>Like <see cref="Fails"/>, but only a scan that counts lines.</summary>
    public bool FailsWithLineStats;

    /// <summary>A scan that counts lines waits for it; null for none.</summary>
    public Task? HoldLineStats;

    /// <summary>For each scan, in call order, whether it was asked to count lines.</summary>
    public readonly ConcurrentQueue<bool> CountedLines = new();

    /// <summary>The repositories that were forgotten, in call order.</summary>
    public readonly ConcurrentQueue<string> Forgotten = new();

    public void Forget(string repoPath) => Forgotten.Enqueue(repoPath);

    /// <summary>Every scan throws it; null for none.</summary>
    public Exception? Throws;

    public int ActiveCalls => Volatile.Read(ref _activeCalls);

    /// <summary>A scan waits until this many have run together, so one that starts late on a busy machine is waited for. Then comes <see cref="Delay"/>.</summary>
    public int HoldUntilActive { get; init; } = 1;

    private readonly TaskCompletionSource _allActive = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource? _held;

    /// <summary>Scans do not end until the result is disposed.</summary>
    public IDisposable Hold()
    {
        var held = _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return new Held(held);
    }

    private sealed class Held(TaskCompletionSource held) : IDisposable
    {
        public void Dispose() => held.TrySetResult();
    }

    /// <summary>Snapshot versions observed by each <see cref="GetStatusAsync"/> call, in call order - lets
    /// tests identify which scan (first vs. follow-up) a given caller's result actually came from.</summary>
    public readonly ConcurrentQueue<long> ObservedVersions = new();

    private readonly ConcurrentDictionary<string, int> _callsPerRepo = new(StringComparer.OrdinalIgnoreCase);

    public int MaxConcurrentCalls => _maxConcurrentCalls;

    public int CallsFor(string repoPath) => _callsPerRepo.GetValueOrDefault(repoPath, 0);

    public int MaxConcurrentCallsForRepo(string repoPath) =>
        _maxConcurrentCallsPerRepo.GetValueOrDefault(repoPath, 0);

    public async Task<GitChangeStatusResult> GetStatusAsync(string repoPath, long snapshotVersion, CancellationToken cancellationToken, bool includeLineStats = false)
    {
        Interlocked.Increment(ref CallCount);
        ObservedVersions.Enqueue(snapshotVersion);
        CountedLines.Enqueue(includeLineStats);
        _callsPerRepo.AddOrUpdate(repoPath, 1, (_, c) => c + 1);

        var globalActive = Interlocked.Increment(ref _activeCalls);
        InterlockedMax(ref _maxConcurrentCalls, globalActive);
        if (globalActive == HoldUntilActive)
        {
            _allActive.TrySetResult();
        }

        var repoActive = _activeCallsPerRepo.AddOrUpdate(repoPath, 1, (_, c) => c + 1);
        _maxConcurrentCallsPerRepo.AddOrUpdate(repoPath, repoActive, (_, existing) => Math.Max(existing, repoActive));

        try
        {
            // Only a safety limit: when the others never come, no scan waits any more and the test fails at its count.
            if (!_allActive.Task.IsCompleted)
            {
                var limit = Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                await Task.WhenAny(_allActive.Task, limit);
                if (limit.IsCompletedSuccessfully)
                {
                    _allActive.TrySetResult();
                }
            }

            await Task.Delay(Delay, cancellationToken);
            if (_held is { } held)
            {
                await held.Task.WaitAsync(cancellationToken);
            }

            if (includeLineStats && HoldLineStats is { } counting)
            {
                await counting.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeCalls);
            _activeCallsPerRepo.AddOrUpdate(repoPath, 0, (_, c) => c - 1);
        }

        if (Throws is { } error)
        {
            throw error;
        }

        if (Fails || (FailsWithLineStats && includeLineStats))
        {
            return new GitChangeStatusResult { Success = false, ErrorCode = ErrorCode, ErrorMessage = "Simulated failure." };
        }

        return new GitChangeStatusResult
        {
            Success = true,
            Snapshot = new GitChangeSnapshot
            {
                Version = snapshotVersion,
                BranchName = "main",
                Changes = [],
                ScannedAt = DateTimeOffset.UtcNow,
            },
        };
    }

    public Task<GitDiffDocument> GetDiffAsync(string repoPath, GitDiffRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Not used by these tests.");

    public Task<GitMutationResult> StageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Not used by these tests.");

    public Task<GitMutationResult> UnstageAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Not used by these tests.");

    public Task<GitMutationResult> DiscardAsync(string repoPath, GitStageOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Not used by these tests.");

    public Task<GitCommitResult> CommitAsync(string repoPath, GitCommitOperationRequest request, long nextSnapshotVersion, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Not used by these tests.");

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = target;
            if (value <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
