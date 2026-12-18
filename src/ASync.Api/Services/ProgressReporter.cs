namespace ASync.Api.Services;

/// <summary>
/// A background job's progress, saved every couple of seconds while the job works. Reports only keep the latest value
/// (synchronously: <see cref="Progress{T}"/> would post to the thread pool). A save that fails, such as when the database
/// does not answer in time, is logged and left out: the next one carries newer numbers, and the job must not stop over it.
/// </summary>
public sealed class ProgressReporter<T> : IProgress<T>, IAsyncDisposable where T : class
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    private T? _latest;

    /// <param name="save">Saves a report; runs on another task than the job, so it needs a database context of its own.</param>
    public ProgressReporter(Func<T, Task> save, ILogger logger, CancellationToken ct, TimeSpan? every = null)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Task.Run(() => LoopAsync(save, logger, every ?? TimeSpan.FromSeconds(2), _stop.Token), CancellationToken.None);
    }

    public void Report(T value) { lock (_lock) _latest = value; }

    private T? Take() { lock (_lock) { var v = _latest; _latest = null; return v; } }

    private async Task LoopAsync(Func<T, Task> save, ILogger logger, TimeSpan every, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(every);
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (Take() is not { } latest) continue;
                try { await save(latest); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("Saving a job's progress failed; the job goes on: {Error}", e.GetBaseException().Message);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Stops reporting, after a save that is under way. Never fails.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}
