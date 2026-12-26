namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// Raises an event of work that must go on whatever its listeners do. Components of a tab listen to process-wide
/// operations, and one that fails must not stop the others from being told, fail the work, or keep it from settling.
/// </summary>
internal static class Listeners
{
    public static void Tell<THandler>(THandler? listeners, Action<THandler> tell, ILogger logger) where THandler : Delegate
    {
        foreach (var listener in Delegate.EnumerateInvocationList(listeners))
        {
            try
            {
                tell(listener);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The listener {Listener} failed: {Message}", $"{listener.Method.DeclaringType?.Name}.{listener.Method.Name}", ex.Message);
            }
        }
    }
}
