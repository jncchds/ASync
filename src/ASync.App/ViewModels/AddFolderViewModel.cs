using System.Collections.ObjectModel;
using System.Text;
using ASync.Agent.Control;
using ASync.App.Services;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>A storage back-end in the New folder form (names and types only: the device never sees settings).</summary>
public sealed record StorageChoice(int Id, string Name, StorageBackendType Type, bool Shared)
{
    public string Label => $"{Name} ({Format.StorageType(Type)}{(Shared ? ", shared" : "")})";
}

/// <summary>A folder preset as it lands on this device (task 27): its path here, and which SD card when there are several.</summary>
public sealed record PresetChoice(ResolvedPreset Resolved, bool ShowPlace)
{
    public string Label => ShowPlace ? $"{Resolved.Preset.Name} ({Resolved.Label})" : Resolved.Preset.Name;
    public string Description => Resolved.Preset.Description;
}

/// <summary>A sync interval the form offers.</summary>
public sealed record IntervalChoice(int Minutes, string Label);

/// <summary>A wait after local changes the form offers (task 26): the quiet period; its cap is <see cref="ChangeDelayDefaults.CapFor"/>.</summary>
public sealed record ChangeDelayChoice(int Seconds, string Label)
{
    public int CapSeconds => ChangeDelayDefaults.CapFor(Seconds);
}

/// <summary>One of "How it syncs": a mode for files, or one of a phone's kinds (always Backup).</summary>
public sealed class FolderTypeChoice(AddFolderViewModel form, FolderKind kind, SyncMode mode, string label) : ObservableObject
{
    public string Label { get; } = label;

    public bool IsChecked
    {
        get => form.Kind == kind && (kind != FolderKind.Files || form.Mode == mode);
        set { if (value) form.Choose(kind, mode); }
    }

    internal void Refresh() => OnPropertyChanged(nameof(IsChecked));
}

/// <summary>One of the owner's folders this device could join.</summary>
public sealed record JoinableFolder(DeviceJoinableFolderDto Folder)
{
    public int Id => Folder.FolderId;
    public string Name => Folder.Name;

    public string Description
    {
        get
        {
            var what = Format.Mode(Folder.Mode) +(Folder.Encryption == FolderEncryption.EndToEnd ? ", end-to-end" : "");
            var where = $"{Folder.StorageBackendName}: {Folder.RootPath}";
            var devices = Folder.Devices.Length == 0 ? "no devices yet" : string.Join(", ", Folder.Devices);
            return $"{what} · {where} · {devices}";
        }
    }
}

/// <summary>
/// Adding a folder from this device (task 18): <b>New folder</b> (name, mode, Mirror direction, encryption, storage, the
/// directory on the storage, interval, and where it lives here) or <b>Add this device to a folder</b> (one of the owner's
/// folders, then where it lives here). The agent asks the server (<c>folder-options</c>, <c>create-folder</c>,
/// <c>join-folder</c>), which applies the web UI's rules and the device's "May add folders" setting. Local folders are
/// chosen with the platform's pickers: on a phone the All files access picker (<see cref="LocalFolderViewModel"/>) or the
/// system's, elsewhere the native folder picker or a typed path. A new end-to-end folder goes straight into the
/// encryption setup; a new standard Backup folder shows its recovery key once.
/// </summary>
public sealed partial class AddFolderViewModel : ObservableObject, IOverlay
{
    private readonly ShellViewModel _shell;
    private bool _rootPathEdited;
    private bool _settingRootPath;

    public AddFolderViewModel(ShellViewModel shell, bool join)
    {
        _shell = shell;
        SelectedInterval = Intervals[2];
        SelectedChangeDelay = ChangeDelays[0];
        Presets = ResolvePresets(shell.Platform);
        Types =
        [
            new(this, FolderKind.Files, SyncMode.TwoWay, "Two-way"), new(this, FolderKind.Files, SyncMode.Mirror, "Mirror"),
            new(this, FolderKind.Files, SyncMode.Backup, "Backup"),
            .. OffersPhotos ? [new FolderTypeChoice(this, FolderKind.Photos, SyncMode.Backup, "Photos & videos")] : Array.Empty<FolderTypeChoice>(),
            .. shell.Platform.Contacts is not null ? [new FolderTypeChoice(this, FolderKind.Contacts, SyncMode.Backup, "Contacts")] : Array.Empty<FolderTypeChoice>(),
            .. shell.Platform.Calendars is not null ? [new FolderTypeChoice(this, FolderKind.Calendars, SyncMode.Backup, "Calendars")] : Array.Empty<FolderTypeChoice>(),
        ];
        IsJoining = join;
    }

