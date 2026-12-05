using Patchouli.Infrastructure.Update;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    /// <summary>
    /// Update file retention needs no Library or service instance; the existing
    /// UpdateDownloader workers remain authoritative.
    /// </summary>
    public static IDeviceUpdateFiles DeviceUpdateFiles { get; } = new UpdateFilesWorker();

    private sealed class UpdateFilesWorker : IDeviceUpdateFiles
    {
        public void CleanupStaleDownloads()
        {
            UpdateDownloader.CleanupStaleDownloads();
        }

        public void DeleteDownload(string? path)
        {
            UpdateDownloader.DeleteDownload(path);
        }
    }
}
