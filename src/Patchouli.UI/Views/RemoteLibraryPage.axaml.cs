using Avalonia;
using Avalonia.Controls;
using Patchouli.UI.Controls;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.Views;

public sealed partial class RemoteLibraryPage : UserControl, IWorkspaceTabPage
{
    private RemoteLibraryViewModel? _observed;

    public RemoteLibraryPage()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        _observed?.Sharing.ClearSecret();
        _observed = DataContext as RemoteLibraryViewModel;
        base.OnDataContextChanged(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _observed?.Sharing.ClearSecret();
        base.OnDetachedFromVisualTree(e);
    }

    public void OnTabActivated()
    {
        _observed?.Sharing.RefreshStatus();
    }

    public void OnTabDeactivated()
    {
        _observed?.Sharing.ClearSecret();
    }

    public void OnTabClosed()
    {
        _observed?.Sharing.ClearSecret();
    }
}
