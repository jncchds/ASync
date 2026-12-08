using System.Collections.ObjectModel;
using System.Globalization;
using ASync.Agent.Control;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>The lowest level the Log page shows: everything, information and up, warnings and up, errors.</summary>
public enum LogFilterLevel { Everything, Info, Warnings, Errors }

/// <summary>
/// The Log page: what the agent is doing, newest first, following live: each run's steps and results, folders it skipped and why,
/// problems. The agent keeps its last lines in memory (<see cref="LogPageDto.Capacity"/>); the full history is in its log file or
/// the system's log. Filters: the lowest level, a folder (or the agent), text in the message. New lines are fetched every
/// <see cref="FollowEvery"/> while the page is open and not paused.
/// </summary>
public sealed partial class LogViewModel : ObservableObject, IOverlay
{
    public const int PageSize = 300;
    /// <summary>Lines the page holds at most while following (older ones are dropped; "Older lines" fetches them again).</summary>
    public const int MaxLines = 3000;
    public static readonly TimeSpan FollowEvery = TimeSpan.FromSeconds(1);
    public const string AllSources = "All folders and the agent";

    private readonly ShellViewModel _shell;
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _searchDelay;
    private int _generation; // a filter change makes answers to older queries stale

    public LogViewModel(ShellViewModel shell)
    {
        _shell = shell;
        Sources.Add(AllSources);
        SelectedSource = AllSources;
        Subtitle = Explanation(null);
    }

    public ObservableCollection<LogLineViewModel> Lines { get; } = [];
    public ObservableCollection<string> Sources { get; } = [];

    [ObservableProperty] public partial LogFilterLevel Level { get; private set; } = LogFilterLevel.Info;
    [ObservableProperty] public partial string SelectedSource { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool Paused { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool LoadingOlder { get; private set; }
    [ObservableProperty] public partial bool AtEnd { get; private set; } = true;
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string Subtitle { get; private set; } = "";

    public bool IsEverything => Level == LogFilterLevel.Everything;
    public bool IsInfo => Level == LogFilterLevel.Info;
    public bool IsWarnings => Level == LogFilterLevel.Warnings;
    public bool IsErrors => Level == LogFilterLevel.Errors;
    public bool IsEmpty => Lines.Count == 0 && !IsLoading && Error is null;
    public bool CanLoadOlder => Lines.Count > 0 && !AtEnd;
    public string PauseText => Paused ? "▶ Follow live" : "⏸ Pause";
    public string EmptyText => Level != LogFilterLevel.Info || SelectedSource != AllSources || Search.Trim().Length > 0
        ? "No log lines that match the filter."
        : "No log lines yet. Press Sync now on a folder to see what happens.";

    /// <summary>On a computer the agent is a service with a log file; on a phone it runs in the app and keeps only these lines.</summary>
    private string Explanation(int? capacity) =>
        "What the agent is doing, step by step: each run's steps and how long they took, its results, folders it skipped and why, " +
        $"and problems. Not every file. The agent keeps its last {(capacity ?? 5000).ToString("N0", CultureInfo.InvariantCulture)} lines " +
        (_shell.Platform.DeviceNoun == "computer"
            ? "since it started; the full history is in its log file (Windows, macOS) or the system's log (Linux: journalctl --user -u async-agent)."
            : $"since the app started on this {_shell.Platform.DeviceNoun}.");

    private LogQueryDto Query(long? before = null, long? after = null) => new(before, after,
        Level switch
        {
            LogFilterLevel.Everything => LogSeverity.Debug,
            LogFilterLevel.Warnings => LogSeverity.Warning,
            LogFilterLevel.Errors => LogSeverity.Error,
            _ => LogSeverity.Information,
        },
        SelectedSource is { } s && s != AllSources ? s : null,
        Search.Trim() is { Length: > 0 } text ? text : null,
        PageSize);

    /// <summary>Loads the newest lines and follows until <see cref="Close"/>.</summary>
    public async Task StartAsync()
    {
        await ReloadAsync();
        _ = FollowAsync(_stop.Token);
    }

    private async Task FollowAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(FollowEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                if (!Paused && !IsLoading) await FetchNewerAsync(ct);
        }
        catch (OperationCanceledException) { }
    }

    private async Task<LogPageDto?> AskAsync(LogQueryDto query, CancellationToken ct)
    {
        if (_shell.Session is not { } session)
        {
            Error = "Not connected to the agent.";
            return null;
        }
        try
        {
            var page = await session.LogsAsync(query, ct);
            Error = null;
            return page;
        }
        catch (Exception e) when (e is ControlException or IOException or InvalidDataException or ObjectDisposedException)
        {
            Error = e.Message;
            return null;
        }
    }

    [RelayCommand]
    public async Task ReloadAsync()
    {
        var generation = ++_generation;
        IsLoading = true;
        try
        {
            var page = await AskAsync(Query(), _stop.Token);
            if (generation != _generation) return;
            Lines.Clear();
            if (page is not null)
            {
                foreach (var line in page.Lines) Lines.Add(new LogLineViewModel(line));
                AtEnd = page.Lines.Count < PageSize;
                UpdateSources(page);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (generation == _generation) IsLoading = false;
            Changed();
        }
    }

    private async Task FetchNewerAsync(CancellationToken ct)
    {
        var generation = _generation;
        var newest = Lines.Count > 0 ? Lines[0].Id : 0;
        var page = await AskAsync(Query(after: newest), ct);
        if (page is null || generation != _generation || Paused) return;
        UpdateSources(page);
        if (page.Lines.Count == 0) return;
        for (var i = page.Lines.Count - 1; i >= 0; i--)
            if (page.Lines[i].Id > newest) Lines.Insert(0, new LogLineViewModel(page.Lines[i]));
        while (Lines.Count > MaxLines)
        {
            Lines.RemoveAt(Lines.Count - 1);
            AtEnd = false;
        }
        Changed();
    }

    [RelayCommand]
    private async Task LoadOlderAsync()
    {
        if (Lines.Count == 0) return;
        var generation = _generation;
        LoadingOlder = true;
        try
        {
            var page = await AskAsync(Query(before: Lines[^1].Id), _stop.Token);
            if (page is null || generation != _generation) return;
            foreach (var line in page.Lines) Lines.Add(new LogLineViewModel(line));
            AtEnd = page.Lines.Count < PageSize;
        }
        catch (OperationCanceledException) { }
        finally
        {
            LoadingOlder = false;
            Changed();
        }
    }

    private void UpdateSources(LogPageDto page)
    {
        Subtitle = Explanation(page.Capacity);
        foreach (var source in page.Sources)
            if (!Sources.Contains(source)) Sources.Add(source);
    }

    [RelayCommand]
    private Task SetLevel(LogFilterLevel level)
    {
        if (Level == level) return Task.CompletedTask;
        Level = level;
        OnPropertyChanged(nameof(IsEverything));
        OnPropertyChanged(nameof(IsInfo));
        OnPropertyChanged(nameof(IsWarnings));
        OnPropertyChanged(nameof(IsErrors));
        return ReloadAsync();
    }

    [RelayCommand]
    private void TogglePause()
    {
        Paused = !Paused;
        OnPropertyChanged(nameof(PauseText));
    }

    [RelayCommand]
    public void Close() => _shell.Close(this);

    void IOverlay.OnClosed()
    {
        _stop.Cancel();
        _searchDelay?.Cancel();
    }

    partial void OnSelectedSourceChanged(string value)
    {
        if (value is null) return; // the ComboBox clears it while its items change
        _ = ReloadAsync();
    }

    partial void OnSearchChanged(string value) => _ = SearchSoonAsync();

    /// <summary>Typing waits a moment, so not every key asks the agent (continues on the caller's thread: the UI's).</summary>
    private async Task SearchSoonAsync()
    {
        _searchDelay?.Cancel();
        var delay = _searchDelay = new CancellationTokenSource();
        try { await Task.Delay(300, delay.Token); }
        catch (OperationCanceledException) { return; }
        await ReloadAsync();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanLoadOlder));
        OnPropertyChanged(nameof(EmptyText));
    }
}

