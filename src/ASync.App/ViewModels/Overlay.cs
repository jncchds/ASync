namespace ASync.App.ViewModels;

/// <summary>
/// A view model on <see cref="ShellViewModel"/>'s overlay stack: a cover (Settings, New folder, Log) takes the page's
/// place below the top bar, a dialog sits over everything.
/// </summary>
public interface IOverlay
{
    bool IsDialog => false;

    /// <summary>Called once when it leaves the stack (closed, cancelled, the back button or replaced): clean up here.</summary>
    void OnClosed() { }
}
