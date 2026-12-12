using System.Collections.ObjectModel;
using ASync.Agent.Control;
using ASync.App.Services;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>Photos, Contacts and Calendars folders: what they back up here, and restoring a snapshot into the phone.</summary>
public sealed partial class FolderViewModel
{
    /// <summary>What a Photos folder backs up here ("All photos and videos", "2 albums: …").</summary>
    [ObservableProperty] public partial string? MediaText { get; private set; }

    /// <summary>What its last backup holds ("1,204 photos, 37 videos · 6.1 GB").</summary>
    [ObservableProperty] public partial string? MediaCountsText { get; private set; }

    /// <summary>ASync may not read the photos (or only some): what to do about it, or null.</summary>
    [ObservableProperty] public partial string? PhotoAccessText { get; private set; }

    public string ChooseCollectionsText => Kind == FolderKind.Calendars ? "Calendars…" : "Contacts…";

    /// <summary>The Photos screen: the permission's explanation while it is missing, then all photos or chosen albums.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task ChoosePhotos()
    {
        var dialog = SelectionViewModel.ForPhotos(shell, Name, _folder.Media, selection => RunAsync((s, ct) => s.SetMediaAsync(Id, selection, ct)!));
        shell.Push(dialog);
        await dialog.LoadAsync();
    }

    /// <summary>The Contacts or Calendars screen: the permission's explanation while it is missing, then everything or chosen ones.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task ChooseCollections()
    {
        var dialog = SelectionViewModel.ForCollections(shell, Kind, Name, _folder.Collections,
            selection => RunAsync((s, ct) => s.SetCollectionsAsync(Id, selection, ct)!));
        shell.Push(dialog);
        await dialog.LoadAsync();
    }

    // ── Restore into the phone ────────────────────────────────────────────────

    [ObservableProperty] public partial bool RestoreRunning { get; private set; }
    [ObservableProperty] public partial string? RestoreText { get; private set; }
    [ObservableProperty] public partial double RestorePercent { get; private set; }

    public string RestoreButtonText => IsCollection ? $"Restore into the {CollectionTexts.Noun(Kind)}…" : "Restore into the library…";

    public string RestoreQuestion => IsCollection ? "Restore which snapshot, and into which " + (Kind == FolderKind.Calendars ? "calendar?" : "account?")
        : "Restore which snapshot into the library?";

    public string RestoreHint => IsCollection
        ? (Kind == FolderKind.Calendars ? "Events already in the calendar are skipped; nothing on the phone is changed or deleted."
            : "Contacts already in the account are skipped; nothing on the phone is changed or deleted.")
        : "Photos still on the phone are skipped. An older snapshot brings back what was deleted since.";

    /// <summary>The snapshots to choose from (newest first), while <see cref="ChoosingRestore"/>.</summary>
    public ObservableCollection<RestoreChoice> RestoreChoices { get; } = [];

    /// <summary>Where a restore imports to: the original accounts / calendars, or one of the phone's.</summary>
    public ObservableCollection<RestoreTarget> RestoreTargets { get; } = [];

    [ObservableProperty] public partial RestoreTarget? SelectedTarget { get; set; }

