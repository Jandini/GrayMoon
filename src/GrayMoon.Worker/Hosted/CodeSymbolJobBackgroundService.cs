using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Queue;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Hosted;

/// <summary>Runs the queue of the CodeGraph questions, one at a time.</summary>
public sealed class CodeSymbolJobBackgroundService(
    ICodeSymbolJobQueue jobQueue,
    CodeSymbolJobQueue queueTracker,
    ICommandDispatcher dispatcher,
    INotifySyncHandler notifySyncHandler,
    IHubConnectionProvider hubProvider,
    CommandJobCancellationRegistry cancellationRegistry,
    ILogger<CodeSymbolJobBackgroundService> logger)
    : JobBackgroundService(
        jobQueue,
        queueTracker,
        dispatcher,
        notifySyncHandler,
        hubProvider,
        cancellationRegistry,
        maxConcurrent: 1,
        logger);
