using ASync.App.Services;

namespace ASync.App.Android;

/// <summary>What the background card and the photos screen say on Android.</summary>
public static class AndroidTexts
{
    public static readonly BackgroundTexts Background = new(
        AllowanceLabel: "Battery",
        Unrestricted: "ASync may run in the background without battery restrictions.",
        Restricted: "Battery optimisation is on for ASync: Android may delay or skip its background syncs, most of all when the phone is idle.",
        PromptTitle: "Let ASync sync in the background",
        PromptExplanation:
            "Folders sync in the background on their schedule, also with the app closed. Android's battery optimisation can hold that " +
            "work back for hours. Allowing ASync to run in the background lets it sync on time; transfers still wait for the " +
            "conditions you set (Wi-Fi, charging).",
        AllowLabel: "Allow background sync",
        SettingsLabel: "Battery settings",
        PushLabel: "Wake-ups (UnifiedPush)",
        PushExplanation:
            "With a UnifiedPush distributor such as ntfy installed, the server can wake this phone when another device changes a " +
            "folder, when it has not synced for too long, or when you browse its folders from the web. Nothing else goes through it: " +
            "the message only says \"wake up\". " +
            "Without one, folders still sync on their schedule.",
        ReminderNote: "A notification from the phone itself, moved on after every successful run: it needs neither the server nor push.",
        PermissionBrief: "Allow this to sync on time with the app closed.");

    public static readonly PhotoTexts Photos = new(
        Explanation: "To back up your photos and videos ASync needs to read them. It reads each original as it is, never changes or deletes " +
                     "anything, and sends it only to your own server's storage (encrypted there if the folder is end-to-end). " +
                     "Allow the location in photos too, or Android removes it from what ASync reads.",
        PartialText: "With \"Select photos\" Android lets ASync see only the photos you pick, and only those are backed up; new photos are not " +
                     "seen until you pick them too. Choose \"Allow all\" in the settings to back up everything.",
        AllowAllLabel: "Allow all photos…",
        NoLocation: "Android removes the location from photos unless ASync may read it: allow \"media location\" to keep it in the backup.",
        CardPartial: "ASync may read only the photos chosen for it (\"Select photos\"): only those are backed up.");
}
