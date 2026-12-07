using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Patchouli.Core.Ids;
using Patchouli.Core.Results;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Remote;

internal sealed class RemoteDocumentPageReadUseCases(IPeerInteractionClient peer, Func<bool> available)
    : IDocumentPageReadUseCases
{
    public async Task<Result<DocumentPageNavigation>> GetPagesAsync(DocumentInstanceId documentId,
        CancellationToken cancellationToken = default)
    {
        if (!available())
        {
            return Unavailable<DocumentPageNavigation>();
        }

        Result<DocumentPageNavigation> result = await peer.InvokeAsync<DocumentPageNavigation>(
            PeerInteractionProtocol.DocumentPageReadPath, "pages", new PeerDocumentPages(documentId),
            cancellationToken);
        if (result.IsFailure)
        {
            return result;
        }

        DocumentPageNavigation? value = result.Value;
        if (value is null || value.DocumentId != documentId || value.Pages is null || value.Pages.Count > 4096 ||
            value.Pages.Any(page => page is null || page.PageId.Value == Guid.Empty || page.Index < 0 ||
                                    page.Uri != $"patchouli://texts/{documentId}/page-{page.Index + 1}.xml") ||
            value.Pages.Select(page => page.PageId).Distinct().Count() != value.Pages.Count ||
            !value.Pages.Select(page => page.Index).SequenceEqual(value.Pages.Select(page => page.Index).Order()))
        {
            return Invalid<DocumentPageNavigation>();
        }

        return result;
    }

    public async Task<Result<CommittedPageText>> ReadTextAsync(CommittedPageTextRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!available())
        {
            return Unavailable<CommittedPageText>();
        }

        Result<CommittedPageText> result =
            await peer.InvokeAsync<CommittedPageText>(PeerInteractionProtocol.DocumentPageReadPath, "text", request,
                cancellationToken);
        if (result.IsFailure)
        {
            return result;
        }

        CommittedPageText? value = result.Value;
        if (value is null || value.Xml is null || !Guid.TryParseExact(value.SourceRevision, "D", out _) ||
            (request.Revision is { } expected && value.SourceRevision != expected.ToString()))
        {
            return Invalid<CommittedPageText>();
        }

        try
        {
            using XmlReader reader = XmlReader.Create(new StringReader(value.Xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XElement? root = XDocument.Load(reader).Root;
            if (root is null || root.Name != "page" ||
                (string?)root.Attribute("document_id") != request.DocumentId.ToString() ||
                (string?)root.Attribute("page_index") != request.PageIndex.ToString(CultureInfo.InvariantCulture) ||
                (string?)root.Attribute("source_revision") != value.SourceRevision ||
                (request.BoxId is { } box && !root.Descendants("box")
                    .Any(element => (string?)element.Attribute("id") == box.ToString())))
            {
                return Invalid<CommittedPageText>();
            }
        }
        catch (XmlException)
        {
            return Invalid<CommittedPageText>();
        }

        return result;
    }

    private static Result<T> Unavailable<T>()
    {
        return Result<T>.Failure(SessionErrorCodes.CapabilityUnavailable,
            "Document page/text read is unavailable on this peer.");
    }

    private static Result<T> Invalid<T>()
    {
        return Result<T>.Failure(SessionErrorCodes.InvalidResponse, "Invalid document page read response.");
    }
}
