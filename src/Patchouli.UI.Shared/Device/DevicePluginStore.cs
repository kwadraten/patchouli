using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

public sealed record DevicePluginCard(
    string Id,
    string Name,
    string Description,
    string Version,
    string License,
    string Repository,
    string SourceRevision,
    IReadOnlyList<string> RequestedVerbs);

public sealed record DeviceExtensionCard(
    string Id,
    string Name,
    string Description,
    string Version,
    string Kind,
    string HostApi,
    string Repository,
    string SourceRevision);

public sealed record DevicePluginStoreItem(
    DevicePluginCard Catalog,
    string? InstalledVersion,
    bool IsEnabled,
    bool IsManaged,
    IReadOnlyList<string> InstalledVersions,
    string? UnavailableReason,
    bool UpdateAvailable);

public sealed record DeviceExtensionStoreItem(
    DeviceExtensionCard Catalog,
    string? InstalledVersion,
    bool UpdateAvailable);

public sealed record DevicePluginStoreSnapshot(
    IReadOnlyList<DevicePluginStoreItem> Items,
    IReadOnlyList<DeviceExtensionStoreItem> Extensions,
    DateTimeOffset GeneratedAt,
    bool FromCache,
    string? Warning);

public interface IDevicePluginStore
{
    Task<Result<DevicePluginStoreSnapshot>> RefreshAsync(bool force, CancellationToken cancellationToken = default);
    Task<Result> InstallAsync(string pluginId, CancellationToken cancellationToken = default);
    Task<Result> ActivateAsync(string pluginId, string version, CancellationToken cancellationToken = default);
    Task<Result> InstallExtensionAsync(string extensionId, CancellationToken cancellationToken = default);
    Task<Result> SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default);
    Task<Result> UninstallAsync(string pluginId, CancellationToken cancellationToken = default);
    bool IsMounted(string pluginId);
}
