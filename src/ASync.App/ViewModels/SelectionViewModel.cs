using System.Collections.ObjectModel;
using ASync.Agent.Control;
using ASync.App.Services;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>An album, contact account or calendar of the phone in the selection dialog.</summary>
public sealed partial class SelectionChoice(string id, string name, string details, string? color = null) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;

    /// <summary>"120 photos, 3 videos", "Google · 300 contacts".</summary>
    public string Details { get; } = details;

    public string Color { get; } = color ?? "#8a6d9a";
    public bool HasColor { get; } = color is not null;
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>How far back a Calendars folder keeps events.</summary>
public sealed record PastChoice(int? Days, string Label)
{
    public static readonly PastChoice[] All =
    [
        new(365, "The last year"), new(730, "The last 2 years"), new(1825, "The last 5 years"), new(null, "Everything"),
    ];

    public override string ToString() => Label;
}

/// <summary>
/// What a Photos, Contacts or Calendars folder backs up on this phone. First, while ASync may not read them, why it asks and what
/// it reads, in the platform's words where they differ (<see cref="PhotoTexts"/>, <see cref="ICollectionAccess.Note"/>); then
/// everything, or chosen albums / accounts / calendars of the phone's own list. Photos add videos, screenshots and (iOS) iCloud
/// originals; calendars how far back. Opened from a folder's card and from Add folder, each with its own apply.
/// </summary>
public sealed partial class SelectionViewModel : ObservableObject, IOverlay
{
    private readonly ShellViewModel _shell;
    private readonly IReadAccess? _access;
    private readonly IPhotoAccess? _photos;
    private readonly Func<SelectionViewModel, Task<bool>> _apply;
    private readonly DateTime? _since;
    private readonly Dictionary<string, string> _initial;

