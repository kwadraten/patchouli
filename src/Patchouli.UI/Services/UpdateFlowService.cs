using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Patchouli.Core.Downloads;
using Patchouli.Core.Results;
using Patchouli.Core.Update;
using Patchouli.Host.Composition;
using Patchouli.UI.Device;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;

namespace Patchouli.UI.Services
{
    public sealed class UpdateFlowService
    {
        private readonly MainWindowViewModel _main;

        public UpdateFlowService(MainWindowViewModel main)
        {
            _main = main;
        }

        public async Task CheckForUpdatesManualAsync(CancellationToken cancellationToken = default)
        {
            _main.Report(UiText.Get("CheckingForUpdates"));
            DeviceUpdateCheckOutcome outcome;
            try
            {
                IDeviceUpdateChecks updates = await _main.DeviceUpdateChecksAsync();
                outcome = await updates.CheckForUpdatesAsync(
                    true, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _main.Report(UiText.Get("UpdateCheckCanceled"));
                return;
            }
            catch (Exception exception)
            {
                _main.ReportError(UiText.Format("UpdateCheckFailed", exception.Message));
                await _main.Dialogs.ShowDialogAsync<bool>(
                    new InfoDialogViewModel(UiText.Get("CheckForUpdates"),
                        UiText.Format("UpdateCheckFailed", exception.Message)));
                return;
            }

            await ShowManualCheckResultAsync(outcome);
        }

        internal async Task ShowManualCheckResultAsync(DeviceUpdateCheckOutcome outcome)
        {
            switch (outcome.Status)
            {
                case DeviceUpdateCheckStatus.AlreadyRunning:
                    _main.Report(UiText.Get("AnUpdateIsAlreadyInProgress"));
                    break;
                case DeviceUpdateCheckStatus.UpToDate:
                    string message = outcome.Release is null
                        ? UiText.Get("NoStableReleaseFound")
                        : UiText.Format("InstalledVersionUpToDate", Core.BuildInfo.Version);
                    _main.Report(message);
                    await _main.Dialogs.ShowDialogAsync<bool>(
                        new InfoDialogViewModel(UiText.Get("CheckForUpdates"), message));
                    break;
                case DeviceUpdateCheckStatus.UpdateAvailable:
                    _main.Report(UiText.Format("VersionIsAvailable", outcome.Release!.Version));
                    await OfferDownloadAsync(outcome.Release, outcome.Asset!);
                    break;
                case DeviceUpdateCheckStatus.NotAvailableForPlatform:
                    _main.Report(UiText.Get("NoInstallerAvailableForThisPlatform"));
                    if (outcome.Release is { } unsupportedRelease &&
                        UpdateVersion.TryParse(Core.BuildInfo.Version, out UpdateVersion? installed) &&
                        installed is not null)
                    {
                        await ShowReleasePageAsync(installed, unsupportedRelease);
                    }
                    else
                    {
                        await _main.Dialogs.ShowDialogAsync<bool>(
                            new InfoDialogViewModel(UiText.Get("CheckForUpdates"),
                                UiText.Get("NoInstallerAvailableForThisPlatform")));
                    }

                    break;
                case DeviceUpdateCheckStatus.CheckFailed:
                    _main.ReportError(outcome.Message ?? UiText.Get("UpdateCheckFailedMessage"));
                    await _main.Dialogs.ShowDialogAsync<bool>(
                        new InfoDialogViewModel(UiText.Get("CheckForUpdates"),
                            outcome.Message ?? UiText.Get("UpdateCheckFailedTryAgainLater")));
                    break;
                default:
                    _main.Report(UiText.Get("UpdateCheckComplete"));
                    break;
            }
        }

        public void StartAutomaticCheckOnStartup()
        {
            AutomaticCheckOnStartupAsync().Observe("update", "startup-auto-check");
        }

        private async Task AutomaticCheckOnStartupAsync()
        {
            try
            {
                IDeviceUpdateChecks updates = await _main.DeviceUpdateChecksAsync();
                DeviceUpdateCheckOutcome outcome = await updates.CheckForUpdatesAsync(
                    false);
                if (outcome.Status == DeviceUpdateCheckStatus.UpdateAvailable &&
                    outcome is { Release: not null, Asset: not null })
                {
                    await OfferDownloadAsync(outcome.Release, outcome.Asset);
                }
                else if (outcome.Status == DeviceUpdateCheckStatus.NotAvailableForPlatform &&
                         outcome.Release is { } release &&
                         UpdateVersion.TryParse(Core.BuildInfo.Version, out UpdateVersion? current) &&
                         current is not null)
                {
                    await ShowReleasePageAsync(current, release);
                }
            }
            catch (Exception exception)
            {
                UnexpectedExceptions.Sink.Report(exception, "update", "startup-auto-check");
            }
        }

        private async Task OfferDownloadAsync(ReleaseInfo release, ReleaseAssetInfo asset)
        {
            if (!UpdateVersion.TryParse(Core.BuildInfo.Version, out UpdateVersion? current) ||
                current is null)
            {
                return;
            }

            bool canDownload = UpdateInstallability.CanInstallInPlace();
            UpdateAvailableDialogViewModel dialog = new(current, release, asset, canDownload)
            {
                RequestOpenReleasePage = OpenReleasePage
            };
            bool downloadStarted = await ContinueDownloadAsync(canDownload,
                () => _main.Dialogs.ShowDialogAsync<bool>(dialog),
                () => DownloadAndConfirmInstallAsync(release, asset));
            if (!downloadStarted)
            {
                _main.Report(canDownload
                    ? UiText.Get("UpdateDeferred")
                    : UiText.Get("DownloadThePackageForYourInstallationFrom"));
                return;
            }
        }

        internal static async Task<bool> ContinueDownloadAsync(bool canDownload, Func<Task<bool>> showPrompt,
            Func<Task> download)
        {
            bool requested = await showPrompt();
            if (!canDownload || !requested)
            {
                return false;
            }

            await download();
            return true;
        }

        private async Task ShowReleasePageAsync(UpdateVersion current, ReleaseInfo release)
        {
            UpdateAvailableDialogViewModel dialog = new(current, release, null, false)
            {
                RequestOpenReleasePage = OpenReleasePage
            };
            await _main.Dialogs.ShowDialogAsync<bool>(dialog);
        }

        internal async Task DownloadAndConfirmInstallAsync(ReleaseInfo release, ReleaseAssetInfo asset)
        {
            (IDeviceUpdateDownloads downloads, Func<bool> isCurrentLibrary) = _main.GetDeviceUpdateDownloads();
            Result<DeviceVerifiedUpdate> downloadResult;
            try
            {
                IDeviceUpdateChecks updates = await _main.DeviceUpdateChecksAsync();
                DeviceUpdateDownloadOutcome outcome = await downloads.DownloadAsync(
                    UiText.Format("DownloadUpdateFormat", release.Version), updates,
                    asset, new DownloadOperationRunner(_main.Dialogs).RunAsync);
                if (outcome.IsCancelled)
                {
                    _main.Report(UiText.Get("DownloadCanceled"));
                    return;
                }

                downloadResult = outcome.Download;
            }
            catch (OperationCanceledException)
            {
                _main.Report(UiText.Get("DownloadCanceled"));
                return;
            }
            catch (Exception exception)
            {
                _main.ReportError(UiText.Format("UpdateDownloadFailed", exception.Message));
                await _main.Dialogs.ShowDialogAsync<bool>(
                    new InfoDialogViewModel(UiText.Get("DownloadUpdate"),
                        UiText.Format("UpdateDownloadFailedTryAgain", exception.Message)));
                return;
            }

            if (downloadResult.IsFailure)
            {
                _main.ReportError(downloadResult.ErrorMessage ?? UiText.Get("UpdateDownloadFailedMessage"));
                await _main.Dialogs.ShowDialogAsync<bool>(
                    new InfoDialogViewModel(UiText.Get("DownloadUpdate"),
                        UiText.Format("TryAgain",
                            downloadResult.ErrorMessage ?? UiText.Get("UpdateDownloadFailedMessage"))));
                return;
            }

            DeviceVerifiedUpdate verified = downloadResult.Value;
            if (!isCurrentLibrary())
            {
                downloads.DeleteDownload(verified.FilePath);
                _main.Report(UiText.Get("LibraryChangedInstallationPromptCanceled"));
                return;
            }

            string verifyText = verified.Sha256Verified
                ? UiText.Get("InstallerSHA256Verified")
                : UiText.Get("MissingReleaseChecksum");
            _main.Report(UiText.Format("UpdateDownloaded", verifyText));

            ConfirmDialogResult? choice = await _main.Dialogs.ShowDialogAsync<ConfirmDialogResult>(
                new ConfirmDialogViewModel(
                    UiText.Format("InstallUpdate", release.Version),
                    UiText.Format("InstallerDownloaded", verifyText) +
                    UiText.Get("InstallNowAndQuitStartsTheInstaller"),
                    UiText.Get("InstallNowAndQuit"),
                    UiText.Get("InstallLater"),
                    false));

            if (choice != ConfirmDialogResult.Confirm)
            {
                if (choice == ConfirmDialogResult.Discard)
                {
                    _main.Report(UiText.Format("InstallerSavedInTemporaryFolder", verified.FilePath));
                }
                else
                {
                    downloads.DeleteDownload(verified.FilePath);
                    _main.Report(UiText.Get("InstallationCanceledDownloadedInstallerRemoved"));
                }

                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                    desktop.MainWindow is MainWindow window)
                {
                    window.RequestExitAfterAsync(async () =>
                    {
                        Result launchResult = await downloads.LaunchInstallerAsync(verified.FilePath);
                        if (launchResult.IsFailure)
                        {
                            _main.ReportError(launchResult.ErrorMessage ?? UiText.Get("InstallerFailedToStart"));
                            await _main.Dialogs.ShowDialogAsync<bool>(
                                new InfoDialogViewModel(UiText.Get("InstallUpdateLabel"),
                                    UiText.Format("PatchouliWillKeepRunningInstallerSavedAt",
                                        launchResult.ErrorMessage ?? UiText.Get("InstallerFailedToStart"),
                                        verified.FilePath)));
                            return false;
                        }

                        _main.Report(UiText.Get("InstallerStartedClosingPatchouli"));
                        return true;
                    });
                }
            });
        }

