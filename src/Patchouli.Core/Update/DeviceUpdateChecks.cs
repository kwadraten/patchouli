using Patchouli.Core.Update;

namespace Patchouli.Core.Update;

public enum DeviceUpdateCheckStatus
{
    AlreadyRunning,
    AutoCheckDisabled,
    SkippedRecently,
    UpToDate,
    UpdateAvailable,
    NotAvailableForPlatform,
    CheckFailed
}

public sealed record DeviceUpdateCheckOutcome(
    DeviceUpdateCheckStatus Status,
    ReleaseInfo? Release,
    ReleaseAssetInfo? Asset,
    string? Message);

public interface IDeviceUpdateChecks
{
    Task<DeviceUpdateCheckOutcome> CheckForUpdatesAsync(bool manual, CancellationToken cancellationToken = default);
}
