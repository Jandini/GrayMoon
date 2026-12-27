using System.Runtime.CompilerServices;
using System.Threading.Channels;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs;

namespace GrayMoon.Worker.Queue;

/// <summary>
/// Dedicated queue for the CodeGraph questions, which run one at a time: each one starts several processes that read the
/// whole Workspace. Like <see cref="DiffJobQueue"/> it does not broadcast <c>ReportQueueStatus</c>. A question that
/// waits here holds no slot of another pool, and the App withdraws it when it waits too long.
/// </summary>
public sealed class CodeSymbolJobQueue : ICodeSymbolJobQueue, IWorkerQueueTracker
{
    private readonly Channel<JobEnvelope> _channel = Channel.CreateBounded<JobEnvelope>(
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait });

    public async ValueTask EnqueueAsync(JobEnvelope job, CancellationToken cancellationToken = default) =>
        await _channel.Writer.WriteAsync(job, cancellationToken);

    public async IAsyncEnumerable<JobEnvelope> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var envelope in _channel.Reader.ReadAllAsync(cancellationToken))
            yield return envelope;
    }

    /// <inheritdoc />
    public void ReportJobCompleted(JobEnvelope envelope)
    {
        // Intentionally a no-op: CodeGraph questions are not part of the worker-busy queue-status telemetry.
    }
}