    private SelectionViewModel(ShellViewModel shell, FolderKind kind, string folderName, bool all, IEnumerable<(string Id, string Name)> chosen,
        Func<SelectionViewModel, Task<bool>> apply, DateTime? since = null)
    {
        _shell = shell;
        Kind = kind;
        FolderName = folderName;
        _access = kind == FolderKind.Photos ? shell.Platform.Photos : shell.Platform.CollectionAccess(kind);
        _photos = _access as IPhotoAccess;
        _apply = apply;
        _since = since;
        BackUpAll = all;
        _initial = chosen.DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => c.Name);
        if (_access is not null) _access.Changed += OnAccessChanged;
        RefreshAccess();
    }

    /// <summary>A Photos folder: all photos and videos, or chosen albums.</summary>
    public static SelectionViewModel ForPhotos(ShellViewModel shell, string folderName, MediaSelectionDto? current, Func<MediaSelectionDto, Task<bool>> apply)
    {
        var selection = current ?? MediaSelectionDto.Everything;
        return new SelectionViewModel(shell, FolderKind.Photos, folderName, selection.All, (selection.Albums ?? []).Select(a => (a.Id, a.Name)),
            s => apply(s.MediaSelection()), selection.Since)
        {
            IncludeVideos = selection.IncludeVideos,
            IncludeScreenshots = selection.IncludeScreenshots,
        };
    }

    /// <summary>A Contacts or Calendars folder: everything, or chosen accounts / calendars.</summary>
    public static SelectionViewModel ForCollections(ShellViewModel shell, FolderKind kind, string folderName, CollectionSelectionDto? current,
        Func<CollectionSelectionDto, Task<bool>> apply)
    {
        var selection = current ?? CollectionSelectionDto.Everything;
        var vm = new SelectionViewModel(shell, kind, folderName, selection.All, (selection.Collections ?? []).Select(c => (c.Id, c.Name)),
            s => apply(s.CollectionSelection()));
        vm.SelectedPast = PastChoice.All.FirstOrDefault(p => p.Days == selection.PastDays)
            ?? new PastChoice(selection.PastDays, CollectionSelectionDto.DescribePast(selection.PastDays));
        if (!vm.PastChoices.Contains(vm.SelectedPast)) vm.PastChoices.Insert(0, vm.SelectedPast);
        return vm;
    }

    public FolderKind Kind { get; }
    public bool IsPhotos => Kind == FolderKind.Photos;
    public bool IsCalendars => Kind == FolderKind.Calendars;
    public string FolderName { get; }

    /// <summary>"photos and videos", "contacts", "calendars".</summary>
    public string Noun => IsPhotos ? "photos and videos" : CollectionTexts.Noun(Kind);

    public string Title => $"{(IsPhotos ? "Photos" : IsCalendars ? "Calendars" : "Contacts")} for \"{FolderName}\"";

    // ── Permission ────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsPermission), nameof(IsPartial), nameof(CanChoose), nameof(AccessText))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial MediaAccess Access { get; private set; } = MediaAccess.None;

    [ObservableProperty] public partial bool HasLocation { get; private set; }

    public bool NeedsPermission => Access is MediaAccess.None;

    /// <summary>Photos with partial access: the notice that only the chosen ones are backed up.</summary>
    public bool IsPartial => IsPhotos && Access is MediaAccess.Partial;

    public bool CanChoose => Access is MediaAccess.Full or MediaAccess.Partial;
    public bool NoLocation => CanChoose && !HasLocation && PhotoTexts?.NoLocation is not null;

    public string AccessText => Access switch
    {
        MediaAccess.Full when IsPhotos => HasLocation ? "ASync may read all photos and videos, with their location." : "ASync may read all photos and videos.",
        MediaAccess.Partial when IsPhotos => "ASync may read only the photos and videos chosen for it.",
        MediaAccess.Partial when (_access as ICollectionAccess)?.PartialText is { } partial => partial,
        MediaAccess.Full or MediaAccess.Partial => $"ASync may read the {Noun} on this phone.",
        MediaAccess.Unsupported => IsPhotos ? $"This {_shell.Platform.DeviceNoun} has no photo library ASync can read."
            : $"This {_shell.Platform.DeviceNoun} has no {Noun} ASync can read.",
        _ => $"ASync may not read {(IsPhotos ? "" : "the ")}{Noun} yet.",
    };

    public string PermissionQuestion => $"Allow ASync to read your {Noun}?";

    public string AllowText => $"Allow access to {Noun}";

    private PhotoTexts? PhotoTexts => IsPhotos ? _photos?.Texts : null;

    public string Explanation => IsPhotos ? PhotoTexts?.Explanation ?? "" : (IsCalendars
        ? "To back up your calendars ASync needs to read them: every event with its repetitions, changes, reminders and guests. It never " +
          "changes or deletes anything, and sends them only to your own server's storage (encrypted there if the folder is end-to-end). " +
          "ASync asks to add events only when you restore a backup."
        : "To back up your contacts ASync needs to read them: names, numbers, addresses, photos and the rest, of the accounts you choose. " +
          "It never changes or deletes anything, and sends them only to your own server's storage (encrypted there if the folder is " +
          "end-to-end). ASync asks to add contacts only when you restore a backup.");

    /// <summary>Photos: what partial access means, where the platform has it ("" otherwise).</summary>
    public string PartialText => _photos?.OffersPartial == true ? PhotoTexts!.PartialText : "";

    /// <summary>Below the explanation: photos' partial access, or the platform's own words for contacts and calendars; null for none.</summary>
    public string? PermissionNote => IsPhotos ? PartialText is { Length: > 0 } p ? p : null : (_access as ICollectionAccess)?.Note;

    public string? AllowAllLabel => PhotoTexts?.AllowAllLabel;

    public string? NoLocationText => PhotoTexts?.NoLocation;

    /// <summary>With partial access: the system's picker of the photos ASync may see (iOS).</summary>
    public bool CanChooseMore => IsPartial && _photos?.CanChooseMore == true;

    /// <summary>The switch for originals kept only in iCloud (iOS); hidden elsewhere.</summary>
    public bool OffersCloudDownloads => CanChoose && _photos?.OffersCloudDownloads == true;

    public string? CloudLabel => PhotoTexts?.CloudLabel;
    public string? CloudHint => PhotoTexts?.CloudHint;

    public bool CloudDownloads
    {
        get => _photos?.CloudDownloads ?? false;
        set
        {
            if (_photos is null || _photos.CloudDownloads == value) return;
            _photos.CloudDownloads = value;
            OnPropertyChanged();
        }
    }

    private void OnAccessChanged() => _shell.Post(() =>
    {
        RefreshAccess();
        _ = LoadAsync();
    });

    private void RefreshAccess()
    {
        Access = _access?.Access ?? MediaAccess.Unsupported;
        HasLocation = _photos?.HasLocation ?? false;
        OnPropertyChanged(nameof(NoLocation));
        OnPropertyChanged(nameof(PartialText));
        OnPropertyChanged(nameof(PermissionNote));
        OnPropertyChanged(nameof(CanChooseMore));
        OnPropertyChanged(nameof(OffersCloudDownloads));
        OnPropertyChanged(nameof(CloudDownloads));
    }

    [RelayCommand]
    private void Allow() => _access?.Request();

    [RelayCommand]
    private void OpenSettings() => _access?.OpenSettings();

    [RelayCommand]
    private void ChooseMore() => _photos?.ChooseMore();

    // ── What to back up ───────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChooseSome))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool BackUpAll { get; set; }

    public bool ChooseSome
    {
        get => !BackUpAll;
        set { if (value) BackUpAll = false; }
    }

    public string AllText => IsPhotos ? "All photos and videos" : IsCalendars ? "All calendars" : "All contacts";
    public string SomeText => IsPhotos ? "Chosen albums" : IsCalendars ? "Chosen calendars" : "Chosen accounts";
    public string LoadingText => IsPhotos ? "Reading the albums…" : "Reading the list…";
    private string Unit => IsPhotos ? "album" : IsCalendars ? "calendar" : "account";

    /// <summary>The list's own dialog (<see cref="SelectionListViewModel"/>): its title, and the button that opens it.</summary>
    public string ChooseTitle => $"Choose {Unit}s";
    public string ChooseListText => $"Choose {Unit}s…";

    /// <summary>What is ticked, in one line under Chosen …: "3 albums: Camera, Family, Trips".</summary>
    public string ChosenSummary
    {
        get
        {
            var names = Choices.Where(c => c.IsChecked).Select(c => c.Name)
                .Concat(_initial.Where(i => Choices.All(c => c.Id != i.Key)).Select(i => i.Value)).ToList();
            return names.Count == 0 ? $"No {Unit}s chosen yet."
                : $"{Format.Count(names.Count, Unit)}: {string.Join(", ", names.Take(4))}{(names.Count > 4 ? $" … {names.Count - 4} more" : "")}";
        }
    }

    private SelectionListViewModel? _list;

    /// <summary>Opens the list to tick over this dialog.</summary>
    [RelayCommand]
    public void ChooseList()
    {
        _list = new SelectionListViewModel(this, _shell);
        _shell.Push(_list);
    }

    internal void OnChoicesChanged()
    {
        SaveCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ChosenSummary));
    }

    public ObservableCollection<SelectionChoice> Choices { get; } = [];

    [ObservableProperty] public partial bool IncludeVideos { get; set; }
    [ObservableProperty] public partial bool IncludeScreenshots { get; set; }

    public ObservableCollection<PastChoice> PastChoices { get; } = [.. PastChoice.All];

    [ObservableProperty] public partial PastChoice SelectedPast { get; set; } = PastChoice.All[^1];

    [ObservableProperty] public partial string? ListText { get; private set; }
    [ObservableProperty] public partial bool Loading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    public string Footnote => Kind switch
    {
        FolderKind.Photos => "Originals are kept as they are, with a small file of their details beside each; a photo in several albums is " +
                             "stored once. New photos are backed up soon after you take them.",
        FolderKind.Calendars => "Each event is kept as an .ics file (with its repetitions, changes and reminders), so any calendar app can " +
                                "import it. Changes are backed up soon after you make them.",
        _ => "Each contact is kept as a .vcf file with its photo, so any address book can import it. Changes are backed up soon after you make them.",
    };

    /// <summary>The phone's albums, accounts or calendars (through the agent), the chosen ones ticked.</summary>
    public async Task LoadAsync()
    {
        if (!CanChoose || _shell.Session is not { } session) return;
        Loading = true;
        try
        {
            var (choices, text) = IsPhotos ? await LoadAlbumsAsync(session) : await LoadCollectionsAsync(session);
            var checkedNow = Choices.Count > 0 ? Choices.Where(c => c.IsChecked).Select(c => c.Id).ToHashSet() : [.. _initial.Keys];
            Choices.Clear();
            foreach (var choice in choices)
            {
                choice.IsChecked = checkedNow.Contains(choice.Id);
                choice.PropertyChanged += (_, _) => OnChoicesChanged();
                Choices.Add(choice);
            }
            ListText = text;
            Error = null;
        }
        catch (Exception e) when (AgentErrors.IsTransient(e))
        {
            Error = e.Message;
        }
        finally
        {
            Loading = false;
            OnChoicesChanged();
        }
    }

    private static async Task<(IEnumerable<SelectionChoice>, string)> LoadAlbumsAsync(IAgentSession session)
    {
        var library = await session.MediaLibraryAsync(CancellationToken.None);
        return (library.Albums.Select(a => new SelectionChoice(a.Id, a.Name, Format.MediaCounts(a.Photos, a.Videos))),
            library.Problem ?? $"{Format.MediaCounts(library.Photos, library.Videos)} in {Format.Count(library.Albums.Count, "album")}.");
    }

    private async Task<(IEnumerable<SelectionChoice>, string)> LoadCollectionsAsync(IAgentSession session)
    {
        var list = await session.CollectionListAsync(Kind, CancellationToken.None);
        var unit = Kind == FolderKind.Contacts ? "contact" : "event";
        return (list.Collections.Select(c => new SelectionChoice(c.Id, c.Name,
                string.Join(" · ", new[] { c.Account, Format.Count(c.Count, unit) }.Where(s => s is { Length: > 0 })), c.Color)),
            list.Problem ?? $"{CollectionTexts.Counts(Kind, list.Items, list.Collections.Count)} on this {_shell.Platform.DeviceNoun}.");
    }

    /// <summary>The chosen ones, with those of the saved selection the phone does not list now.</summary>
    private IEnumerable<(string Id, string Name)> Chosen() => BackUpAll ? [] :
        Choices.Where(c => c.IsChecked).Select(c => (c.Id, c.Name))
            .Concat(_initial.Where(i => Choices.All(c => c.Id != i.Key)).Select(i => (i.Key, i.Value)));

    public MediaSelectionDto MediaSelection() =>
        new(BackUpAll, [.. Chosen().Select(c => new MediaAlbumRef(c.Id, c.Name))], _since, IncludeVideos, IncludeScreenshots);

    public CollectionSelectionDto CollectionSelection() =>
        new(BackUpAll, [.. Chosen().Select(c => new CollectionRef(c.Id, c.Name))], IsCalendars ? SelectedPast.Days : null);

    private bool CanSave() => CanChoose && !Working && (BackUpAll || Choices.Any(c => c.IsChecked));

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool Working { get; private set; }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task Save()
    {
        if (await BusyFlag.Run(b => Working = b, () => _apply(this))) Close();
    }

    [RelayCommand]
    public void Close() => _shell.Close(this);

    bool IOverlay.IsDialog => true;

    void IOverlay.OnClosed()
    {
        if (_list is not null) _shell.Close(_list);
        if (_access is not null) _access.Changed -= OnAccessChanged;
    }
}
