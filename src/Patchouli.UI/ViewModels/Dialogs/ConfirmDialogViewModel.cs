using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Dialogs;

public enum ConfirmDialogResult
{
    Cancel,
    Confirm,
    Discard
}

public sealed class ConfirmDialogViewModel
{
    public ConfirmDialogViewModel(
        string title,
        string message,
        string? confirmText = null,
        string? discardText = null,
        bool confirmDanger = false,
        bool discardDanger = true,
        string? cancelText = null)
    {
        confirmText ??= UiText.Get("Confirm");
        Title = title;
        Message = message;
        ConfirmText = confirmText;
        CancelText = cancelText ?? UiText.Get("Cancel");
        DiscardText = discardText;
        ConfirmDanger = confirmDanger;
        DiscardDanger = discardDanger;
        ConfirmCommand = new RelayCommand(_ => RequestClose?.Invoke(ConfirmDialogResult.Confirm));
        DiscardCommand = new RelayCommand(_ => RequestClose?.Invoke(ConfirmDialogResult.Discard));
        CancelCommand = new RelayCommand(_ => RequestClose?.Invoke(ConfirmDialogResult.Cancel));
    }

    public string Title { get; }
    public string Message { get; }
    public string ConfirmText { get; }
    public string CancelText { get; }
    public string? DiscardText { get; }
    public bool HasDiscard => DiscardText is not null;
    public bool ConfirmDanger { get; }
    public bool ConfirmPrimary => !ConfirmDanger;

    public bool DiscardDanger { get; }

    public Action<ConfirmDialogResult>? RequestClose { get; set; }
    public RelayCommand ConfirmCommand { get; }
    public RelayCommand DiscardCommand { get; }
    public RelayCommand CancelCommand { get; }
}
