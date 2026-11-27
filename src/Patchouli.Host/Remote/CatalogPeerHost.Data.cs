using Microsoft.AspNetCore.Http;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Host.Remote;

public sealed partial class CatalogPeerHost
{
    private async Task DataInteractionAsync(HttpContext context, ILibraryUseCases useCases,
        PeerInteractionRequest request, CancellationToken token)
    {
        if (context.Request.Path == PeerInteractionProtocol.DocumentPageReadPath)
        {
            if (!useCases.Capabilities.DocumentPageRead)
            {
                await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
                return;
            }

            if (request.Operation == "pages")
            {
                PeerDocumentPages input = Decode<PeerDocumentPages>(request.Payload);
                if (input.DocumentId.Value == Guid.Empty)
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                await InteractionReply(context, await useCases.DocumentPageRead.GetPagesAsync(input.DocumentId, token));
            }
            else if (request.Operation == "text")
            {
                CommittedPageTextRequest input = Decode<CommittedPageTextRequest>(request.Payload);
                if (input.DocumentId.Value == Guid.Empty || input.PageId.Value == Guid.Empty || input.PageIndex < 1 ||
                    (input.Revision is { Value: var revision } && revision == Guid.Empty) ||
                    (input.BoxId is { Value: var box } && box == Guid.Empty))
                {
                    await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                    return;
                }

                await InteractionReply(context, await useCases.DocumentPageRead.ReadTextAsync(input, token));
            }
            else
            {
                await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
            }
        }
        else
        {
            if (!useCases.Capabilities.ItemWrite)
            {
                await ErrorAsync(context, 400, SessionErrorCodes.CapabilityUnavailable);
                return;
            }

            if (request.Operation != "item")
            {
                await ErrorAsync(context, 400, CatalogPeerProtocol.InvalidRequest);
                return;
            }

            PeerItemMetadataWrite input = Decode<PeerItemMetadataWrite>(request.Payload);
            Result<DateTimeOffset> expected = ItemWritePreconditions.Parse(input.ExpectedUpdatedAt);
            if (expected.IsFailure)
            {
                await ErrorAsync(context, 400, expected.ErrorCode!);
                return;
            }

            if (input.ItemId.Value == Guid.Empty || input.Yaml is null)
            {
                await ErrorAsync(context, 400, AppErrorCodes.ValidationFailed);
                return;
            }

            await InteractionReply(context, await useCases.ItemWrite.WriteAsync(new LibraryItemWriteRequest(
                input.ItemId, expected.Value, input.Yaml,
                input.PreserveTags, input.PreserveCollections), token));
        }
    }
}
