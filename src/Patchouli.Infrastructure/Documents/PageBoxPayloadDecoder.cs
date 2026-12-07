using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Infrastructure.Documents;

public static class PageBoxPayloadDecoder
{
    public static Result<IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload>> Decode(
        IReadOnlyList<DocumentBox> listed, IReadOnlyList<PageBoxContent> requested, bool translation)
    {
        Dictionary<DocumentBoxId, DocumentBox> sources = listed.ToDictionary(box => box.BoxId);
        Dictionary<DocumentBoxId, DocumentBoxPayload> replacements = [];
        List<BoxContentError> errors = [];
        foreach (PageBoxContent replacement in requested)
        {
            if (!Guid.TryParseExact(replacement.BoxId, "D", out Guid boxGuid) ||
                !sources.TryGetValue(new DocumentBoxId(boxGuid), out DocumentBox? source))
            {
                errors.Add(new BoxContentError(replacement.BoxId, "Box does not belong to this page revision."));
                continue;
            }

            if (replacements.ContainsKey(source.BoxId))
            {
                errors.Add(new BoxContentError(replacement.BoxId, "Duplicate box id."));
                continue;
            }

            if (listed.Any(box => box.ParentBoxId == source.BoxId))
            {
                errors.Add(new BoxContentError(replacement.BoxId, "Only leaf box payloads can be replaced."));
                continue;
            }

            Result<DocumentBoxPayload> decoded = PageXmlCodec.DecodeBox(
                replacement.Content, source, translation);
            if (decoded.IsFailure)
            {
                errors.Add(new BoxContentError(replacement.BoxId, decoded.ErrorMessage ?? "Invalid box content."));
            }
            else
            {
                replacements.Add(source.BoxId, decoded.Value);
            }
        }

        if (errors.Count > 0)
        {
            return Result<IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload>>.Failure(
                AppErrorCodes.ValidationFailed,
                "No boxes were written because the batch contains invalid content.",
                details: new BoxContentFailureDetails(errors));
        }

        return Result<IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload>>.Success(replacements);
    }
}
