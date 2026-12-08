using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>A folder's run conditions on this device (Wi-Fi, charging, battery) and their editor.</summary>
public sealed partial class FolderViewModel
{
    /// <summary>This device's run conditions in words ("Runs by itself only on Wi-Fi, while charging"), or null.</summary>
    [ObservableProperty] public partial string? ConditionsText { get; private set; }

    /// <summary>The run-conditions editor is open.</summary>
    [ObservableProperty] public partial bool EditingConditions { get; private set; }
    [ObservableProperty] public partial bool EditUnmeteredOnly { get; set; }
    [ObservableProperty] public partial bool EditChargingOnly { get; set; }
    [ObservableProperty] public partial bool EditBatteryNotLow { get; set; }

    /// <summary>What this platform ignores of the conditions.</summary>
    public string? ConditionsNote => shell.Platform.ConditionsNote;
    public bool HasConditionsNote => ConditionsNote is not null;

    public static string? Describe(RunConditionsDto? c)
    {
        if (c is null || !c.Any) return null;
        var parts = new List<string>();
        if (c.UnmeteredOnly) parts.Add("on Wi-Fi");
        if (c.ChargingOnly) parts.Add("while charging");
        if (c.BatteryNotLow) parts.Add("when the battery is not low");
        return $"Runs by itself only {string.Join(", ", parts)}";
    }

    [RelayCommand]
    private void EditConditions()
    {
        var c = _folder.Conditions ?? RunConditionsDto.None;
        (EditUnmeteredOnly, EditChargingOnly, EditBatteryNotLow) = (c.UnmeteredOnly, c.ChargingOnly, c.BatteryNotLow);
        EditingConditions = true;
    }

    [RelayCommand]
    private void CancelConditions() => EditingConditions = false;

    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task SaveConditions()
    {
        var conditions = new RunConditionsDto(EditUnmeteredOnly, EditChargingOnly, EditBatteryNotLow);
        if (await RunAsync((s, ct) => s.SetConditionsAsync(Id, conditions, ct)!)) EditingConditions = false;
    }
}
