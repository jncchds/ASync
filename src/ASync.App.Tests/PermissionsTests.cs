using ASync.App.Android;
using ASync.App.Services;
using ASync.App.ViewModels;
using ASync.App.Views;
using ASync.Contracts;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace ASync.App.Tests;

/// <summary>
/// Settings → Permissions on a phone: one compact row per permission (background work, All files access, photos, their location,
/// contacts, calendars, adding them back for a restore, the platform's switches), each asking the system once and then opening the
/// system settings; partial access leads to full; the battery and All files access keep a button to change them.
/// </summary>
public sealed class PermissionsTests
{
    private static readonly StorageVolumeInfo[] Volumes = [new("Internal storage", "/storage/emulated/0", true, false)];

    private static SystemPermission Switch(string id, FakeSwitch access) => new(id, id, $"Allow this to {id}.", $"What {id} is for.", access);

    private static ShellFixture Phone(Action<FakePlatform>? setup = null)
    {
        var f = new ShellFixture();
        f.Platform.Phone = true;
        f.Platform.BackgroundServices = new FakeBackground();
        f.Platform.StorageAccess = new FakeStorage(Volumes);
        f.Platform.PhotoAccess = new FakePhotos();
        f.Platform.ContactsAccess = new FakeCollectionAccess(FolderKind.Contacts);
        f.Platform.CalendarsAccess = new FakeCollectionAccess(FolderKind.Calendars);
        f.Platform.Switches.Add(Switch("NotificationsPermission", new FakeSwitch()));
        f.Platform.Switches.Add(Switch("KeepPermissions", new FakeSwitch()));
        setup?.Invoke(f.Platform);
        return f.Start(Statuses.Connected());
    }

    private static PermissionRow Row(SettingsViewModel settings, string id) => settings.Permissions!.Rows.Single(r => r.Id == id);

    private static FakeSwitch SwitchOf(FakePlatform platform, string id) => (FakeSwitch)platform.Switches.Single(s => s.Id == id).Access;

    /// <summary>A row of the card in a window (its grid carries the row's id as automation id).</summary>
    internal static Control RowView(Window window, string id) => window.GetVisualDescendants().OfType<Grid>()
        .First(g => AutomationProperties.GetAutomationId(g) == id && g.IsEffectivelyVisible);

