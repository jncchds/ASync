using ASync.Agent.Control;
using ASync.App.Services;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>
/// One folder on this device: what it is doing, its last result and next run, Sync now, Pause and Unlock. The other parts
/// are in their own files: where it lives here and leaving it (<c>FolderViewModel.Membership.cs</c>), its run conditions
/// (<c>.Conditions.cs</c>) and restores into the phone (<c>.Restore.cs</c>).
/// </summary>
public sealed partial class FolderViewModel(ShellViewModel shell, int id) : ObservableObject
{
    private FolderStatusDto _folder = new() { FolderId = id };

    public int Id { get; } = id;

    [ObservableProperty] public partial string Name { get; private set; } = "";
    [ObservableProperty] public partial string ModeText { get; private set; } = "";
    [ObservableProperty] public partial string LocalPath { get; private set; } = "";
    [ObservableProperty] public partial bool HasLocalPath { get; private set; }
    /// <summary>A Mirror's direction after its path (" · ↑ this computer is the original"), or empty.</summary>
    [ObservableProperty] public partial string DirectionText { get; private set; } = "";
    [ObservableProperty] public partial bool Paused { get; private set; }
    [ObservableProperty] public partial bool Locked { get; private set; }
    /// <summary>End-to-end and not set up yet: this device can set it up (passphrase, recovery key).</summary>
    [ObservableProperty] public partial bool NeedsSetup { get; private set; }

    /// <summary>Locked but set up: the passphrase or recovery key unlocks it here.</summary>
    public bool CanBeUnlocked => Locked && !NeedsSetup;

    /// <summary>What the Locked and Not set up yet pills mean, behind the ⓘ next to them.</summary>
    public string? StateHint => CanBeUnlocked
        ? "Locked on this device: unlock it with the passphrase or the recovery key to back it up here."
        : NeedsSetup
            ? "End-to-end encrypted and not set up yet: choose its passphrase here (you get its recovery key once). Other devices then unlock it with the same passphrase."
            : null;
    [ObservableProperty] public partial Pill State { get; private set; } = new("", PillKind.Muted);

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    /// <summary>A sync or backup runs (not maintenance): Stop replaces Sync now.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial bool IsProgressIndeterminate { get; private set; }
    [ObservableProperty] public partial double ProgressPercent { get; private set; }
    [ObservableProperty] public partial string ProgressText { get; private set; } = "";
    [ObservableProperty] public partial string? CurrentFile { get; private set; }
    /// <summary>What the run is doing now ("Listing the storage (no sync state yet): 1,500 entries so far").</summary>
    [ObservableProperty] public partial string? ProgressStep { get; private set; }

    [ObservableProperty] public partial bool LastResultOk { get; private set; }
    [ObservableProperty] public partial string LastResultText { get; private set; } = "";
    [ObservableProperty] public partial string LastRunText { get; private set; } = "";
    [ObservableProperty] public partial string NextRunText { get; private set; } = "";

    /// <summary>What the server's overdue detection says (Overdue, Failing, a failed check).</summary>
    [ObservableProperty] public partial string? AlertText { get; private set; }

