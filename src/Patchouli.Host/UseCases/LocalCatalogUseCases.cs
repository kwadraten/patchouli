using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Host.UseCases;

/// <summary>
/// Local implementation of the catalog use case (issue #84, ADR 0058): one bounded keyset page
/// through the existing first-screen read model, projected onto the path-free summary row, plus
/// the watermark of the same SQLite read snapshot. It owns its worker boundary through
/// <see cref="LocalUseCaseExecution"/>; results are the in-process objects, nothing is
/// serialized, and a stopped session fails explicitly instead of answering with an empty page.
/// </summary>
internal sealed class LocalCatalogUseCases : ILibraryCatalogUseCases
{
    private readonly LocalUseCaseExecution _execution = new();
    private readonly ILibraryItemQueryService _query;

    private readonly ILibraryIdentityService? _identity;

    internal LocalCatalogUseCases(ILibraryItemQueryService query, ILibraryIdentityService? identity = null)
    {
        _query = query;
        _identity = identity;
    }

    public Task<Result<LibraryCatalogIdentity>> GetIdentityAsync(CancellationToken cancellationToken = default)
    {
        return _execution.RunAsync(async () =>
        {
            if (_identity is null)
            {
                return Result<LibraryCatalogIdentity>.Failure(SessionErrorCodes.CapabilityUnavailable,
                    "Catalog identity is unavailable.");
            }

            Result<LibraryMetadata> result =
                await _identity.GetCurrentLibraryAsync(cancellationToken).ConfigureAwait(false);
            return result.IsFailure
                ? Result<LibraryCatalogIdentity>.Failure(result.ErrorCode!, result.ErrorMessage!)
                : Result<LibraryCatalogIdentity>.Success(new LibraryCatalogIdentity(result.Value.LibraryId,
                    result.Value.DisplayName, result.Value.LibraryRevision));
        }, cancellationToken);
    }

    public Task<Result<LibraryCatalogPage>> BrowseItemsAsync(LibraryCatalogBrowseRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _execution.RunAsync(async () =>
        {
            if (request.Limit <= 0 || request.Limit > CatalogLimits.MaxPageSize)
            {
                return Result<LibraryCatalogPage>.Failure(AppErrorCodes.ValidationFailed,
                    $"Catalog page size must be between 1 and {CatalogLimits.MaxPageSize}.");
            }

            Result<LibraryItemWatermarkedPage> page = await _query.ListRowsWithWatermarkAsync(
                request.Limit, request.After, request.RequiredTags, request.RequiredCollection,
                request.UntaggedOnly, request.Search, cancellationToken).ConfigureAwait(false);
            if (page.IsFailure)
            {
                return Result<LibraryCatalogPage>.Failure(page.ErrorCode!, page.ErrorMessage!);
            }

            return Result<LibraryCatalogPage>.Success(ToCatalogPage(page.Value));
        }, cancellationToken);
    }

    internal Task StopAdmissionAndDrainAsync()
    {
        return _execution.StopAdmissionAndDrainAsync();
    }

    /// <summary>
    /// Projects the read-model rows onto the path-free contract row. File locations never cross
    /// this boundary: the local Host resolves them separately for the rows it is actually
    /// displaying or acting on.
    /// </summary>
    private static LibraryCatalogPage ToCatalogPage(LibraryItemWatermarkedPage page)
    {
        LibraryItemPage rows = page.Page;
        return new LibraryCatalogPage(
            rows.Rows.Select(static row => new LibraryCatalogItem(
                row.ItemId,
                row.Title,
                row.ItemType,
                row.Authors,
                row.Year,
                row.PublicationTitle,
                row.Publisher,
                row.DocumentInstanceId,
                row.CreatedAt,
                row.PageCount,
                row.SearchUnitCount,
                row.HasOcrText,
                row.PrimaryDocumentOcrIndexState,
                row.IndexStatus)).ToArray(),
            rows.NextCursor,
            rows.HasMore,
            page.Watermark);
    }
}
