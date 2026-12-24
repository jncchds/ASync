using ASync.App.Services;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>
/// Share log…: which lines of the agent's log go into the file (all at first), then the system's share sheet on a phone or a file
/// dialog on a computer. Regular lines name files and folders, which the dialog says while they are ticked.
/// </summary>
public sealed partial class ShareLogViewModel(ShellViewModel shell) : ObservableObject, IOverlay
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShareCommand))]
    public partial bool Errors { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShareCommand))]
    public partial bool Warnings { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShareCommand))]
    public partial bool Regular { get; set; } = true;

    [ObservableProperty] public partial string? Error { get; private set; }

    private bool OnComputer => shell.Platform.DeviceNoun == "computer";
    public string ConfirmText => OnComputer ? "Save file…" : "Share…";
    public bool CanShare => Errors || Warnings || Regular;

    public LogSeverity[] Levels =>
        [.. new[] { (Errors, LogSeverity.Error), (Warnings, LogSeverity.Warning), (Regular, LogSeverity.Information) }.Where(l => l.Item1).Select(l => l.Item2)];

    [RelayCommand(CanExecute = nameof(CanShare))]
    private async Task Share()
    {
        Error = null;
        if (shell.Session is not { } session)
        {
            Error = "Not connected to the agent.";
            return;
        }
        try
        {
            var reply = await session.LogFileAsync(new DeviceLogRequest(Levels), CancellationToken.None);
            if (reply.Packed is not { } packed)
            {
                Error = reply.Message ?? "The agent did not give its log.";
                return;
            }
            if (await shell.Platform.ShareTextAsync($"ASync log {DateTime.Now:yyyy-MM-dd HHmm}.txt", DeviceLogLimits.Unpack(packed))) shell.Close(this);
        }
        catch (Exception e) when (AgentErrors.IsTransient(e) || e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            Error = e.Message;
        }
    }

    [RelayCommand]
    private void Cancel() => shell.Close(this);

    bool IOverlay.IsDialog => true;
}
