using System.Text.Json;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Remote;

internal sealed class RemoteItemReadUseCases(IPeerInteractionClient peer, Func<LibraryId> library, Func<bool> available)
    : ILibraryItemReadUseCases
{
    public async Task<Result<LibraryItemReadResult>> ReadAsync(LibraryItemReadRequest request,
        CancellationToken cancellationToken = default)
    {
        Result valid = LibraryItemReadValidation.Validate(request);
        if (valid.IsFailure)
        {
            return Result<LibraryItemReadResult>.Failure(valid.ErrorCode!, valid.ErrorMessage!);
        }

        if (!available())
        {
            return Result<LibraryItemReadResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
                "Item read is unavailable on this peer.");
        }

        Result<LibraryItemReadResult> result =
            await peer.InvokeAsync<LibraryItemReadResult>(PeerInteractionProtocol.ItemReadPath, "item", request,
                cancellationToken);
        if (result.IsFailure)
        {
            return result;
        }

        LibraryItemReadResult? value = result.Value;
        if (value is null || value.Watermark is null || value.Watermark.LibraryId != library() ||
            value.Watermark.LibraryRevision < 0
            || !Enum.IsDefined(value.State) || value.Fields is null || value.Collections is null ||
            value.Documents is null
            || value.Fields.Any(field =>
                field is null || field.Name is null || field.Value.ValueKind == JsonValueKind.Undefined)
            || value.Collections.Count > LibraryItemReadValidation.MaxRelatedRows ||
            value.Documents.Count > LibraryItemReadValidation.MaxRelatedRows
            || value.Collections.Any(id => id.Value == Guid.Empty) ||
            value.Collections.Distinct().Count() != value.Collections.Count
            || value.Documents.Any(document => document is null || document.DocumentInstanceId.Value == Guid.Empty)
            || value.Documents.Select(document => document.DocumentInstanceId).Distinct().Count() !=
            value.Documents.Count
            || (request.ItemId is { } expected && value.ItemId != expected)
            || (value.State == LibraryItemReadState.Active &&
                (value.ItemId is null || value.ItemId.Value.Value == Guid.Empty || value.Metadata is null
                 || value.Metadata.ItemId != value.ItemId || value.Metadata.Title is null ||
                 value.Metadata.ItemType is null || value.Metadata.CitationKey is null
                 || value.Metadata.Creators is null || value.Metadata.Dates is null ||
                 value.Metadata.Identifiers is null
                 || value.Metadata.Creators.Count > LibraryItemReadValidation.MaxRelatedRows ||
                 value.Metadata.Dates.Count > LibraryItemReadValidation.MaxRelatedRows
                 || value.Metadata.Identifiers.Count > LibraryItemReadValidation.MaxRelatedRows
                 || (request.CitationKey is not null && request.CitationKey != value.Metadata.CitationKey)
                 || !value.Fields.Select(field => field.Name).SequenceEqual(new[] { "profile", "csl", "extensions" })
                 || value.Fields[0].Value.ValueKind != JsonValueKind.String ||
                 value.Fields[0].Value.GetString() != "patchouli-item-1"
                 || value.Fields[1].Value.ValueKind != JsonValueKind.Object ||
                 value.Fields[2].Value.ValueKind != JsonValueKind.Object || !ProfileIdentityMatches(value)))
            || (value.State != LibraryItemReadState.Active && (value.Metadata is not null || value.Fields.Count != 0 ||
                                                               value.Collections.Count != 0 ||
                                                               value.Documents.Count != 0))
            || (value.State == LibraryItemReadState.Trash && value.DeletedAt is null)
            || (value.State == LibraryItemReadState.Merged &&
                (value.MergedIntoItemId is null || value.MergedIntoItemId.Value.Value == Guid.Empty))
            || (value.State == LibraryItemReadState.Purged && value.PurgedAt is null)
            || JsonSerializer.SerializeToUtf8Bytes(value).Length > LibraryItemReadValidation.MaxProjectionBytes)
        {
            return Result<LibraryItemReadResult>.Failure(SessionErrorCodes.InvalidResponse,
                "Invalid item read response.");
        }

        return result;
    }

    private static bool ProfileIdentityMatches(LibraryItemReadResult value)
    {
        return value.Fields[2].Value.TryGetProperty("patchouli", out JsonElement profile) &&
               profile.ValueKind == JsonValueKind.Object
               && profile.TryGetProperty("item_id", out JsonElement id) && id.ValueKind == JsonValueKind.String
               && id.GetString() == value.ItemId.ToString()
               && profile.TryGetProperty("citation_key", out JsonElement key) && key.ValueKind == JsonValueKind.String
               && key.GetString() == value.Metadata!.CitationKey;
    }
}
