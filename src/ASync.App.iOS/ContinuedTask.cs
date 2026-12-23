using System.Runtime.Versioning;
using BackgroundTasks;

namespace ASync.App.iOS;

/// <summary>
/// <c>BGContinuedProcessingTask</c> behind <see cref="IosContinuedSync"/>. Each task has an identifier of its own under the wildcard in
/// Info.plist (<c>ua.pp.chds.async.sync.*</c>), and unlike the other kinds it is registered when it is needed.
/// </summary>
[SupportedOSPlatform("ios26.0")]
[UnsupportedOSPlatform("maccatalyst")]
internal sealed class ContinuedTask : IIosContinuedTask
{
    private const string Prefix = "ua.pp.chds.async.sync.";
    private const string Title = "Syncing with ASync";
    private BGTask? _task;

    public bool Submit(string title, string subtitle, Action started, Action expired)
    {
        var id = Prefix + Guid.NewGuid().ToString("N");
        var registered = BGTaskScheduler.Shared.Register(id, null, task =>
        {
            _task = task;
            task.ExpirationHandler = expired;
            if (task is BGContinuedProcessingTask t) t.Progress.TotalUnitCount = 1_000_000;
            started();
        });
        if (!registered) return false;
        // Fail: at once or not at all. A task iOS starts minutes later would have nothing left to show.
        var request = new BGContinuedProcessingTaskRequest(id, title, subtitle) { Strategy = BGContinuedProcessingTaskRequestSubmissionStrategy.Fail };
#pragma warning disable CA1422 // obsolete on iOS 27, as in BgTaskScheduler
        var submitted = BGTaskScheduler.Shared.Submit(request, out var error);
#pragma warning restore CA1422
        if (!submitted) Console.WriteLine($"ASync: iOS does not let this sync go on in the background: {error?.LocalizedDescription}");
        return submitted;
    }

    public void Report(int millionths, string subtitle)
    {
        if (_task is not BGContinuedProcessingTask task) return;
        task.Progress.CompletedUnitCount = millionths;
        task.UpdateTitle(Title, subtitle);
    }

    public void Complete(bool success)
    {
        if (success && _task is BGContinuedProcessingTask t) t.Progress.CompletedUnitCount = t.Progress.TotalUnitCount;
        _task?.SetTaskCompleted(success);
        _task = null;
    }
}
