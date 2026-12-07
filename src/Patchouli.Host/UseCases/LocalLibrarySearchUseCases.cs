using Patchouli.Core.Documents;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.UseCases.Search;

namespace Patchouli.Host.UseCases;

internal sealed class LocalLibrarySearchUseCases(ISearchService search, IVersionedEvidenceReader evidence)
    : ILibrarySearchUseCases
{
    private readonly LocalUseCaseExecution _execution = new();

    internal Task StopAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    public Task<Result<LibrarySearchPage>> SearchAsync(LibraryFullTextSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result validation = LibrarySearchValidation.ValidateSearch(request);
            if (validation.IsFailure)
            {
                return Result<LibrarySearchPage>.Failure(validation.ErrorCode!, validation.ErrorMessage!);
            }

            SearchRequest query = new(request.Query.Trim(), request.DocumentId, request.PageSize, request.Cursor,
                ProfileId: request.ProfileId, IncludeRewritePlan: false, ItemFilters: request.ItemFilters,
                IncludeAllMatchedUnits: false, IncludeAllDocumentPages: false);
            Result<SearchResultPage> result = await search.SearchLibraryAsync(query, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.IsFailure)
            {
                return Result<LibrarySearchPage>.Failure(result.ErrorCode!, "Full-text search failed.");
            }

            SearchResultPage page = result.Value;
            if (page.IndexStatus == SearchIndexStatusValue.Unavailable)
            {
                return Result<LibrarySearchPage>.Failure(LibrarySearchErrorCodes.IndexUnavailable,
                    "The full-text index is unavailable.");
            }

            if (page.Results.Count > request.PageSize ||
                page.Results.Any(hit => hit.MatchedUnits.Count > LibrarySearchValidation.MaxMatchesPerPage) ||
                page.NextCursor is { Length: > LibrarySearchValidation.MaxCursorLength })
            {
                return Result<LibrarySearchPage>.Failure(AppErrorCodes.InvalidState,
                    "The search provider exceeded the result limits.");
            }

            // Index diagnostics can contain storage exceptions. Project the status and keep the
            // existing hit list for the in-process caller.
            return Result<LibrarySearchPage>.Success(new LibrarySearchPage(page.Results, page.NextCursor,
                page.EstimatedTotal, page.IndexStatus));
        }, cancellationToken);
    }

    public Task<Result<IReadOnlyList<SearchMatchedUnit>>> GetContextAsync(LibrarySearchContextRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result validation = LibrarySearchValidation.ValidateContext(request);
            if (validation.IsFailure)
            {
                return Result<IReadOnlyList<SearchMatchedUnit>>.Failure(validation.ErrorCode!,
                    validation.ErrorMessage!);
            }

            Result<IReadOnlyList<SearchMatchedUnit>> result = await search.GetSearchResultContextAsync(request.UnitId,
                request.Before, request.After, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.IsFailure)
            {
                return Result<IReadOnlyList<SearchMatchedUnit>>.Failure(result.ErrorCode!,
                    "Search context could not be read.");
            }

            return result.Value.Count <= request.Before + 1 + request.After
                ? result
                : Result<IReadOnlyList<SearchMatchedUnit>>.Failure(AppErrorCodes.InvalidState,
                    "The search provider exceeded the context limit.");
        }, cancellationToken);
    }

    public Task<Result<EvidencePageText>> ResolveEvidenceAsync(LibraryEvidenceRequest request,
        CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            Result validation = LibrarySearchValidation.ValidateEvidence(request);
            if (validation.IsFailure)
            {
                return Result<EvidencePageText>.Failure(validation.ErrorCode!, validation.ErrorMessage!);
            }

            Result<EvidencePageText> result = await evidence.GetBoxTextAsync(request.DocumentId,
                request.PageIndex1Based, request.RevisionId, request.BoxId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result.IsSuccess
                ? result
                : Result<EvidencePageText>.Failure(result.ErrorCode!, "Committed evidence could not be read.");
        }, cancellationToken);
    }
}
