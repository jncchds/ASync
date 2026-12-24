using ASync.Agent.Control;
using ASync.Contracts;
using ASync.App.ViewModels;
using ASync.App.Views;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace ASync.App.Tests;

/// <summary>The Log page: the agent's recent lines, filtered, following live, paging back.</summary>
public class LogTests
{
    private static async Task<(ShellFixture F, LogViewModel Log)> OpenAsync(Action<FakeAgent>? lines = null)
    {
        var f = new ShellFixture();
        lines?.Invoke(f.Agent);
        await f.StartAndWait(Statuses.Connected());
        await f.Shell.OpenLogCommand.ExecuteAsync(null);
        return (f, f.Shell.Open<LogViewModel>()!);
    }

    [Fact]
    public async Task Opening_ShowsTheNewestLinesFirst_AndTheFolders()
    {
        var (f, log) = await OpenAsync(a =>
        {
            a.Log.Write(LogSeverity.Information, "Docs", "Listing the storage (no sync state yet)…");
            a.Log.Write(LogSeverity.Error, "agent", "Live updates are unavailable", "System.Net.Http.HttpRequestException: refused");
        });
        await using var _ = f;

        Assert.Equal(["Live updates are unavailable", "Listing the storage (no sync state yet)…"], log.Lines.Select(l => l.Message));
        Assert.Equal([LogViewModel.AllSources, "Docs", "agent"], log.Sources);
        Assert.Equal(("error", true, "▸ details"), (log.Lines[0].LevelText, log.Lines[0].HasDetail, log.Lines[0].DetailHint));
        log.Lines[0].ToggleDetailCommand.Execute(null);
        Assert.Equal((true, "▾ details"), (log.Lines[0].IsOpen, log.Lines[0].DetailHint));
        Assert.False(log.IsEmpty);
        Assert.Equal(LogSeverity.Information, f.Agent.LogQueries[0].MinLevel);
    }

    [Fact]
    public async Task NewLines_AppearWhileFollowing_NotWhilePaused()
    {
        var (f, log) = await OpenAsync();
        await using var _ = f;
        Assert.True(log.IsEmpty);
        Assert.Equal("No log lines yet. Press Sync now on a folder to see what happens.", log.EmptyText);

        f.Agent.Log.Write(LogSeverity.Information, "Docs", "Scanning the local folder…");
        await ShellFixture.Until(() => log.Lines.Count == 1, "the followed line");

        log.TogglePauseCommand.Execute(null);
        Assert.Equal("Follow live", log.PauseText);
        f.Agent.Log.Write(LogSeverity.Information, "Docs", "Comparing the two sides…");
        await Task.Delay(LogViewModel.FollowEvery * 2.5, TestContext.Current.CancellationToken);
        Assert.Single(log.Lines);

        log.TogglePauseCommand.Execute(null);
        await ShellFixture.Until(() => log.Lines.Count == 2, "the line after the pause");
        Assert.Equal("Comparing the two sides…", log.Lines[0].Message);
    }

    [Fact]
    public async Task TheFilters_AskTheAgentAgain()
    {
        var (f, log) = await OpenAsync(a =>
        {
            a.Log.Write(LogSeverity.Information, "Docs", "Listing the storage…");
            a.Log.Write(LogSeverity.Warning, "Photos", "Could not read IMG_1.jpg");
            a.Log.Write(LogSeverity.Information, "Photos", "Backing up…");
        });
        await using var _ = f;
        Assert.Equal(3, log.Lines.Count);

        Assert.Equal(["Debug", "Info", "Warning", "Error"], LogViewModel.Levels.Select(l => l.Label));
        Assert.Equal("Info", log.SelectedLevel.Label);
        log.SelectedLevel = LogViewModel.Levels[2];
        await ShellFixture.Until(() => log.Lines.Count == 1, "warnings and up");
        Assert.Equal(["Could not read IMG_1.jpg"], log.Lines.Select(l => l.Message));
        Assert.Equal("No log lines that match the filter.", log.SelectedLevel == LogViewModel.Levels[1] ? "" : log.EmptyText);

        log.SelectedLevel = LogViewModel.Levels[1];
        await ShellFixture.Until(() => log.Lines.Count == 3, "info and up");
        log.SelectedSource = "Docs";
        await ShellFixture.Until(() => log.Lines.Count == 1, "the folder's lines");
        Assert.Equal("Listing the storage…", log.Lines[0].Message);

        log.SelectedSource = LogViewModel.AllSources;
        await ShellFixture.Until(() => log.Lines.Count == 3, "every line again");
        log.Search = "backing";
        await ShellFixture.Until(() => log.Lines.Count == 1, "the search");
        Assert.Equal("Backing up…", log.Lines[0].Message);
        Assert.Equal("No log lines that match the filter.", log.EmptyText);
    }

