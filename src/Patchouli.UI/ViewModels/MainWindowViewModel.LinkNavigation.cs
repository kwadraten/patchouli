using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    public LinkNavigator Links { get; }

    private LinkNavigator CreateLinkNavigator()
    {
        return new LinkNavigator(
            NavigateToVfsUriAsync,
            ConfirmExternalLinkAsync,
            OpenExternalLinkAsync,
            ReportExternalLinkFailureAsync,
            ReportRejectedLinkAsync);
    }

    private async Task<bool> ConfirmExternalLinkAsync(Uri uri)
    {
        ConfirmDialogResult? choice = await Dialogs.ShowDialogAsync<ConfirmDialogResult>(
            new ConfirmDialogViewModel(
                UiText.Get("OpenExternalLink"),
                UiText.Format("YourDefaultApplicationWillOpenThisLink", uri.AbsoluteUri),
                UiText.Get("OpenLink")));
        return choice == ConfirmDialogResult.Confirm;
    }

    private static async Task<bool> OpenExternalLinkAsync(Uri uri)
    {
        ILauncher? launcher = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Launcher;
        return launcher is not null && await launcher.LaunchUriAsync(uri);
    }

    private async Task ReportExternalLinkFailureAsync(Uri uri)
    {
        ReportError(UiText.Format("CannotOpenLink", uri.AbsoluteUri));
        await Dialogs.ShowDialogAsync<bool>(
            new InfoDialogViewModel(UiText.Get("OpenLink"),
                UiText.Format("CannotOpenLinkCheckThatADefault", uri.AbsoluteUri)));
    }

    private async Task ReportRejectedLinkAsync(string url)
    {
        string display = string.IsNullOrWhiteSpace(url) ? UiText.Get("EmptyAddress") : url;
        ReportError(UiText.Format("InvalidLinkOrUnsupportedProtocol", display));
        await Dialogs.ShowDialogAsync<bool>(
            new InfoDialogViewModel(UiText.Get("UnrecognizedLink"),
                UiText.Format("InvalidOrUnsupportedLink", display)));
    }
}
