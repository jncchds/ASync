using ASync.Engine.Backup;

namespace ASync.Client.Core.Sync;

/// <summary>A point-in-time copy of a <see cref="RunProgress"/>.</summary>
/// <param name="Work">Goes up with everything the run does, requests to the storage included: whether it gets on before there is a file to count.</param>
public sealed record ProgressSnapshot(int Files, int? TotalFiles, long Bytes, long? TotalBytes, string? CurrentFile, string? Step = null, long Work = 0);

/// <summary>
/// How far a running sync or backup is. The syncer only writes plain fields (no events, no locks, no allocation per
/// update), so reporting costs nothing measurable; readers (the control channel) take a <see cref="Snapshot"/> when they
/// want one, e.g. twice a second while somebody watches. Values are read without a lock and may be a moment apart from
/// each other, which is fine for display.
/// </summary>
public sealed class RunProgress : IProgress<BackupProgress>
{
    private int _files;
    private int _totalFiles = -1;
    private long _bytesDone;      // completed files
    private long _currentBytes;   // within the current file
    private long _totalBytes = -1;
    private string? _current;
    private string? _step;
    private string? _detail;
    private long _work;
    private int _handed;
    private readonly System.Diagnostics.Stopwatch _stepTime = new();

    /// <summary>
    /// Told each step as it starts and, at the next step or <see cref="Finish"/>, how long the previous one took (the agent's log:
    /// what a run is doing, and where its time goes). Called on the syncer's thread.
    /// </summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// What the run is doing now, in words ("Listing the storage"); replaces the step before. Steps are few per run (not one per
    /// file), so each is logged.
    /// </summary>
    public void Step(string step)
    {
        EndStep();
        Volatile.Write(ref _detail, null);
        Volatile.Write(ref _step, step);
        _stepTime.Restart();
        Log?.Invoke($"{step}…");
    }

    /// <summary>How far the current step is ("12,345 files"), or what it does to the current file; shown, not logged.</summary>
    public void Detail(string? detail) => Volatile.Write(ref _detail, detail);

    /// <summary>Files the phone's system took over: it uploads them, so they are not among <see cref="Files"/>.</summary>
    public void HandedOver(int files) => Interlocked.Add(ref _handed, files);

    /// <summary>The run did something that no other number shows (a request to the storage).</summary>
    public void Worked() => Interlocked.Increment(ref _work);

    /// <summary>The run is over: logs how long its last step took.</summary>
    public void Finish() => EndStep();

    private void EndStep()
    {
        if (Volatile.Read(ref _step) is not { } previous || !_stepTime.IsRunning) return;
        _stepTime.Stop();
        var detail = Volatile.Read(ref _detail);
        Log?.Invoke($"{previous}{(detail is null ? "" : $" ({detail})")} took {Took(_stepTime.Elapsed)}");
    }

    internal static string Took(TimeSpan t) => t.TotalSeconds < 1 ? $"{t.TotalMilliseconds:0} ms"
        : t.TotalMinutes < 1 ? $"{t.TotalSeconds:0.0} s"
        : $"{(int)t.TotalMinutes} min {t.Seconds} s";

    /// <summary>Files handled so far (transferred, deleted, or for a backup: read).</summary>
    public int Files => Volatile.Read(ref _files);

    public void SetTotals(int files, long bytes)
    {
        Volatile.Write(ref _totalFiles, files);
        Volatile.Write(ref _totalBytes, bytes);
    }

    /// <summary>More to do in the same run, on top of what is done (a photo backup's slices).</summary>
    public void AddTotals(int files, long bytes) => SetTotals(Files + files, Volatile.Read(ref _bytesDone) + bytes);

    /// <summary>Where the run was when it was stopped: "Listing the storage; 3 files, 4.2 MB done".</summary>
    public string Reached()
    {
        var s = Snapshot();
        var handed = Volatile.Read(ref _handed);
        return $"{s.Step ?? "Starting"}; {s.Files:N0} file{(s.Files == 1 ? "" : "s")}, {ASync.Engine.Maintenance.ByteSize.Format(s.Bytes)} done{(handed > 0 ? $", {handed:N0} handed to the system" : "")}";
    }

    public void StartFile(string path)
    {
        Volatile.Write(ref _currentBytes, 0);
        Volatile.Write(ref _current, path);
    }

    /// <summary>Bytes of the current file transferred so far.</summary>
    public void FileBytes(long bytes) => Volatile.Write(ref _currentBytes, bytes);

    public void FinishFile(long bytes)
    {
        Interlocked.Add(ref _bytesDone, bytes);
        Volatile.Write(ref _currentBytes, 0);
        Interlocked.Increment(ref _files);
    }

    /// <summary>From <see cref="BackupRunner"/>: it counts files and bytes itself.</summary>
    public void Report(BackupProgress value)
    {
        Volatile.Write(ref _current, value.CurrentPath);
        Volatile.Write(ref _files, value.Files);
        Volatile.Write(ref _bytesDone, value.BytesProcessed);
    }

    public ProgressSnapshot Snapshot()
    {
        var totalFiles = Volatile.Read(ref _totalFiles);
        var totalBytes = Volatile.Read(ref _totalBytes);
        return new ProgressSnapshot(Files, totalFiles < 0 ? null : totalFiles, Volatile.Read(ref _bytesDone) + Volatile.Read(ref _currentBytes),
            totalBytes < 0 ? null : totalBytes, Volatile.Read(ref _current),
            Volatile.Read(ref _step) is { } step ? Volatile.Read(ref _detail) is { } detail ? $"{step}: {detail}" : step : null,
            Volatile.Read(ref _work));
    }
}