    public bool ChoosesTarget => IsCollection && ChoosingRestore;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChoosesTarget))]
    public partial bool ChoosingRestore { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmRestoreCommand))]
    public partial RestoreChoice? SelectedRestore { get; set; }

    private bool CanRestorePhotos() => !Working && !RestoreRunning && CanImport && (_folder.LastResult is not null || IsCollection);

    /// <summary>Restore into the library: first which snapshot (this phone's newest preselected; an older one brings back what was deleted since).</summary>
    [RelayCommand(CanExecute = nameof(CanRestorePhotos))]
    private Task RestorePhotos() => RunAsync(async (session, ct) =>
    {
        var snapshots = IsCollection ? await session.CollectionSnapshotsAsync(Id, ct) : await session.MediaSnapshotsAsync(Id, ct);
        if (snapshots.Count == 0) return $"\"{Name}\" has no snapshots yet.";
        RestoreChoices.Clear();
        var now = shell.Time.GetUtcNow();
        foreach (var s in snapshots) RestoreChoices.Add(new RestoreChoice(s, now));
        SelectedRestore = RestoreChoices.FirstOrDefault(c => c.Snapshot.Mine) ?? RestoreChoices[0];
        if (IsCollection)
        {
            RestoreTargets.Clear();
            RestoreTargets.Add(new RestoreTarget(null, Kind == FolderKind.Calendars ? "The calendars they came from" : "The accounts they came from"));
            try
            {
                var list = await session.CollectionListAsync(Kind, ct);
                foreach (var c in list.Collections.Where(c => !c.ReadOnly))
                    RestoreTargets.Add(new RestoreTarget(c.Id, c.Account is { Length: > 0 } a ? $"{c.Name} ({a})" : c.Name));
            }
            catch (Exception e) when (AgentErrors.IsTransient(e)) { }
            SelectedTarget = RestoreTargets[0];
        }
        ChoosingRestore = true;
        return null;
    });

    private bool CanConfirmRestore() => SelectedRestore is not null;

    [RelayCommand(CanExecute = nameof(CanConfirmRestore))]
    private async Task ConfirmRestore()
    {
        var chosen = SelectedRestore!.Snapshot.Id;
        var target = SelectedTarget?.Id;
        ChoosingRestore = false;
        if (!IsCollection)
        {
            await RunAsync((s, ct) => s.RestoreMediaAsync(Id, chosen, ct)!);
            return;
        }
        // Adding contacts or events is asked only now, for the restore.
        if (CollectionAccess is { CanWrite: false } access && !await BusyFlag.Run(b => Working = b, () => AskWriteAsync(access)))
        {
            shell.ShowMessage($"ASync may not add {CollectionTexts.Noun(Kind)}: allow it to restore (in the app's settings if the question no longer appears).", error: true);
            return;
        }
        await RunAsync((s, ct) => s.RestoreCollectionsAsync(Id, chosen, target, ct)!);
    }

    /// <summary>Asks for the permission to add and waits for the answer (at most a minute).</summary>
    private static async Task<bool> AskWriteAsync(ICollectionAccess access)
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged() => answered.TrySetResult();
        access.Changed += OnChanged;
        try
        {
            access.RequestWrite();
            if (!access.CanWrite) await Task.WhenAny(answered.Task, Task.Delay(TimeSpan.FromMinutes(1)));
            return access.CanWrite;
        }
        finally { access.Changed -= OnChanged; }
    }

    [RelayCommand]
    private void CancelRestore() => ChoosingRestore = false;

    /// <summary>The agent's restore into the library, when it is this folder's.</summary>
    public void UpdateRestore(MediaRestoreDto? restore)
    {
        if (restore is null || restore.FolderId != Id)
        {
            RestoreRunning = false;
            RestoreText = null;
        }
        else
        {
            // Progress and text first, the running flag last: whoever reacts to RestoreRunning sees the matching numbers.
            RestorePercent = restore.Total > 0 ? 100.0 * restore.Done / restore.Total : 0;
            var into = IsCollection ? $"the {CollectionTexts.Noun(Kind)}" : "the photo library";
            RestoreText = restore.Running
                ? $"Restoring snapshot {restore.Snapshot} into {into}: {restore.Done} of {restore.Total} ({restore.Restored} restored, {restore.Skipped} already there)"
                : $"Restore of snapshot {restore.Snapshot}: {restore.Message}";
            RestoreRunning = restore.Running;
        }
        RestorePhotosCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Where a Contacts or Calendars restore imports to: <paramref name="Id"/> null = each into the one it came from.</summary>
public sealed record RestoreTarget(string? Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A snapshot in the restore's choice: "Today 06:53 · Pixel 8 · 22 files".</summary>
public sealed record RestoreChoice(MediaSnapshotDto Snapshot, DateTimeOffset Now)
{
    public string Label => $"{Format.Ago(Snapshot.Time, Now)} ({Snapshot.Time.ToLocalTime():yyyy-MM-dd HH:mm}) · {(Snapshot.Mine ? "this phone" : Snapshot.Device ?? "another device")} · " +
                           $"{Snapshot.Files} files · {Snapshot.ShortId}";
}
