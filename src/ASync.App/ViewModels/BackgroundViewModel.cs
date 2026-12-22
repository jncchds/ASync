using ASync.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>
/// The phone's background side, in Settings and as the dashboard's prompt: on Android the battery-optimisation exemption
/// (explained, offered, the maker's extra steps as text) and UnifiedPush wake-ups through an installed distributor; on iOS
/// Background App Refresh, the notification permission and Apple's push (<see cref="IBackgroundServices.Texts"/>); and the
/// local "nothing synced in N days" reminder. Only exists when the platform has <see cref="IPlatformServices.Background"/>.
/// </summary>
public sealed partial class BackgroundViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private readonly IBackgroundServices _services;
    private bool _loading;

    public BackgroundViewModel(ShellViewModel shell, IBackgroundServices services)
    {
        _shell = shell;
        _services = services;
        services.Changed += () => shell.Post(Refresh);
        Refresh();
    }

    /// <summary>The platform's words for the card and the prompt.</summary>
    public BackgroundTexts Texts => _services.Texts;

    public static readonly int[] ReminderChoices = [0, 1, 2, 3, 7, 14];

    public IReadOnlyList<string> ReminderOptions { get; } =
        [.. ReminderChoices.Select(d => d switch { 0 => "Never", 1 => "After 1 day", _ => $"After {d} days" })];

    // ── Battery ───────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBatteryPrompt), nameof(BatteryText))]
    public partial bool BatteryUnrestricted { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBatteryPrompt))]
    public partial bool BatteryPromptDismissed { get; private set; }

    /// <summary>The dashboard's prompt: optimised, and not dismissed.</summary>
    public bool ShowBatteryPrompt => !BatteryUnrestricted && !BatteryPromptDismissed;

    public string BatteryText => _services.RestrictionText ?? (BatteryUnrestricted ? Texts.Unrestricted : Texts.Restricted);

    /// <summary>What holds background work back now, when the platform says more than allowed or not (iOS: Low Power Mode…).</summary>
    public string? RestrictionText => _services.RestrictionText;

    public string? VendorHint => _services.VendorHint;
    public bool HasVendorHint => VendorHint is not null;

    [RelayCommand]
    private void AllowBattery() => _services.RequestIgnoreBatteryOptimizations();

    [RelayCommand]
    private void OpenBatterySettings() => _services.OpenBatterySettings();

    [RelayCommand]
    private void DismissBatteryPrompt()
    {
        BatteryPromptDismissed = true;
        _shell.SaveSettings(_shell.Settings with { BatteryPromptDismissed = true });
    }

    // ── UnifiedPush ───────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDistributors), nameof(NoDistributor))]
    public partial IReadOnlyList<PushDistributor> Distributors { get; private set; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RegisterPushCommand))]
    public partial PushDistributor? SelectedDistributor { get; set; }

    public bool HasDistributors => _services.UsesDistributors && Distributors.Count > 0;
    public bool NoDistributor => _services.UsesDistributors && Distributors.Count == 0 && !PushActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoDistributor))]
    [NotifyCanExecuteChangedFor(nameof(UnregisterPushCommand))]
    public partial bool PushActive { get; private set; }

    [ObservableProperty] public partial string PushText { get; private set; } = "";

    [ObservableProperty] public partial bool PushProblem { get; private set; }

    private bool CanRegister() => SelectedDistributor is not null;

    [RelayCommand(CanExecute = nameof(CanRegister))]
    private void RegisterPush()
    {
        if (SelectedDistributor is { } d) _services.RegisterPush(d.Id);
        Refresh();
    }

    [RelayCommand(CanExecute = nameof(PushActive))]
    private void UnregisterPush()
    {
        _services.UnregisterPush();
        Refresh();
    }

    // ── Reminder ──────────────────────────────────────────────────────────────

    [ObservableProperty] public partial int ReminderIndex { get; set; }

    partial void OnReminderIndexChanged(int value)
    {
        if (_loading || value < 0 || value >= ReminderChoices.Length) return;
        _services.ReminderDays = ReminderChoices[value];
    }

    // ── Waking on movement (iOS) ──────────────────────────────────────────────

    public bool OffersWakeOnMove => _services.WakeOnMove is not null;

    [ObservableProperty] public partial bool WakeOnMove { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWakeOnMoveProblem))]
    public partial string? WakeOnMoveProblem { get; private set; }

    public bool HasWakeOnMoveProblem => WakeOnMoveProblem is not null;

    partial void OnWakeOnMoveChanged(bool value)
    {
        if (!_loading) _services.SetWakeOnMove(value);
    }

    /// <summary>Reads everything again (after the system's battery question, a distributor's answer, the app coming back).</summary>
    public void Refresh()
    {
        _loading = true;
        try
        {
            BatteryUnrestricted = _services.IsIgnoringBatteryOptimizations;
            OnPropertyChanged(nameof(BatteryText));
            OnPropertyChanged(nameof(RestrictionText));
            BatteryPromptDismissed = _shell.Settings.BatteryPromptDismissed;
            Distributors = _services.Distributors();
            var push = _services.Push;
            PushActive = _services.UsesDistributors && push.Distributor is not null;
            SelectedDistributor = Distributors.FirstOrDefault(d => d.Id == push.Distributor) ?? SelectedDistributor ?? Distributors.FirstOrDefault();
            PushProblem = push.Problem is not null;
            PushText = _services.PushStatusText ?? push switch
            {
                { Problem: { } problem } => problem,
                { Registered: true } => $"The server can wake this phone through {push.DistributorName ?? push.Distributor}.",
                { HasEndpoint: true } => $"{push.DistributorName ?? push.Distributor} gave an address; sending it to the server…",
                { Distributor: not null } => $"Waiting for {push.DistributorName ?? push.Distributor} to answer…",
                _ when Distributors.Count == 0 => "No UnifiedPush distributor is installed. Install ntfy (F-Droid or GitHub) to let the server wake this phone.",
                _ => "Off: folders sync on their schedule only.",
            };
            WakeOnMove = _services.WakeOnMove == true;
            WakeOnMoveProblem = _services.WakeOnMoveProblem;
            var days = _services.ReminderDays;
            ReminderIndex = Array.IndexOf(ReminderChoices, days) is >= 0 and var i ? i : Array.IndexOf(ReminderChoices, 3);
        }
        finally
        {
            _loading = false;
        }
    }
}
