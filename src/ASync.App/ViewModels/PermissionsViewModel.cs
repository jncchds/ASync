using System.Collections.ObjectModel;
using ASync.App.Services;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>Where one permission is: allowed, allowed for some only (selected photos, limited contacts), or not.</summary>
public enum PermissionStatus { Allowed, Partial, NotAllowed }

/// <summary>
/// What a permission row reads from the platform: its status, the system's question, the app's page in the system settings, and
/// with partial access the button that leads to full access (its label: "Allow all photos…").
/// </summary>
public sealed record PermissionState(PermissionStatus Status, Action Ask, Action Settings, string? AllowAllLabel = null, string? PartialLabel = null);

/// <summary>
/// One permission in Settings → <i>Permissions</i>: a title, a one-line brief ("Allow this to back up your contacts."), the details
/// behind the ⓘ, a pill with its status and one button. The button asks the system; once it was asked and the answer is still no
/// (Android answers at once when the person refused for good), it opens the app's page in the system settings instead.
/// </summary>
public sealed partial class PermissionRow : ObservableObject
{
    private readonly Func<PermissionState?> _read;
    private readonly Func<string> _info;
    private bool _asked;

    public PermissionRow(string id, string title, string brief, Func<string> info, Func<PermissionState?> read)
    {
        Id = id;
        Title = title;
        Brief = brief;
        _info = info;
        _read = read;
        Refresh();
    }

    /// <summary>The automation name of the row's parts ("Photos" → "PhotosAllow").</summary>
    public string Id { get; }
    public string Title { get; }
    public string Brief { get; }
    public string Info => _info();

    /// <summary>False while the row means nothing here (the location before photos may be read, say).</summary>
    [ObservableProperty] public partial bool IsShown { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllowed), nameof(IsPartial), nameof(IsNotAllowed), nameof(StatusText), nameof(HasAction))]
    public partial PermissionStatus Status { get; private set; }

    public bool IsAllowed => Status == PermissionStatus.Allowed;
    public bool IsPartial => Status == PermissionStatus.Partial;
    public bool IsNotAllowed => Status == PermissionStatus.NotAllowed;

    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    [ObservableProperty] public partial string ActionText { get; private set; } = "";

    public bool HasAction => !IsAllowed;

    public void Refresh()
    {
        var state = _read();
        IsShown = state is not null;
        if (state is null) return;
        Status = state.Status;
        StatusText = state.Status switch
        {
            PermissionStatus.Allowed => "Allowed",
            PermissionStatus.Partial => state.PartialLabel ?? "Some only",
            _ => "Not allowed",
        };
        ActionText = state.Status switch
        {
            PermissionStatus.Partial => state.AllowAllLabel ?? "Allow all…",
            PermissionStatus.NotAllowed when _asked => "Open settings",
            _ => "Allow",
        };
        OnPropertyChanged(nameof(Info));
    }

    [RelayCommand]
    private void Act()
    {
        if (_read() is not { } state) return;
        switch (state.Status)
        {
            case PermissionStatus.Partial:
                state.Settings();
                break;
            case PermissionStatus.NotAllowed when _asked:
                state.Settings();
                break;
            case PermissionStatus.NotAllowed:
                _asked = true;
                state.Ask();
                Refresh();
                break;
        }
    }
}

/// <summary>
/// Settings → <i>Permissions</i> on a phone: everything ASync may ask for, each as a compact row (<see cref="PermissionRow"/>), so a
/// person allows at once what this phone should back up and sets up the folders, albums and accounts afterwards, here or in the web
/// UI. Photos and videos (with the location in them on Android), contacts and calendars (and, on Android, adding them back for a
/// restore), and notifications where the app asks for them itself (Android 13+). Exists only when the platform has one of them;
/// All files access and the battery keep their own cards.
/// </summary>
public sealed class PermissionsViewModel
{
    private readonly ShellViewModel _shell;

    private PermissionsViewModel(ShellViewModel shell, IReadOnlyList<PermissionRow> rows)
    {
        _shell = shell;
        Rows = new ObservableCollection<PermissionRow>(rows);
    }