/// <summary>One line of the Log page.</summary>
public sealed partial class LogLineViewModel(LogLineDto line) : ObservableObject
{
    public long Id => line.Id;
    public LogSeverity Severity => line.Level;
    public string Source => line.Source;
    public string Message => line.Message;
    public string? Detail => line.Detail;
    public bool HasDetail => line.Detail is not null;

    /// <summary>The time today, or the date and time for older lines (local time).</summary>
    public string Time
    {
        get
        {
            var local = line.At.ToLocalTime();
            return local.Date == DateTime.Today ? local.ToString("HH:mm:ss", CultureInfo.CurrentCulture) : local.ToString("g", CultureInfo.CurrentCulture);
        }
    }

    public string FullTime => line.At.ToLocalTime().ToString("F", CultureInfo.CurrentCulture);

    public string LevelText => line.Level switch
    {
        LogSeverity.Debug => "debug",
        LogSeverity.Information => "info",
        LogSeverity.Warning => "warning",
        _ => "error",
    };

    public bool IsDebug => line.Level == LogSeverity.Debug;
    public bool IsInfo => line.Level == LogSeverity.Information;
    public bool IsWarning => line.Level == LogSeverity.Warning;
    public bool IsError => line.Level == LogSeverity.Error;

    [ObservableProperty] public partial bool IsOpen { get; set; }

    [RelayCommand]
    private void ToggleDetail()
    {
        if (HasDetail) IsOpen = !IsOpen;
    }

    partial void OnIsOpenChanged(bool value) => OnPropertyChanged(nameof(DetailHint));

    public string DetailHint => !HasDetail ? "" : IsOpen ? "▾ details" : "▸ details";
}
