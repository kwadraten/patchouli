using Avalonia.Controls;
using Avalonia.Interactivity;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.Views;

public partial class RemoteLibraryDialog : Window
{
    public RemoteLibraryDialog()
    {
        InitializeComponent();
        DialogCloseBinding.Bind<RemoteLibraryViewModel, bool>(
            this, static (viewModel, close) => viewModel.RequestClose = close);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is RemoteLibraryViewModel viewModel &&
            Owner is Window { DataContext: MainWindowViewModel main })
        {
            viewModel.SetDialogSessionActions(() => ReturnToLocalAsync(main), () => main.IsRemoteSession);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is RemoteLibraryViewModel viewModel)
        {
            viewModel.CancelPendingSshConnection();
            viewModel.Credential = "";
            viewModel.SetDialogSessionActions(null, null);
        }

        base.OnClosed(e);
    }

    private void OnSshModeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is RemoteLibraryViewModel viewModel)
        {
            viewModel.IsSshMode = true;
        }
    }

    private void OnManualModeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is RemoteLibraryViewModel viewModel)
        {
            viewModel.IsSshMode = false;
        }
    }

    private static async Task ReturnToLocalAsync(MainWindowViewModel main)
    {
        if (main.HasDirtySettings)
        {
            throw new InvalidOperationException(UiText.Get("SaveOrDiscardPendingSettingsFirst"));
        }

        await main.OpenDatabaseCommand.ExecuteAsync();
        if (!main.HasOpenRuntimeDatabase)
        {
            throw new InvalidOperationException(UiText.Get("CannotOpenLocalLibrary"));
        }

        await main.Shell.RefreshAsync();
    }
}
