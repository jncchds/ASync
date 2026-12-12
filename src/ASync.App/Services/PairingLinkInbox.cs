using System.ComponentModel;
using ASync.App.ViewModels;
using ASync.Contracts;

namespace ASync.App.Services;

/// <summary>
/// The <c>async://pair?s=…&amp;c=…</c> links the system hands the app (opened from another app, a QR reader, or the link
/// that launched it): kept until the shell shows the enrollment form (a cold start first connects to the agent), then
/// put into it; a link arriving when the device is enrolled already is dropped with a message (of no use then). Other URLs are ignored.
/// </summary>
public sealed class PairingLinkInbox
{
    private readonly Lock _gate = new();
    private string? _pending;
    private ShellViewModel? _shell;

    /// <summary>Keeps a pairing link for the shell; false for any other URL.</summary>
    public bool Offer(string link)
    {
        if (!link.StartsWith("async:", StringComparison.OrdinalIgnoreCase)) return false;
        lock (_gate) _pending = link;
        return true;
    }

    public bool HasPending
    {
        get { lock (_gate) return _pending is not null; }
    }

    /// <summary>Delivers to this shell from now on, whenever its page changes (on the UI thread, where the shell raises it).</summary>
    public void Attach(ShellViewModel shell)
    {
        if (_shell == shell) return;
        _shell = shell;
        shell.PropertyChanged += OnShellChanged;
        if (HasPending) Deliver(shell); // the form may be shown already
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Page) && HasPending) Deliver(_shell);
    }

    /// <summary>
    /// Fills the enrollment form with the pending link (on the UI thread). True when it was used. The link stays while there
    /// is no shell or it is still connecting to the agent; it is dropped when the device is enrolled already.
    /// </summary>
    public bool Deliver(ShellViewModel? shell)
    {
        if (shell is null) return false;
        string link;
        lock (_gate)
        {
            if (_pending is null) return false;
            if (shell.Page is not (EnrollViewModel or DashboardViewModel)) return false; // not decided yet: wait for the page
            link = _pending;
            _pending = null;
        }
        if (shell.Page is EnrollViewModel) return shell.Enroll.ApplyLink(link);
        if (PairingLink.TryParse(link, out _, out _))
            shell.ShowMessage($"This {shell.Platform.DeviceNoun} is already added to your ASync server. To use the link, sign out in Settings first.", error: true);
        return false;
    }
}