    [Fact]
    public async Task OlderLines_PageBack()
    {
        var (f, log) = await OpenAsync(a =>
        {
            for (var i = 1; i <= LogViewModel.PageSize + 20; i++) a.Log.Write(LogSeverity.Information, "agent", $"line {i}");
        });
        await using var _ = f;
        Assert.Equal(LogViewModel.PageSize, log.Lines.Count);
        Assert.True(log.CanLoadOlder);

        await log.LoadOlderCommand.ExecuteAsync(null);
        Assert.Equal(LogViewModel.PageSize + 20, log.Lines.Count);
        Assert.Equal("line 1", log.Lines[^1].Message);
        Assert.False(log.CanLoadOlder);
    }

    [Fact]
    public async Task AnOldAgent_SaysToUpdate_AndBackCloses()
    {
        var (f, log) = await OpenAsync();
        await using var _ = f;
        f.Agent.Fail = new ControlException("Unknown operation \"logs\" (this agent speaks control protocol 1).");
        await log.ReloadCommand.ExecuteAsync(null);
        Assert.Equal("Unknown operation \"logs\" (this agent speaks control protocol 1).", log.Error);
        Assert.False(log.IsEmpty);

        Assert.True(f.Shell.GoBack());
        Assert.Null(f.Shell.Open<LogViewModel>());
    }

    [Fact]
    public async Task ShareLog_SendsEverythingAtFirst_AndOnlyWhatIsTicked()
    {
        var (f, log) = await OpenAsync(a =>
        {
            a.Log.Write(LogSeverity.Information, "Docs", "Uploading secret.pdf");
            a.Log.Write(LogSeverity.Error, "agent", "It broke");
        });
        await using var _ = f;
        f.Platform.Phone = true;

        log.ShareCommand.Execute(null);
        var share = f.Shell.Open<ShareLogViewModel>()!;
        Assert.Equal((true, true, true, "Share…"), (share.Errors, share.Warnings, share.Regular, share.ConfirmText));
        f.Platform.ShareCancelled = true;
        await share.ShareCommand.ExecuteAsync(null);
        Assert.NotNull(f.Shell.Open<ShareLogViewModel>()); // cancelled: still there
        Assert.Contains("secret.pdf", f.Platform.Shared.Single().Text);

        f.Platform.ShareCancelled = false;
        share.Regular = false;
        await share.ShareCommand.ExecuteAsync(null);
        Assert.Null(f.Shell.Open<ShareLogViewModel>());
        Assert.NotNull(f.Shell.Open<LogViewModel>());
        Assert.DoesNotContain("secret.pdf", f.Platform.Shared.Last().Text);
        Assert.Contains("It broke", f.Platform.Shared.Last().Text);
        Assert.StartsWith("ASync log ", f.Platform.Shared.Last().Name);

        share.Errors = share.Warnings = false;
        Assert.False(share.ShareCommand.CanExecute(null));
    }

    [Fact]
    public async Task ShareLog_AnOldAgent_SaysSo()
    {
        var (f, log) = await OpenAsync();
        await using var _ = f;
        log.ShareCommand.Execute(null);
        var share = f.Shell.Open<ShareLogViewModel>()!;
        f.Agent.Fail = new ControlException("Unknown operation \"log-file\".");
        await share.ShareCommand.ExecuteAsync(null);
        Assert.Equal("Unknown operation \"log-file\".", share.Error);
        Assert.Empty(f.Platform.Shared);
    }

