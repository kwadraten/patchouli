using System;
using Avalonia.Controls;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.Views;

public partial class RemoteLibraryDialog : Window
{
    public RemoteLibraryDialog()
    {
        InitializeComponent();
        DialogCloseBinding.Bind<RemoteLibraryViewModel, bool>(
            this, static (viewModel, close) => viewModel.RequestClose = close);
        Closed += OnClosed;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        Closed -= OnClosed;
        if (DataContext is RemoteLibraryViewModel viewModel)
        {
            viewModel.Sharing.ClearSecret();
        }
    }
}
