using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Remote;

/// <summary>Wire whitelist. Runtime diagnostic prose never crosses the peer boundary.</summary>
public sealed record CatalogPeerItem(
    ItemId ItemId,
    string Title,
    string ItemType,
    string Authors,
    string? Year,
    string? PublicationTitle,
    string? Publisher,
    DocumentInstanceId? DocumentInstanceId,
    string CreatedAt,
    int PageCount,
    int SearchUnitCount,
    bool HasOcrText,
    string OcrStateValue,
    string OcrStateLabel,
    string IndexStatus)
{
    public static CatalogPeerItem FromDomain(LibraryCatalogItem item)
    {
        PrimaryDocumentOcrIndexState state =
            PrimaryDocumentOcrIndexState.FromValue(item.PrimaryDocumentOcrIndexState.Value);
        return new CatalogPeerItem(item.ItemId, item.Title, item.ItemType, item.Authors, item.Year,
            item.PublicationTitle,
            item.Publisher, item.DocumentInstanceId, item.CreatedAt, item.PageCount, item.SearchUnitCount,
            item.HasOcrText, state.Value, state.ChineseLabel, NormalizeIndexStatus(item.IndexStatus));
    }

    public LibraryCatalogItem ToDomain()
    {
        PrimaryDocumentOcrIndexState state = PrimaryDocumentOcrIndexState.FromValue(OcrStateValue);
        if (state.Value != OcrStateValue || state.ChineseLabel != OcrStateLabel ||
            NormalizeIndexStatus(IndexStatus) != IndexStatus)
        {
            throw new InvalidDataException();
        }

        return new LibraryCatalogItem(ItemId, Title, ItemType, Authors, Year, PublicationTitle, Publisher,
            DocumentInstanceId,
            CreatedAt, PageCount, SearchUnitCount, HasOcrText, state, IndexStatus);
    }

    private static string NormalizeIndexStatus(string? value)
    {
        return value switch
        {
            "current" or "stale" or "partial" or "unavailable" or "not_indexed" => value,
            _ => "unavailable"
        };
    }
}

public sealed record CatalogPeerPage(
    IReadOnlyList<CatalogPeerItem> Items,
    LibraryItemCursor? NextCursor,
    bool HasMore,
    LibraryWatermark Watermark)
{
    public static CatalogPeerPage FromDomain(LibraryCatalogPage page)
    {
        return new CatalogPeerPage(page.Items.Select(CatalogPeerItem.FromDomain).ToArray(), page.NextCursor,
            page.HasMore,
            page.Watermark);
    }

    public LibraryCatalogPage ToDomain()
    {
        if (Items is null || Items.Any(item => item is null))
        {
            throw new InvalidDataException();
        }

        return new LibraryCatalogPage(Items.Select(item => item.ToDomain()).ToArray(), NextCursor, HasMore, Watermark);
    }
}
