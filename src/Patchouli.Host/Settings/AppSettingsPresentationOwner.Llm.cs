using System.Text.Json;
using Patchouli.Core.Credentials;
using Patchouli.Llm;
using Patchouli.UI.Device;

namespace Patchouli.Host.Settings;

public sealed partial class AppSettingsPresentationOwner
{
    // Configuration DTO conversion stays in the owner; all decisions remain in the existing Llm implementation.
    private static T LlmProjection<T>(object value)
    {
        return JsonSerializer.SerializeToElement(value).Deserialize<T>()!;
    }

    public DeviceLlmValidationBounds LlmValidationBounds => new(TranslationAppSettings.MinRequestIntervalSeconds,
        TranslationAppSettings.MaxRequestIntervalSeconds, TranslationAppSettings.MinRequestTimeoutSeconds,
        TranslationAppSettings.MaxRequestTimeoutSeconds);

    public DeviceLlmSettings NormalizeLlm(DeviceLlmSettings settings)
    {
        return LlmProjection<DeviceLlmSettings>(LlmProjection<LlmAppSettings>(settings).Normalize());
    }

    public DeviceTranslationSettings NormalizeTranslation(DeviceTranslationSettings settings)
    {
        return LlmProjection<DeviceTranslationSettings>(LlmProjection<TranslationAppSettings>(settings).Normalize());
    }

    public DeviceLlmProviderSettings? FindLlmProvider(DeviceLlmSettings settings, string? providerId)
    {
        return LlmProjection<LlmAppSettings>(settings).FindProvider(providerId) is { } found
            ? LlmProjection<DeviceLlmProviderSettings>(found)
            : null;
    }

    public DeviceLlmSettings WithLlmProvider(DeviceLlmSettings settings, DeviceLlmProviderSettings provider)
    {
        return LlmProjection<DeviceLlmSettings>(LlmProjection<LlmAppSettings>(settings)
            .WithProvider(LlmProjection<LlmProviderAppSettings>(provider)));
    }

    public DeviceLlmSettings WithoutLlmProvider(DeviceLlmSettings settings, string providerId)
    {
        return LlmProjection<DeviceLlmSettings>(LlmProjection<LlmAppSettings>(settings).WithoutProvider(providerId));
    }

    public bool IsLlmProviderImplicitlyEmpty(DeviceLlmProviderSettings provider)
    {
        return LlmProjection<LlmProviderAppSettings>(provider).IsImplicitlyEmpty();
    }

    public DeviceLlmProviderSettings DefaultLlmProvider(DeviceLlmProvider provider)
    {
        return LlmProjection<DeviceLlmProviderSettings>(LlmProviderAppSettings.FromCatalog(provider.ProviderId,
            provider.DisplayName, provider.Protocol, provider.DefaultBaseUrl, provider.RequiresSubscription,
            provider.RequiresDeployment));
    }

    public DeviceLlmProviderReadiness EvaluateLlmProvider(DeviceLlmProvider provider,
        DeviceLlmProviderSettings settings, bool hasCredential)
    {
        return LlmProjection<DeviceLlmProviderReadiness>(LlmProviderReadiness.Evaluate(provider.ProviderId,
            provider.DisplayName,
            provider.Protocol, provider.DefaultBaseUrl, provider.RequiresSubscription, provider.RequiresDeployment,
            LlmProjection<LlmProviderAppSettings>(settings), hasCredential));
    }

    public (string ProviderId, string Model) LlmChatSelection(DeviceLlmSettings settings)
    {
        return LlmProjection<LlmAppSettings>(settings).ChatSelection;
    }

    public (string ProviderId, string Model) LlmOcrSelection(DeviceLlmSettings settings)
    {
        return LlmProjection<LlmAppSettings>(settings).OcrSelection;
    }

    public async Task<IReadOnlyList<DeviceLlmProviderReadiness>> InspectLlmAsync(DeviceLlmSettings settings,
        ICredentialStore credentialStore, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LlmProviderReadiness> readiness =
            await LlmProviderClientFactory.InspectAsync(LlmProjection<LlmAppSettings>(settings), credentialStore,
                cancellationToken);
        return readiness.Select(LlmProjection<DeviceLlmProviderReadiness>).ToArray();
    }
}
