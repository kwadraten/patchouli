using System.Globalization;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.Browse;

public sealed record LibraryBrowseFilter(string Key, string Value);

public sealed record LibraryBrowseCursor(string UpdatedAt, ItemId ItemId);

public sealed record LibraryBrowseRequest(
    int Limit = 20,
    string? Query = null,
    IReadOnlyList<LibraryBrowseFilter>? Filters = null,
    LibraryBrowseCursor? After = null);

public sealed record LibraryBrowseItem(
    ItemId ItemId,
    string Title,
    string ItemType,
    string? Status,
    string? CitationKey,
    DateTimeOffset UpdatedAt,
    string PrimaryDocumentOcrIndexStatus);

public sealed record LibraryBrowsePage(
    IReadOnlyList<LibraryBrowseItem> Items,
    int DomainTotal,
    int FilteredTotal,
    LibraryBrowseCursor? Next,
    LibraryWatermark Watermark);

public interface ILibraryBrowseUseCases
{
    Task<Result<LibraryBrowsePage>> BrowseAsync(LibraryBrowseRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableLibraryBrowse : ILibraryBrowseUseCases
{
    public static UnavailableLibraryBrowse Instance { get; } = new();

    public Task<Result<LibraryBrowsePage>> BrowseAsync(LibraryBrowseRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LibraryBrowsePage>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Item browse is unavailable."));
    }
}

public static class LibraryBrowseValidation
{
    public const int MaxPageSize = 50;

    public static Result Validate(LibraryBrowseRequest request)
    {
        if (request.Limit is < 1 or > MaxPageSize || request.Query is { Length: > 4096 } ||
            request.Filters is { Count: > 6 }
            || (request.After is { } after && (after.ItemId.Value == Guid.Empty ||
                                               after.UpdatedAt is not { Length: > 0 and <= 48 }
                                               || !DateTimeOffset.TryParse(after.UpdatedAt,
                                                   CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))))
        {
            return Invalid();
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var filter in request.Filters ?? [])
        {
            if (filter is null || string.IsNullOrWhiteSpace(filter.Key) || !seen.Add(filter.Key)
                || filter.Value is not { Length: > 0 and <= 512 } || filter.Value.Any(char.IsControl))
            {
                return Invalid();
            }

            bool valid = filter.Key switch
            {
                "item_type" => CslItemTypeValidation.Validate(filter.Value).IsSuccess,
                "item_status" => filter.Value.Length <= 128,
                "tag" => !string.IsNullOrWhiteSpace(filter.Value),
                "collection_id" => Guid.TryParse(filter.Value, out Guid id) && id != Guid.Empty,
                "citable" => bool.TryParse(filter.Value, out _),
                "primary_document_ocr_index_status" => filter.Value is "no_primary_document" or "no_ocr" or "ocr_failed"
                    or "ocr_running" or "indexed" or "ocr_not_indexed",
                _ => false
            };
            if (!valid)
            {
                return Invalid();
            }
        }

        return Result.Success();
    }

    private static Result Invalid()
    {
        return Result.Failure(AppErrorCodes.ValidationFailed, "Invalid item browse limit, query, cursor or filter.");
    }
}
