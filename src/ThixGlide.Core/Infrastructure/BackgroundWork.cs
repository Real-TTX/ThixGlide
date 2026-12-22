using System.Collections.Concurrent;

namespace ThixGlide.Core.Infrastructure;

/// <summary>
/// The work the engine, the links, the transfers and the discovery start and do not wait for. Stopping them cancels it, but a step that is just running
/// ends after that (the UI thread must not wait for it): a test waits here before the next one gets its own data folder – else that step wrote a
/// computer of the last test into it.
/// </summary>
internal static class BackgroundWork
{
    private static readonly ConcurrentDictionary<Task, string> Running = new();

    public static void Run(Func<Task> work, CancellationToken token = default)
    {
        var task = Task.Run(work, token);
        Running[task] = $"{work.Method.DeclaringType?.Name}.{work.Method.Name}";
        task.ContinueWith(ended => Running.TryRemove(ended, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Waits until nothing runs any more; answers what still does after <paramref name="limit"/>.</summary>
    internal static IReadOnlyList<string> WaitUntilIdle(TimeSpan limit)
    {
        var until = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        while (!Running.IsEmpty && Environment.TickCount64 < until)
        {
            Thread.Sleep(5);
        }

        return [.. Running.Values];
    }
}
