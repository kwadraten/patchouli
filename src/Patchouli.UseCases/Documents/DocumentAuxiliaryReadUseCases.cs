using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Documents;

public sealed record DocumentMapReadResult(string Yaml);

public interface IDocumentMapReadUseCases
{
    Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default);

    Task<Result<DocumentMapReadResult>> ReadAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default);
}

public sealed record TranslationPageReadStatus(
    int TranslatedBoxCount,
    int TotalBoxCount,
    IReadOnlyList<string> StaleBoxIds,
    string SourceTreeRevisionId,
    bool IsCurrent);

public sealed record TranslationXmlReadResult(
    string Xml,
    string SourceRevision,
    int? TranslationVersion,
    TranslationPageReadStatus? Status);

public sealed record TranslationPageReadResult(
    PageId PageId,
    DocumentInstanceId DocumentId,
    string? PageLabel,
    int PageIndex,
    string Markdown,
    DocumentTreeRevisionId RevisionId,
    TranslationPageReadStatus Status);

public sealed record TranslationPageStatusRow(
    PageId PageId,
    string? Label,
    int Index,
    int TranslatedBoxCount,
    int TotalBoxCount,
    string Status,
    string Uri);

public sealed record TranslationDocumentReadResult(
    DocumentInstanceId DocumentId,
    string? Title,
    IReadOnlyList<TranslationPageStatusRow> Pages,
    ItemId? ItemId);

public interface ITranslationReadUseCases
{
    Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default);

    Task<Result<TranslationDocumentReadResult>> GetStatusAsync(DocumentInstanceId documentId, string? query = null,
        CancellationToken cancellationToken = default);

    Task<Result<TranslationXmlReadResult>> ReadXmlAsync(CommittedPageTextRequest request,
        CancellationToken cancellationToken = default);

    Task<Result<TranslationPageReadResult>> ReadMarkdownAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableDocumentMapRead : IDocumentMapReadUseCases
{
    public static UnavailableDocumentMapRead Instance { get; } = new();

    public Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentPageNavigation>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Document map reads are not delivered by this session."));
    }

    public Task<Result<DocumentMapReadResult>> ReadAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentMapReadResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Document map reads are not delivered by this session."));
    }
}

public sealed class UnavailableTranslationRead : ITranslationReadUseCases
{
    public static UnavailableTranslationRead Instance { get; } = new();

    public Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<DocumentPageNavigation>();
    }

    private static Task<Result<T>> Unavailable<T>()
    {
        return Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Translation status/content reads are not delivered by this session."));
    }

    public Task<Result<TranslationDocumentReadResult>> GetStatusAsync(DocumentInstanceId documentId,
        string? query = null, CancellationToken cancellationToken = default)
    {
        return Unavailable<TranslationDocumentReadResult>();
    }

    public Task<Result<TranslationXmlReadResult>> ReadXmlAsync(CommittedPageTextRequest request,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<TranslationXmlReadResult>();
    }

    public Task<Result<TranslationPageReadResult>> ReadMarkdownAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<TranslationPageReadResult>();
    }
}
