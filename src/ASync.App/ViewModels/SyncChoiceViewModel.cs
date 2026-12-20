using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>
/// One run condition in <see cref="SyncChoiceViewModel"/>: what it asks for, whether it holds on this device now, and whether
/// this run ignores it.
/// </summary>
public sealed partial class SyncConditionChoice(string label) : ObservableObject
{
    public string Label { get; } = label;

    /// <summary>"Holds now", "Not now: on mobile data", "This device cannot tell" (or "Checking…" until the agent answers).</summary>
    [ObservableProperty] public partial string StateText { get; set; } = "Checking…";

    /// <summary>True: it holds; false: it does not; null: unknown (an unknown condition never holds a run back).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMet), nameof(IsUnmet))]
    public partial bool? Holds { get; set; }

    public bool IsMet => Holds == true;
    public bool IsUnmet => Holds == false;

    /// <summary>This run ignores the condition (the tick). Suggested once the state is known: only a condition that does not hold.</summary>
    [ObservableProperty] public partial bool Ignore { get; set; }

    /// <summary>The person changed the tick: their choice stays when the state arrives.</summary>
    private bool _chosen;
    private bool _suggesting;

    partial void OnIgnoreChanged(bool value) => _chosen |= !_suggesting;

    /// <summary>Ticks the condition when it does not hold now (nothing else keeps the run back), unless the person chose already.</summary>
    public void Suggest()
    {
        if (_chosen) return;
        _suggesting = true;
        Ignore = Holds == false;
        _suggesting = false;
    }
}

/// <summary>
/// Sync now of a folder (or of every folder) whose run conditions are set: which of them this run ignores, each with whether it
/// holds now. Those that do not hold are ticked (ignored), so Sync now runs at once; those that hold, or that this device cannot
/// tell, stay unticked: the run keeps them. A condition left unticked that does not hold makes the run wait (the app says why,
/// and the folder runs once it holds).
/// </summary>
public sealed partial class SyncChoiceViewModel : ObservableObject, IOverlay
{
    private readonly ShellViewModel _shell;
    private readonly Func<RunConditionsDto, Task> _run;

    /// <summary>The ticks wait for the device's state: confirming before it is there would keep a condition nobody saw.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    public partial bool Loaded { get; private set; }

    public SyncChoiceViewModel(ShellViewModel shell, string title, RunConditionsDto conditions, Func<RunConditionsDto, Task> run)
    {
        _shell = shell;
        _run = run;
        Title = title;
        if (conditions.UnmeteredOnly) Choices.Add(Unmetered = new SyncConditionChoice("On Wi-Fi (not on mobile data or a metered hotspot)"));
        if (conditions.ChargingOnly) Choices.Add(Charging = new SyncConditionChoice("While charging"));
        if (conditions.BatteryNotLow) Choices.Add(Battery = new SyncConditionChoice("When the battery is not low"));
        foreach (var c in Choices) c.PropertyChanged += (_, _) => Refresh();
        Refresh();
    }

    public string Title { get; }

    public List<SyncConditionChoice> Choices { get; } = [];

    private SyncConditionChoice? Unmetered { get; }
    private SyncConditionChoice? Charging { get; }
    private SyncConditionChoice? Battery { get; }

    /// <summary>What happens on Sync now: it runs at once, or what it waits for.</summary>
    [ObservableProperty] public partial string Outcome { get; private set; } = "";

    /// <summary>A condition left unticked does not hold now: the run will wait.</summary>
    [ObservableProperty] public partial bool WillWait { get; private set; }

    [ObservableProperty] public partial string ConfirmText { get; private set; } = "Sync now";

    /// <summary>The conditions ticked (the ones this run ignores).</summary>
    public RunConditionsDto Ignored => new(Unmetered?.Ignore ?? false, Charging?.Ignore ?? false, Battery?.Ignore ?? false);

    private void Refresh()
    {
        var waitsFor = Choices.Where(c => !c.Ignore && c.Holds == false).Select(c => c.Label).ToList();
        WillWait = waitsFor.Count > 0;
        var honoured = Choices.Count(c => !c.Ignore);
        Outcome = WillWait
            ? $"It does not start now: it waits for {Lower(string.Join(", ", waitsFor))}, and runs once that holds."
            : !Loaded ? "Checking the network and battery…"
            : honoured == 0 ? "It runs now, whatever the network and battery."
            : honoured == Choices.Count ? "It runs now and ignores nothing: no condition holds it back."
            : "It runs now. Conditions without a tick still apply.";
        ConfirmText = WillWait ? "Sync when they hold" : "Sync now";
    }

    private static string Lower(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];

    /// <summary>Asks the agent for the device's network and battery now and shows whether each condition holds.</summary>
    public async Task LoadAsync()
    {
        DeviceStatusDto? now = null;
        if (_shell.Session is { } session)
            try { now = (await session.StatusAsync(CancellationToken.None)).Conditions; }
            catch (Exception e) when (Services.AgentErrors.IsTransient(e)) { }
        Apply(now);
    }

    /// <summary>Shows the device's conditions (null: unknown, from an older agent).</summary>
    public void Apply(DeviceStatusDto? now)
    {
        if (Unmetered is { } u)
        {
            u.Holds = now?.Metered is { } metered ? !metered : null;
            u.StateText = u.Holds switch
            {
                true => now!.Network is NetworkKind.WiFi or NetworkKind.Ethernet ? $"Holds now: on {Network(now.Network)}" : "Holds now: not metered",
                false => now!.Network is NetworkKind.None ? "Not now: no network" : $"Not now: on {Network(now.Network)} (metered)",
                null => "Not known on this device",
            };
        }
        if (Charging is { } c)
        {
            c.Holds = now?.Charging;
            c.StateText = c.Holds switch
            {
                true => "Holds now: charging",
                false => now!.BatteryPercent is { } p ? $"Not now: on battery ({p} %)" : "Not now: on battery",
                null => "Not known on this device",
            };
        }
        if (Battery is { } b)
        {
            b.Holds = now?.BatteryLow is { } low ? !low : null;
            b.StateText = b.Holds switch
            {
                true => now!.BatteryPercent is { } p ? $"Holds now: {p} %" : "Holds now",
                false => now!.LowPowerMode ? "Not now: Low Power Mode is on" : now.BatteryPercent is { } p ? $"Not now: {p} %" : "Not now: the battery is low",
                null => "Not known on this device",
            };
        }
        foreach (var choice in Choices) choice.Suggest();
        Loaded = true;
        Refresh();
    }

    private static string Network(NetworkKind kind) => kind switch
    {
        NetworkKind.WiFi => "Wi-Fi",
        NetworkKind.Cellular => "mobile data",
        NetworkKind.Ethernet => "Ethernet",
        NetworkKind.None => "no network",
        _ => "this network",
    };

    [RelayCommand(CanExecute = nameof(Loaded))]
    private async Task Confirm()
    {
        var ignored = Ignored;
        _shell.Close(this);
        await _run(ignored);
    }

    [RelayCommand]
    private void Cancel() => _shell.Close(this);

    bool IOverlay.IsDialog => true;
}
