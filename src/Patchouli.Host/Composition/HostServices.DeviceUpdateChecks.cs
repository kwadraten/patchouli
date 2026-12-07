using Patchouli.Core.Credentials;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Core.Time;
using Patchouli.Core.Update;
using Patchouli.Host.Network;
using Patchouli.Infrastructure.Credentials;
using Patchouli.Infrastructure.Update;
using Patchouli.UI;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    /// <summary>Composes update checks and settings for one device profile.</summary>
    public static (IDeviceUpdateChecks Checks, IUpdateCheckSettingsService Settings) CreateDeviceUpdateChecks(
        string? settingsPath = null, HostInfrastructureOptions? infrastructure = null)
    {
        string profilePath = PatchouliAppSettings.ResolvePath(settingsPath);
        IClock clock = infrastructure?.Clock ?? new SystemClock();
        UpdateCheckSettingsService settings = new(profilePath, clock);
        return (new DeviceUpdateWorker(settings, clock, new CredentialStore(profilePath),
            string.IsNullOrWhiteSpace(settingsPath) ? null : profilePath, infrastructure), settings);
    }

    public static Task<Result<VerifiedDownload>> DownloadDeviceUpdateAsync(IDeviceUpdateChecks checks,
        ReleaseAssetInfo asset, IProgress<UpdateDownloadProgress> progress, CancellationToken cancellationToken)
    {
        return ((DeviceUpdateWorker)checks).DownloadAsync(asset, progress, cancellationToken);
    }

    public static Task<Result> LaunchDeviceUpdateInstallerAsync(string path)
    {
        return new UpdateLauncher().LaunchAsync(path);
    }

    private sealed class DeviceUpdateWorker(
        IUpdateCheckSettingsService settings,
        IClock clock,
        ICredentialStore credentials,
        string? settingsPath,
        HostInfrastructureOptions? infrastructure)
        : IDeviceUpdateChecks
    {
        private int _running;

        public Task<DeviceUpdateCheckOutcome> CheckForUpdatesAsync(bool manual,
            CancellationToken cancellationToken = default)
        {
            return RunAsync(coordinator => ((IDeviceUpdateChecks)coordinator).CheckForUpdatesAsync(manual,
                    cancellationToken),
                new DeviceUpdateCheckOutcome(DeviceUpdateCheckStatus.AlreadyRunning, null, null,
                    "已有更新检查或下载任务正在进行，请稍后再试。"), cancellationToken);
        }

        public Task<Result<VerifiedDownload>> DownloadAsync(ReleaseAssetInfo asset,
            IProgress<UpdateDownloadProgress> progress, CancellationToken cancellationToken)
        {
            return RunAsync(coordinator => coordinator.DownloadAsync(asset, progress, cancellationToken),
                Result<VerifiedDownload>.Failure(AppErrorCodes.ValidationFailed,
                    "已有更新检查或下载任务正在进行，请等待其完成。"), cancellationToken);
        }

        private async Task<T> RunAsync<T>(Func<UpdateCoordinator, Task<T>> run, T alreadyRunning,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                return alreadyRunning;
            }

            try
            {
                // Resolve committed proxy settings and credentials for each operation. The clients
                // are scoped to that operation and outlive any Library switch during the request.
                IHttpTransportPolicy? transport = infrastructure?.HttpTransportPolicy;
                if (transport is null)
                {
                    NetworkAppSettings network = await Task.Run(() => PatchouliAppSettings.Load(settingsPath).Network,
                        cancellationToken).ConfigureAwait(false);
                    transport = new HttpTransportPolicy(network, LoadProxyPasswordAsync);
                }

                HostHttpClientFactory clients = new(infrastructure?.HttpHandlerFactory, transport);
                using HttpClient api = clients.CreateClient(HostHttpPurpose.UpdateApi);
                using HttpClient download = clients.CreateClient(HostHttpPurpose.UpdateDownload);
                UpdateCoordinator coordinator = new(new GitHubReleaseSource(api), settings,
                    new UpdateDownloader(download), new UpdateLauncher(), clock, Core.BuildInfo.Version);
                return await run(coordinator).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        }

        private async Task<string?> LoadProxyPasswordAsync(CancellationToken cancellationToken)
        {
            Result<string> secret = await credentials.GetActiveSecretForProviderAsync(ProviderIds.NetworkProxy,
                cancellationToken).ConfigureAwait(false);
            return secret.IsSuccess ? secret.Value : null;
        }
    }
}
