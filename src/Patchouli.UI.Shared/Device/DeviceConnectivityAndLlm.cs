using Patchouli.Core.Credentials;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Core.Settings;

namespace Patchouli.UI.Device;

public enum DeviceNetworkConnectionKind
{
    Error,
    Ok,
    ProxyTunnel,
    Tls,
    Dns,
    Connection,
    Authentication,
    Timeout,
    Http,
    InvalidConfiguration,
    Canceled
}

/// <summary>Classified connectivity outcome without proxy credentials or exception text.</summary>
public sealed record DeviceNetworkConnectionResult(DeviceNetworkConnectionKind Kind, int? HttpStatus);

public interface IDeviceNetworkProxy
{
    void ApplySettings(NetworkAppSettings settings);
    void InvalidateCredentials();
    Task<DeviceNetworkConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default);
}

public sealed record DeviceLlmSubscriptionAccount(string Email, string Plan);

public sealed record DeviceLlmSubscriptionModel(string Id, bool IsDefault);

public interface IDeviceLlmSubscription
{
    Task LoginAsync(string providerId, Action<Uri> openBrowser, CancellationToken cancellationToken = default);

    Task<DeviceLlmSubscriptionAccount?> GetAccountAsync(string providerId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DeviceLlmSubscriptionModel>> ListModelsAsync(string providerId,
        CancellationToken cancellationToken = default);

    Task LogoutAsync(string providerId, CancellationToken cancellationToken = default);
}

public interface IDeviceLlmConnectivity
{
    /// <summary>Opens a subscription session. Dispose its transport after all operations complete.</summary>
    (IDeviceLlmSubscription Service, IDisposable Transport) OpenSubscription(ICredentialStore credentials);
}

public sealed record DeviceTranslationEngineSource(string Id, string Name, string Fingerprint, string Description);

public interface IDeviceTranslationEngineSources
{
    Task<IReadOnlyList<DeviceTranslationEngineSource>> ListTranslationEngineSourcesAsync();
}

public interface IDeviceMcpPreview
{
    Task<Result<McpServerSettings>> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task<Result<string>> GetLibraryYamlAsync(bool exposeTags, bool exposeCollections,
        CancellationToken cancellationToken = default);

    Task<Result<string>> SearchLibraryJsonAsync(string query, CancellationToken cancellationToken = default);
}
