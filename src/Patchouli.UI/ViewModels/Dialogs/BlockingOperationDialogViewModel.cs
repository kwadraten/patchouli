using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Dialogs;

public sealed partial class BlockingOperationDialogViewModel : ViewModelBase
{
    private readonly Action? _cancel;
    private bool _canCancel;

    public BlockingOperationDialogViewModel(Action? cancel = null)
    {
        _cancel = cancel;
        ConfirmCommand = new AsyncCommand(ConfirmAsync);
        CancelCommand = new AsyncCommand(CancelAsync);
        ToggleDetailsCommand = new AsyncCommand(ToggleDetailsAsync);
    }

    [ObservableProperty] public partial string Title { get; set; } = UiText.Get("Processing");

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = UiText.Get("PleaseWaitForTheOperationToFinish");

    [ObservableProperty] public partial bool IsIndeterminate { get; set; } = true;

    [ObservableProperty] public partial double ProgressValue { get; set; }

    [ObservableProperty] public partial bool IsDetailsVisible { get; set; }

    public string DetailsToggleText => IsDetailsVisible ? UiText.Get("HideDetails") : UiText.Get("ShowDetails");

    public ObservableCollection<string> Logs { get; } = new();

    [ObservableProperty] public partial string DetailedResult { get; private set; } = "";

    public AsyncCommand ConfirmCommand { get; }
    public AsyncCommand CancelCommand { get; }
    public AsyncCommand ToggleDetailsCommand { get; }
    public Action<object?>? RequestClose { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    public partial bool IsRunning { get; private set; } = true;

    public bool IsTerminal => !IsRunning;

    [ObservableProperty] public partial string OperationState { get; private set; } = UiText.Get("RunningLabel");

    [ExcludeFromDerivedGeneration]
    public bool CanCancel
    {
        get => _canCancel && IsRunning;
        set
        {
            _canCancel = value;
            Raise();
        }
    }

    public void AddLog(string log)
    {
        Logs.Add($"[{DateTime.Now:HH:mm:ss}] {log}");
        DetailedResult = string.Join(Environment.NewLine, Logs);
    }

    private Task ConfirmAsync()
    {
        if (IsRunning)
        {
            return Task.CompletedTask;
        }

        RequestClose?.Invoke(null);
        return Task.CompletedTask;
    }

    private Task CancelAsync()
    {
        if (!CanCancel)
        {
            return Task.CompletedTask;
        }

        CanCancel = false;
        StatusMessage = UiText.Get("CancelingOperation");
        AddLog(UiText.Get("CancellationRequested"));
        _cancel?.Invoke();
        return Task.CompletedTask;
    }

    private Task ToggleDetailsAsync()
    {
        IsDetailsVisible = !IsDetailsVisible;
        return Task.CompletedTask;
    }

    public void MarkCompleted(string? resultMessage = null)
    {
        IsRunning = false;
        IsIndeterminate = false;
        ProgressValue = 100;
        OperationState = UiText.Get("Succeeded");
        StatusMessage = resultMessage ?? UiText.Get("OperationCompletedSuccessfully");
        AddLog(StatusMessage);
    }

    public void MarkCancelled()
    {
        IsRunning = false;
        IsIndeterminate = false;
        OperationState = UiText.Get("Canceled");
        StatusMessage = UiText.Get("OperationCanceled");
        AddLog(StatusMessage);
    }

    public void MarkFailed(string message)
    {
        IsRunning = false;
        IsIndeterminate = false;
        OperationState = UiText.Get("FailedLabel");
        StatusMessage = UiText.Format("OperationFailedFormat", message);
        AddLog(StatusMessage);
    }
}
