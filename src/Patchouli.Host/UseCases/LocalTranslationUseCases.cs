using Patchouli.Core.Capture;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.TranslationServer;

namespace Patchouli.Host.UseCases;

/// <summary>Session-owned client; drain Translation before closing capture admission and disposing HTTP.</summary>
internal sealed class LocalTranslationUseCases : ITranslationCaptureService
{
    private readonly LocalUseCaseExecution _execution = new();
    private readonly TranslationServerClient? _client;
    private readonly TranslationCaptureService? _service;

    internal LocalTranslationUseCases(HostServices services, IWebCaptureService capture)
    {
        if (services.StartupSettings.TranslationServer is not { } configuration || configuration.Validate().IsFailure)
        {
            return;
        }

        _client = new TranslationServerClient(configuration, services.Clock, services.HttpTransportPolicy);
        _service = new TranslationCaptureService(_client, capture);
    }

    internal bool IsConfigured => _service is not null;

    private Task<Result<TranslationCaptureResult>> Run(
        Func<TranslationCaptureService, Task<Result<TranslationCaptureResult>>> invoke, CancellationToken token)
    {
        return _execution.RunAsync(() => _service is null
            ? Task.FromResult(Result<TranslationCaptureResult>.Failure(
                TranslationCaptureErrorCodes.InvalidConfiguration,
                "The Library Host has no valid Translation Server configuration."))
            : invoke(_service), token);
    }

    public Task<Result<TranslationCaptureResult>> CaptureWebAsync(string url,
        CancellationToken cancellationToken = default, WebCaptureTargetSelection? target = null)
    {
        return Run(service => service.CaptureWebAsync(url, cancellationToken, target), cancellationToken);
    }

    public Task<Result<TranslationCaptureResult>> SearchAsync(string identifier,
        CancellationToken cancellationToken = default, WebCaptureTargetSelection? target = null)
    {
        return Run(service => service.SearchAsync(identifier, cancellationToken, target), cancellationToken);
    }

    public Task<Result<TranslationCaptureResult>> SelectWebAsync(string selectionId, IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        return Run(service => service.SelectWebAsync(selectionId, keys, cancellationToken), cancellationToken);
    }

    public Task<Result<TranslationCaptureResult>> SelectSearchAsync(string selectionId, string identifier,
        CancellationToken cancellationToken = default)
    {
        return Run(service => service.SelectSearchAsync(selectionId, identifier, cancellationToken), cancellationToken);
    }

    internal async Task StopAsync()
    {
        await _execution.StopAdmissionAndDrainAsync().ConfigureAwait(false);
        _client?.Dispose();
    }
}
