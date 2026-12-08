using System.Windows.Input;

namespace ASync.App.ViewModels;

/// <summary>An entry of a folder card's ⋯ menu.</summary>
public sealed record FolderAction(string Label, ICommand Command);

/// <summary>The questions and small editors that open over the page (<see cref="Views.PanelDialogView"/>).</summary>
public enum DialogPanel { Leave, Conditions, Restore, SignOut }

/// <summary>
/// One of <see cref="DialogPanel"/> as a dialog on the shell's stack. <paramref name="Owner"/> (a folder card, Settings)
/// keeps the state and commands; <paramref name="Closed"/> tells it the dialog went (Cancel, Escape, the back button).
/// </summary>
public sealed record PanelDialog(object Owner, DialogPanel Panel, Action Closed) : IOverlay
{
    bool IOverlay.IsDialog => true;

    void IOverlay.OnClosed() => Closed();

    public bool IsLeave => Panel == DialogPanel.Leave;
    public bool IsConditions => Panel == DialogPanel.Conditions;
    public bool IsRestore => Panel == DialogPanel.Restore;
    public bool IsSignOut => Panel == DialogPanel.SignOut;

    /// <summary>Shows or closes the owner's dialog as its flag changes; returns the open one (null when closed).</summary>
    public static PanelDialog? Toggle(ShellViewModel shell, PanelDialog? open, bool show, object owner, DialogPanel panel, Action closed)
    {
        if (show)
        {
            if (open is not null) return open;
            var dialog = new PanelDialog(owner, panel, closed);
            shell.Push(dialog);
            return dialog;
        }
        if (open is not null) shell.Close(open);
        return null;
    }
}
