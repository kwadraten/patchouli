using Patchouli.Llm;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices
{
    /// <summary>Device catalog needs no Library or service instance; the existing catalogs remain authoritative.</summary>
    public static IDeviceLlmCatalog DeviceLlmCatalog { get; } = new LlmCatalogView();

    private static DeviceLlmProvider ProjectProvider(LlmProviderCatalogEntry entry)
    {
        return new DeviceLlmProvider(entry.ProviderId,
            entry.DisplayName, entry.Protocol, entry.DefaultBaseUrl, entry.RequiresSubscription,
            entry.RequiresDeployment,
            entry.IsAzure, entry.RequiresBaseUrl, entry.IsSupportedProtocol);
    }

    private sealed class LlmCatalogView : IDeviceLlmCatalog
    {
        public string SettingsSectionName => LlmProviderCatalog.SectionName;
        public IReadOnlyList<DeviceLlmProvider> Providers => LlmProviderCatalog.All.Select(ProjectProvider).ToArray();

        public DeviceLlmProvider? Find(string? providerId)
        {
            return LlmProviderCatalog.Find(providerId) is { } entry ? ProjectProvider(entry) : null;
        }

        public DeviceLlmProvider Describe(string providerId, string displayName)
        {
            return ProjectProvider(
                LlmProviderCatalog.Find(providerId) ?? new LlmProviderCatalogEntry(providerId, displayName, "", ""));
        }

        public int CatalogOrder(string? providerId)
        {
            return LlmProviderCatalog.CatalogOrder(providerId);
        }

        public IReadOnlyList<string> GetModelIds(string providerId)
        {
            return LlmModelCatalog.Shared.GetModelIds(providerId);
        }

        public Task RefreshModelsInBackgroundAsync(string cacheDirectory)
        {
            return LlmModelCatalog.Shared.RefreshInBackgroundAsync(cacheDirectory);
        }
    }
}
