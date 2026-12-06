using System.Globalization;
using System.Text.Json;
using Patchouli.Core.Credentials;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;
using Patchouli.Extensions.Contracts;
using Patchouli.Host.Network;
using Patchouli.Llm;
using Patchouli.Mcp;
using Patchouli.UI.Device;

namespace Patchouli.Host.Composition;

public sealed partial class HostServices : IDeviceNetworkProxy, IDeviceLlmConnectivity, IDeviceTranslationEngineSources,
    IDeviceMcpPreview
{
    private static readonly JsonSerializerOptions McpPreviewJsonOptions = new() { WriteIndented = true };

    void IDeviceNetworkProxy.ApplySettings(NetworkAppSettings settings)
    {
        UpdateNetworkSettings(settings);
    }

    void IDeviceNetworkProxy.InvalidateCredentials()
    {
        HttpTransportPolicy.InvalidateCredentials();
    }

    async Task<DeviceNetworkConnectionResult> IDeviceNetworkProxy.TestConnectionAsync(
        CancellationToken cancellationToken)
    {
        NetworkConnectionTestResult result = await NetworkConnectionTest.TestAsync(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return ProjectDeviceNetworkConnectionResult(result);
    }

    // Also projects responses from the settings page's existing probe injection seam.
    public static DeviceNetworkConnectionResult ProjectDeviceNetworkConnectionResult(NetworkConnectionTestResult result)
    {
        DeviceNetworkConnectionKind kind = result.Kind switch
        {
            NetworkConnectionTestKinds.Ok => DeviceNetworkConnectionKind.Ok,
            NetworkConnectionTestKinds.ProxyTunnel => DeviceNetworkConnectionKind.ProxyTunnel,
            NetworkConnectionTestKinds.Tls => DeviceNetworkConnectionKind.Tls,
            NetworkConnectionTestKinds.Dns => DeviceNetworkConnectionKind.Dns,
            NetworkConnectionTestKinds.Connection => DeviceNetworkConnectionKind.Connection,
            NetworkConnectionTestKinds.Authentication => DeviceNetworkConnectionKind.Authentication,
            NetworkConnectionTestKinds.Timeout => DeviceNetworkConnectionKind.Timeout,
            NetworkConnectionTestKinds.Http => DeviceNetworkConnectionKind.Http,
            NetworkConnectionTestKinds.InvalidConfiguration => DeviceNetworkConnectionKind.InvalidConfiguration,
            NetworkConnectionTestKinds.Canceled => DeviceNetworkConnectionKind.Canceled,
            _ => DeviceNetworkConnectionKind.Error
        };
        return new DeviceNetworkConnectionResult(kind, result.HttpStatus);
    }

    public static DeviceLlmSubscriptionProvider? FindDeviceLlmSubscriptionProvider(string providerId)
    {
        return LlmSubscriptionCatalog.Find(providerId) is { } provider
            ? new DeviceLlmSubscriptionProvider(provider.DisplayName)
            : null;
    }

    (IDeviceLlmSubscription Service, IDisposable Transport) IDeviceLlmConnectivity.OpenSubscription(
        ICredentialStore credentials)
    {
        HttpClient transport = CreateHttpClient(HostHttpPurpose.Subscription);
        return (AdaptDeviceLlmSubscription(new LlmSubscriptionService(credentials, transport)), transport);
    }

    // The injected service remains caller-owned.
    public static IDeviceLlmSubscription AdaptDeviceLlmSubscription(ILlmSubscriptionService service)
    {
        return new LlmSubscriptionView(service);
    }

    private sealed class LlmSubscriptionView(ILlmSubscriptionService service) : IDeviceLlmSubscription
    {
        public Task LoginAsync(string providerId, Action<Uri> openBrowser,
            CancellationToken cancellationToken = default)
        {
            return service.LoginAsync(providerId, openBrowser, cancellationToken);
        }

        public async Task<DeviceLlmSubscriptionAccount?> GetAccountAsync(string providerId,
            CancellationToken cancellationToken = default)
        {
            LlmSubscriptionAccount? account = await service.GetAccountAsync(providerId, cancellationToken)
                .ConfigureAwait(false);
            return account is null ? null : new DeviceLlmSubscriptionAccount(account.Email, account.Plan);
        }

        public async Task<IReadOnlyList<DeviceLlmSubscriptionModel>> ListModelsAsync(string providerId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<LlmSubscriptionModel> models = await service.ListModelsAsync(providerId, cancellationToken)
                .ConfigureAwait(false);
            return models.Select(model => new DeviceLlmSubscriptionModel(model.Id, model.IsDefault)).ToArray();
        }

        public Task LogoutAsync(string providerId, CancellationToken cancellationToken = default)
        {
            return service.LogoutAsync(providerId, cancellationToken);
        }
    }

    public static IDeviceOcrMultimodalLegacySettings DeviceOcrMultimodalLegacySettings { get; } =
        new OcrMultimodalLegacySettingsView();

    private sealed class OcrMultimodalLegacySettingsView : IDeviceOcrMultimodalLegacySettings
    {
        public DeviceOcrMultimodalDefaults Defaults { get; } = new(OcrLayoutModelIds.PpDocLayoutV3,
            OcrLayoutModelIds.DocLayoutYolo, OcrPerformanceSettings.DefaultConcurrency,
            OcrPerformanceSettings.MaxConcurrency);

        public Dictionary<string, string> CreateSeedValues(DeviceLlmSettings legacy,
            (string ProviderId, string Model) ocrSelection)
        {
            ArgumentNullException.ThrowIfNull(legacy);
            (string providerId, string model) = ocrSelection;
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // Match the model picker JSON. An unresolved pair follows the provider default.
                ["model"] = providerId.Length == 0 && model.Length == 0
                    ? ""
                    : JsonSerializer.Serialize(new { providerId, model }),
                ["model-id"] = model,
                ["use-local-layout"] = legacy.OcrUseLocalLayout ? "true" : "false",
                ["layout-model"] = OcrLayoutModelIds.Normalize(legacy.OcrLayoutModel),
                ["concurrency"] = Math.Clamp(legacy.OcrConcurrency, 1, Defaults.MaxConcurrency)
                    .ToString(CultureInfo.InvariantCulture),
                ["reasoning-effort"] = OcrPerformanceSettings.NormalizeReasoning(legacy.OcrReasoningEffort)
            };
        }
    }

    async Task<IReadOnlyList<DeviceTranslationEngineSource>>
        IDeviceTranslationEngineSources.ListTranslationEngineSourcesAsync()
    {
        Dictionary<string, ExtensionPackageSnapshot> packages = TranslationExtensions.BundledPackageSnapshots
            .ToDictionary(package => package.Id, StringComparer.Ordinal);
        foreach (string id in TranslationExtensions.ListWorkingPackages())
        {
            try
            {
                ExtensionPackageSnapshot working = await TranslationExtensions.Manager.ReadSourceAsync(id);
                // Config/state overlays have no package payload and must not shadow the bundled manifest.
                if (working.Sources.Count > 0 || working.BinaryFiles.Count > 0)
                {
                    packages[id] = working;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A source being edited can be temporarily unavailable.
            }
        }

        List<DeviceTranslationEngineSource> sources = [];
        foreach (ExtensionPackageSnapshot package in packages.Values)
        {
            try
            {
                ExtensionEntryMetadata metadata = ExtensionEntryMetadata.Parse(package);
                if (metadata.Kind == ExtensionKind.Translation)
                {
                    sources.Add(new DeviceTranslationEngineSource(metadata.Id, metadata.Name, package.Fingerprint,
                        metadata.Summary));
                }
            }
            catch (ExtensionMetadataException)
            {
                // Invalid packages remain available in the source editor.
            }
        }

        return sources;
    }

    Task<Result<McpServerSettings>> IDeviceMcpPreview.GetSettingsAsync(CancellationToken cancellationToken)
    {
        return McpSettings.GetSettingsAsync(cancellationToken);
    }

    async Task<Result<string>> IDeviceMcpPreview.GetLibraryYamlAsync(bool exposeTags, bool exposeCollections,
        CancellationToken cancellationToken)
    {
        Result<McpLibraryProjection> projection = await Mcp.GetLibraryProjectionAsync(exposeTags, exposeCollections,
            cancellationToken).ConfigureAwait(false);
        return RenderMcpPreview(projection, value => McpYamlCodec.Encode(value));
    }

    async Task<Result<string>> IDeviceMcpPreview.SearchLibraryJsonAsync(string query,
        CancellationToken cancellationToken)
    {
        Result<McpSearchLibraryResponse> response = await Mcp.SearchLibraryAsync(new McpSearchLibraryRequest(query),
            cancellationToken).ConfigureAwait(false);
        return RenderMcpPreview(response, value => JsonSerializer.Serialize(value, McpPreviewJsonOptions));
    }

    private static Result<string> RenderMcpPreview<T>(Result<T> result, Func<T, string> render)
    {
        return result.IsSuccess
            ? Result<string>.Success(render(result.Value))
            : Result<string>.Failure(result.ErrorCode!, result.ErrorMessage!, result.Conflicts, result.Details);
    }
}
