using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.Core.Search;

namespace Patchouli.UseCases.Search;

/// <summary>One page of full-text results. Reuse the returned cursor with the same query and scope.</summary>
public sealed record LibraryFullTextSearchRequest(
    string Query,
    DocumentInstanceId? DocumentId = null,
    int PageSize = 20,
    string? Cursor = null,
    IReadOnlyList<BibliographicSearchFilter>? ItemFilters = null,
    SearchProfileId? ProfileId = null);

public sealed record LibrarySearchPage(
    IReadOnlyList<SearchPageResult> Results,
    string? NextCursor,
    int? EstimatedTotal,
    string IndexStatus);

public sealed record LibrarySearchContextRequest(SearchUnitId UnitId, int Before = 2, int After = 2);

/// <summary>Locates a box or a whole physical page at a committed revision. A missing revision resolves HEAD.</summary>
public sealed record LibraryEvidenceRequest(
    DocumentInstanceId DocumentId,
    int PageIndex1Based,
    DocumentTreeRevisionId? RevisionId = null,
    DocumentBoxId? BoxId = null);

public interface ILibrarySearchUseCases
{
    Task<Result<LibrarySearchPage>> SearchAsync(LibraryFullTextSearchRequest request,
        CancellationToken cancellationToken = default);

    Task<Result<IReadOnlyList<SearchMatchedUnit>>> GetContextAsync(LibrarySearchContextRequest request,
        CancellationToken cancellationToken = default);

    Task<Result<EvidencePageText>> ResolveEvidenceAsync(LibraryEvidenceRequest request,
        CancellationToken cancellationToken = default);
}

public static class LibrarySearchErrorCodes
{
    public const string IndexUnavailable = "search_index_unavailable";
}

public static class LibrarySearchValidation
{
    public const int MaxPageSize = 100;
    public const int MaxMatchesPerPage = 5;
    public const int MaxContextUnitsPerSide = 10;
    public const int MaxQueryLength = 4096;
    public const int MaxCursorLength = 32;
    public const int MaxFilterCount = 16;

    public static Result ValidateSearch(LibraryFullTextSearchRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > MaxQueryLength ||
            request.PageSize is < 1 or > MaxPageSize ||
            request.DocumentId?.Value == Guid.Empty || request.ProfileId?.Value == Guid.Empty ||
            (request.Cursor is not null && (string.IsNullOrWhiteSpace(request.Cursor) ||
                                            request.Cursor.Length > MaxCursorLength)) ||
            request.ItemFilters is { Count: > MaxFilterCount })
        {
            return Result.Failure(AppErrorCodes.ValidationFailed, "Invalid search query, scope, page size or cursor.");
        }

        foreach (BibliographicSearchFilter filter in request.ItemFilters ?? [])
        {
            if (filter is null || string.IsNullOrWhiteSpace(filter.Key) || filter.Key.Length > 64 ||
                string.IsNullOrWhiteSpace(filter.Value) || filter.Value.Length > 512)
            {
                return Result.Failure(AppErrorCodes.ValidationFailed, "Invalid search filter.");
            }
        }

        return Result.Success();
    }

    public static Result ValidateContext(LibrarySearchContextRequest? request)
    {
        return request is not null && request.UnitId.Value != Guid.Empty &&
               request.Before is >= 0 and <= MaxContextUnitsPerSide &&
               request.After is >= 0 and <= MaxContextUnitsPerSide
            ? Result.Success()
            : Result.Failure(AppErrorCodes.ValidationFailed, "Invalid search unit identity or context size.");
    }

    public static Result ValidateEvidence(LibraryEvidenceRequest? request)
    {
        return request is not null && request.DocumentId.Value != Guid.Empty && request.PageIndex1Based >= 1 &&
               request.RevisionId?.Value != Guid.Empty && request.BoxId?.Value != Guid.Empty
            ? Result.Success()
            : Result.Failure(AppErrorCodes.ValidationFailed, "Invalid document, page, revision or box identity.");
    }
}

public sealed class UnavailableLibrarySearchUseCases : ILibrarySearchUseCases
{
    public static UnavailableLibrarySearchUseCases Instance { get; } = new();

    public Task<Result<LibrarySearchPage>> SearchAsync(LibraryFullTextSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<LibrarySearchPage>();
    }

    public Task<Result<IReadOnlyList<SearchMatchedUnit>>> GetContextAsync(LibrarySearchContextRequest request,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<IReadOnlyList<SearchMatchedUnit>>();
    }

    public Task<Result<EvidencePageText>> ResolveEvidenceAsync(LibraryEvidenceRequest request,
        CancellationToken cancellationToken = default)
    {
        return Unavailable<EvidencePageText>();
    }

    private static Task<Result<T>> Unavailable<T>()
    {
        return Task.FromResult(Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Full-text search and evidence reads are unavailable in this Library session."));
    }
}
