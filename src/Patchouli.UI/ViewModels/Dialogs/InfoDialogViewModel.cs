using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Dialogs;

public sealed class InfoDialogViewModel
{
    public InfoDialogViewModel(string title, string message, string? confirmText = null)
    {
        confirmText ??= UiText.Get("OK");
        Title = title;
        Message = message;
        ConfirmText = confirmText;
        ConfirmCommand = new RelayCommand(_ => RequestClose?.Invoke(true));
    }

    public string Title { get; }
    public string Message { get; }
    public string ConfirmText { get; }

    public Action<bool>? RequestClose { get; set; }
    public RelayCommand ConfirmCommand { get; }
}
