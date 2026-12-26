using Avalonia;
using Avalonia.Media;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;

namespace Patchouli.Reading;

public enum ReadingColumnRole
{
    Source,
    Translation
}

public enum ReadingCompareMode
{
    SideBySide,
    Stacked
}

public sealed record ReadingTable(
    IReadOnlyList<IReadOnlyList<string>> Rows,
    bool HasHeader)
{
    public IReadOnlyList<ReadingTableCell>? Cells { get; init; }
}

public sealed record ReadingLinkSpan(int Start, int Length, string Url);

public sealed record ReadingTableCell(
    int Row,
    int Column,
    string Text,
    int RowSpan = 1,
    int ColumnSpan = 1,
    bool IsHeader = false)
{
    public IReadOnlyList<ReadingLinkSpan>? Links { get; init; }
}

public sealed record ReadingImageRegion(string ImageKey, NormalizedBBox Region);

public sealed record ReadingBlock(
    DocumentBoxId? BoxId,
    string Kind,
    int Level,
    string Text,
    IReadOnlyList<MarkdownInlineModel>? Inlines = null,
    ReadingTable? Table = null,
    string? MediaLabel = null,
    string? CodeLanguage = null,
    ReadingImageRegion? Image = null,
    int PageIndex = -1)
{
    public IReadOnlyList<ReadingBlockSegment>? Segments { get; init; }

    public DocumentBoxId? ContinuesFromBoxId { get; init; }

    public IReadOnlyList<DocumentBoxId>? SourceBoxIds { get; init; }

    public string? ContinuationDiagnostic { get; init; }

    public const string UntranslatedKind = "untranslated";

    public static string UntranslatedText => ReadingText.Get("Untranslated");

    public static ReadingBlock Untranslated(DocumentBoxId? boxId = null, int pageIndex = -1)
    {
        return new ReadingBlock(boxId, UntranslatedKind, 0, UntranslatedText, PageIndex: pageIndex);
    }

    public static ReadingBlock Empty(int pageIndex = -1)
    {
        return new ReadingBlock(null, "paragraph", 0, string.Empty, PageIndex: pageIndex);
    }
}

public sealed record ReadingBlockSegment(int Start, int Length, int PageIndex, DocumentBoxId BoxId);

public sealed record ReadingScene(IReadOnlyList<ReadingBlock> Blocks)
{
    public static ReadingScene Empty { get; } = new([]);
}

public interface IReadingImageSource
{
    Task<IImage?> LoadImageAsync(string imageKey, CancellationToken cancellationToken);

    void ReleaseImage(string imageKey, IImage image)
    {
    }
}

public readonly record struct ReadingTextPosition(int BlockIndex, int CharacterIndex)
{
    public static ReadingTextPosition Min(ReadingTextPosition first, ReadingTextPosition second)
    {
        return Compare(first, second) <= 0 ? first : second;
    }

    public static ReadingTextPosition Max(ReadingTextPosition first, ReadingTextPosition second)
    {
        return Compare(first, second) >= 0 ? first : second;
    }

    public static int Compare(ReadingTextPosition first, ReadingTextPosition second)
    {
        int byBlock = first.BlockIndex.CompareTo(second.BlockIndex);
        return byBlock != 0 ? byBlock : first.CharacterIndex.CompareTo(second.CharacterIndex);
    }
}

public sealed record ReadingSelection(
    ReadingColumnRole Column,
    ReadingTextPosition Anchor,
    ReadingTextPosition Focus)
{
    public ReadingTextPosition Start => ReadingTextPosition.Min(Anchor, Focus);

    public ReadingTextPosition End => ReadingTextPosition.Max(Anchor, Focus);

    public bool IsEmpty => Compare(Start, End) == 0;

    private static int Compare(ReadingTextPosition first, ReadingTextPosition second)
    {
        return ReadingTextPosition.Compare(first, second);
    }
}

public sealed record ReadingMeasuredBlock(
    ReadingColumnRole Column,
    int BlockIndex,
    Rect Bounds,
    string Kind,
    DocumentBoxId? BoxId,
    int PageIndex = -1);

public sealed record ReadingBlockActivation(ReadingColumnRole Column, DocumentBoxId? BoxId);

public sealed record ReadingLinkActivation(ReadingColumnRole Column, string Url);

public sealed record ReadingEditSelectionRequest(
    IReadOnlyList<DocumentBoxId> BoxIds,
    string SelectedText,
    int PageIndex = -1);
