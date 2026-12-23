using ASync.Agent.Control;
using ASync.App.Services;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>The tray icon's three looks.</summary>
public enum TrayStatus { Ok, Syncing, Problem }

/// <summary>
/// The app's root: keeps a connection to the agent (reconnecting when it goes away), routes its status to a page —
/// <see cref="ServiceSetupViewModel"/> without an agent, <see cref="EnrollViewModel"/> before enrollment,
/// <see cref="DashboardViewModel"/> afterwards — and derives the tray's state and the notifications from the event stream.
/// All UI state changes happen on the thread that called <see cref="Start"/> (the UI thread in the app).
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IAgentConnector _connector;
    private readonly IAgentServiceManager _service;
    private readonly ISettingsStore _settingsStore;
    private readonly CancellationTokenSource _stop = new();
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly HashSet<int> _failing = [];
    private TaskCompletionSource _retry = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _loop = Task.CompletedTask;
    private bool _triedToStartService;
    private bool _reportedAgentVersion;

    public ShellViewModel(IAgentConnector connector, IAgentServiceManager service, IPlatformServices platform, ISettingsStore settings,
        TimeProvider? time = null, IUpdateService? updates = null)
    {
        _connector = connector;
        _service = service;
        _settingsStore = settings;
        Platform = platform;
        Time = time ?? TimeProvider.System;
        Settings = settings.Load();
        Dashboard = new DashboardViewModel(this);
        Enroll = new EnrollViewModel(this);
        ServiceSetup = new ServiceSetupViewModel(this, service);
        Updates = new UpdatesViewModel(this, updates ?? new NoUpdates("This version of ASync does not update itself."));
        Background = platform.Background is { } background ? new BackgroundViewModel(this, background) : null;
        Storage = platform.Storage is { } storage ? new StorageViewModel(this, storage) : null;
        Permissions = PermissionsViewModel.Create(this);
        Page = new ConnectingViewModel("Looking for the ASync agent…", null);
        TrayToolTip = "ASync";
        platform.ApplyTheme(Settings.Theme);
    }

    public IPlatformServices Platform { get; }
    public TimeProvider Time { get; }
    public DashboardViewModel Dashboard { get; }
    public EnrollViewModel Enroll { get; }
    public ServiceSetupViewModel ServiceSetup { get; }
    public UpdatesViewModel Updates { get; }

    /// <summary>Phones: battery, wake-ups and the reminder (null on desktops).</summary>
    public BackgroundViewModel? Background { get; }

    /// <summary>Phones: All files access (null on desktops).</summary>
    public StorageViewModel? Storage { get; }

    /// <summary>Phones: photos, contacts, calendars and notifications, to allow in Settings (null on desktops).</summary>
    public PermissionsViewModel? Permissions { get; }

    /// <summary>The agent's service, for the update (stopped before the program is replaced).</summary>
    internal IAgentServiceManager ServiceManager => _service;

    /// <summary>This run is the first after an update (the updater restarted the app with <c>--after-update</c>).</summary>
    public bool StartedAfterUpdate { get; init; }

    /// <summary>The app should exit now (the updater waits for it). The head ends its lifetime.</summary>
    public event Action? ExitRequested;

    internal void RequestExit() => ExitRequested?.Invoke();

    /// <summary>How long to wait before looking for the agent again.</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(3);

    public string AppVersion => Platform.AppVersion;

    public AppSettings Settings { get; private set; }

    public void SaveSettings(AppSettings settings)
    {
        Settings = settings;
        _settingsStore.Save(settings);
    }

    /// <summary>The agent connection, while there is one.</summary>
    public IAgentSession? Session { get; private set; }

    /// <summary>The agent's last full status (folders kept current by the folder events).</summary>
    public AgentStatusDto? Status { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsDashboard))]
    public partial object Page { get; private set; }

    /// <summary>The folders are on screen (enrolled and connected): the top bar offers Sync all and Pause all.</summary>
    public bool ShowsDashboard => Page is DashboardViewModel;

    // ── Overlays ──────────────────────────────────────────────────────────────

    private readonly List<IOverlay> _overlays = [];

    /// <summary>What is open over <see cref="Page"/>, bottom first.</summary>
    public IReadOnlyList<IOverlay> Overlays => _overlays;

    /// <summary>What is on top on screen (a dialog sits over every cover): what the back button closes.</summary>
    public IOverlay? Current => CurrentDialog ?? CurrentCover;

    /// <summary>The top cover, shown in place of <see cref="Page"/> below the top bar.</summary>
    public IOverlay? CurrentCover => _overlays.LastOrDefault(o => !o.IsDialog);

    /// <summary>The top cover is the Log, which scrolls its own list (the others scroll in the shell).</summary>
    public bool CoverFillsHeight => CurrentCover is LogViewModel;

    /// <summary>The top dialog, over everything.</summary>
    public IOverlay? CurrentDialog => _overlays.LastOrDefault(o => o.IsDialog);

    /// <summary>The open overlay of this type (the top one), or null.</summary>
    public T? Open<T>() where T : class, IOverlay => _overlays.OfType<T>().LastOrDefault();

    /// <summary>Shows an overlay on top. One of the same type that is open is closed first; the same one moves to the top.</summary>
    public void Push(IOverlay overlay)
    {
        if (!_overlays.Remove(overlay))
            foreach (var same in _overlays.Where(o => o.GetType() == overlay.GetType()).ToList()) Close(same);
        _overlays.Add(overlay);
        OverlaysChanged();
    }

    /// <summary>Closes the top overlay. False when nothing is open.</summary>
    public bool Pop()
    {
        if (Current is not { } top) return false;
        Close(top);
        return true;
    }

    /// <summary>Closes an overlay wherever it is on the stack (nothing when it is not open).</summary>
    public void Close(IOverlay overlay)
    {
        if (!_overlays.Remove(overlay)) return;
        overlay.OnClosed();
        OverlaysChanged();
    }

    private void OverlaysChanged()
    {
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(CurrentCover));
        OnPropertyChanged(nameof(CoverFillsHeight));
        OnPropertyChanged(nameof(CurrentDialog));
    }

    /// <summary>A short message at the top: what an action did, or why it failed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    public partial string? Message { get; private set; }

    [ObservableProperty] public partial bool MessageIsError { get; private set; }

    public bool HasMessage => Message is not null;

    [ObservableProperty] public partial TrayStatus TrayStatus { get; private set; }
    [ObservableProperty] public partial string TrayToolTip { get; private set; }

    /// <summary>Whether every folder is paused (the tray offers "Resume all" then).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseAllText))]
    public partial bool AllPaused { get; private set; }

    public string PauseAllText => AllPaused ? "Resume all" : "Pause all";

    /// <summary>Raised for every status the agent sends (the desktop head's tray listens).</summary>
    public event Action? StatusChanged;

    // ── Connection loop ───────────────────────────────────────────────────────

    public void Start()
    {
        if (StartedAfterUpdate) ShowMessage($"ASync was updated to {AppVersion}.");
        _loop = Task.WhenAll(RunAsync(_stop.Token), TickAsync(_stop.Token), Updates.RunAsync(_stop.Token));
    }

    /// <summary>Keeps "5 min ago" and "in 10 min" current.</summary>
    private async Task TickAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), Time, ct);
                Dashboard.Tick();
                Updates.Tick();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Look for the agent again now (after installing or starting it).</summary>
    public void Retry() => _retry.TrySetResult();

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            IAgentSession? session = null;
            try { session = await _connector.ConnectAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { /* unusable endpoint: treated as no agent */ }

            if (session is null)
            {
                try { await NoAgentAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                await WaitForRetryAsync(ct);
                continue;
            }

            Session = session;
            _triedToStartService = false;
            if (StartedAfterUpdate && !_reportedAgentVersion)
            {
                _reportedAgentVersion = true;
                var agent = session.Hello.AgentVersion;
                ShowMessage(agent == AppVersion ? $"ASync was updated to {AppVersion}; the agent runs it too."
                    : $"ASync was updated to {AppVersion}, but the agent runs version {agent} (another program, such as async-cli, runs it).");
            }
            try
            {
                await foreach (var e in session.SubscribeAsync(ct)) Apply(e);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { /* the agent went away mid-stream */ }
            finally
            {
                Session = null;
                await session.DisposeAsync();
            }
            if (ct.IsCancellationRequested) return;
            Status = null;
            Page = new ConnectingViewModel("The agent stopped", "Waiting for it to come back…");
            SetTray(TrayStatus.Problem, "ASync: the agent is not running");
            await WaitForRetryAsync(ct);
        }
    }

    private async Task WaitForRetryAsync(CancellationToken ct)
    {
        var retry = _retry.Task;
        try { await Task.WhenAny(Task.Delay(RetryInterval, Time, ct), retry); }
        catch (OperationCanceledException) { }
        if (retry.IsCompleted) _retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>No agent answers: start an installed one once, or offer to install it.</summary>
    private async Task NoAgentAsync(CancellationToken ct)
    {
        Status = null;
        var state = await _service.GetStateAsync(ct);
        if (state == AgentServiceState.Stopped && !_triedToStartService)
        {
            _triedToStartService = true;
            Page = new ConnectingViewModel("Starting the ASync agent…", null);
            try
            {
                await _service.StartAsync(ct);
                Retry();
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                ServiceSetup.Error = $"Could not start the agent: {e.Message}";
            }
        }
        if (state == AgentServiceState.Running)
            Page = new ConnectingViewModel("Connecting to the ASync agent…", "It is starting; this takes a moment.");
        else
        {
            ServiceSetup.State = state;
            Page = ServiceSetup;
        }
        SetTray(TrayStatus.Problem, "ASync: the agent is not running");
    }

    // ── Events ────────────────────────────────────────────────────────────────

    internal void Apply(ControlEvent e)
    {
        switch (e.Kind)
        {
            case ControlEventKinds.Status when e.Status is { } status:
                Status = status;
                ShowStatus(status);
                break;
            case ControlEventKinds.Folder or ControlEventKinds.RunFinished when e.Folder is { } folder && Status is { } current:
                Status = current with { Folders = [.. current.Folders.Select(f => f.FolderId == folder.FolderId ? folder : f)] };
                Dashboard.UpdateFolder(folder);
                if (e.Kind == ControlEventKinds.RunFinished && (e.Result ?? folder.LastResult) is { } result) OnRunFinished(result, folder);
                break;
        }
        UpdateTray();
        StatusChanged?.Invoke();
    }

    private void ShowStatus(AgentStatusDto status)
    {
        Updates.SetRequired(status.RequiredVersion, status.AgentVersion);
        if (status.State == AgentState.NotEnrolled)
        {
            Enroll.Update(status);
            Page = Enroll;
            foreach (var o in _overlays.Where(o => o is SettingsViewModel or AddFolderViewModel).ToList()) Close(o);
        }
        else
        {
            Dashboard.Update(status);
            Page = Dashboard;
        }
        Open<SettingsViewModel>()?.Update(status);
        foreach (var f in status.Folders)
            if (f.LastResult is { Ok: false, Skipped: false }) _failing.Add(f.FolderId);
            else _failing.Remove(f.FolderId);
    }

    /// <summary>A system notification when a folder starts failing (not on every retry) and for conflict copies.</summary>
    private void OnRunFinished(FolderRunDto result, FolderStatusDto folder)
    {
        // Too old for the server: every run fails, and one notification says why (UpdatesViewModel).
        var notify = Settings.Notifications && Status?.RequiredVersion is null;
        // A locked end-to-end folder cannot run until it is unlocked: its card says so, a notification on every try would not help.
        if (!result.Ok && !result.Skipped && folder.Locked) return;
        if (!result.Ok && !result.Skipped)
        {
            if (_failing.Add(result.FolderId) && notify) Platform.Notify($"Sync failed: {result.Name}", result.Message);
        }
        else if (result.Ok)
        {
            if (_failing.Remove(result.FolderId) && notify) Platform.Notify($"{result.Name} syncs again", result.Message);
        }
        if (result.Conflicts > 0 && notify)
            Platform.Notify($"{result.Conflicts} conflict{(result.Conflicts == 1 ? "" : "s")} in {result.Name}",
                "Both versions were kept: the other one is next to it, named \"… (conflict …)\".");
    }

    private void UpdateTray()
    {
        var status = Status;
        if (status is null) return;
        var folders = status.Folders;
        AllPaused = folders.Count > 0 && folders.All(f => f.Paused);
        var busy = folders.Count(f => f.Activity is FolderActivity.Syncing or FolderActivity.BackingUp or FolderActivity.Maintenance);
        var problem = status.State switch
        {
            _ when status.RequiredVersion is not null => "an update is needed to keep syncing",
            AgentState.NotEnrolled => "not set up yet",
            AgentState.Revoked => "this device was removed from the account",
            AgentState.Offline => "the server cannot be reached",
            _ => null,
        };
        problem ??= folders.FirstOrDefault(f => f.LastResult is { Ok: false, Skipped: false }) is { } failed ? $"{failed.Name} failed"
            : folders.FirstOrDefault(f => f.Alerts is { Count: > 0 }) is { } alerted ? $"{alerted.Name}: {Format.Alert(alerted.Alerts![0].Kind).ToLowerInvariant()}"
            : folders.FirstOrDefault(f => f.Locked) is { } locked ? $"{locked.Name} is locked"
            : null;
        if (problem is not null) SetTray(TrayStatus.Problem, $"ASync: {problem}");
        else if (busy > 0) SetTray(TrayStatus.Syncing, $"ASync: syncing {busy} folder{(busy == 1 ? "" : "s")}");
        else SetTray(TrayStatus.Ok, folders.Count == 0 ? "ASync: no folders yet" : "ASync: up to date");
    }

    private void SetTray(TrayStatus status, string tip)
    {
        TrayStatus = status;
        TrayToolTip = tip;
    }

    // ── Actions ───────────────────────────────────────────────────────────────

    /// <summary>How long a message about a success stays (errors stay until dismissed or replaced).</summary>
    public TimeSpan MessageLifetime { get; init; } = TimeSpan.FromSeconds(8);

    private int _messageVersion;

    public void ShowMessage(string? message, bool error = false)
    {
        Message = message;
        MessageIsError = error;
        var version = ++_messageVersion;
        if (message is not null && !error) _ = ClearLaterAsync(version);
    }

    private async Task ClearLaterAsync(int version)
    {
        try { await Task.Delay(MessageLifetime, Time, _stop.Token); }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }
        if (version == _messageVersion) Message = null;
    }

    [RelayCommand]
    private void DismissMessage() => Message = null;

    /// <summary>Runs an action on the UI thread (the one that made the shell): at once when called there, posted otherwise.</summary>
    public void Post(Action action)
    {
        if (_ui is { } ui && SynchronizationContext.Current != ui) ui.Post(_ => action(), null);
        else action();
    }

    /// <summary>
    /// Runs a request on the agent; its message (or the error) is shown at the top. Returns false when it failed or no
    /// agent was connected.
    /// </summary>
    public async Task<bool> RunAsync(Func<IAgentSession, CancellationToken, Task<string?>> action)
    {
        if (await TryAsync(action) is not { } error) return true;
        ShowMessage(error, error: true);
        return false;
    }

    /// <summary>
    /// Like <see cref="RunAsync"/>, but the error is returned for a form or dialog to show beside its fields, not at the top.
    /// Null when it worked (its message is shown at the top).
    /// </summary>
    public async Task<string?> TryAsync(Func<IAgentSession, CancellationToken, Task<string?>> action)
    {
        if (Session is not { } session) return "The ASync agent is not running.";
        try
        {
            if (await action(session, _stop.Token) is { } message) ShowMessage(message);
            return null;
        }
        catch (Exception e) when (AgentErrors.IsTransient(e))
        {
            return e.Message;
        }
    }

    /// <summary>Sync every folder now, every run condition ignored (the automation's; people get <see cref="AskSyncAllCommand"/>).</summary>
    [RelayCommand]
    private Task SyncAll() => SyncAllAsync(null);

    /// <summary>The run conditions any folder of this device has (null: none), which Sync all offers to ignore.</summary>
    public RunConditionsDto? AllConditions =>
        (Status?.Folders ?? []).Where(f => !f.Paused).Select(f => f.Conditions).Aggregate((RunConditionsDto?)null, RunConditionsDto.Union) is { Any: true } any
            ? any : null;

    /// <summary>
    /// Sync all (the top bar, the tray): at once when no folder has run conditions here; otherwise a choice of the ones to ignore,
    /// each with whether it holds now (<see cref="SyncChoiceViewModel"/>).
    /// </summary>
    [RelayCommand]
    private async Task AskSyncAll()
    {
        if (AllConditions is not { } conditions)
        {
            await SyncAllAsync(null);
            return;
        }
        var choice = new SyncChoiceViewModel(this, "Sync every folder now", conditions, SyncAllAsync);
        Push(choice);
        await choice.LoadAsync();
    }

    private Task SyncAllAsync(RunConditionsDto? ignore) => RunAsync(async (s, ct) =>
    {
        ShowMessage("Syncing every folder…");
        var results = await s.SyncAsync(null, ct, ignore);
        var failed = results.Count(r => !r.Ok && !r.Skipped);
        // Folders that wait for the conditions this run kept, or were stopped: said at the top and as a notification.
        var waiting = ignore is null ? [] : results.Where(r => r.Deferred).ToList();
        var ran = results.Count - waiting.Count;
        var text = failed == 0 ? $"Synced {ran} folder{(ran == 1 ? "" : "s")}." : $"{failed} of {results.Count} folders failed.";
        if (waiting.Count == 0) return text;
        var why = string.Join("; ", waiting.Select(r => $"{r.Name}: {r.Message}"));
        Platform.Notify(waiting.Count == 1 ? $"{waiting[0].Name} did not sync" : $"{waiting.Count} folders did not sync", why);
        return waiting.All(r => r.Conditions)
            ? $"{text} Not now, they sync by themselves once their conditions hold — {why}."
            : $"{text} Not finished, they go on by themselves — {why}.";
    });

    [RelayCommand]
    private Task PauseAll() => RunAsync(async (s, ct) =>
    {
        var folders = Status?.Folders ?? [];
        var pause = !AllPaused;
        foreach (var f in folders.Where(f => f.Paused != pause)) await s.SetPausedAsync(f.FolderId, pause, ct);
        return pause ? "Every folder is paused on this device." : "Every folder runs again.";
    });

    public string? WebUiUrl => Status?.Device?.ServerUrl ?? Settings.LastServer;

    /// <summary>Whether to show the web UI buttons (not on phones: see <see cref="IPlatformServices.OffersWebUi"/>).</summary>
    public bool OffersWebUi => Platform.OffersWebUi;

    [RelayCommand]
    private async Task OpenWebUi()
    {
        if (WebUiUrl is { } url) await Platform.OpenUrlAsync(url);
        else ShowMessage("Enroll this device first: the web UI is on its server.", error: true);
    }

    /// <summary>The project's GitHub repository: the version pill opens it, the Settings' About names it.</summary>
    public const string RepositoryUrl = "https://github.com/jncchds/ASync";

    [RelayCommand]
    private Task OpenRepository() => Platform.OpenUrlAsync(RepositoryUrl);

    [RelayCommand]
    private void OpenSettings()
    {
        var settings = new SettingsViewModel(this);
        if (Status is { } status) settings.Update(status);
        Push(settings);
    }

    [RelayCommand]
    private Task OpenLog()
    {
        if (Open<LogViewModel>() is { } open)
        {
            Push(open);
            return open.ReloadCommand.ExecuteAsync(null);
        }
        var page = new LogViewModel(this);
        Push(page);
        return page.StartAsync();
    }

    /// <summary>Opens New folder (or, with <paramref name="join"/>, Add this device to a folder) and asks the agent what this device may do.</summary>
    public Task OpenAddFolderAsync(bool join)
    {
        var page = new AddFolderViewModel(this, join);
        if (Open<SettingsViewModel>() is { } settings) Close(settings);
        Push(page);
        return page.ReloadCommand.ExecuteAsync(null);
    }

    /// <summary>Add folder: a new one, or one of the account's (the form's two tabs).</summary>
    [RelayCommand]
    private Task AddFolder() => OpenAddFolderAsync(join: false);

    /// <summary>
    /// The system's back gesture (Android's back button, Escape): closes the top overlay (a dialog is cancelled, its
    /// secret cleared), else the message. False when there is nothing to close: the head then lets the system go back.
    /// </summary>
    public bool GoBack()
    {
        if (Pop()) return true;
        if (Message is not null)
        {
            ShowMessage(null);
            return true;
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _loop; }
        catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}

/// <summary>A page that only says what the app is waiting for.</summary>
public sealed record ConnectingViewModel(string Title, string? Detail);
