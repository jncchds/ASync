using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>
/// The albums, accounts or calendars of a <see cref="SelectionViewModel"/> to tick, in a dialog of its own over it, so the
/// list is the only thing that scrolls there. Ticks change the owner's choices at once; Cancel (or the back button) puts back
/// what was ticked when it opened, Done keeps them.
/// </summary>
public sealed partial class SelectionListViewModel(SelectionViewModel owner, ShellViewModel shell) : ObservableObject, IOverlay
{
    private readonly HashSet<string> _before = [.. owner.Choices.Where(c => c.IsChecked).Select(c => c.Id)];
    private bool _done;

    public SelectionViewModel Owner => owner;

    [RelayCommand]
    private void Done()
    {
        _done = true;
        shell.Close(this);
    }

    [RelayCommand]
    private void Cancel() => shell.Close(this);

    bool IOverlay.IsDialog => true;

    void IOverlay.OnClosed()
    {
        if (_done) return;
        foreach (var choice in owner.Choices) choice.IsChecked = _before.Contains(choice.Id);
    }
}