    /// <summary>What the form shows follows from these; raised together whenever one of them changes.</summary>
    private static readonly string[] FormProperties =
    [
        nameof(IsCreating), nameof(Title), nameof(ShowNewForm), nameof(ShowJoinForm), nameof(IsRefused), nameof(ShowLocal), nameof(SubmitText),
        nameof(HasRecoveryKey), nameof(FormKind), nameof(ForFiles), nameof(ForPhotos), nameof(ForCollections), nameof(ShowPresets), nameof(LocalTitle),
        nameof(ModeHint), nameof(ShowDirection), nameof(ShowChangeDelay), nameof(ChangeDelayHint), nameof(CollectionsText), nameof(ChooseCollectionsText),
    ];

    private void FormChanged()
    {
        foreach (var name in FormProperties) OnPropertyChanged(name);
        foreach (var type in Types) type.Refresh();
        SubmitCommand.NotifyCanExecuteChanged();
    }

    // ── Presets and what this device ignores (task 27) ────────────────────────

    /// <summary>
    /// The presets of this device's system that resolve here: the home folder on computers; on phones internal storage and each SD
    /// card (with All files access; without it the explanation comes first, see <see cref="OnSelectedPresetChanged"/>).
    /// </summary>
    public static IReadOnlyList<PresetChoice> ResolvePresets(IPlatformServices platform)
    {
        List<BrowsePlace> places;
        if (platform.Storage is { } storage)
            places = [.. storage.Volumes().Select(v => new BrowsePlace(v.Label, v.Path, BrowsePlaceKind.Storage, Removable: !v.Primary))];
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) home = Environment.GetEnvironmentVariable("HOME") ?? "";
            places = home.Length > 0 ? [new BrowsePlace("Home", home, BrowsePlaceKind.Home)] : [];
        }
        var separator = platform.Platform == DevicePlatform.Windows ? "\\" : "/";
        var cards = places.Count(FolderPresets.IsRemovable);
        return [.. FolderPresets.For(platform.Platform)
            .SelectMany(p => FolderPresets.Resolve(p, places, separator))
            .Select(r => new PresetChoice(r, r.Preset.Root == PresetRoot.RemovableStorage && cards > 1))];
    }

    public IReadOnlyList<PresetChoice> Presets { get; }

    public bool ShowPresets => Presets.Count > 0 && ForFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PresetDescription), nameof(HasPreset))]
    public partial PresetChoice? SelectedPreset { get; set; }

    public bool HasPreset => SelectedPreset is not null;
    public string? PresetDescription => SelectedPreset?.Description;

    /// <summary>A preset fills the local path and what this device ignores; on a phone without All files access, the explanation first.</summary>
    partial void OnSelectedPresetChanged(PresetChoice? value)
    {
        if (value is null) return;
        LocalPath = value.Resolved.Path;
        DeviceExcludes = value.Resolved.Preset.Excludes;
        if (_shell.Platform.Storage is { HasAllFilesAccess: false }) ChooseLocalCommand.Execute(null);
    }

    /// <summary>What this device will ignore in the folder: a preset's patterns and the ignore tree's choices.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IgnoreSummary))]
    public partial string[] DeviceExcludes { get; set; } = [];

    public string IgnoreSummary => DeviceExcludes.Length switch
    {
        0 => $"Nothing is ignored on this {DeviceNoun}.",
        1 => $"Ignored on this {DeviceNoun}: {DeviceExcludes[0]}",
        var n => $"{n} patterns ignored on this {DeviceNoun}: {string.Join("  ", DeviceExcludes.Take(4))}{(n > 4 ? " …" : "")}",
    };

    /// <summary>The ignore tree over the chosen folder; its patterns go with the new folder or the join.</summary>
    [RelayCommand(CanExecute = nameof(HasLocalPath))]
    private void ChooseIgnored()
    {
        string[] folderExcludes = []; // a folder to join does not tell its excludes before joining, a new one has none
        IgnoreViewModel? dialog = null;
        dialog = new IgnoreViewModel($"What {Quote(FolderLabel)} ignores on this {DeviceNoun}", LocalPath.Trim(), folderExcludes,
            DeviceExcludes, excludes =>
            {
                DeviceExcludes = excludes;
                return Task.FromResult(true);
            }, () => _shell.Close(dialog!));
        _shell.Push(dialog);
    }

    /// <summary>The presets of the wait after local changes ("Immediately" is the default 5 seconds).</summary>
    public static IReadOnlyList<ChangeDelayChoice> ChangeDelays { get; } =
    [
        new(ChangeDelayDefaults.QuietSeconds, "Immediately"), new(60, "1 minute after changes"), new(300, "5 minutes after changes"),
        new(900, "15 minutes after changes"), new(1800, "30 minutes after changes"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChangeDelayHint))]
    public partial ChangeDelayChoice SelectedChangeDelay { get; set; }

    /// <summary>Only TwoWay and Mirror folders wait for changes (backups run on their interval).</summary>
    public bool ShowChangeDelay => !IsJoining && Kind == FolderKind.Files && Mode != SyncMode.Backup;

    public string ChangeDelayHint => SelectedChangeDelay.Seconds <= ChangeDelayDefaults.QuietSeconds
        ? "Changed files sync within seconds."
        : $"Syncs once no file changed for {SelectedChangeDelay.Label.Replace(" after changes", "", StringComparison.Ordinal)}, " +
          $"at the latest {SelectedChangeDelay.CapSeconds / 60} minutes after the first change. Fewer runs and fewer stored versions" +
          (Mode == SyncMode.TwoWay ? ", but more chance of a conflict with another device." : ".");

    public static IReadOnlyList<IntervalChoice> Intervals { get; } =
    [
        new(5, "Every 5 minutes"), new(15, "Every 15 minutes"), new(60, "Every hour"), new(360, "Every 6 hours"), new(1440, "Once a day"),
    ];

    public string DeviceNoun => _shell.Platform.DeviceNoun;

    /// <summary>A phone: local folders come from the phone's pickers and are not typed.</summary>
    public bool IsPhone => _shell.Platform.Storage is not null;

    public bool CanTypePath => !IsPhone;

    // ── Which form ────────────────────────────────────────────────────────────

    [ObservableProperty] public partial bool IsJoining { get; set; }

    public bool IsCreating
    {
        get => !IsJoining;
        set { if (value) IsJoining = false; }
    }

    partial void OnIsJoiningChanged(bool value)
    {
        Error = null;
        FormChanged();
    }

    public string Title => IsJoining ? $"Add this {DeviceNoun} to a folder" : "New folder";

    // ── Loading what the device may do ────────────────────────────────────────

    [ObservableProperty] public partial bool Loaded { get; private set; }

    /// <summary>Why this device may not add folders (its "May add folders" is off), or null.</summary>
    [ObservableProperty] public partial string? Refusal { get; private set; }

    partial void OnLoadedChanged(bool value) => FormChanged();

    partial void OnRefusalChanged(string? value) => FormChanged();

    public bool IsRefused => Refusal is not null;

    public bool ShowNewForm => Loaded && !IsRefused && IsCreating && RecoveryKey is null;
    public bool ShowJoinForm => Loaded && !IsRefused && IsJoining;

    /// <summary>The local folder card and the buttons: with either form.</summary>
    public bool ShowLocal => ShowNewForm || ShowJoinForm;

    public string JoinTabText => $"Add this {DeviceNoun} to a folder";

    public string UploadText => $"Upload: this {DeviceNoun} is the original";
    public string DownloadText => $"Download: this {DeviceNoun} gets a copy";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand), nameof(ReloadCommand))]
    public partial bool IsBusy { get; private set; }

    public ObservableCollection<StorageChoice> Storages { get; } = [];
    public ObservableCollection<JoinableFolder> JoinableFolders { get; } = [];

    [ObservableProperty] public partial bool HasNoStorage { get; private set; }
    [ObservableProperty] public partial bool HasNothingToJoin { get; private set; }

    /// <summary>Asks the agent (and so the server) what this device may do. Errors (offline, an old agent) stay on the page.</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    public async Task Reload()
    {
        if (_shell.Session is not { } session)
        {
            Error = "The ASync agent is not running.";
            return;
        }
        IsBusy = true;
        Error = null;
        try
        {
            var options = await session.FolderOptionsAsync(CancellationToken.None);
            Apply(options);
        }
        catch (Exception e) when (AgentErrors.IsTransient(e))
        {
            Error = e.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool NotBusy() => !IsBusy;

    internal void Apply(DeviceFolderOptionsDto options)
    {
        Refusal = options.MayAddFolders ? null : options.Refusal;
        var selectedStorage = SelectedStorage?.Id;
        Storages.Clear();
        foreach (var s in options.Storages) Storages.Add(new StorageChoice(s.Id, s.Name, s.Type, s.Shared));
        SelectedStorage = Storages.FirstOrDefault(s => s.Id == selectedStorage) ?? Storages.FirstOrDefault();
        var selectedFolder = SelectedFolder?.Id;
        JoinableFolders.Clear();
        // Photos folders only for a device with a photo library (the server refuses the others).
        foreach (var f in options.Folders.Where(f => (f.Kind != FolderKind.Photos || OffersPhotos) && (f.Kind is not (FolderKind.Contacts or FolderKind.Calendars) || OffersCollections))
                     .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
            JoinableFolders.Add(new JoinableFolder(f));
        SelectedFolder = JoinableFolders.FirstOrDefault(f => f.Id == selectedFolder);
        HasNoStorage = options.MayAddFolders && Storages.Count == 0;
        HasNothingToJoin = options.MayAddFolders && JoinableFolders.Count == 0;
        Loaded = true;
    }

    // ── New folder ────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocalTitle))]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string Name { get; set; } = "";

    partial void OnNameChanged(string value)
    {
        if (_rootPathEdited) return;
        _settingRootPath = true;
        RootPath = DefaultRootPath(value);
        _settingRootPath = false;
    }

    /// <summary>The directory on the storage. Follows the name until it is edited.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string RootPath { get; set; } = "";

    partial void OnRootPathChanged(string value)
    {
        if (!_settingRootPath) _rootPathEdited = value.Length > 0;
    }

    /// <summary>"Holiday photos" → "holiday-photos": lower case, letters, digits, dots, dashes and underscores.</summary>
    public static string DefaultRootPath(string name)
    {
        var b = new StringBuilder();
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '.' or '_' or '-') b.Append(c);
            else if (b.Length > 0 && b[^1] != '-') b.Append('-');
        }
        var path = b.ToString().Trim('-', '.');
        return path.Length > 60 ? path[..60].TrimEnd('-', '.') : path;
    }

    /// <summary>A new folder's kind: files (then <see cref="Mode"/>), or a phone's photos, contacts or calendars (always Backup).</summary>
    [ObservableProperty] public partial FolderKind Kind { get; private set; } = FolderKind.Files;

    [ObservableProperty] public partial SyncMode Mode { get; private set; } = SyncMode.TwoWay;

    partial void OnKindChanged(FolderKind value) => FormChanged();

    partial void OnModeChanged(SyncMode value) => FormChanged();

    /// <summary>"How it syncs": Two-way, Mirror, Backup, and what the phone has of Photos, Contacts and Calendars.</summary>
    public IReadOnlyList<FolderTypeChoice> Types { get; }

    /// <summary>Picks the kind and mode. A phone's kinds are Backup folders and name themselves while the name is not the user's.</summary>
    public void Choose(FolderKind kind, SyncMode mode = SyncMode.Backup)
    {
        var defaultName = Kind == FolderKind.Files ? null : DefaultName(Kind);
        if (kind is FolderKind.Contacts or FolderKind.Calendars && kind != Kind) Collections = CollectionSelectionDto.Everything;
        Mode = kind == FolderKind.Files ? mode : SyncMode.Backup;
        Kind = kind;
        if (kind != FolderKind.Files && (Name.Trim().Length == 0 || Name == defaultName)) Name = DefaultName(kind);
    }

    private static string DefaultName(FolderKind kind) => kind == FolderKind.Photos ? "Photos" : kind.ToString();

    /// <summary>The device has a photo library (phones): New folder offers "Photos" too.</summary>
    public bool OffersPhotos => _shell.Platform.Photos is not null;

    /// <summary>The kind the form is about: the new folder's, or the one's to join.</summary>
    public FolderKind FormKind => IsJoining ? SelectedFolder?.Folder.Kind ?? FolderKind.Files : Kind;

    /// <summary>A media selection instead of a local folder.</summary>
    public bool ForPhotos => FormKind == FolderKind.Photos;
    public bool ForFiles => FormKind == FolderKind.Files;

    /// <summary>The device has contacts and calendars (phones): New folder offers them too.</summary>
    public bool OffersCollections => _shell.Platform.Contacts is not null || _shell.Platform.Calendars is not null;

    /// <summary>The kind of the Contacts or Calendars folder the form is about; null otherwise.</summary>
    public FolderKind? FormCollectionKind => FormKind is FolderKind.Contacts or FolderKind.Calendars ? FormKind : null;

    public bool ForCollections => FormCollectionKind is not null;

    /// <summary>What the Contacts or Calendars folder backs up here; everything until chosen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CollectionsText))]
    public partial CollectionSelectionDto Collections { get; set; } = CollectionSelectionDto.Everything;

    public string CollectionsText => FormCollectionKind is { } kind ? Collections.Describe(kind) : "";

    public string ChooseCollectionsText => FormCollectionKind == FolderKind.Calendars ? "Choose calendars…" : "Choose contacts…";

    [RelayCommand]
    private async Task ChooseCollections()
    {
        if (FormCollectionKind is not { } kind) return;
        var dialog = SelectionViewModel.ForCollections(_shell, kind, FolderLabel.Trim('"'), Collections, selection =>
        {
            Collections = selection;
            return Task.FromResult(true);
        });
        _shell.Push(dialog);
        await dialog.LoadAsync();
    }

    /// <summary>What the Photos folder backs up here; everything until chosen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MediaText))]
    public partial MediaSelectionDto Media { get; set; } = MediaSelectionDto.Everything;

    public string MediaText => Media.Describe();

    [RelayCommand]
    private async Task ChoosePhotos()
    {
        var dialog = SelectionViewModel.ForPhotos(_shell, FolderLabel.Trim('"'), Media, selection =>
        {
            Media = selection;
            return Task.FromResult(true);
        });
        _shell.Push(dialog);
        await dialog.LoadAsync();
    }

    public string ModeHint => Kind switch
    {
        FolderKind.Photos => $"Snapshots of this {DeviceNoun}'s photos and videos (all of them, or chosen albums), originals as they are; several phones can share the folder.",
        FolderKind.Contacts => $"Snapshots of this {DeviceNoun}'s contacts (all accounts, or chosen ones), one .vcf file each with its photo; a restore imports them.",
        FolderKind.Calendars => $"Snapshots of this {DeviceNoun}'s calendars (all, or chosen ones), one .ics file per event; a restore imports them.",
        _ => Mode switch
        {
            SyncMode.Backup => $"Snapshots of this {DeviceNoun}'s folder, kept by the folder's retention; nothing comes back unless you restore.",
            SyncMode.Mirror => "One side is a copy of the other: choose which.",
            _ => "Changes on any device are copied to the others; edits on both sides keep both versions.",
        },
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpload), nameof(IsDownload))]
    public partial MirrorDirection Direction { get; set; } = MirrorDirection.Upload;

    public bool IsUpload { get => Direction == MirrorDirection.Upload; set { if (value) Direction = MirrorDirection.Upload; } }
    public bool IsDownload { get => Direction == MirrorDirection.Download; set { if (value) Direction = MirrorDirection.Download; } }

    /// <summary>Mirror folders need a direction (a new one, or the folder to join).</summary>
    public bool ShowDirection => IsJoining ? SelectedFolder?.Folder.Mode == SyncMode.Mirror : Kind == FolderKind.Files && Mode == SyncMode.Mirror;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Encrypted), nameof(EndToEnd))]
    public partial FolderEncryption Encryption { get; set; } = FolderEncryption.None;

    /// <summary>The form's first box: names and contents encrypted on the storage with a key the server holds (off: ordinary files there).</summary>
    public bool Encrypted
    {
        get => Encryption != FolderEncryption.None;
        set => Encryption = value ? FolderEncryption.Transport : FolderEncryption.None;
    }

    /// <summary>The second box: encrypted on the devices with a passphrase (the first box is hidden then).</summary>
    public bool EndToEnd
    {
        get => Encryption == FolderEncryption.EndToEnd;
        set => Encryption = value ? FolderEncryption.EndToEnd : FolderEncryption.None;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial StorageChoice? SelectedStorage { get; set; }

    /// <summary>Photos: where each photo goes in the folder on the storage (the server checks it).</summary>
    [ObservableProperty] public partial string PathTemplate { get; set; } = PathTemplates.Default;

    [ObservableProperty] public partial IntervalChoice SelectedInterval { get; set; }

    // ── Joining ───────────────────────────────────────────────────────────────

    [ObservableProperty] public partial JoinableFolder? SelectedFolder { get; set; }

    partial void OnSelectedFolderChanged(JoinableFolder? value) => FormChanged();

    // ── Where it lives on this device ─────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocalDisplay), nameof(HasLocalPath))]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand), nameof(ChooseIgnoredCommand))]
    public partial string LocalPath { get; set; } = "";

    public bool HasLocalPath => LocalPath.Trim().Length > 0;

    public string LocalDisplay => HasLocalPath ? _shell.Platform.DisplayPath(LocalPath.Trim()) : "Not chosen yet";

    private string FolderLabel => IsJoining ? SelectedFolder?.Name ?? "the folder" : Name.Trim() is { Length: > 0 } n ? n : "the new folder";

    public string LocalTitle => ForPhotos || ForCollections ? $"What {Quote(FolderLabel)} backs up on this {DeviceNoun}" : $"Where {Quote(FolderLabel)} lives on this {DeviceNoun}";

    private static string Quote(string name) => name.StartsWith("the ", StringComparison.Ordinal) ? name : $"\"{name}\"";

    /// <summary>
    /// The platform's picker: on a phone the All files access picker (or first its explanation, which offers the system
    /// picker), elsewhere the native folder picker.
    /// </summary>
    [RelayCommand]
    private async Task ChooseLocal()
    {
        var title = $"Where {Quote(FolderLabel)} lives on this {DeviceNoun}";
        if (_shell.Platform.Storage is { } storage)
        {
            _shell.Push(new LocalFolderViewModel(_shell, storage, FolderLabel, path =>
            {
                LocalPath = path;
                return Task.FromResult(true);
            }, ChooseSystemLocalAsync, HasLocalPath ? LocalPath : null));
            return;
        }
        if (await _shell.Platform.PickFolderAsync(title, HasLocalPath ? LocalPath : null) is { } picked) LocalPath = picked;
    }

    private async Task ChooseSystemLocalAsync()
    {
        var previous = LocalPath;
        if (await _shell.Platform.PickFolderAsync(LocalTitle, HasLocalPath ? LocalPath : null) is not { } picked) return;
        LocalPath = picked;
        // A document tree this form took and no longer uses gives its permission back.
        if (previous.StartsWith("content://", StringComparison.Ordinal) && previous != picked) _shell.Platform.Storage?.ReleaseTree(previous);
    }

    // ── Submitting ────────────────────────────────────────────────────────────

    private bool CanSubmit() => !IsBusy && Loaded && !IsRefused && (HasLocalPath || ForPhotos || ForCollections) && RecoveryKey is null
                                && (IsJoining ? SelectedFolder is not null : Name.Trim().Length > 0 && RootPath.Trim().Length > 0 && SelectedStorage is not null);

    public string SubmitText => IsJoining ? "Add this " + DeviceNoun : "Create folder";

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task Submit()
    {
        if (_shell.Session is not { } session)
        {
            Error = "The ASync agent is not running.";
            return;
        }
        IsBusy = true;
        Error = null;
        try
        {
            if (IsJoining) await JoinAsync(session);
            else await CreateAsync(session);
        }
        catch (ControlException e) when (e.Refused)
        {
            Refusal = e.Message; // turned off in the meantime: the page's state
        }
        catch (Exception e) when (AgentErrors.IsTransient(e))
        {
            Error = e.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CreateAsync(IAgentSession session)
    {
        var name = Name.Trim();
        var encryption = Encryption;
        var photos = Kind == FolderKind.Photos;
        var pim = Kind is FolderKind.Contacts or FolderKind.Calendars;
        var noPath = Kind != FolderKind.Files;
        var request = new DeviceCreateFolderRequest(
            new SaveFolderRequest(name, Mode, encryption, Kind, SelectedStorage!.Id,
                RootPath.Trim(), SelectedInterval.Minutes,
                ChangeDelaySeconds: ShowChangeDelay ? SelectedChangeDelay.Seconds : ChangeDelayDefaults.QuietSeconds,
                ChangeMaxDelaySeconds: ShowChangeDelay ? SelectedChangeDelay.CapSeconds : ChangeDelayDefaults.MaxSeconds,
                PathTemplate: photos && PathTemplate.Trim() != PathTemplates.Default ? PathTemplate.Trim() : null),
            noPath ? "" : LocalPath.Trim(), !noPath && Mode == SyncMode.Mirror ? Direction : null, photos ? Media : null, pim ? Collections : null,
            noPath || DeviceExcludes.Length == 0 ? null : DeviceExcludes);
        var added = await session.CreateFolderAsync(request, CancellationToken.None);
        if (added.RecoveryKey is { } key)
        {
            // A standard Backup folder: the server made its repository and this is its recovery key, shown once.
            CreatedName = name;
            RecoveryKey = key;
            _shell.ShowMessage(added.Message);
            return;
        }
        Close();
        _shell.ShowMessage(added.Message);
        if (encryption == FolderEncryption.EndToEnd) _shell.Push(new UnlockViewModel(_shell, added.FolderId, name, setup: true));
    }

    private async Task JoinAsync(IAgentSession session)
    {
        var folder = SelectedFolder!.Folder;
        var added = folder.Kind == FolderKind.Photos
            ? await session.JoinPhotosAsync(folder.FolderId, Media, CancellationToken.None)
            : folder.Kind is FolderKind.Contacts or FolderKind.Calendars
            ? await session.JoinCollectionsAsync(folder.FolderId, Collections, CancellationToken.None)
            : await session.JoinFolderAsync(folder.FolderId, LocalPath.Trim(), folder.Mode == SyncMode.Mirror ? Direction : null,
                DeviceExcludes.Length == 0 ? null : DeviceExcludes, CancellationToken.None);
        Close();
        _shell.ShowMessage(added.Message);
        if (folder.Encryption == FolderEncryption.EndToEnd)
            _shell.Push(new UnlockViewModel(_shell, added.FolderId, folder.Name, setup: !folder.RepositoryReady));
    }

    /// <summary>A new standard Backup folder's recovery key, shown until the page closes and never kept.</summary>
    [ObservableProperty] public partial string? RecoveryKey { get; private set; }

    partial void OnRecoveryKeyChanged(string? value) => FormChanged();

    public bool HasRecoveryKey => RecoveryKey is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CreatedText))]
    public partial string CreatedName { get; private set; } = "";

    public string CreatedText => $"\"{CreatedName}\" was created";

    [RelayCommand]
    public void Close() => _shell.Close(this);

    void IOverlay.OnClosed() => RecoveryKey = null;
}
