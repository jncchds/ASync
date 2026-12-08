namespace ASync.App.ViewModels;

public static class BusyFlag
{
    /// <summary>Runs <paramref name="work"/> with a view model's busy flag set, cleared again when it ends or throws.</summary>
    public static async Task<T> Run<T>(Action<bool> busy, Func<Task<T>> work)
    {
        busy(true);
        try { return await work(); }
        finally { busy(false); }
    }

    public static Task Run(Action<bool> busy, Func<Task> work) => Run(busy, async () =>
    {
        await work();
        return true;
    });
}
