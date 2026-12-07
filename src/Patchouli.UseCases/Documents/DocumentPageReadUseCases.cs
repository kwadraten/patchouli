using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Documents;

public sealed record DocumentPageNavigationEntry(PageId PageId, string? Label, int Index, string Uri);

public sealed record DocumentPageNavigation(
    DocumentInstanceId DocumentId,
    string? Title,
    string? Revision,
    IReadOnlyList<DocumentPageNavigationEntry> Pages,
    ItemId? ItemId);

public sealed record CommittedPageTextRequest(
    DocumentInstanceId DocumentId,
    PageId PageId,
    int PageIndex,
    DocumentTreeRevisionId? Revision = null,
    DocumentBoxId? BoxId = null);

public sealed record CommittedPageText(string Xml, string SourceRevision);

/// <summary>Read-only document page navigation and committed page/box text projection. No edits or native execution.</summary>
public interface IDocumentPageReadUseCases
{
    Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default);

    Task<Result<CommittedPageText>> ReadTextAsync(CommittedPageTextRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableDocumentPageRead : IDocumentPageReadUseCases
{
    public static UnavailableDocumentPageRead Instance { get; } = new();

    public Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<DocumentPageNavigation>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Document page/text reads are unavailable in this Library session."));
    }

    public Task<Result<CommittedPageText>> ReadTextAsync(CommittedPageTextRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<CommittedPageText>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Document page/text reads are unavailable in this Library session."));
    }
}