    internal static List<string?> Texts(Control control) =>
        [.. control.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)];

    [Fact]
    public async Task Desktops_HaveNoPermissionsCard()
    {
        await using var f = new ShellFixture().Start(Statuses.Connected());
        Assert.Null(f.Shell.Permissions);
        Assert.False(new SettingsViewModel(f.Shell).HasPermissions);
    }

    [Fact]
    public async Task APhone_ListsEveryPermission_WithABrief()
    {
        await using var f = Phone();
        var settings = new SettingsViewModel(f.Shell);
        Assert.True(settings.HasPermissions);
        Assert.Equal(["Battery", "AllFilesAccess", "Photos", "PhotoLocation", "Contacts", "RestoreContacts", "Calendars", "RestoreCalendars",
            "NotificationsPermission", "KeepPermissions"], settings.Permissions!.Rows.Select(r => r.Id));
        Assert.All(settings.Permissions.Rows, r => Assert.StartsWith("Allow this to", r.Brief));
        Assert.All(settings.Permissions.Rows, r => Assert.False(string.IsNullOrWhiteSpace(r.Info)));
        // The location means nothing before photos may be read: its row waits.
        Assert.DoesNotContain("PhotoLocation", settings.Permissions.Rows.Where(r => r.IsShown).Select(r => r.Id));
        Assert.All(settings.Permissions.Rows.Where(r => r.IsShown), r => Assert.Equal(("Not allowed", "Allow"), (r.StatusText, r.ActionText)));
    }

    [Fact]
    public async Task Allow_AsksTheSystem_AndShowsTheAnswer()
    {
        await using var f = Phone();
        var settings = new SettingsViewModel(f.Shell);

        Row(settings, "Photos").ActCommand.Execute(null);
        Assert.Equal(["request"], f.Platform.PhotoAccess!.Calls);
        Assert.True(Row(settings, "Photos").IsAllowed);
        Assert.False(Row(settings, "Photos").HasAction);
        Assert.True(Row(settings, "PhotoLocation").IsShown);
        Assert.True(Row(settings, "PhotoLocation").IsAllowed);

        Row(settings, "Contacts").ActCommand.Execute(null);
        Assert.Equal(["read"], f.Platform.ContactsAccess!.Calls);
        Assert.True(Row(settings, "Contacts").IsAllowed);

        Row(settings, "RestoreCalendars").ActCommand.Execute(null);
        Assert.Equal(["write"], f.Platform.CalendarsAccess!.Calls);
        Assert.True(Row(settings, "RestoreCalendars").IsAllowed);

        Row(settings, "NotificationsPermission").ActCommand.Execute(null);
        Assert.Equal(["request"], SwitchOf(f.Platform, "NotificationsPermission").Calls);
        Assert.Equal("Allowed", Row(settings, "NotificationsPermission").StatusText);
    }

    [Fact]
    public async Task Refused_TheButtonOpensTheSystemSettings()
    {
        await using var f = Phone(p => SwitchOf(p, "KeepPermissions").Grants = false);
        var row = Row(new SettingsViewModel(f.Shell), "KeepPermissions");
        row.ActCommand.Execute(null);
        Assert.True(row.IsNotAllowed);
        Assert.Equal("Open settings", row.ActionText);
        row.ActCommand.Execute(null);
        Assert.Equal(["request", "settings"], SwitchOf(f.Platform, "KeepPermissions").Calls);
    }

    [Fact]
    public async Task PartialAccess_LeadsToFullAccess_InTheSystemSettings()
    {
        await using var f = Phone(p => p.PhotoAccess!.Access = MediaAccess.Partial);
        var settings = new SettingsViewModel(f.Shell);
        var photos = Row(settings, "Photos");
        Assert.True(photos.IsPartial);
        Assert.Equal("Selected only", photos.StatusText);
        Assert.Equal(AndroidTexts.Photos.AllowAllLabel, photos.ActionText);
        photos.ActCommand.Execute(null);
        Assert.Equal(["settings"], f.Platform.PhotoAccess!.Calls);
        // Android's location: asked for apart, once photos may be read.
        Assert.True(Row(settings, "PhotoLocation").IsShown);
        Assert.True(Row(settings, "PhotoLocation").IsNotAllowed);
    }

    [Fact]
    public async Task TheBattery_AsksForTheExemption_SaysTheMakersStep_AndKeepsItsSettingsButton()
    {
        await using var f = Phone();
        var services = f.Platform.BackgroundServices!;
        var battery = Row(new SettingsViewModel(f.Shell), "Battery");
        Assert.Equal(("Battery", "Allow this to sync on time with the app closed."), (battery.Title, battery.Brief));
        Assert.Equal("Xiaomi: also allow Autostart.", battery.Note);
        battery.ActCommand.Execute(null);
        Assert.Equal("battery", services.Calls[^1]);

        services.IsIgnoringBatteryOptimizations = true;
        services.RaiseChanged();
        Assert.True(battery.IsAllowed);
        Assert.Equal("Battery settings", battery.ActionText);
        battery.ActCommand.Execute(null);
        Assert.Equal("battery-settings", services.Calls[^1]);
    }

    [Fact]
    public async Task AllFilesAccess_IsARow_FollowingTheStorageModel()
    {
        await using var f = Phone();
        var storage = f.Platform.StorageAccess!;
        var row = Row(new SettingsViewModel(f.Shell), "AllFilesAccess");
        Assert.Contains(storage.UnreachableNote, row.Info);
        row.ActCommand.Execute(null);
        Assert.Equal(["request"], storage.Calls);
        storage.HasAllFilesAccess = true;
        storage.RaiseChanged();
        Assert.True(row.IsAllowed);
        Assert.Equal("Settings", row.ActionText);
    }

    [Fact]
    public async Task AChangeInTheSystemSettings_ShowsAtOnce()
    {
        await using var f = Phone();
        var settings = new SettingsViewModel(f.Shell);
        f.Platform.ContactsAccess!.Access = MediaAccess.Full;
        f.Platform.ContactsAccess.RaiseChanged();
        Assert.True(Row(settings, "Contacts").IsAllowed);
        var keep = SwitchOf(f.Platform, "KeepPermissions");
        keep.Allowed = true;
        keep.RaiseChanged();
        Assert.True(Row(settings, "KeepPermissions").IsAllowed);
    }

    [Fact]
    public async Task AnIphone_HasBackgroundAppRefresh_NoRestoreRows_AndTheLocalNetwork()
    {
        await using var f = Phone(p =>
        {
            p.BackgroundServices = new FakeBackground { Texts = iOS.IosBackgroundTexts.Texts, UsesDistributors = false, VendorHint = null };
            p.StorageAccess = null;
            p.ContactsAccess!.AsksWriteSeparately = false;
            p.CalendarsAccess!.AsksWriteSeparately = false;
            p.PhotoAccess!.Texts = iOS.IosPhotoTexts.Texts;
            p.Switches.Clear();
            p.Switches.Add(new SystemPermission("LocalNetwork", iOS.IosPermissionTexts.LocalNetworkTitle, iOS.IosPermissionTexts.LocalNetworkBrief,
                iOS.IosPermissionTexts.LocalNetworkInfo, new FakeSwitch()));
        });
        var settings = new SettingsViewModel(f.Shell);
        Assert.Equal(["Battery", "Photos", "Contacts", "Calendars", "LocalNetwork"], settings.Permissions!.Rows.Select(r => r.Id));
        Assert.Equal("Background App Refresh", Row(settings, "Battery").Title);
        Assert.Equal("Allow this to reach a server on your home network.", Row(settings, "LocalNetwork").Brief);
    }

    [AvaloniaFact]
    public async Task TheCard_ShowsItsRows_AndFitsAPhone()
    {
        await using var f = Phone();
        var window = new Window { Width = 360, Height = 760, Content = new ShellView { DataContext = f.Shell } };
        window.Show();
        f.Shell.OpenSettingsCommand.Execute(null);
        await Pump(() => window.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "PermissionsCard" && b.IsEffectivelyVisible));
        var card = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PermissionsCard");
        Assert.True(card.Bounds.Width <= 360);
        var texts = Texts(card);
        Assert.Contains("Photos and videos", texts);
        Assert.Contains("Allow this to back up all photos or chosen albums.", texts);
        Assert.DoesNotContain("Photo locations", texts);
        Assert.Equal(9, card.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && b.Content as string == "Allow"));
        // The old cards are gone: no "Folders on this phone", and Background sync keeps only wake-ups and the reminder.
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Border>(), b => b.Name == "StorageCard");
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "AllowBattery");
    }

    private static async Task Pump(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }
}
