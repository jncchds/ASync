using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Client.Core.Media;

/// <summary>
/// Reads the photo library by itself, apart from the runs (AGENTS.md "Photos: the library is read apart from the runs"): what
/// <see cref="IMediaLibrary.Scan"/> learns is kept by the library, so the runs of open-layout Photos folders upload from it at once,
/// while the rest is still being read, and make the snapshot once all of it is known. It needs no network and keeps no run
/// condition: reading the library touches nothing on the server. Thread-safe.
/// </summary>
public sealed class PhotoIndexer(IMediaLibrary library, ILogger? logger = null)
{
    /// <summary>The first slice; each further one is twice as long, up to <see cref="LongestSlice"/>.</summary>
    public static readonly TimeSpan FirstSlice = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan LongestSlice = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly Lock _gate = new();
    private Task? _reading;
    private bool _again;
    private volatile bool _complete;
    private (int Known, int All) _counts;
    private int _knownAtStart;

    /// <summary>
    /// After each slice that read something (<c>false</c>) and once the whole library is known (<c>true</c>): the agent then runs the
    /// Photos folders. On the indexer's thread; handlers must be quick.
    /// </summary>
    public event Action<bool>? Read;

    /// <summary>The whole library was known at the end of the last reading (until something new turns up).</summary>
    public bool Complete => _complete;

    /// <summary>How many assets were known, and how many there were, at the last slice.</summary>
    public (int Known, int All) Counts { get { lock (_gate) return _counts; } }

    /// <summary>The reading in progress (tests wait for it); a finished task when there is none.</summary>
    public Task Reading { get { lock (_gate) return _reading ?? Task.CompletedTask; } }

    /// <summary>
    /// Starts reading the library unless it is being read; while it is, it looks once more after it ends (the library changed
    /// meanwhile). Returns at once.
    /// </summary>
    public void Ensure(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_reading is { IsCompleted: false })
            {
                _again = true;
                return;
            }
            _reading = Task.Run(() => LoopAsync(ct), CancellationToken.None);
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var slice = FirstSlice;
                lock (_gate) _knownAtStart = _counts.Known;
                while (!ct.IsCancellationRequested)
                {
                    var done = Slice(slice, ct);
                    if (done) break;
                    Read?.Invoke(false);
                    slice = slice * 2 < LongestSlice ? slice * 2 : LongestSlice;
                    await Task.Yield();
                }
                if (ct.IsCancellationRequested) return;
                _complete = true;
                bool readSome;
                lock (_gate) readSome = _counts.Known != _knownAtStart;
                // Only when it read something: a run that found the library incomplete waits for this to make the snapshot; a look that
                // found nothing new (every reload of the folder list) runs nothing.
                if (readSome)
                {
                    _logger.LogInformation("The photo library is read: {Count:N0} photos and videos.", Counts.All);
                    Read?.Invoke(true);
                }
                lock (_gate)
                {
                    if (!_again) return;
                    _again = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // No permission, the library briefly unavailable: the next run, or the next change of the library, starts it again.
            _logger.LogInformation("Reading the photo library stopped: {Message}", e.Message);
        }
    }

    /// <summary>One slice of reading; true once nothing is missing.</summary>
    private bool Slice(TimeSpan budget, CancellationToken ct)
    {
        var done = library.Scan(budget, (known, all) =>
        {
            lock (_gate) _counts = (known, all);
        }, ct);
        if (!done) _complete = false;
        return done;
    }
}
