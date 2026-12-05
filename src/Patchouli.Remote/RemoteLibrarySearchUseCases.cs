using Patchouli.Core.Documents;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.UseCases.Search;

namespace Patchouli.Remote;

internal sealed class RemoteLibrarySearchUseCases(RemoteLibrarySession session) : ILibrarySearchUseCases
{
    public Task<Result<LibrarySearchPage>> SearchAsync(LibraryFullTextSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        Result validation = LibrarySearchValidation.ValidateSearch(request);
        return validation.IsSuccess
            ? session.InvokeMediaSearchAsync<LibraryFullTextSearchRequest, LibrarySearchPage>(
                CatalogPeerProtocol.FullTextSearchPath, request, cancellationToken, page => ValidPage(page, request))
            : Task.FromResult(Result<LibrarySearchPage>.Failure(validation.ErrorCode!, validation.ErrorMessage!));
    }

    public async Task<Result<IReadOnlyList<SearchMatchedUnit>>> GetContextAsync(LibrarySearchContextRequest request,
        CancellationToken cancellationToken = default)
    {
        Result validation = LibrarySearchValidation.ValidateContext(request);
        if (validation.IsFailure)
        {
            return Result<IReadOnlyList<SearchMatchedUnit>>.Failure(validation.ErrorCode!, validation.ErrorMessage!);
        }

        Result<CatalogPeerSearchContext> result = await session
            .InvokeMediaSearchAsync<LibrarySearchContextRequest, CatalogPeerSearchContext>(
                CatalogPeerProtocol.SearchContextPath, request, cancellationToken,
                context => context.Units is not null && context.Units.Count <= request.Before + 1 + request.After &&
                           context.Units.All(ValidUnit)).ConfigureAwait(false);
        return result.IsSuccess
            ? Result<IReadOnlyList<SearchMatchedUnit>>.Success(result.Value.Units)
            : Result<IReadOnlyList<SearchMatchedUnit>>.Failure(result.ErrorCode!, result.ErrorMessage!);
    }

    public Task<Result<EvidencePageText>> ResolveEvidenceAsync(LibraryEvidenceRequest request,
        CancellationToken cancellationToken = default)
    {
        Result validation = LibrarySearchValidation.ValidateEvidence(request);
        return validation.IsSuccess
            ? session.InvokeMediaSearchAsync<LibraryEvidenceRequest, EvidencePageText>(
                CatalogPeerProtocol.SearchEvidencePath, request, cancellationToken,
                evidence => evidence.DocumentInstanceId == request.DocumentId &&
                            evidence.PageIndex1Based == request.PageIndex1Based && evidence.BoxId == request.BoxId &&
                            evidence.PageId.Value != Guid.Empty && evidence.TreeRevisionId.Value != Guid.Empty &&
                            (request.RevisionId is null || evidence.TreeRevisionId == request.RevisionId) &&
                            evidence.SourceTitle is not null && evidence.Markdown is not null)
            : Task.FromResult(Result<EvidencePageText>.Failure(validation.ErrorCode!, validation.ErrorMessage!));
    }

    private static bool ValidPage(LibrarySearchPage page, LibraryFullTextSearchRequest request)
    {
        return page.Results is not null && page.Results.Count <= request.PageSize &&
               page.NextCursor is null or { Length: > 0 and <= LibrarySearchValidation.MaxCursorLength } &&
               page.EstimatedTotal is null or >= 0 && ValidIndexStatus(page.IndexStatus) &&
               page.Results.All(hit => hit is not null && hit.ItemId.Value != Guid.Empty &&
                                       hit.DocumentInstanceId.Value != Guid.Empty &&
                                       (request.DocumentId is null || hit.DocumentInstanceId == request.DocumentId) &&
                                       hit.PageId.Value != Guid.Empty && hit.PageIndex >= 0 &&
                                       hit.ItemTitle is not null &&
                                       ValidIndexStatus(hit.IndexStatus) &&
                                       hit.MatchedUnits is { Count: <= LibrarySearchValidation.MaxMatchesPerPage } &&
                                       hit.MatchedUnits.All(unit => ValidUnit(unit) && unit.PageId == hit.PageId));
    }

    private static bool ValidIndexStatus(string status)
    {
        return status is SearchIndexStatusValue.Current or SearchIndexStatusValue.Partial
            or SearchIndexStatusValue.Stale;
    }

    private static bool ValidUnit(SearchMatchedUnit unit)
    {
        return unit is not null && unit.UnitId.Value != Guid.Empty && unit.PageId.Value != Guid.Empty &&
               unit.BoxId.Value != Guid.Empty && unit.TreeRevisionId.Value != Guid.Empty && unit.Ordinal >= 0 &&
               unit.Text is not null && unit.BoxType is not null;
    }
}
