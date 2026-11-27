using System.Globalization;
using System.Text;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Remote;

internal sealed class RemoteLibraryItemWriteUseCases(IPeerInteractionClient peer, Func<bool> available)
    : ILibraryItemWriteUseCases
{
    public async Task<Result<LibraryItemWriteResult>> WriteAsync(LibraryItemWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!available())
        {
            return Result<LibraryItemWriteResult>.Failure(SessionErrorCodes.CapabilityUnavailable,
                "Item metadata writes are unavailable on this peer.");
        }

        PeerItemMetadataWrite wire = new(request.ItemId,
            request.ExpectedUpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            request.Yaml, request.PreserveTags, request.PreserveCollections);
        Result<LibraryItemWriteResult> result =
            await peer.InvokeAsync<LibraryItemWriteResult>(PeerInteractionProtocol.ItemWritePath, "item", wire,
                cancellationToken);
        if (result.IsFailure)
        {
            return result;
        }

        LibraryItemWriteResult? value = result.Value;
        if (value is null || !value.Committed || value.ContentBytes != Encoding.UTF8.GetByteCount(request.Yaml) ||
            value.Warnings is { Count: > 64 } ||
            value.Warnings?.Any(warning => warning is null || warning.Length > 4096) == true)
        {
            return Result<LibraryItemWriteResult>.Failure(SessionErrorCodes.InvalidResponse,
                "Invalid item metadata write response.");
        }

        return result;
    }
}
