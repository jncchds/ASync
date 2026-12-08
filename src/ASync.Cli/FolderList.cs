using ASync.Contracts;

namespace ASync.Cli;

/// <summary>One folder as <c>status</c> and <c>folders</c> print it, from the server's list or the running agent's.</summary>
internal sealed record FolderLine(int Id, string Name, SyncMode Mode, MirrorDirection? Direction, int IntervalMinutes, string LocalPath,
    IReadOnlyList<string> Notes, string? Activity = null);

internal static class FolderList
{
    public static void Print(IReadOnlyList<FolderLine> folders, TextWriter output)
    {
        if (folders.Count == 0)
        {
            output.WriteLine("No folders yet: assign some to this device in the web UI.");
            return;
        }
        output.WriteLine();
        foreach (var f in folders)
        {
            var mode = f.Mode == SyncMode.Mirror ? $"Mirror {f.Direction}" : f.Mode.ToString();
            var notes = f.Notes.Count > 0 ? $"  ({string.Join(", ", f.Notes)})" : "";
            output.WriteLine($"  [{f.Id}] {f.Name,-24} {mode,-16} every {f.IntervalMinutes} min  {f.LocalPath}{notes}");
            if (f.Activity is { } activity) output.WriteLine($"        {activity}");
        }
    }
}
