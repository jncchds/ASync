using System.Text;
using Foundation;
using ObjCRuntime;

namespace ASync.App.iOS;

/// <summary>
/// What a .NET exception that ends the app leaves behind: <c>Documents/ASync crash report.txt</c>, which the Files app shows
/// under On My iPhone › ASync, so the person can read or send it without Xcode or TestFlight's crash feed. Installed first
/// thing in <see cref="Program"/>, before UIKit starts: a failure while the app launches is written too. Also an exception
/// that reaches Objective-C (<see cref="Runtime.MarshalManagedException"/>) and unobserved task exceptions (written, not
/// fatal). Native crashes (signals) are not seen here: iOS reports them at a later start (<see cref="ExitReports"/>).
/// </summary>
public static class CrashReports
{
    public const string FileName = "ASync crash report.txt";
    private const long MaxBytes = 256 * 1024;
    private static readonly Lock Gate = new();

    public static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write(e.IsTerminating ? "Unhandled exception (the app stopped)" : "Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => Write("Unobserved task exception", e.Exception);
        Runtime.MarshalManagedException += (_, e) => Write($"Exception passed to Objective-C ({e.ExceptionMode})", e.Exception);
    }

    /// <summary>Appends one report (never throws: it runs while the app is going down).</summary>
    public static void Write(string what, Exception? exception) => Write(what, exception?.ToString() ?? "(no exception object)");

    /// <inheritdoc cref="Write(string, Exception?)"/>
    public static void Write(string what, string report)
    {
        try
        {
            var text = new StringBuilder()
                .Append("── ").Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz")).Append(" ── ").AppendLine(what)
                .Append("ASync ").Append(Version()).Append(", iOS ").Append(NSProcessInfo.ProcessInfo.OperatingSystemVersionString)
                .Append(", ").AppendLine(Runtime.Arch == Arch.SIMULATOR ? "simulator" : "device")
                .Append("Thread: ").AppendLine(Environment.CurrentManagedThreadId.ToString())
                .AppendLine(report)
                .AppendLine()
                .ToString();
            Console.Error.WriteLine($"ASync: {what}: {report}");
            lock (Gate)
            {
                var directory = Path.Combine(Home(), "Documents");
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, FileName);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Delete(path); // keep it readable
                File.AppendAllText(path, text);
            }
        }
        catch (Exception) { /* nothing more to do while going down */ }
    }

    private static string Home() =>
        NSFileManager.HomeDirectory is { Length: > 0 } home ? home : Environment.GetEnvironmentVariable("HOME") ?? "/";

    private static string Version()
    {
        try { return NSBundle.MainBundle.ObjectForInfoDictionary("CFBundleVersion")?.ToString() ?? "?"; }
        catch (Exception) { return "?"; }
    }
}
