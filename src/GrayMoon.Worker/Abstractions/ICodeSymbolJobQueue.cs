namespace GrayMoon.Worker.Abstractions;

/// <summary>
/// Marker interface for the queue of the CodeGraph questions (QueryCodeSymbols). Kept separate from the other queues so
/// it resolves as its own DI service and gets its own pool of one worker.
/// </summary>
public interface ICodeSymbolJobQueue : IJobQueue
{
}