    /// <summary>The card's model, or null when the platform asks for none of these (desktops).</summary>
    public static PermissionsViewModel? Create(ShellViewModel shell)
    {
        var platform = shell.Platform;
        var rows = new List<PermissionRow>();
        if (platform.Photos is { } photos)
        {
            rows.Add(new PermissionRow("Photos", "Photos and videos", "Allow this to back up all photos or chosen albums.",
                () => photos.Texts.Explanation + (photos.OffersPartial ? " " + photos.Texts.PartialText : "") +
                      " Which albums are backed up is chosen for each Photos folder.",
                () => photos.Access switch
                {
                    MediaAccess.Unsupported => null,
                    var a => new PermissionState(Status(a), photos.Request, photos.OpenSettings, photos.Texts.AllowAllLabel, "Selected only"),
                }));
            // Android only (iOS's photos always carry it): shown once photos may be read, since the first question asks for both.
            if (photos.Texts.NoLocation is { } noLocation)
                rows.Add(new PermissionRow("PhotoLocation", "Photo locations", "Allow this to keep where each photo was taken.",
                    () => noLocation,
                    () => photos.Access is MediaAccess.None or MediaAccess.Unsupported ? null
                        : new PermissionState(photos.HasLocation ? PermissionStatus.Allowed : PermissionStatus.NotAllowed, photos.Request, photos.OpenSettings)));
        }
        foreach (var access in new[] { platform.Contacts, platform.Calendars })
        {
            if (access is null) continue;
            var contacts = access.Kind == FolderKind.Contacts;
            var noun = CollectionTexts.Noun(access.Kind);
            rows.Add(new PermissionRow(contacts ? "Contacts" : "Calendars", contacts ? "Contacts" : "Calendars", $"Allow this to back up your {noun}.",
                () => CollectionTexts.Explanation(access.Kind) + (access.Note is { } note ? " " + note : ""),
                () => access.Access switch
                {
                    MediaAccess.Unsupported => null,
                    var a => new PermissionState(Status(a), access.Request, access.OpenSettings, "Allow full access…", "Limited"),
                }));
            if (access.AsksWriteSeparately)
                rows.Add(new PermissionRow(contacts ? "RestoreContacts" : "RestoreCalendars", contacts ? "Restoring contacts" : "Restoring events",
                    $"Allow this to put {(contacts ? "contacts" : "events")} back from a backup.",
                    () => $"ASync adds {(contacts ? "contacts" : "events")} only when you restore a backup to this phone, and never changes or " +
                          $"deletes the ones you have. Without this, a restore asks for it first.",
                    () => access.Access is MediaAccess.Unsupported ? null
                        : new PermissionState(access.CanWrite ? PermissionStatus.Allowed : PermissionStatus.NotAllowed, access.RequestWrite, access.OpenSettings)));
        }
        if (platform.NotificationAccess is { } notifications)
            rows.Add(new PermissionRow("NotificationsPermission", "Notifications", "Allow this to hear when a folder fails or has conflicts.",
                () => "Android asks before an app may show notifications. ASync notifies only about folders that fail to sync or have " +
                      "conflicts; turn that off under This app.",
                () => new PermissionState(notifications.Allowed ? PermissionStatus.Allowed : PermissionStatus.NotAllowed, notifications.Request,
                    notifications.OpenSettings)));
        if (rows.Count == 0) return null;

        var vm = new PermissionsViewModel(shell, rows);
        void Changed() => shell.Post(vm.Refresh);
        if (platform.Photos is { } p) p.Changed += Changed;
        if (platform.Contacts is { } c) c.Changed += Changed;
        if (platform.Calendars is { } k) k.Changed += Changed;
        if (platform.NotificationAccess is { } n) n.Changed += Changed;
        return vm;
    }

    private static PermissionStatus Status(MediaAccess access) => access switch
    {
        MediaAccess.Full => PermissionStatus.Allowed,
        MediaAccess.Partial => PermissionStatus.Partial,
        _ => PermissionStatus.NotAllowed,
    };

    public ObservableCollection<PermissionRow> Rows { get; }

    public string Info =>
        $"Allow here what this {_shell.Platform.DeviceNoun} may back up, then set up its folders, albums and accounts here or in the web UI. " +
        "Nothing is read until a folder backs it up, and each permission can be taken back in the system settings.";

    /// <summary>Reads every permission again (a dialog was answered, the app came back to the front).</summary>
    public void Refresh()
    {
        foreach (var row in Rows) row.Refresh();
    }
}
