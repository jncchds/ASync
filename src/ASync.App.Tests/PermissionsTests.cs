using ASync.App.Android;
using ASync.App.Services;
using ASync.App.ViewModels;
using ASync.App.Views;
using ASync.Contracts;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace ASync.App.Tests;

/// <summary>
/// Settings → Permissions on a phone: one compact row per permission (photos, their location, contacts, calendars, adding them back
/// for a restore, notifications), each asking the system once and then opening the system settings; partial access leads to full.
/// </summary>
public sealed class PermissionsTests
{
    private static ShellFixture Phone(Action<FakePlatform>? setup = null)
    {
        var f = new ShellFixture();
        f.Platform.Phone = true;
        f.Platform.PhotoAccess = new FakePhotos();
        f.Platform.ContactsAccess = new FakeCollectionAccess(FolderKind.Contacts);
        f.Platform.CalendarsAccess = new FakeCollectionAccess(FolderKind.Calendars);
        f.Platform.NotificationPermission = new FakeNotificationAccess();
        setup?.Invoke(f.Platform);
        return f.Start(Statuses.Connected());
    }

    private static PermissionRow Row(SettingsViewModel settings, string id) => settings.Permissions!.Rows.Single(r => r.Id == id);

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
        Assert.Equal(["Photos", "PhotoLocation", "Contacts", "RestoreContacts", "Calendars", "RestoreCalendars", "NotificationsPermission"],
            settings.Permissions!.Rows.Select(r => r.Id));
        Assert.All(settings.Permissions.Rows, r => Assert.StartsWith("Allow this to", r.Brief));
        Assert.All(settings.Permissions.Rows, r => Assert.False(string.IsNullOrWhiteSpace(r.Info)));
        // The location means nothing before photos may be read: its row waits.
        Assert.Equal(["Photos", "Contacts", "RestoreContacts", "Calendars", "RestoreCalendars", "NotificationsPermission"],
            settings.Permissions.Rows.Where(r => r.IsShown).Select(r => r.Id));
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
        Assert.Equal(["request"], f.Platform.NotificationPermission!.Calls);
        Assert.Equal("Allowed", Row(settings, "NotificationsPermission").StatusText);
    }

    [Fact]
    public async Task Refused_TheButtonOpensTheSystemSettings()
    {
        await using var f = Phone(p => p.NotificationPermission!.Grants = false);
        var row = Row(new SettingsViewModel(f.Shell), "NotificationsPermission");
        row.ActCommand.Execute(null);
        Assert.True(row.IsNotAllowed);
        Assert.Equal("Open settings", row.ActionText);
        row.ActCommand.Execute(null);
        Assert.Equal(["request", "settings"], f.Platform.NotificationPermission!.Calls);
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
    public async Task AChangeInTheSystemSettings_ShowsAtOnce()
    {
        await using var f = Phone();
        var settings = new SettingsViewModel(f.Shell);
        f.Platform.ContactsAccess!.Access = MediaAccess.Full;
        f.Platform.ContactsAccess.RaiseChanged();
        Assert.True(Row(settings, "Contacts").IsAllowed);
    }

    [Fact]
    public async Task WhereOneAnswerCoversAdding_ThereIsNoRestoreRow()
    {
        await using var f = Phone(p =>
        {
            p.ContactsAccess!.AsksWriteSeparately = false;
            p.CalendarsAccess!.AsksWriteSeparately = false;
            p.PhotoAccess!.Texts = ASync.App.iOS.IosPhotoTexts.Texts;
            p.NotificationPermission = null;
        });
        Assert.Equal(["Photos", "Contacts", "Calendars"], new SettingsViewModel(f.Shell).Permissions!.Rows.Select(r => r.Id));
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
        var texts = card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.Contains("Photos and videos", texts);
        Assert.Contains("Allow this to back up all photos or chosen albums.", texts);
        Assert.DoesNotContain("Photo locations", texts);
        Assert.Equal(6, card.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && b.Content as string == "Allow"));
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