    [AvaloniaFact]
    public async Task ShareLog_WarnsAboutNames_WhileRegularLinesAreTicked()
    {
        var f = new ShellFixture();
        await using var _ = f;
        f.Platform.Phone = true;
        f.Start(Statuses.Connected());
        var window = new Window { Width = 360, Height = 740, Content = new ShellView { DataContext = f.Shell } };
        window.Show();
        await Pump(() => f.Shell.Status is not null);
        var share = new ShareLogViewModel(f.Shell);
        f.Shell.Push(share);
        await Pump(() => window.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "ShareRegularNote"));
        var note = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ShareRegularNote");
        Assert.True(note.IsVisible);
        share.Regular = false;
        Assert.False(note.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task TheView_ListsTheLines_AndTheLevelButtonsFilter()
    {
        var f = new ShellFixture();
        await using var _ = f;
        f.Agent.Log.Write(LogSeverity.Information, "Docs", "Listing the storage (no sync state yet)…");
        f.Agent.Log.Write(LogSeverity.Information, "Docs", "Listing the storage (no sync state yet) (3,000 files) took 41.2 s");
        f.Agent.Log.Write(LogSeverity.Warning, "Docs", "Failed: The folder C:\\Users\\alice\\Docs does not exist (is the disk mounted?).");
        f.Agent.Log.Write(LogSeverity.Error, "agent", "\"Docs\": unexpected error.", "System.IO.IOException: The device is not ready.\n   at ASync.Engine…");
        f.Start(Statuses.Connected());
        var window = new Window { Width = 1000, Height = 640, Content = new ShellView { DataContext = f.Shell } };
        window.Show();
        await Pump(() => f.Shell.Status is not null);

        Named<Button>(window, "LogButton").Command!.Execute(null);
        await Pump(() => window.GetVisualDescendants().OfType<LogView>().Any(v => v.IsEffectivelyVisible)
                         && f.Shell.Open<LogViewModel>() is { Lines.Count: 4 });
        Assert.Equal(4, Named<ListBox>(window, "LogLines").ItemCount);

        f.Shell.Open<LogViewModel>()!.Lines[0].IsOpen = true;
        await Pump(() => true);
        Screenshot(window, "desktop-log");
        Assert.True(Named<TextBlock>(window, "LogButtonLabel").IsEffectivelyVisible);

        // A narrow window: the top bar's buttons keep only their icons, the lines put the message under the time and source.
        window.Width = 480;
        await Pump(() => true);
        window.UpdateLayout();
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("bar-label") && t.IsEffectivelyVisible);
        Screenshot(window, "desktop-log-narrow");
        window.Width = 1000;
        await Pump(() => true);

        Named<ComboBox>(window, "LogLevel").SelectedItem = LogViewModel.Levels[3]; // Error
        await Pump(() => f.Shell.Open<LogViewModel>()!.Lines.Count == 1);
        Named<Button>(window, "CloseLog").Command!.Execute(null);
        await Pump(() => f.Shell.Open<LogViewModel>() is null);
    }

    [AvaloniaFact]
    public async Task OnAPhone_ThePageFits_WithoutHorizontalOverflow()
    {
        var f = new ShellFixture();
        await using var _ = f;
        f.Platform.Phone = true;
        f.Agent.Log.Write(LogSeverity.Information, "Camera", "Backing up (full scan (no snapshot yet))…");
        f.Agent.Log.Write(LogSeverity.Information, "Camera", "Backing up (full scan (no snapshot yet)) took 2 min 14 s");
        f.Agent.Log.Write(LogSeverity.Warning, "A folder with a rather long name", "Failed: Cannot read /storage/emulated/0/DCIM/Camera (permission denied).");
        f.Agent.Log.Write(LogSeverity.Error, "agent", "Live updates are unavailable", "System.Net.Http.HttpRequestException: Connection refused\n   at ASync…");
        f.Start(Statuses.Connected());
        var window = new Window { Width = 360, Height = 740, Content = new ShellView { DataContext = f.Shell } };
        window.Show();
        await Pump(() => f.Shell.Status is not null);

        await f.Shell.OpenLogCommand.ExecuteAsync(null);
        await Pump(() => window.GetVisualDescendants().OfType<LogView>().Any(v => v.IsEffectivelyVisible) && f.Shell.Open<LogViewModel>() is { Lines.Count: 4 });
        f.Shell.Open<LogViewModel>()!.Lines[0].IsOpen = true;
        await Pump(() => true);
        window.UpdateLayout();

        var outside = window.GetVisualDescendants().OfType<Control>()
            .Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0 && c.TranslatePoint(new Point(c.Bounds.Width, 0), window) is { } right && right.X > 360.5)
            .Select(c => $"{c.GetType().Name} {c.Name} {c.Bounds.Width}")
            .ToList();
        Screenshot(window, "phone-log");
        Assert.Empty(outside);
    }

    /// <summary>With <c>ASYNC_APP_SCREENSHOTS=&lt;dir&gt;</c>: the page, light and dark.</summary>
    private static void Screenshot(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("ASYNC_APP_SCREENSHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        foreach (var (theme, variant) in new[] { ("light", ThemeVariant.Light), ("dark", ThemeVariant.Dark) })
        {
            Avalonia.Application.Current!.RequestedThemeVariant = variant;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            frame!.Save(Path.Combine(dir, $"{name}-{theme}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        Avalonia.Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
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

    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().First(c => c.Name == name && c.IsEffectivelyVisible);
}
