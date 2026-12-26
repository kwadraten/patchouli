using Patchouli.Core.Update;
using Patchouli.UI.ViewModels;

namespace Patchouli.UI.ViewModels.Dialogs;

public sealed class UpdateAvailableDialogViewModel
{
    public UpdateAvailableDialogViewModel(
        UpdateVersion currentVersion,
        ReleaseInfo release,
        ReleaseAssetInfo? asset,
        bool canDownload = true)
    {
        CurrentVersionText = UiText.Format("CurrentVersion", currentVersion);
        NewVersionText = UiText.Format("NewVersion", release.Version);
        Title = UiText.Format("VersionAvailable", release.Version);
        PublishedText = release.PublishedAt.HasValue
            ? UiText.Format("Released", release.PublishedAt.Value.ToLocalTime())
            : string.Empty;
        ReleaseNotes = string.IsNullOrWhiteSpace(release.Body)
            ? UiText.Get("NoReleaseNotesProvided")
            : release.Body;
        AssetText = canDownload
            ? asset is null ? UiText.Get("NoInstallerAvailableForThisPlatform") : UiText.Format("Installer", asset.Name)
            : UiText.Get("ChooseAnUpdatePackageFromGitHubReleases");
        CanDownload = canDownload;
        InstallGuidanceText = canDownload
            ? UiText.Get("PatchouliCanInstallThisUpdate")
            : UiText.Get("ThisInstallationRequiresAManualUpdateDownload");
        ReleasePageUrl = $"https://github.com/kwadraten/patchouli/releases/tag/{Uri.EscapeDataString(release.TagName)}";

        DownloadCommand = new RelayCommand(_ => RequestClose?.Invoke(true));
        PostponeCommand = new RelayCommand(_ => RequestClose?.Invoke(false));
        OpenReleasePageCommand = new RelayCommand(_ => RequestOpenReleasePage?.Invoke(ReleasePageUrl));
    }

    public string Title { get; }
    public string CurrentVersionText { get; }
    public string NewVersionText { get; }
    public string PublishedText { get; }
    public string ReleaseNotes { get; }
    public string AssetText { get; }
    public string InstallGuidanceText { get; }
    public bool CanDownload { get; }
    public bool RequiresManualDownload => !CanDownload;
    public string ReleasePageUrl { get; }

    public Action<bool>? RequestClose { get; set; }

    public Action<string>? RequestOpenReleasePage { get; set; }

    public RelayCommand DownloadCommand { get; }
    public RelayCommand PostponeCommand { get; }
    public RelayCommand OpenReleasePageCommand { get; }
}
