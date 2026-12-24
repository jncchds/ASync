using ASync.Agent.Control;
using ASync.App.Controls;
using ASync.App.Services;
using ASync.App.ViewModels;
using ASync.App.Views;
using ASync.Contracts;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ASync.App.Tests;

/// <summary>
/// Phone-width renders of the main screens, light and dark, for reviews and the README: only with
/// <c>ASYNC_APP_SHOTS=&lt;directory&gt;</c> set (does nothing otherwise).
/// </summary>
public class ScreenshotTests
{
    private static readonly string? Directory = Environment.GetEnvironmentVariable("ASYNC_APP_SHOTS");

    [AvaloniaFact]
    public async Task PhoneScreens()
    {
        if (string.IsNullOrEmpty(Directory)) return;
        System.IO.Directory.CreateDirectory(Directory);
        var now = DateTimeOffset.UtcNow;
        var f = new ShellFixture();
        await using var _ = f;
        f.Platform.Phone = true;
        // Settings' Permissions card: photos for some only, contacts allowed, the rest still to allow.
        f.Platform.PhotoAccess = new FakePhotos { Access = MediaAccess.Partial };
        f.Platform.ContactsAccess = new FakeCollectionAccess(FolderKind.Contacts) { Access = MediaAccess.Full, CanWrite = true };
        f.Platform.CalendarsAccess = new FakeCollectionAccess(FolderKind.Calendars);
        f.Platform.BackgroundServices = new FakeBackground();
        f.Platform.StorageAccess = new FakeStorage(new StorageVolumeInfo("Internal storage", "/storage/emulated/0", true, false)) { HasAllFilesAccess = true };
        f.Platform.Switches.Add(new SystemPermission("NotificationsPermission", "Notifications", "Allow this to hear when a folder fails or has conflicts.", "", new FakeSwitch()));
        f.Platform.Switches.Add(new SystemPermission("KeepPermissions", "Keep permissions", "Allow this to keep its permissions while you don't open the app.", "", new FakeSwitch()));
        f.Agent.Log.Write(LogSeverity.Information, "Docs", "Scanning the local folder…");
        f.Agent.Log.Write(LogSeverity.Information, "Docs", "Listing the storage (3,000 files) took 41 s");
        f.Agent.Log.Write(LogSeverity.Warning, "Photos", "Could not read IMG_1.jpg: permission denied");
        f.Agent.Log.Write(LogSeverity.Error, "agent", "Live updates are unavailable", "System.Net.Http.HttpRequestException: refused");
        f.Start(Statuses.Connected(
            Statuses.Folder(1, "Docs", "/storage/emulated/0/Docs") with
            {
                LastResult = new FolderRunDto(1, "Docs", true, "3 up, 1 down", false, now.AddMinutes(-4)),
            },
            Statuses.Folder(2, "Music", "/storage/emulated/0/Music") with
            {
                Mode = SyncMode.Mirror, Direction = MirrorDirection.Download, Encryption = FolderEncryption.None,
                LastResult = new FolderRunDto(2, "Music", false, "The storage refused the login", false, now.AddMinutes(-20)),
            },
            Statuses.Folder(3, "Vault", "/storage/emulated/0/Vault") with { Mode = SyncMode.Backup, Encryption = FolderEncryption.EndToEnd, Locked = true },
            Statuses.Folder(4, "Projects", "") with { Mode = SyncMode.Backup, Paused = true }));
        var window = new Window { Width = 390, Height = 844, Content = new ShellView { DataContext = f.Shell } };
        window.Show();
        await Until(() => f.Shell.Dashboard.Folders.Count == 4);
        var docs = f.Shell.Dashboard.Folders.Single(c => c.Name == "Docs");

        await Both(window, "dashboard");
        Fakes.More(docs, "Stop syncing here…");
        await Both(window, "leave-dialog");
        f.Shell.Pop();
        Fakes.More(docs, "Conditions…");
        await Both(window, "conditions-dialog");
        f.Shell.Pop();

        await f.Shell.AddFolderCommand.ExecuteAsync(null);
        await Until(() => f.Shell.Open<AddFolderViewModel>() is { Loaded: true });
        f.Shell.Open<AddFolderViewModel>()!.Name = "Holiday Photos";
        await Both(window, "add-folder");
        // An ⓘ opened (once per theme: a popup takes the theme it opened with).
        var info = window.GetVisualDescendants().OfType<InfoButton>().First(b => b.Name == "EncryptionHint");
        foreach (var (variant, theme) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            Dispatcher.UIThread.RunJobs();
            info.Flyout!.ShowAt(info);
            await Until(() => info.TextBlock.Bounds.Width > 0);
            for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            using (var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("no frame"))
                frame.Save(Path.Combine(Directory!, $"phone-info-flyout-{theme}.png"), PngBitmapEncoderOptions.Default);
            info.Flyout.Hide();
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        f.Shell.Open<AddFolderViewModel>()!.CloseCommand.Execute(null);

        f.Shell.OpenSettingsCommand.Execute(null);
        await Both(window, "settings");
        f.Shell.Pop();

        await f.Shell.OpenLogCommand.ExecuteAsync(null);
        await Until(() => f.Shell.Open<LogViewModel>() is { Lines.Count: > 0 });
        await Both(window, "log");
        f.Shell.Push(new ShareLogViewModel(f.Shell));
        await Both(window, "share-log");
    }

    private static async Task Both(Window window, string name)
    {
        foreach (var (variant, theme) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
        {
            Application.Current!.RequestedThemeVariant = variant;
            for (var i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            // The whole page, not only the window: a long page grows the window to its height.
            var height = Math.Max(844, window.GetVisualDescendants().OfType<ScrollViewer>().Select(s => s.Extent.Height + 64).DefaultIfEmpty(0).Max());
            window.Height = height;
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("no frame");
            frame.Save(Path.Combine(Directory!, $"phone-{name}-{theme}.png"), PngBitmapEncoderOptions.Default);
            window.Height = 844;
        }
        Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(25); }
        if (!condition()) throw new TimeoutException();
    }
}
