using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;

namespace Patchouli.Infrastructure.Documents;

public sealed partial class DocumentTreeService
{
    public Task<Result<IReadOnlyList<DocumentBox>>> ReplaceWorkingBoxPayloadsAsync(PageEditSessionId sessionId,
        IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload> replacements,
        CancellationToken cancellationToken = default)
    {
        if (replacements.Count is < 1 or > 100)
        {
            return Task.FromResult(Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.InvalidArgument,
                "Between 1 and 100 box payload replacements are required."));
        }

        return MutateWorkingAsync(sessionId, (_, boxes) =>
        {
            Result<IReadOnlyList<DocumentBox>> changed = ApplyBoxPayloadReplacements(boxes, replacements);
            if (changed.IsFailure)
            {
                return Mutation<IReadOnlyList<DocumentBox>>.Failure(changed.ErrorMessage!, changed.ErrorCode,
                    changed.Details);
            }

            boxes.Clear();
            boxes.AddRange(changed.Value);
            return Mutation<IReadOnlyList<DocumentBox>>.Success(changed.Value);
        }, cancellationToken);
    }

    private Result<IReadOnlyList<DocumentBox>> ApplyBoxPayloadReplacements(IReadOnlyList<DocumentBox> existingBoxes,
        IReadOnlyDictionary<DocumentBoxId, DocumentBoxPayload> replacements)
    {
        Dictionary<DocumentBoxId, DocumentBox> boxesById = existingBoxes.ToDictionary(box => box.BoxId);
        HashSet<DocumentBoxId> nonLeafBoxIds = existingBoxes
            .Where(box => box.ParentBoxId is not null)
            .Select(box => box.ParentBoxId!.Value)
            .ToHashSet();
        foreach ((DocumentBoxId boxId, DocumentBoxPayload payload) in replacements)
        {
            if (!boxesById.TryGetValue(boxId, out DocumentBox? box))
            {
                return Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.NotFound,
                    $"Box '{boxId}' does not belong to the current page revision.",
                    details: BoxContentDetails(boxId, "The box does not belong to the current page revision."));
            }

            if (box.BoxType == DocumentBoxType.LogicalPage || nonLeafBoxIds.Contains(boxId))
            {
                return Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.ValidationFailed,
                    "Only leaf boxes accept payload replacements.",
                    details: BoxContentDetails(boxId, "Only leaf boxes accept payload replacements."));
            }

            if (payload is null)
            {
                return Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.ValidationFailed,
                    $"Box '{boxId}' requires a typed payload.",
                    details: BoxContentDetails(boxId, "A typed payload is required."));
            }

            string effectiveType = box.BoxType;
            if (!PimCodec.CanReplace(box.Payload, payload))
            {
                return Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.ValidationFailed,
                    "The PIM format, opaque content or list identities are invalid.");
            }

            if (!(box.SubType == DocumentBoxType.Algorithm && payload is AlgorithmBoxPayload) &&
                !(payload is PimPayload pim && PimContent.Supports(effectiveType, box.SubType, pim)) &&
                !HasExpectedPayloadType(effectiveType, payload))
            {
                string message = $"Box '{boxId}' requires a {PayloadName(effectiveType)} payload.";
                return Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.ValidationFailed, message,
                    details: BoxContentDetails(boxId, message));
            }

            if (box.Payload is TableBoxPayload originalTable && payload is TableBoxPayload editedTable &&
                (TableContentAdapter.TryGetHtml(originalTable, out _) ||
                 TableContentAdapter.IsHtml(originalTable)) &&
                !TableContentAdapter.IsHtml(editedTable))
            {
                return Result<IReadOnlyList<DocumentBox>>.Failure(AppErrorCodes.ValidationFailed,
                    "A table with authoritative or recoverable HTML must be saved as validated HTML.",
                    details: BoxContentDetails(boxId,
                        "A table with authoritative or recoverable HTML must be saved as validated HTML."));
            }

            DocumentBoxPayload replacement = (box.Payload, payload) switch
            {
                (EquationBoxPayload original, EquationBoxPayload edited) => edited with
                {
                    HasImage = original.HasImage
                },
                (TableBoxPayload original, TableBoxPayload edited) => TableContentAdapter.IsHtml(edited)
                    ? edited
                    : edited with
                    {
                        Html = original.Html,
                        ContentFormat = TableContentFormat.LegacyMarkdown,
                        ContentFormatVersion = 0
                    },
                (MediaBoxPayload original, MediaBoxPayload edited) => edited with { AssetId = original.AssetId },
                _ => payload
            };
            Result payloadValidation = _markdownEngine.ValidateLeaf(effectiveType, replacement);
            if (payloadValidation.IsFailure)
            {
                return Result<IReadOnlyList<DocumentBox>>.Failure(payloadValidation.ErrorCode!,
                    payloadValidation.ErrorMessage!, payloadValidation.Conflicts,
                    BoxContentDetails(boxId, payloadValidation.ErrorMessage!));
            }

            boxesById[boxId] = box with
            {
                Payload = replacement with { Annotations = box.Payload?.Annotations },
                // 与 UpdateLeaf 相同：旧版接续框被写入自己的文字后解除兼容状态。
                ContinuationState =
                box.ContinuationState == DocumentContinuationState.LegacyUnrecovered &&
                HasPayloadContent(replacement)
                    ? null
                    : box.ContinuationState
            };
        }

        return Result<IReadOnlyList<DocumentBox>>.Success(existingBoxes.Select(box => boxesById[box.BoxId]).ToArray());
    }
}
