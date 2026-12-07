using System.Runtime.InteropServices;
using Patchouli.Core.Results;
using Patchouli.Extensions.Contracts;
using Patchouli.UI.Device;

namespace Patchouli.Host.Plugins;

public sealed record PluginStoreOptions
{
    public required string DataDirectory { get; init; }

    public string IndexUrl { get; init; } =
        "https://kwadraten.github.io/patchouli-community/index/v1/index.json";

    public string SignatureUrl { get; init; } =
        "https://kwadraten.github.io/patchouli-community/index/v1/index.json.minisig";

    public IReadOnlyList<string> PublicKeys { get; init; } =
        ["RWTZ1DMVvPaw/MopSgCdUn6QcdmZTjXAps4mrvl9eacvDGi9fwZIDAOA"];

    public string CurrentPlatform { get; init; } = DetectPlatform();

    private static string DetectPlatform()
    {
        string architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException(
                $"Plugin packages are not published for {RuntimeInformation.OSArchitecture}.")
        };
        string system = OperatingSystem.IsWindows() ? "win" :
            OperatingSystem.IsMacOS() ? "osx" :
            OperatingSystem.IsLinux() ? "linux" :
            throw new PlatformNotSupportedException("This operating system does not support community plugins.");
        return $"{system}-{architecture}";
    }
}

public sealed record PluginStoreItem(
    PluginCatalogEntry Catalog,
    string? InstalledVersion,
    bool IsEnabled,
    bool IsManaged,
    IReadOnlyList<string> InstalledVersions,
    string? UnavailableReason)
{
    public bool UpdateAvailable => InstalledVersion is not null &&
                                   ExtensionVersion.Parse(Catalog.Version).CompareTo(
                                       ExtensionVersion.Parse(InstalledVersion)) > 0;

    public string? RollbackVersion => InstalledVersion is null
        ? null
        : InstalledVersions.FirstOrDefault(version =>
            ExtensionVersion.Parse(version).CompareTo(ExtensionVersion.Parse(InstalledVersion)) < 0);
}

public sealed record ExtensionStoreItem(
    ExtensionCatalogEntry Catalog,
    string? InstalledVersion)
{
    public bool UpdateAvailable => InstalledVersion is not null &&
                                   ExtensionVersion.Parse(Catalog.Version).CompareTo(
                                       ExtensionVersion.Parse(InstalledVersion)) > 0;
}

public sealed record PluginStoreSnapshot(
    IReadOnlyList<PluginStoreItem> Items,
    IReadOnlyList<ExtensionStoreItem> Extensions,
    DateTimeOffset GeneratedAt,
    bool FromCache,
    string? Warning);

public interface IPluginStore
{
    async Task<Result<UI.Device.DevicePluginStoreSnapshot>> RefreshDeviceAsync(bool force,
        CancellationToken cancellationToken = default)
    {
        Result<PluginStoreSnapshot> result = await RefreshAsync(force, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result<UI.Device.DevicePluginStoreSnapshot>.Failure(result.ErrorCode!, result.ErrorMessage!);
        }

        PluginStoreSnapshot value = result.Value;
        return Result<UI.Device.DevicePluginStoreSnapshot>.Success(new DevicePluginStoreSnapshot(
            value.Items.Select(item => new UI.Device.DevicePluginStoreItem(new DevicePluginCard(item.Catalog.Id,
                    item.Catalog.Name,
                    item.Catalog.Description, item.Catalog.Version, item.Catalog.License, item.Catalog.Repository,
                    item.Catalog.SourceRevision,
                    item.Catalog.RequestedVerbs), item.InstalledVersion, item.IsEnabled, item.IsManaged,
                item.InstalledVersions,
                item.UnavailableReason, item.UpdateAvailable)).ToArray(),
            value.Extensions.Select(item => new UI.Device.DeviceExtensionStoreItem(new DeviceExtensionCard(
                    item.Catalog.Id, item.Catalog.Name,
                    item.Catalog.Description, item.Catalog.Version, item.Catalog.Kind.ToString(), item.Catalog.HostApi,
                    item.Catalog.Repository, item.Catalog.SourceRevision), item.InstalledVersion, item.UpdateAvailable))
                .ToArray(),
            value.GeneratedAt, value.FromCache, value.Warning));
    }

    async Task<Result> InstallDeviceAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        Result<PluginDefinition> result = await InstallAsync(pluginId, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    async Task<Result> ActivateDeviceAsync(string pluginId, string version,
        CancellationToken cancellationToken = default)
    {
        Result<PluginDefinition> result =
            await ActivateAsync(pluginId, version, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    Task<Result<PluginStoreSnapshot>> RefreshAsync(bool force, CancellationToken cancellationToken = default);
    Task<Result<PluginDefinition>> InstallAsync(string pluginId, CancellationToken cancellationToken = default);

    Task<Result> InstallExtensionAsync(string extensionId, CancellationToken cancellationToken = default);
    Task<Result> SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default);

    Task<Result<PluginDefinition>> ActivateAsync(string pluginId, string version,
        CancellationToken cancellationToken = default);

    Task<Result> UninstallAsync(string pluginId, CancellationToken cancellationToken = default);
}
