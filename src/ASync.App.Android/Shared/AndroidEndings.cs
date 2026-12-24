namespace ASync.App.Android;

/// <summary>
/// Android's numbers for why it ended the app (<c>ApplicationExitInfo</c>, Android 11) and why it stopped a background job
/// (<c>WorkInfo</c>/<c>JobParameters</c>), in words for the log. Plain C#, tested on Linux.
/// </summary>
public static class AndroidEndings
{
    /// <summary>Something ASync did wrong, not Android or the person closing it: worth a line in the server's log.</summary>
    public static bool IsWrong(int reason) => reason is 4 or 5 or 6 or 7 or 9;

    public static string Exit(int reason) => reason switch
    {
        1 => "it ended itself",
        2 => "the system killed it",
        3 => "Android needed the memory for other apps, which is normal",
        4 => "it crashed",
        5 => "it crashed in native code",
        6 => "it did not respond",
        7 => "it failed to start",
        8 => "one of its permissions was changed",
        9 => "it used too much battery, processor time or memory",
        10 => "it was closed or stopped by the person",
        11 => "the phone's user was stopped",
        12 => "something it depends on ended",
        14 => "Android froze it and then closed it",
        15 => "the app was changed or disabled",
        16 => "the app was updated",
        _ => $"Android gave no reason ({reason})",
    };

    public static string Stop(int reason) => reason switch
    {
        -128 => "the time for foreground services is used up",
        1 => "cancelled by ASync",
        2 => "Android needed the slot for something more important",
        3 => "the time for a background job was over",
        4 => "Android saves power or the phone got hot",
        5 => "the battery is low",
        6 => "no longer charging",
        7 => "the network it needs is gone",
        8 => "the phone is in use",
        9 => "storage is low",
        10 => "today's background time for ASync is used up",
        11 => "the app's background work is restricted in Android's settings",
        12 => "ASync was not opened for long",
        13 => "stopped by the person",
        14 => "the system stopped it",
        15 => "Android expected the app to be opened later",
        _ => $"Android gave no reason ({reason})",
    };
}
