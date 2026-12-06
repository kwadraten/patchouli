using System.Text.Json.Nodes;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public sealed record DeviceDeclaredFile(string RelativePath, string DestinationPath);

public sealed record DeviceManagedFileGroup(
    string Name,
    string? DirectoryKind,
    string Directory,
    IReadOnlyList<DeviceDeclaredFile> Files,
    IReadOnlyList<DeviceDeclaredFile> Missing);

public sealed record DeviceLocalWorkDirectories(
    string MinerU,
    string NdlKoten,
    string NdlLite,
    string RapidOcr);

public sealed record DevicePageRenderCache(string Directory, int FileCount, long TotalBytes);

/// <summary>Device file operations scoped to the library context that opened the settings page.</summary>
public interface IDeviceLocalFilesScope
{
    bool IsCurrent { get; }
    CancellationToken LifetimeToken { get; }
    DeviceLocalWorkDirectories WorkDirectories { get; }

    Task<IReadOnlyList<DeviceManagedFileGroup>> DescribeAsync(CancellationToken cancellationToken = default);
    Task<Result<DevicePageRenderCache>> DescribePageRenderCacheAsync(CancellationToken cancellationToken = default);
    Task<Result> ClearPageRenderCacheAsync();

    Task<Result<IDeviceManagedFileDownload>> PrepareDownloadAsync(string directory,
        CancellationToken cancellationToken = default);
}

public interface IDeviceManagedFileDownload
{
    bool IsEmpty { get; }
    Task<Result> ConfirmAndDownloadAsync(CancellationToken cancellationToken = default);
}

public sealed record DeviceSyncPreferences(
    string DeviceId,
    string DeviceName,
    string SyncRoot,
    IReadOnlyList<string> EnabledSettingKeys);

/// <summary>A device-local form snapshot. The host retains the binding and operational state.</summary>
public interface IDeviceSyncDraft
{
    DeviceSyncPreferences Preferences { get; }
    IDeviceSyncDraft WithDeviceName(string value);
    IDeviceSyncDraft WithSyncRoot(string value);
    IDeviceSyncDraft WithMetadataLookupSync(bool enabled);

    /// <summary>Encodes the draft in the persisted device form format.</summary>
    JsonObject Serialize();
}

public interface IDeviceSyncSettings
{
    IDeviceSyncDraft Read(LibraryId? libraryId = null);
    IDeviceSyncDraft RestoreDraft(JsonObject savedDraft);

    /// <summary>Saves a draft and its baseline from this editor while the library context is current.</summary>
    Task<(SettingsSaveResult Result, IDeviceSyncDraft? Draft)> SaveAsync(LibraryId libraryId,
        IDeviceSyncDraft persisted, IDeviceSyncDraft draft, Func<bool> isCurrent);
}
