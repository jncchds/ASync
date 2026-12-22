using ASync.Client.Core;
using CoreLocation;

namespace ASync.App.iOS;

/// <summary>
/// "Wake ASync when this iPhone moves" (Settings, off unless the person turns it on): iOS's significant-change location service starts
/// or resumes the app when the phone has moved some hundred metres, a chance to sync iOS gives beside its background slots. Only the
/// fact that it moved is used: the position is neither read, kept nor sent. Needs the location permission "Always".
/// </summary>
internal sealed class MoveWake : CLLocationManagerDelegate
{
    public static readonly MoveWake Instance = new();
    private static readonly NSObject Main = new();

    private CLLocationManager? _manager;
    private volatile IosLocationStatus _status = IosLocationStatus.NotDetermined;

    public IosLocationStatus Status => _status;

    /// <summary>At every launch when it is on: iOS tells a new manager about the movement that started the app.</summary>
    public void Apply(bool on, bool ask) => Main.BeginInvokeOnMainThread(() =>
    {
        if (!on)
        {
            _manager?.StopMonitoringSignificantLocationChanges();
            _manager?.Dispose();
            _manager = null;
            return;
        }
        _manager ??= new CLLocationManager { Delegate = this };
        Read(_manager);
        if (ask && _status is IosLocationStatus.NotDetermined or IosLocationStatus.WhileUsing) _manager.RequestAlwaysAuthorization();
        if (CLLocationManager.SignificantLocationChangeMonitoringAvailable) _manager.StartMonitoringSignificantLocationChanges();
    });

    private void Read(CLLocationManager manager) => _status = manager.AuthorizationStatus switch
    {
        CLAuthorizationStatus.NotDetermined => IosLocationStatus.NotDetermined,
        CLAuthorizationStatus.AuthorizedAlways => IosLocationStatus.Always,
        CLAuthorizationStatus.AuthorizedWhenInUse => IosLocationStatus.WhileUsing,
        _ => IosLocationStatus.Denied,
    };

    public override void DidChangeAuthorization(CLLocationManager manager)
    {
        Read(manager);
        IosBackground.Services.RaiseChanged();
    }

    public override void LocationsUpdated(CLLocationManager manager, CLLocation[] locations) => IosBackground.Moved();

    public override void Failed(CLLocationManager manager, NSError error) => Console.WriteLine($"ASync: movement wake-up: {error.LocalizedDescription}");
}
