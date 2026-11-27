using Patchouli.Core.Results;

namespace Patchouli.Core.Capture;

/// <summary>
/// Optional metadata-only Translation Server capture, executed on the Library's Host (ADR 0058).
/// Remote sessions forward these operations to that Host; local clients never call its server instead.
/// Selection is explicit: neither endpoint automatically imports the first choice.
/// </summary>
public interface ITranslationCaptureService
{
    static ITranslationCaptureService Unavailable { get; } = new UnavailableTranslation();

    Task<Result<TranslationCaptureResult>> CaptureWebAsync(string url, CancellationToken cancellationToken = default,
        WebCaptureTargetSelection? target = null)
    {
        return UnavailableResult();
    }

    Task<Result<TranslationCaptureResult>> SearchAsync(string identifier, CancellationToken cancellationToken = default,
        WebCaptureTargetSelection? target = null)
    {
        return UnavailableResult();
    }

    Task<Result<TranslationCaptureResult>> SelectWebAsync(string selectionId, IReadOnlyList<string> keys,
        CancellationToken cancellationToken = default)
    {
        return UnavailableResult();
    }

    Task<Result<TranslationCaptureResult>> SelectSearchAsync(string selectionId, string identifier,
        CancellationToken cancellationToken = default)
    {
        return UnavailableResult();
    }

    private static Task<Result<TranslationCaptureResult>> UnavailableResult()
    {
        return Task.FromResult(
            Result<TranslationCaptureResult>.Failure("capability_unavailable",
                "Translation invocation is unavailable in this session."));
    }

    private sealed class UnavailableTranslation : ITranslationCaptureService
    {
    }
}

public enum TranslationSelectionKind
{
    Web,
    Search
}

public sealed record TranslationChoice(string Key, string Title, string? ItemType = null, string? Description = null);

/// <summary>
/// Opaque, Host-local selection receipt. Web receipts expire in at most 60 seconds; search choices
/// are identifiers submitted to /search, not web sessions. No server base address crosses this contract.
/// </summary>
public sealed record TranslationSelection(
    string Id,
    TranslationSelectionKind Kind,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<TranslationChoice> Choices);

/// <summary>Imported means bibliographic metadata only, never attachments, full text, OCR or indexing.</summary>
public sealed record TranslationCaptureResult(WebCaptureBatchResult? Imported, TranslationSelection? Selection)
{
    public string Status => Selection is null ? "imported" : "selection_required";
}

public sealed record TranslationServerFailureDetails(int? HttpStatus) : IResultFailureDetails
{
    public string Kind => "translation_server";
}

public static class TranslationCaptureErrorCodes
{
    public const string InvalidConfiguration = "TRANSLATION_SERVER_CONFIGURATION_INVALID";
    public const string InvalidInput = "TRANSLATION_INPUT_INVALID";
    public const string Unavailable = "TRANSLATION_SERVER_UNAVAILABLE";
    public const string Timeout = "TRANSLATION_SERVER_TIMEOUT";
    public const string HttpFailure = "TRANSLATION_SERVER_HTTP_FAILURE";
    public const string InvalidResponse = "TRANSLATION_SERVER_INVALID_RESPONSE";
    public const string ResponseTooLarge = "TRANSLATION_SERVER_RESPONSE_TOO_LARGE";
    public const string NoResults = "TRANSLATION_NO_RESULTS";
    public const string SelectionExpired = "TRANSLATION_SELECTION_EXPIRED";
    public const string InvalidSelection = "TRANSLATION_SELECTION_INVALID";
    public const string SelectionCapacity = "TRANSLATION_SELECTION_CAPACITY";
}
