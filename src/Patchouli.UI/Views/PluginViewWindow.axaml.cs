using Avalonia.Controls;
using Patchouli.UI.Device;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.Views;

public sealed partial class PluginViewWindow : Window, IPluginViewWindow
{
    public PluginViewWindow()
    {
        Session = new PluginViewSession("design-time", new DevicePluginViewInfo(
            "", UiText.Get("DesignPreview"), "window", "patchouli://plugin/design-time/views/x", "", ""));
        InitializeComponent();
    }

    public PluginViewWindow(PluginViewSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
        DataContext = session;
        Title = session.Title;
        InitializeComponent();
    }

    public PluginViewSession Session { get; }

    void IPluginViewWindow.Show(Window? owner)
    {
        if (owner is null)
        {
            Show();
        }
        else
        {
            Show(owner);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        WebHost.Release();
        Session.Release();
        base.OnClosed(e);
    }
}
