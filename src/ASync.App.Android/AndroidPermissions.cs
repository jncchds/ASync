using Android;
using Android.App;
using Android.Content;
using Android.Net;
using Android.Util;
using ASync.App.Services;
using Settings = Android.Provider.Settings;
using Uri = Android.Net.Uri;

namespace ASync.App.Android;

/// <summary>A permission switch told about changes by <see cref="MainActivity"/> (a question answered, the app back from the settings).</summary>
public abstract class AndroidPermissionSwitch : IPermissionSwitch
{
    protected static Context Context => global::Android.App.Application.Context;

    public abstract bool Allowed { get; }
    public abstract void Request();
    public abstract void OpenSettings();

    public event Action? Changed;

    public void NotifyChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception e) { Log.Warn("ASync", $"A permission listener failed: {e.Message}"); }
    }

    protected static void Open(Intent intent)
    {
        intent.AddFlags(ActivityFlags.NewTask);
        try { Context.StartActivity(intent); }
        catch (ActivityNotFoundException) { OpenAppDetails(); }
    }

    protected static void OpenAppDetails()
    {
        var intent = new Intent(Settings.ActionApplicationDetailsSettings, Uri.Parse($"package:{Context.PackageName}"));
        intent.AddFlags(ActivityFlags.NewTask);
        Context.StartActivity(intent);
    }

    /// <summary>The switches of this phone's Android version, for Settings → Permissions.</summary>
    public static IReadOnlyList<SystemPermission> All { get; } = Build();

    private static List<SystemPermission> Build()
    {
        var all = new List<SystemPermission>
        {
            new("NotificationsPermission", "Notifications", "Allow this to hear when a folder fails or has conflicts.",
                "Android asks before an app may show notifications. ASync notifies only about folders that fail to sync or have " +
                "conflicts, the reminder when nothing synced for days, and transfers running in the background; turn the first " +
                "off under This app.",
                AndroidNotificationAccess.Instance),
            new("BackgroundData", "Background data", "Allow this to sync on mobile data while Data Saver is on.",
                "With Android's Data Saver on, apps may not use mobile data in the background: folders would sync on mobile data only " +
                "while ASync is open. \"Unrestricted data\" lets ASync sync anyway; Wi-Fi-only folders still wait for Wi-Fi. Shown " +
                "as allowed while Data Saver is off.",
                AndroidBackgroundData.Instance),
        };
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            all.Add(new("KeepPermissions", "Keep permissions", "Allow this to keep its permissions while you don't open the app.",
                "Android takes permissions back from apps not opened for a few months and pauses them. ASync works in the background " +
                "and is rarely opened, so its backups of photos, contacts and calendars would stop. Turn off \"Pause app activity if " +
                "unused\" (or \"Remove permissions if app isn't used\") on ASync's page.",
                AndroidKeepPermissions.Instance));
        return all;
    }

    /// <summary>Every switch reads again (the app came back to the front).</summary>
    public static void NotifyAll()
    {
        AndroidNotificationAccess.Instance.NotifyChanged();
        AndroidBackgroundData.Instance.NotifyChanged();
        AndroidKeepPermissions.Instance.NotifyChanged();
    }
}

/// <summary>
/// The permission to show notifications: POST_NOTIFICATIONS on Android 13+ (asked with request code <see cref="RequestCode"/>);
/// before 13 there is no question, only the app's notification settings, where they may have been turned off.
/// </summary>
public sealed class AndroidNotificationAccess : AndroidPermissionSwitch
{
    public static readonly AndroidNotificationAccess Instance = new();
    public const int RequestCode = 1;

    public override bool Allowed => Context.GetSystemService(Context.NotificationService) is NotificationManager manager && manager.AreNotificationsEnabled();

    public override void Request()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            OpenSettings();
            return;
        }
        if (MainActivity.Current is not { } activity) return;
        activity.RunOnUiThread(() => activity.RequestPermissions([Manifest.Permission.PostNotifications], RequestCode));
    }

    public override void OpenSettings()
    {
        var intent = new Intent(Settings.ActionAppNotificationSettings);
        intent.PutExtra(Settings.ExtraAppPackage, Context.PackageName);
        Open(intent);
    }
}

/// <summary>
/// Background data with Data Saver on: ConnectivityManager.RestrictBackgroundStatus (Android 7+). Whether ASync is on the
/// "Unrestricted data" list shows only while Data Saver is on; off, nothing is held back and the row says allowed.
/// </summary>
public sealed class AndroidBackgroundData : AndroidPermissionSwitch
{
    public static readonly AndroidBackgroundData Instance = new();

    public override bool Allowed =>
        Context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager
        || manager.RestrictBackgroundStatus != RestrictBackgroundStatus.Enabled;

    public override void Request() => OpenSettings();

    public override void OpenSettings() =>
        Open(new Intent(Settings.ActionIgnoreBackgroundDataRestrictionsSettings, Uri.Parse($"package:{Context.PackageName}")));
}

/// <summary>
/// Permissions kept while the app is unused (Android 11+'s auto-revoke, 12+'s app hibernation): exempt when
/// PackageManager.IsAutoRevokeWhitelisted. The switch is on the app's page (Android 12+) or its permissions page (11).
/// </summary>
public sealed class AndroidKeepPermissions : AndroidPermissionSwitch
{
    public static readonly AndroidKeepPermissions Instance = new();

    public override bool Allowed => !OperatingSystem.IsAndroidVersionAtLeast(30) || Context.PackageManager?.IsAutoRevokeWhitelisted == true;

    public override void Request() => OpenSettings();

    public override void OpenSettings()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(31) || !OperatingSystem.IsAndroidVersionAtLeast(30)) OpenAppDetails();
        else Open(new Intent("android.intent.action.AUTO_REVOKE_PERMISSIONS", Uri.Parse($"package:{Context.PackageName}")));
    }
}