    /// <summary>A request of this folder is running (sync now, pause, a new path).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SyncNowCommand), nameof(TogglePauseCommand), nameof(ChooseFolderCommand), nameof(SwitchToRealPathCommand),
        nameof(SaveConditionsCommand), nameof(ChoosePhotosCommand), nameof(RestorePhotosCommand), nameof(ChooseCollectionsCommand),
        nameof(ConfirmLeaveCommand), nameof(EditIgnoredCommand))]
    public partial bool Working { get; private set; }

    /// <summary>Runs a request on the agent with <see cref="Working"/> set; false when it failed (shown at the top).</summary>
    private Task<bool> RunAsync(Func<IAgentSession, CancellationToken, Task<string?>> action) =>
        BusyFlag.Run(b => Working = b, () => shell.RunAsync(action));

    public string PauseText => Paused ? "Resume" : "Pause";

    /// <summary>The card's ⋯ menu: what is not one of its main buttons, the leaving last.</summary>
    [ObservableProperty] public partial IReadOnlyList<FolderAction> MoreActions { get; private set; } = [];

    // ── Dialogs: Stop syncing here, Conditions, Restore (their flags open and close them) ──

    private PanelDialog? _panel;

    private void ShowPanel(DialogPanel panel, bool show)
    {
        if (!show && _panel?.Panel != panel) return;
        _panel = PanelDialog.Toggle(shell, _panel?.Panel == panel ? _panel : null, show, this, panel, () => PanelClosed(panel));
    }

    private void PanelClosed(DialogPanel panel)
    {
        if (_panel?.Panel == panel) _panel = null;
        switch (panel)
        {
            case DialogPanel.Leave: ConfirmingLeave = false; break;
            case DialogPanel.Conditions: EditingConditions = false; break;
            case DialogPanel.Restore: ChoosingRestore = false; break;
        }
    }

    partial void OnConfirmingLeaveChanged(bool value) => ShowPanel(DialogPanel.Leave, value);
    partial void OnEditingConditionsChanged(bool value) => ShowPanel(DialogPanel.Conditions, value);
    partial void OnChoosingRestoreChanged(bool value) => ShowPanel(DialogPanel.Restore, value);

    [ObservableProperty] public partial FolderKind Kind { get; private set; }

    [ObservableProperty] public partial bool IsPhotos { get; private set; }

    /// <summary>A Contacts or Calendars folder: a selection of accounts or calendars instead of a local path.</summary>
    [ObservableProperty] public partial bool IsCollection { get; private set; }

    public bool NeedsPath => !HasLocalPath && !IsPhotos && !IsCollection;

    /// <summary>The buttons of a folder on disk (open, change): not for a Photos folder, which has a selection instead.</summary>
    public bool ShowFolderButtons => HasLocalPath && !IsPhotos && !IsCollection;

    /// <summary>Sync now / Back up now: a folder with a place on this device, or a Photos folder.</summary>
    public bool CanRunHere => HasLocalPath || IsPhotos || IsCollection;

    public string RunNowText => IsPhotos || IsCollection ? "Back up now" : "Sync now";

    /// <summary>Sync now / Back up now among the main actions: not while it waits to be unlocked or set up, nor while it runs (Stop then).</summary>
    public bool ShowRunNow => CanRunHere && !Locked && !IsRunning;

    /// <summary>
    /// The card's first line: where it lives here (and a Mirror's direction), or what a Photos, Contacts or Calendars folder
    /// backs up and its last snapshot's counts ("All photos and videos · 1,204 photos, 37 videos · 6.1 GB").
    /// </summary>
    /// <summary>The card shows <see cref="PlaceText"/> on one line until it is tapped.</summary>
    [ObservableProperty] public partial bool ShowFullPlace { get; set; }

    [RelayCommand]
    private void ToggleFullPlace() => ShowFullPlace = !ShowFullPlace;

    public string PlaceText => LocalPath + DirectionText + (MediaCountsText is { } counts ? $" · {counts}" : "");

    /// <summary>The card's status line: "5 min ago · 1 up, 0 down, 0 deleted · Next run in 55 min".</summary>
    [ObservableProperty] public partial string StatusLine { get; private set; } = "";

    /// <summary>A Photos, Contacts or Calendars folder: restored by importing into the phone.</summary>
    public bool CanImport => IsPhotos || IsCollection;

    private MediaAccess PhotoAccess => shell.Platform.Photos?.Access ?? MediaAccess.Unsupported;

    private ICollectionAccess? CollectionAccess => shell.Platform.CollectionAccess(Kind);

    public void Update(FolderStatusDto f)
    {
        _folder = f;
        Name = f.Name;
        ModeText = Format.FolderPill(f.Mode, f.Kind, f.Encryption);
        IsPhotos = f.Kind == FolderKind.Photos;
        Kind = f.Kind;
        IsCollection = f.Kind is FolderKind.Contacts or FolderKind.Calendars;
        MediaText = IsPhotos ? (f.Media ?? MediaSelectionDto.Everything).Describe() : null;
        MediaCountsText = f.MediaCounts is { } counts ? $"{Format.MediaCounts(counts.Photos, counts.Videos)} · {Format.Bytes(counts.Bytes)}"
            : IsCollection && f.CollectionCounts is { } items ? $"{CollectionTexts.Counts(f.Kind, items.Items, items.Collections)} · {Format.Bytes(items.Bytes)}"
            : null;
        PhotoAccessText = !IsPhotos ? null : PhotoAccess switch
        {
            MediaAccess.None => "ASync may not read the photos yet: open Photos… to allow it.",
            MediaAccess.Partial => shell.Platform.Photos?.Texts.CardPartial,
            MediaAccess.Unsupported => $"This {shell.Platform.DeviceNoun} has no photo library: Photos folders are backed up by phones.",
            _ => null,
        };
        if (IsCollection)
            PhotoAccessText = (CollectionAccess?.Access ?? MediaAccess.Unsupported) switch
            {
                MediaAccess.None => $"ASync may not read the {CollectionTexts.Noun(f.Kind)} yet: open {ChooseCollectionsText} to allow it.",
                MediaAccess.Partial => CollectionAccess?.PartialText,
                MediaAccess.Unsupported => $"This {shell.Platform.DeviceNoun} has no {CollectionTexts.Noun(f.Kind)}: {f.Kind} folders are backed up by phones.",
                _ => null,
            };
        LocalPath = IsPhotos ? $"Photo library: {MediaText}"
            : IsCollection ? (f.Collections ?? CollectionSelectionDto.Everything).Describe(f.Kind)
            : f.LocalPath is { Length: > 0 } path ? shell.Platform.DisplayPath(path) : $"No folder on this {shell.Platform.DeviceNoun} yet";
        HasLocalPath = f.LocalPath is { Length: > 0 };
        DirectionText = f.Mode != SyncMode.Mirror || !HasLocalPath ? ""
            : f.Direction == MirrorDirection.Download ? $" · ↓ this {shell.Platform.DeviceNoun} gets a copy" : $" · ↑ this {shell.Platform.DeviceNoun} is the original";
        Paused = f.Paused;
        Locked = f.Locked;
        NeedsSetup = f.NeedsSetup;

        var busy = f.Activity is FolderActivity.Syncing or FolderActivity.BackingUp or FolderActivity.Maintenance;
        IsBusy = busy;
        IsRunning = f.Activity is FolderActivity.Syncing or FolderActivity.BackingUp;
        if (!IsRunning) _stopAsked = false;
        if (busy && f.Progress is { } p)
        {
            var fraction = p.TotalBytes is > 0 and long totalBytes ? (double)p.Bytes / totalBytes
                : p.TotalFiles is > 0 and int totalFiles ? (double)p.Files / totalFiles
                : (double?)null;
            IsProgressIndeterminate = fraction is null;
            ProgressPercent = Math.Clamp((fraction ?? 0) * 100, 0, 100);
            // Before the plan (scanning, listing) there is nothing to count yet: the step says what goes on.
            ProgressText = p is { Files: 0, TotalFiles: null, Step: not null } ? "" : Format.Progress(p);
            CurrentFile = p.CurrentFile;
            ProgressStep = p.Step;
        }
        else
        {
            IsProgressIndeterminate = busy;
            ProgressPercent = 0;
            ProgressText = busy ? "Starting…" : "";
            CurrentFile = null;
            ProgressStep = null;
        }

        LastResultOk = f.LastResult is { Ok: true } or { Skipped: true };
        LastResultText = f.LastResult is { } r ? (r.Ok || r.Skipped ? r.Message : $"Failed: {r.Message}") : "Not run on this device yet";
        ConditionsText = Describe(f.Conditions);
        CanIgnore = !IsPhotos && !IsCollection && HasLocalPath;
        IgnoreText = !CanIgnore || f.DeviceExcludes is not { Length: > 0 } ignored ? null
            : $"Ignored on this {shell.Platform.DeviceNoun}: {string.Join("  ", ignored.Take(6))}{(ignored.Length > 6 ? $"  … {ignored.Length - 6} more" : "")}";
        AlertText = f.Alerts is { Count: > 0 } alerts
            ? string.Join("\n", alerts.Select(a => $"{Format.Alert(a.Kind)} (server): {a.Detail}"))
            : null;

        State = f switch
        {
            { Activity: FolderActivity.Syncing } => new Pill("Syncing", PillKind.Accent),
            { Activity: FolderActivity.BackingUp } => new Pill("Backing up", PillKind.Accent),
            { Activity: FolderActivity.Maintenance } => new Pill("Maintenance", PillKind.Accent),
            { Paused: true } => new Pill("Paused", PillKind.Warning),
            { NeedsSetup: true } => new Pill("Not set up yet", PillKind.Warning),
            { Locked: true } => new Pill("Locked", PillKind.Warning),
            { Kind: FolderKind.Photos } when PhotoAccess is MediaAccess.None or MediaAccess.Unsupported => new Pill("No access", PillKind.Warning),
            { Kind: FolderKind.Contacts or FolderKind.Calendars } when (CollectionAccess?.Access ?? MediaAccess.Unsupported) is MediaAccess.None or MediaAccess.Unsupported
                => new Pill("No access", PillKind.Warning),
            { Kind: FolderKind.Files, LocalPath.Length: 0 } => new Pill("No local folder", PillKind.Warning),
            { LastResult: { Ok: false, Skipped: false } } => new Pill("Failed", PillKind.Danger),
            { Alerts: [var alert, ..] } => new Pill($"⚠ {Format.Alert(alert.Kind)}", Format.AlertTone(alert.Kind)),
            { Waiting: not null } => new Pill("Waiting", PillKind.Muted),
            { ChangesWaitingUntil: not null } => new Pill("Changes waiting", PillKind.Muted),
            { LastResult.Pending: > 0 } => new Pill("Transferring", PillKind.Accent),
            { LastResult: not null } => new Pill("Up to date", PillKind.Success),
            _ => new Pill("Waiting", PillKind.Muted),
        };
        foreach (var name in DerivedProperties) OnPropertyChanged(name);
        MoreActions =
        [
            new(PauseText, TogglePauseCommand),
            .. ShowFolderButtons ? [new FolderAction("Change folder…", ChooseFolderCommand)] : Array.Empty<FolderAction>(),
            .. CanIgnore ? [new FolderAction("Ignored here…", EditIgnoredCommand)] : Array.Empty<FolderAction>(),
            .. CanImport ? [new FolderAction(RestoreButtonText, RestorePhotosCommand)] : Array.Empty<FolderAction>(),
            new("Conditions…", EditConditionsCommand),
            new("Stop syncing here…", AskLeaveCommand),
        ];
        SetUpEncryptionCommand.NotifyCanExecuteChanged();
        RestorePhotosCommand.NotifyCanExecuteChanged();
        SyncNowCommand.NotifyCanExecuteChanged();
        AskSyncNowCommand.NotifyCanExecuteChanged();
        OpenFolderCommand.NotifyCanExecuteChanged();
        UnlockCommand.NotifyCanExecuteChanged();
        RefreshStorage();
        RefreshTimes();
    }

    /// <summary>The computed properties, raised once per status.</summary>
    private static readonly string[] DerivedProperties =
    [
        nameof(PauseText), nameof(ShowRunNow), nameof(PlaceText), nameof(CanBeUnlocked), nameof(StateHint), nameof(NeedsPath), nameof(ShowFolderButtons), nameof(CanRunHere), nameof(RunNowText),
        nameof(CanImport), nameof(ChooseCollectionsText), nameof(RestoreButtonText), nameof(RestoreQuestion), nameof(RestoreHint),
        nameof(LeaveQuestion), nameof(LeaveHint),
    ];

    public void RefreshTimes()
    {
        var now = shell.Time.GetUtcNow();
        LastRunText = _folder.LastResult is { } r ? Format.Ago(r.At, now) : "";
        NextRunText = _folder switch
        {
            { Paused: true } => "Paused",
            { NeedsSetup: true } => "Waits for its encryption to be set up",
            { Locked: true } => "Waits to be unlocked",
            { Kind: FolderKind.Files, LocalPath.Length: 0 } => "Waits for a local folder",
            { Waiting: { } waiting } => waiting,
            { ChangesWaitingUntil: { } changes } => $"Changes waiting: syncs {Format.In(changes, now)}",
            { NextRunAt: { } next } => $"Next run {Format.In(next, now)}",
            _ => $"Every {_folder.IntervalMinutes} min",
        };
        // Only when it is not what the last run says anyway: files still on their way, stopped, waiting, failed.
        var completeText = _folder is { CompleteAt: { } at, LastResult: { } last } && last.At - at > TimeSpan.FromMinutes(1) ? $"Complete {Format.Ago(at, now)}" : "";
        StatusLine = string.Join(" · ", new[] { LastRunText, LastResultText, completeText, NextRunText }.Where(t => t.Length > 0));
    }

    private bool CanSync() => !Working && CanRunHere && !Paused && !Locked;

    /// <summary>Sync now, every run condition ignored (as the automation and older versions do).</summary>
    [RelayCommand(CanExecute = nameof(CanSync))]
    private Task SyncNow() => SyncAsync(null);

    /// <summary>
    /// The card's Sync now: at once when this device has no run conditions for the folder; otherwise a choice of the ones to
    /// ignore, each with whether it holds now (<see cref="SyncChoiceViewModel"/>).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task AskSyncNow()
    {
        if (_folder.Conditions is not { Any: true } conditions)
        {
            await SyncAsync(null);
            return;
        }
        var choice = new SyncChoiceViewModel(shell, $"{RunNowText}: {Name}", conditions, SyncAsync);
        shell.Push(choice);
        await choice.LoadAsync();
    }

    /// <summary>Set by Stop: the run's "stopped" result is not a wait for the conditions.</summary>
    private bool _stopAsked;

    /// <summary>Runs the folder now; <paramref name="ignore"/>: the run conditions it ignores (null: all). A run that waits for the
    /// ones it keeps says so at the top and as a notification.</summary>
    private Task SyncAsync(RunConditionsDto? ignore) => RunAsync(async (s, ct) =>
    {
        var result = (await s.SyncAsync(Id, ct, ignore)).FirstOrDefault();
        if (result is null) return null;
        if (!result.Ok && !result.Skipped) throw new ControlException($"{result.Name}: {result.Message}");
        if (result.Deferred && !_stopAsked && ignore is not null)
        {
            var text = WaitText(result);
            shell.Platform.Notify($"{result.Name} did not sync", text);
            return $"{result.Name} did not sync: {text}";
        }
        return $"{result.Name}: {result.Message}";
    });

    /// <summary>A Sync now that did not get through: why, and what happens next. Only a run condition can be ignored; a run the
    /// system stopped says in its message that it goes on.</summary>
    internal static string WaitText(FolderRunDto result) => result.Conditions
        ? $"{result.Message}. It syncs by itself once that holds, or press Sync now and tick that condition to ignore it."
        : $"{result.Message}. Press Sync now to go on at once.";

    private bool CanStop() => IsRunning;

    /// <summary>Stops the run in progress; what was transferred stays and the folder runs again when it is next due.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private Task Stop()
    {
        _stopAsked = true;
        return shell.RunAsync((s, ct) => s.CancelAsync(Id, ct)!);
    }

    private bool CanChange() => !Working;

    [RelayCommand(CanExecute = nameof(CanChange))]
    private Task TogglePause() => RunAsync((s, ct) => s.SetPausedAsync(Id, !Paused, ct)!);

    [RelayCommand(CanExecute = nameof(CanBeUnlocked))]
    private void Unlock() => shell.Push(new UnlockViewModel(shell, Id, Name));

    /// <summary>A new end-to-end folder: this device creates its repository (what `async-cli init-encryption` does).</summary>
    [RelayCommand(CanExecute = nameof(NeedsSetup))]
    private void SetUpEncryption() => shell.Push(new UnlockViewModel(shell, Id, Name, setup: true));
}
