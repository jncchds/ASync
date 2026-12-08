using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>Where a folder lives on this device, what it ignores here, and leaving it.</summary>
public sealed partial class FolderViewModel
{
    [RelayCommand(CanExecute = nameof(HasLocalPath))]
    private Task OpenFolder() => shell.Platform.OpenFolderAsync(_folder.LocalPath);

    /// <summary>Choose or change the folder's local path (<see cref="LocalFolderViewModel.ChooseAsync"/>).</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task ChooseFolder() => LocalFolderViewModel.ChooseAsync(shell, $"Where \"{Name}\" syncs on this {shell.Platform.DeviceNoun}",
        HasLocalPath ? _folder.LocalPath : null, SetPathAsync);

    /// <summary>Sets the folder's local path; a document tree it replaces gives its permission back.</summary>
    public async Task<bool> SetPathAsync(string path)
    {
        var previous = _folder.LocalPath;
        if (!await RunAsync((s, ct) => s.SetPathAsync(Id, path, ct)!)) return false;
        if (previous.StartsWith("content://", StringComparison.Ordinal) && previous != path) shell.Platform.Storage?.ReleaseTree(previous);
        return true;
    }

    /// <summary>
    /// A document-tree folder whose real path ASync may use now (All files access granted): the offer to switch, which
    /// keeps the folder's sync state (the agent sees the same files: <c>FolderSyncer</c>'s rebase). Null otherwise.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitchToRealPath), nameof(SwitchText))]
    public partial string? RealPathOffer { get; private set; }

    public bool CanSwitchToRealPath => RealPathOffer is not null;

    public string SwitchText => RealPathOffer is { } p ? $"Use the real path {p}" : "";

    /// <summary>Looks again whether the switch can be offered (the permission may have changed).</summary>
    public void RefreshStorage()
    {
        string? offer = null;
        if (shell.Platform.Storage is { HasAllFilesAccess: true } storage && _folder.LocalPath.StartsWith("content://", StringComparison.Ordinal))
        {
            try
            {
                if (storage.RealPathOf(_folder.LocalPath) is { } real && Directory.Exists(real)) offer = real;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        RealPathOffer = offer;
    }

    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task SwitchToRealPath()
    {
        if (RealPathOffer is { } real) await SetPathAsync(real);
    }

    // ── What this device ignores ──────────────────────────────────────────────

    /// <summary>A Files folder with a local path.</summary>
    [ObservableProperty] public partial bool CanIgnore { get; private set; }

    /// <summary>This device's own patterns, short; null when there are none.</summary>
    [ObservableProperty] public partial string? IgnoreText { get; private set; }

    /// <summary>The ignore tree over this folder; Save sends the patterns to the agent (<c>set-excludes</c>).</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private void EditIgnored()
    {
        IgnoreViewModel? dialog = null;
        dialog = new IgnoreViewModel($"What \"{Name}\" ignores on this {shell.Platform.DeviceNoun}", _folder.LocalPath,
            _folder.FolderExcludes ?? [], _folder.DeviceExcludes ?? [],
            excludes => RunAsync((s, ct) => s.SetExcludesAsync(Id, excludes, ct)!),
            () => shell.Close(dialog!));
        shell.Push(dialog);
    }

    // ── Stop syncing here (leave the folder) ──────────────────────────────────

    /// <summary>The question before this device leaves the folder is shown.</summary>
    [ObservableProperty] public partial bool ConfirmingLeave { get; private set; }

    public string LeaveQuestion => $"Stop syncing \"{Name}\" on this {shell.Platform.DeviceNoun}?";

    public string LeaveHint => IsPhotos || IsCollection
        ? $"Nothing on this {shell.Platform.DeviceNoun} is deleted, and the backups on the server stay. To back it up here again, use Add to a folder."
        : "Its files stay, here and on the server; they just stop syncing. To sync it here again, use Add to a folder.";

    [RelayCommand]
    private void AskLeave() => ConfirmingLeave = true;

    [RelayCommand]
    private void CancelLeave() => ConfirmingLeave = false;

    /// <summary>The agent detaches this device (a folder already gone on the server counts as left); the card goes with the next status.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task ConfirmLeave()
    {
        var previous = _folder.LocalPath;
        if (!await RunAsync((s, ct) => s.LeaveFolderAsync(Id, ct)!)) return;
        ConfirmingLeave = false;
        // A document tree's permission is not needed any more (the in-app picker's paths have none).
        if (previous.StartsWith("content://", StringComparison.Ordinal)) shell.Platform.Storage?.ReleaseTree(previous);
    }
}
