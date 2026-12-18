using CoreFoundation;
using Foundation;
using UIKit;

namespace ASync.App.iOS;

/// <summary>
/// Settings → Blank screen: a black view over everything, the status bar and home indicator hidden (an OLED lights no pixel),
/// with the idle timer off, so the iPhone does not lock and the app stays in front: the only way iOS lets a sync run without a time
/// limit. Its hint goes after a few seconds; a tap shows it again, a tap while it shows leaves.
/// </summary>
internal sealed class BlankScreen(string hint) : UIViewController
{
    private static readonly TimeSpan HintTime = TimeSpan.FromSeconds(5);
    private static BlankScreen? _open;
    private UILabel? _label;
    private int _shown;

    public static bool IsOpen => _open is not null;

    public static void Show(string hint) => UIApplication.SharedApplication.InvokeOnMainThread(() =>
    {
        if (_open is not null || IosPlatform.Top() is not { } top) return;
        _open = new BlankScreen(hint) { ModalPresentationStyle = UIModalPresentationStyle.FullScreen, ModalTransitionStyle = UIModalTransitionStyle.CrossDissolve };
        UIApplication.SharedApplication.IdleTimerDisabled = true;
        top.PresentViewController(_open, true, null);
    });

    public static void Close() => UIApplication.SharedApplication.InvokeOnMainThread(() => _open?.DismissViewController(true, null));

    public override bool PrefersStatusBarHidden() => true;

    public override bool PrefersHomeIndicatorAutoHidden => true;

    public override void ViewDidLoad()
    {
        base.ViewDidLoad();
        View!.BackgroundColor = UIColor.Black;
        _label = new UILabel
        {
            Text = hint,
            TextColor = UIColor.Gray,
            Lines = 0,
            TextAlignment = UITextAlignment.Center,
            TranslatesAutoresizingMaskIntoConstraints = false,
        };
        View.AddSubview(_label);
        var guide = View.SafeAreaLayoutGuide;
        NSLayoutConstraint.ActivateConstraints(
        [
            _label.LeadingAnchor.ConstraintEqualTo(guide.LeadingAnchor, 24),
            _label.TrailingAnchor.ConstraintEqualTo(guide.TrailingAnchor, -24),
            _label.CenterYAnchor.ConstraintEqualTo(guide.CenterYAnchor),
        ]);
        View.AddGestureRecognizer(new UITapGestureRecognizer(() =>
        {
            if (_label.Hidden) ShowHint();
            else Close();
        }));
        ShowHint();
    }

    private void ShowHint()
    {
        var shown = ++_shown;
        _label!.Hidden = false;
        DispatchQueue.MainQueue.DispatchAfter(new DispatchTime(DispatchTime.Now, HintTime), () =>
        {
            if (shown == _shown) _label.Hidden = true;
        });
    }

    /// <summary>However it went away: the iPhone may lock by itself again.</summary>
    public override void ViewDidDisappear(bool animated)
    {
        base.ViewDidDisappear(animated);
        if (!IsBeingDismissed) return; // only covered by something
        UIApplication.SharedApplication.IdleTimerDisabled = false;
        if (ReferenceEquals(_open, this)) _open = null;
    }
}
