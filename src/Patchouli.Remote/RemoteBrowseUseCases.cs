using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Browse;

namespace Patchouli.Remote;

internal sealed class RemoteBrowseUseCases(IPeerInteractionClient peer, Func<LibraryId> library, Func<bool> available)
    : ILibraryBrowseUseCases
{
    public async Task<Result<LibraryBrowsePage>> BrowseAsync(LibraryBrowseRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!available())
        {
            return Result<LibraryBrowsePage>.Failure(SessionErrorCodes.CapabilityUnavailable,
                "Item browse is unavailable on this peer.");
        }

        Result<LibraryBrowsePage> reply = await peer.InvokeAsync<LibraryBrowsePage>(PeerInteractionProtocol.BrowsePath,
            "items", request, cancellationToken);
        if (reply.IsFailure)
        {
            return reply;
        }

        LibraryBrowsePage page = reply.Value;
        if (page.Watermark is null || page.Items is null || page.Items.Count > request.Limit ||
            page.Items.Count > LibraryBrowseValidation.MaxPageSize
            || page.Watermark.LibraryId != library() || page.Watermark.LibraryRevision < 0 ||
            page.DomainTotal < page.FilteredTotal
            || page.FilteredTotal < page.Items.Count || page.Items.Any(item =>
                item is null || item.ItemId.Value == Guid.Empty || item.Title is null || item.ItemType is null)
            || page.Items.Select(item => item.ItemId).Distinct().Count() != page.Items.Count
            || (page.Next is not null && (page.Items.Count == 0 || page.Next.ItemId != page.Items[^1].ItemId
                                                                || LibraryBrowseValidation
                                                                    .Validate(request with { After = page.Next })
                                                                    .IsFailure)))
        {
            return Result<LibraryBrowsePage>.Failure(SessionErrorCodes.InvalidResponse,
                "Invalid item browse response.");
        }

        return reply;
    }
}
