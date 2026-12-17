using ASync.Contracts;

namespace ASync.App.Services;

/// <summary>
/// The phone's permission to read (and, for a restore only, add to) its contacts or calendars: Android's READ_CONTACTS /
/// WRITE_CONTACTS and READ_CALENDAR / WRITE_CALENDAR. Null on desktops (<see cref="IPlatformServices.Contacts"/>,
/// <see cref="IPlatformServices.Calendars"/>). iOS's Contacts and EventKit authorisation fit the same shape (limited contacts = Partial).
/// </summary>
public interface ICollectionAccess : IReadAccess
{
    /// <summary><see cref="FolderKind.Contacts"/> or <see cref="FolderKind.Calendars"/>.</summary>
    FolderKind Kind { get; }

    /// <summary>Whether ASync may add contacts or events (only a restore asks for it).</summary>
    bool CanWrite { get; }

    /// <summary>Asks the system to let ASync add to them, for a restore.</summary>
    void RequestWrite();

    /// <summary>The platform's own words below the explanation (iOS: which answer to choose, what iOS keeps from apps); null for none.</summary>
    string? Note => null;

    /// <summary>What partial access means here (iOS 18's limited contacts); null: the generic text.</summary>
    string? PartialText => null;

    /// <summary>
    /// Whether adding is a permission of its own (Android's WRITE_CONTACTS / WRITE_CALENDAR), offered on its own in Settings;
    /// false where one answer covers both (iOS).
    /// </summary>
    bool AsksWriteSeparately => true;
}

public static class CollectionTexts
{
    public static string Noun(FolderKind kind) => kind == FolderKind.Contacts ? "contacts" : "calendars";

    /// <summary>Why ASync asks to read contacts or calendars, before the system's question.</summary>
    public static string Explanation(FolderKind kind) => kind == FolderKind.Calendars
        ? "To back up your calendars ASync needs to read them: every event with its repetitions, changes, reminders and guests. It never " +
          "changes or deletes anything, and sends them only to your own server's storage (encrypted there if the folder is end-to-end). " +
          "ASync asks to add events only when you restore a backup."
        : "To back up your contacts ASync needs to read them: names, numbers, addresses, photos and the rest, of the accounts you choose. " +
          "It never changes or deletes anything, and sends them only to your own server's storage (encrypted there if the folder is " +
          "end-to-end). ASync asks to add contacts only when you restore a backup.";

    /// <summary>"312 contacts in 2 accounts", "1,840 events in 3 calendars".</summary>
    public static string Counts(FolderKind kind, int items, int collections) => kind == FolderKind.Contacts
        ? $"{Format.Count(items, "contact")} in {Format.Count(collections, "account")}"
        : $"{Format.Count(items, "event")} in {Format.Count(collections, "calendar")}";
}
