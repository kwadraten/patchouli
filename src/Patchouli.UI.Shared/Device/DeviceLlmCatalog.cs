namespace Patchouli.UI.Device;

/// <summary>Immutable public connection metadata only; no settings snapshots, credentials or local paths.</summary>
public sealed record DeviceLlmProvider(
    string ProviderId,
    string DisplayName,
    string Protocol,
    string DefaultBaseUrl,
    bool RequiresSubscription,
    bool RequiresDeployment,
    bool IsAzure,
    bool RequiresBaseUrl,
    bool IsSupportedProtocol);

public interface IDeviceLlmCatalog
{
    string SettingsSectionName { get; }
    IReadOnlyList<DeviceLlmProvider> Providers { get; }
    DeviceLlmProvider? Find(string? providerId);
    DeviceLlmProvider Describe(string providerId, string displayName);
    int CatalogOrder(string? providerId);
    IReadOnlyList<string> GetModelIds(string providerId);

    /// <summary>Refreshes this device's model cache in the background without opening a Library.</summary>
    Task RefreshModelsInBackgroundAsync(string cacheDirectory);
}
