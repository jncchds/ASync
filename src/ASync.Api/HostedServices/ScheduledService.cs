namespace ASync.Api.HostedServices;

/// <summary>
/// A periodic job: unless turned off, waits <see cref="FirstDelay"/>, then runs <see cref="RunAsync"/> in a fresh scope
/// every <see cref="Every"/>. A failed pass is logged and the next one runs as planned.
/// </summary>
public abstract class ScheduledService(IServiceScopeFactory scopes, TimeProvider clock, ILogger logger) : BackgroundService
{
    protected TimeProvider Clock { get; } = clock;
    protected ILogger Logger { get; } = logger;

    protected virtual bool Enabled => true;

    /// <summary>Logged at start when <see cref="Enabled"/> is false: what is off and the setting that does it.</summary>
    protected virtual string Off => "";

    protected abstract TimeSpan Every { get; }

    /// <summary>The wait before the first pass: a minute (or <see cref="Every"/>, if shorter) for the server to settle.</summary>
    protected virtual TimeSpan FirstDelay => Every < TimeSpan.FromMinutes(1) ? Every : TimeSpan.FromMinutes(1);

    /// <summary>Logged with the exception when a pass fails.</summary>
    protected abstract string Failed { get; }

    protected abstract Task RunAsync(IServiceProvider services, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            Logger.LogInformation("{Off}", Off);
            return;
        }
        try
        {
            await Task.Delay(FirstDelay, Clock, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await RunAsync(scope.ServiceProvider, stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Logger.LogWarning(e, "{Failed}", Failed);
                }
                await Task.Delay(Every, Clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
