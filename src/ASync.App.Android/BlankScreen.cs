using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace ASync.App.Android;

/// <summary>
/// Settings → Blank screen: a black window over everything, system bars included (an OLED lights no pixel), that keeps the phone
/// awake with the app in front. Its hint goes after a few seconds; a tap shows it again, a tap while it shows (or Back) leaves.
/// </summary>
internal static class BlankScreen
{
    private static readonly TimeSpan HintTime = TimeSpan.FromSeconds(5);
    private static Dialog? _open;

    public static bool IsOpen => _open is { IsShowing: true };

    public static void Show(Activity activity, string hint) => activity.RunOnUiThread(() =>
    {
        if (IsOpen || activity.IsFinishing) return;
        var dialog = new Dialog(activity, global::Android.Resource.Style.ThemeBlackNoTitleBarFullScreen);
        var text = new TextView(activity) { Text = hint, Gravity = GravityFlags.Center, TextSize = 16 };
        text.SetTextColor(Color.Gray);
        text.SetBackgroundColor(Color.Black);
        text.SetPadding(48, 48, 48, 48);
        var handler = new Handler(Looper.MainLooper!);
        void ShowHint()
        {
            text.Text = hint;
            handler.RemoveCallbacksAndMessages(null);
            handler.PostDelayed(() => text.Text = "", (long)HintTime.TotalMilliseconds);
        }
        text.Click += (_, _) =>
        {
            if (text.Text is { Length: > 0 }) dialog.Dismiss();
            else ShowHint();
        };
        dialog.SetContentView(text, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        dialog.DismissEvent += (_, _) =>
        {
            handler.RemoveCallbacksAndMessages(null);
            if (ReferenceEquals(_open, dialog)) _open = null;
        };
        if (dialog.Window is { } window)
        {
            window.AddFlags(WindowManagerFlags.KeepScreenOn);
            if (window.Attributes is { } look)
            {
                look.ScreenBrightness = 0.01f; // this window only: LCDs have a backlight
                if (OperatingSystem.IsAndroidVersionAtLeast(28)) look.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.ShortEdges;
                window.Attributes = look;
            }
        }
        _open = dialog;
        dialog.Show();
        HideBars(dialog.Window);
        ShowHint();
    });

    /// <summary>The activity goes away: its window goes with it.</summary>
    public static void Close()
    {
        _open?.Dismiss();
        _open = null;
    }

    private static void HideBars(global::Android.Views.Window? window)
    {
        if (window is null) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (window.InsetsController is not { } bars) return;
            bars.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            bars.Hide(WindowInsets.Type.SystemBars());
            return;
        }
#pragma warning disable CA1422 // the only way before Android 11
        window.DecorView.SystemUiFlags = SystemUiFlags.ImmersiveSticky | SystemUiFlags.HideNavigation | SystemUiFlags.Fullscreen
                                         | SystemUiFlags.LayoutStable | SystemUiFlags.LayoutHideNavigation | SystemUiFlags.LayoutFullscreen;
#pragma warning restore CA1422
    }
}
