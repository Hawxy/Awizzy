using SukiUI.Dialogs;

namespace Awizzy.App.Services;

public static class SukiDialogExtensions
{
    /// <summary>Shows a yes/no dialog in the manager's host; true when the user confirms.</summary>
    public static Task<bool> ConfirmAsync(
        this ISukiDialogManager dialogs, string title, string message, string confirmText = "OK") =>
        dialogs.CreateDialog()
            .WithTitle(title)
            .WithContent(message)
            .WithYesNoResult(confirmText, "Cancel")
            .TryShowAsync();
}
