using ASync.Api.Options;
using ASync.Core.Interfaces;
using ASync.Core.Models;

namespace ASync.Api.Services;

/// <summary>
/// Runs the connection test of every due back-end (<see cref="StorageBackendService.TestSavedAsync"/>, the same test as the
/// Storage page's button), one after the other, and records the outcome on the back-end. Alerts come from
/// <c>AlertMonitor</c>, which reads <see cref="StorageBackend.CheckFailures"/>.
/// </summary>
public class StorageHealthService(IStorageBackendRepository backends, StorageBackendService service, HealthOptions options, TimeProvider clock,
    ILogger<StorageHealthService> logger)
{
    /// <summary>Tests what is due. Returns how many back-ends were tested.</summary>
    public async Task<int> RunDueAsync(CancellationToken ct)
    {
        var tested = 0;
        foreach (var backend in await backends.GetAllAsync())
        {
            ct.ThrowIfCancellationRequested();
            if (!options.IsDue(backend, clock.GetUtcNow().UtcDateTime)) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.Timeout);
            var wasOk = backend.LastCheckOk;
            try
            {
                var result = await service.TestSavedAsync(backend, timeout.Token);
                if (result.Ok != wasOk)
                    logger.Log(result.Ok ? LogLevel.Information : LogLevel.Warning, "Storage back-end {Id} \"{Name}\" {State}{Error}",
                        backend.Id, backend.Name, result.Ok ? "works" : "fails its health check", result.Ok ? "." : $": {result.Error}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await RecordFailureAsync(backend, $"No answer within {options.Timeout.TotalSeconds:0} seconds.");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Settings that cannot be read (a lost Data Protection key) are a failure too.
                await RecordFailureAsync(backend, e.Message);
            }
            tested++;
        }
        return tested;
    }

    private async Task RecordFailureAsync(StorageBackend backend, string error)
    {
        backend.LastCheckedAt = clock.GetUtcNow().UtcDateTime;
        backend.LastCheckOk = false;
        backend.LastCheckError = error.Length > 1000 ? error[..1000] : error;
        backend.CheckFailures++;
        await backends.UpdateAsync(backend);
        logger.LogWarning("Storage back-end {Id} \"{Name}\" fails its health check: {Error}", backend.Id, backend.Name, error);
    }
}
