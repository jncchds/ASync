using Android;
using Android.App;
using Android.Content;
using Android.Util;
using ASync.App.Services;
using Settings = Android.Provider.Settings;

namespace ASync.App.Android;

/// <summary>
/// The permission to show notifications: POST_NOTIFICATIONS on Android 13+ (asked with request code <see cref="RequestCode"/>);
/// before 13 there is no question, only the app's notification settings, where they may have been turned off.
/// </summary>
public sealed class AndroidNotificationAccess : INotificationAccess
{
    public static readonly AndroidNotificationAccess Instance = new();
    public const int RequestCode = 1;

    private static Context Context => global::Android.App.Application.Context;

    public bool Allowed => Context.GetSystemService(Context.NotificationService) is NotificationManager manager && manager.AreNotificationsEnabled();

    public void Request()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            OpenSettings();
            return;
        }
        if (MainActivity.Current is not { } activity) return;
        activity.RunOnUiThread(() => activity.RequestPermissions([Manifest.Permission.PostNotifications], RequestCode));
    }

    public void OpenSettings()
    {
        var intent = new Intent(Settings.ActionAppNotificationSettings);
        intent.PutExtra(Settings.ExtraAppPackage, Context.PackageName);
        intent.AddFlags(ActivityFlags.NewTask);
        Context.StartActivity(intent);
    }

    public event Action? Changed;

    /// <summary>The question was answered, or the app came back from the settings.</summary>
    public void NotifyChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception e) { Log.Warn("ASync", $"A notification-permission listener failed: {e.Message}"); }
    }
}
