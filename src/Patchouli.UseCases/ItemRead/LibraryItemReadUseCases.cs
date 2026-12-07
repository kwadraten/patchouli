using System.Text.Json;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;

namespace Patchouli.UseCases.ItemRead;

/// <summary>Exactly one selector. Citation keys are internal selectors, not a new MCP URI grammar.</summary>
public sealed record LibraryItemReadRequest(ItemId? ItemId = null, string? CitationKey = null);

public enum LibraryItemReadState
{
    Active,
    NotFound,
    Trash,
    Merged,
    Purged
}

/// <summary>Declaration order and JSON value kinds are part of the exchange-profile contract.</summary>
public sealed record LibraryItemField(string Name, JsonElement Value);

public sealed record LibraryItemDocumentLink(DocumentInstanceId DocumentInstanceId, string? Title, bool IsPrimary);

public sealed record LibraryItemReadResult(
    LibraryWatermark Watermark,
    LibraryItemReadState State,
    ItemId? ItemId,
    ItemId? MergedIntoItemId,
    DateTimeOffset? DeletedAt,
    DateTimeOffset? PurgedAt,
    DateTimeOffset? UpdatedAt,
    LibraryItemMetadata? Metadata,
    IReadOnlyList<LibraryItemField> Fields,
    IReadOnlyList<CollectionId> Collections,
    IReadOnlyList<LibraryItemDocumentLink> Documents);

public sealed record LibraryItemIdentifier(string Scheme, string Value, string? Note);

public sealed record LibraryItemCreator(
    string Role,
    string? Family,
    string? Given,
    string? Literal,
    string? Suffix,
    string? Particles,
    int SequenceIndex,
    string DisplayName);

public sealed record LibraryItemDate(string Role, string DatePartsJson, bool Circa, string? Season, string? Literal);

public sealed record LibraryItemMetadata(
    ItemId ItemId,
    string ItemType,
    string CitationKey,
    string Title,
    string? Subtitle,
    string? TitleShort,
    string CreatorsJson,
    string? Date,
    string? PublicationTitle,
    string? ContainerTitleShort,
    string? CollectionTitle,
    string? Publisher,
    string? Place,
    string? Edition,
    string? Genre,
    string? Number,
    string? ChapterNumber,
    string? Volume,
    string? Version,
    string? Issue,
    string? Pages,
    string? Language,
    string? Status,
    string? Note,
    string? Abstract,
    string TagsJson,
    string CollectionsJson,
    string CustomFieldsJson,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<LibraryItemCreator> Creators,
    IReadOnlyList<LibraryItemDate> Dates,
    IReadOnlyList<LibraryItemIdentifier> Identifiers);

public interface ILibraryItemReadUseCases
{
    Task<Result<LibraryItemReadResult>> ReadAsync(LibraryItemReadRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class UnavailableLibraryItemRead : ILibraryItemReadUseCases
{
    public static UnavailableLibraryItemRead Instance { get; } = new();

    public Task<Result<LibraryItemReadResult>> ReadAsync(LibraryItemReadRequest request,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Result<LibraryItemReadResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Item read is unavailable on this session."));
    }
}

public static class LibraryItemReadValidation
{
    public const int MaxCitationKeyLength = 512;
    public const int MaxRelatedRows = 4096;
    public const int MaxProjectionBytes = 1024 * 1024;

    public static Result Validate(LibraryItemReadRequest request)
    {
        return request is not null && request.ItemId is null != request.CitationKey is null
                                   && (request.ItemId is null || request.ItemId.Value.Value != Guid.Empty)
                                   && (request.CitationKey is null ||
                                       (request.CitationKey.Length is > 0 and <= MaxCitationKeyLength &&
                                        !string.IsNullOrWhiteSpace(request.CitationKey) &&
                                        !request.CitationKey.Any(char.IsControl)))
            ? Result.Success()
            : Result.Failure(AppErrorCodes.ValidationFailed, "Specify one valid item id or citation key.");
    }
}