        private void OpenReleasePage(string url)
        {
            try
            {
                Process? process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                process?.Dispose();
            }
            catch (Exception exception)
            {
                _main.ReportError(UiText.Format("CannotOpenGitHubReleases", exception.Message));
            }
        }

        private static string FormatBytes(long bytes)
        {
            const long kb = 1024;
            const long mb = kb * 1024;
            const long gb = mb * 1024;
            if (bytes >= gb)
            {
                return $"{bytes / (double)gb:0.00} GB";
            }

            if (bytes >= mb)
            {
                return $"{bytes / (double)mb:0.00} MB";
            }

            if (bytes >= kb)
            {
                return $"{bytes / (double)kb:0.00} KB";
            }

            return $"{bytes} B";
        }
    }
}

namespace Patchouli.UI.ViewModels
{
    public sealed partial class MainWindowViewModel
    {
        internal static IDeviceNavigationUris GetDeviceNavigationUris()
        {
            return HostServices.DeviceNavigationUris;
        }

        internal static IDeviceDownloadObservation ObserveDeviceDownload(IDownloadTaskRunner queue, Guid taskId)
        {
            return HostServices.ObserveDeviceDownload(queue, taskId);
        }

        internal (IDeviceUpdateDownloads Downloads, Func<bool> IsCurrentLibrary) GetDeviceUpdateDownloads()
        {
            HostServices? library = CurrentUpdateDownloadLibrary;
            int generation = LibraryGeneration;
            return (HostServices.CreateDeviceUpdateDownloads(library), IsCurrentLibrary);

            bool IsCurrentLibrary()
            {
                return library is null || IsCurrentLibraryContext(library, generation);
            }
        }
    }
}
