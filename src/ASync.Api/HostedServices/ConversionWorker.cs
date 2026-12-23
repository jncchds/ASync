using System.Text.Json;
using ASync.Api.Hubs;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;

namespace ASync.Api.HostedServices;

/// <summary>Wakes <see cref="ConversionWorker"/> as soon as a job starts.</summary>
public sealed class ConversionSignal : WorkSignal;

/// <summary>
/// Runs the conversion jobs the server holds the key for (see <see cref="ConversionService"/>) and moves folders (<see cref="FolderMoveService"/>), one at a time: at start (a job a
/// restart interrupted continues where it stopped), when signalled, and every minute (a job that failed is tried again).
/// </summary>
public class ConversionWorker(IServiceScopeFactory scopes, ConversionSignal signal, ILogger<ConversionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RunPendingAsync(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "Looking for folder conversions to run failed (is the database busy?); tried again in a minute.");
                }
                await signal.WaitAsync(RetryEvery, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RunPendingAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var folders = scope.ServiceProvider.GetRequiredService<IFolderRepository>();
        var service = scope.ServiceProvider.GetRequiredService<ConversionService>();
        var moves = scope.ServiceProvider.GetRequiredService<FolderMoveService>();
        foreach (var folder in await folders.GetAllWithBackendAsync())
        {
            ct.ThrowIfCancellationRequested();
            if (ConversionService.Get(folder) is not { Running: true, RunBy: FolderConversionDto.Server } job) continue;
            var full = await folders.GetAsync(folder.Id);
            if (full is null) continue;
            Func<FolderConversionDto, Task> save = async progress =>
            {
                // Through a context of its own: the job's context is busy with the run.
                await using var progressScope = scopes.CreateAsyncScope();
                var repo = progressScope.ServiceProvider.GetRequiredService<IFolderRepository>();
                if (await repo.GetAsync(full.Id) is not { } row) return;
                row.ConversionJson = JsonSerializer.Serialize(progress, JsonSerializerOptions.Web);
                await repo.SaveAsync();
                await progressScope.ServiceProvider.GetRequiredService<ISyncNotifier>().ToUserAsync(row.UserId, SyncEvents.FolderStatus, row.Id);
            };
            await (job.Kind == ConversionKind.Location ? moves.RunAsync(full, save, ct) : service.RunAsync(full, save, ct));
        }
    }
}
