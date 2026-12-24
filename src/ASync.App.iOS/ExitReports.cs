using System.Text;
using MetricKit;

namespace ASync.App.iOS;

/// <summary>
/// What only iOS knows about how the app ended, from MetricKit (AGENTS.md "Why iOS ended the app"): once a day how often it was closed in the
/// background and why (<see cref="IosExits"/>), and crashes also of native code, hangs and too much processor time. A line in the log and, for
/// what went wrong, in the server's; a crash with its stack in the crash report too. All of it stays on the phone but that line.
/// </summary>
internal sealed class ExitReports : NSObject, IMXMetricManagerSubscriber
{
    private const int MostStack = 60_000;
    private static ExitReports? _instance; // iOS holds it weakly

    public static void Start()
    {
        if (_instance is not null) return;
        _instance = new ExitReports();
        try { MXMetricManager.SharedManager.Add(_instance); }
        catch (Exception e) { IosLog.Warn($"iOS's reports about the app are not available: {e.Message}"); }
    }

    [Export("didReceiveMetricPayloads:")]
    public void DidReceiveMetricPayloads(MXMetricPayload[] payloads)
    {
        foreach (var p in payloads)
        {
            try
            {
                if (p.ApplicationExitMetrics?.BackgroundExitData is not { } b) continue;
                var exits = new IosExits(
                    ForMemory: (long)b.CumulativeMemoryPressureExitCount,
                    MemoryLimit: (long)b.CumulativeMemoryResourceLimitExitCount,
                    Cpu: (long)b.CumulativeCpuResourceLimitExitCount,
                    Watchdog: (long)b.CumulativeAppWatchdogExitCount,
                    Overran: (long)b.CumulativeBackgroundTaskAssertionTimeoutExitCount,
                    LockedFile: (long)b.CumulativeSuspendedWithLockedFileExitCount,
                    Crashes: (long)b.CumulativeBadAccessExitCount + (long)b.CumulativeIllegalInstructionExitCount + (long)b.CumulativeAbnormalExitCount);
                if (exits.Describe() is not { } words) continue;
                var line = $"iOS's report on ASync in the background, {Period(p.TimeStampBegin, p.TimeStampEnd)}: {words}";
                if (exits.AnyWrong) IosAgent.Report(line);
                else IosLog.Write(line);
            }
            catch (Exception e) { IosLog.Warn($"iOS's report could not be read: {e.Message}"); }
        }
    }

    [Export("didReceiveDiagnosticPayloads:")]
    public void DidReceiveDiagnosticPayloads(MXDiagnosticPayload[] payloads)
    {
        foreach (var p in payloads)
        {
            try
            {
                var period = Period(p.TimeStampBegin, p.TimeStampEnd);
                foreach (var c in p.CrashDiagnostics ?? [])
                {
                    var what = $"ASync {c.ApplicationVersion} crashed, {period}: {c.TerminationReason ?? "no reason given"} (signal {c.Signal}, exception {c.ExceptionType})";
                    CrashReports.Write($"Crash reported by iOS, {period}", $"{what}\n{Stack(c.CallStackTree)}");
                    IosAgent.Report(what);
                }
                foreach (var h in p.HangDiagnostics ?? [])
                    IosLog.Warn($"ASync {h.ApplicationVersion} did not respond for {h.HangDuration.DoubleValue:0.#} {h.HangDuration.Unit.Symbol}, {period}.");
                foreach (var c in p.CpuExceptionDiagnostics ?? [])
                    IosLog.Warn($"ASync {c.ApplicationVersion} used much processor time ({c.TotalCpuTime.DoubleValue:0} {c.TotalCpuTime.Unit.Symbol}), {period}.");
            }
            catch (Exception e) { IosLog.Warn($"iOS's report could not be read: {e.Message}"); }
        }
    }

    private static string Period(NSDate begin, NSDate end) =>
        $"{((DateTime)begin).ToLocalTime():yyyy-MM-dd HH:mm} to {((DateTime)end).ToLocalTime():yyyy-MM-dd HH:mm}";

    /// <summary>MetricKit's JSON: addresses to look up in the build's symbols.</summary>
    private static string Stack(MXCallStackTree tree)
    {
        var json = Encoding.UTF8.GetString(tree.JsonRepresentation.ToArray());
        return json.Length <= MostStack ? json : json[..MostStack];
    }
}
