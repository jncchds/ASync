using ASync.App.Services;
using CoreFoundation;
using Foundation;
using Network;
using UIKit;

namespace ASync.App.iOS;

/// <summary>
/// iOS 14's local network permission, which a server on the home network needs (without it connections to it fail with no clear
/// reason). iOS has no call that reads it, so a probe tells: the app advertises a Bonjour service (<see cref="ServiceType"/>, listed
/// in Info.plist's NSBonjourServices) and browses for it. Found = allowed; the browser waiting with DNS error -65570
/// (kDNSServiceErr_PolicyDenied) = refused. The first probe shows iOS's question, so it runs only when the person taps Allow;
/// once it ran, each return to the app probes again quietly (iOS asks only once), to follow a change in Settings.
/// </summary>
public sealed class IosLocalNetwork : IPermissionSwitch
{
    public static readonly IosLocalNetwork Instance = new();

    public const string ServiceType = "_asyncprobe._tcp";
    private const string Key = "LocalNetworkPermission";
    private const int PolicyDenied = -65570;
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private NWListener? _listener;
    private NWBrowser? _browser;
    private Timer? _timeout;

    /// <summary>"allowed", "denied", or null before the first probe.</summary>
    private static string? Stored
    {
        get => NSUserDefaults.StandardUserDefaults.StringForKey(Key);
        set => NSUserDefaults.StandardUserDefaults.SetString(value ?? "", Key);
    }

    public bool Allowed => Stored == "allowed";

    public void Request()
    {
        if (Stored == "denied") OpenSettings(); // iOS asks once; afterwards only Settings › ASync › Local Network
        else Probe();
    }

    public void OpenSettings() => UIApplication.SharedApplication.InvokeOnMainThread(() =>
    {
        if (NSUrl.FromString(UIApplication.OpenSettingsUrlString) is { } url)
            UIApplication.SharedApplication.OpenUrl(url, new UIApplicationOpenUrlOptions(), null);
    });

    public event Action? Changed;

    /// <summary>The app came to the front: probes again when it was probed before (no question then).</summary>
    public void AppActive()
    {
        if (!string.IsNullOrEmpty(Stored)) Probe();
    }

    private void Probe()
    {
        lock (_gate)
        {
            if (_browser is not null) return; // one at a time
            var queue = new DispatchQueue("ua.pp.chds.async.localnetwork");
            var listener = NWListener.Create(NWParameters.CreateTcp());
            if (listener is null) return;
            listener.SetQueue(queue);
            if (NWAdvertiseDescriptor.CreateBonjourService(UIDevice.CurrentDevice.IdentifierForVendor?.AsString() ?? "ASync", ServiceType) is { } advertised)
                listener.SetAdvertiseDescriptor(advertised);
            listener.SetNewConnectionHandler(c => c.Cancel());
            listener.Start();

            var browser = new NWBrowser(NWBrowserDescriptor.CreateBonjourService(ServiceType, null), NWParameters.CreateTcp());
            browser.SetDispatchQueue(queue);
            // Refused, iOS puts the browser in its waiting state (not in .NET's NWBrowserState) with this error: the error alone tells.
            browser.SetStateChangesHandler((_, error) =>
            {
                if (error is { ErrorDomain: NWErrorDomain.Dns, ErrorCode: PolicyDenied }) Done("denied");
            });
            browser.IndividualChangesDelegate = (_, added) =>
            {
                if (added is not null) Done("allowed");
            };
            _listener = listener;
            _browser = browser;
            browser.Start();
            _timeout = new Timer(_ => Done(null), null, GiveUp, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Ends the probe; <paramref name="answer"/> null: no answer in time (the question still open, say), nothing learnt.</summary>
    private void Done(string? answer)
    {
        lock (_gate)
        {
            _browser?.Cancel();
            _listener?.Cancel();
            _timeout?.Dispose();
            (_browser, _listener, _timeout) = (null, null, null);
        }
        if (answer is null || answer == Stored) return;
        Stored = answer;
        Changed?.Invoke();
    }

    /// <summary>The row of Settings → Permissions.</summary>
    public static readonly SystemPermission Permission = new("LocalNetwork", IosPermissionTexts.LocalNetworkTitle,
        IosPermissionTexts.LocalNetworkBrief, IosPermissionTexts.LocalNetworkInfo, Instance);
}
