using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Reading;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.Media;

namespace Patchouli.UI.Reading;

public sealed class BookReadingStream : IBookReadingStream
{
    private sealed record ReadingPage(PageId PageId, int Index);

    private sealed record PageList(DocumentInstanceId DocumentId, ReadingPage[] Pages);

    private readonly Func<DocumentInstanceId, CancellationToken, Task<ReadingPage[]?>> _listPages;

    private readonly Func<DocumentInstanceId, PageId, CancellationToken,
        Task<(CompiledMarkdown Markdown, IReadOnlyList<DocumentBox> Boxes)?>> _readPage;

    private readonly IDocumentMediaUseCases? _media;

    private readonly Func<string, MarkdownDocumentModel> _parseMarkdown;

    private readonly Func<DocumentInstanceId, PageId, CancellationToken, Task<TranslatedPageMarkdown?>>
        _getPageTranslation;

    private PageList? _pages;

    public BookReadingStream(HostServices services)
        : this((services ?? throw new ArgumentNullException(nameof(services))).Pages.ListPagesAsync,
            services.DocumentTrees.GetCurrentRevisionAsync, services.DocumentMarkdown.CompilePageMarkdownAsync,
            (revisionId, token) => services.DocumentTrees.ListBoxesAsync(revisionId, token),
            services.PageTranslations.GetPageTranslationAsync, services.Markdown.Parse)
    {
    }

    internal BookReadingStream(ILibraryUseCases useCases, IPageTranslationService? translations = null,
        IMarkdownEngine? markdown = null)
    {
        IDocumentMediaUseCases media = useCases.DocumentMedia;
        _media = media;
        IDocumentPageReadUseCases navigation = useCases.DocumentPageRead;
        IPageContentUseCases content = useCases.PageContent;
        _listPages = async (documentId, token) =>
        {
            Result<int> count = await media.GetPageCountAsync(documentId, token).ConfigureAwait(false);
            if (count.IsFailure || count.Value == 0)
            {
                return count.IsFailure ? null : [];
            }

            Result<DocumentPageNavigation> listed = await navigation.GetPagesAsync(documentId, token)
                .ConfigureAwait(false);
            return listed.IsSuccess
                ? listed.Value.Pages.Select(page => new ReadingPage(page.PageId, page.Index)).ToArray()
                : null;
        };
        _readPage = async (documentId, pageId, token) =>
        {
            Result<PageContentSnapshot> read = await content.ReadAsync(new PageContentRead(documentId, pageId), token)
                .ConfigureAwait(false);
            return read.IsSuccess ? (read.Value.Markdown, read.Value.Boxes) : null;
        };
        _parseMarkdown = markdown is null ? ParsePlainMarkdown : markdown.Parse;
        _getPageTranslation = translations is null ? NoTranslationAsync : translations.GetPageTranslationAsync;
    }

    internal BookReadingStream(
        Func<DocumentInstanceId, CancellationToken, Task<Result<IReadOnlyList<Page>>>> listPages,
        Func<DocumentInstanceId, PageId, CancellationToken, Task<Result<DocumentTreeRevision>>> getCurrentRevision,
        Func<DocumentTreeRevisionId, bool, CancellationToken, bool, Task<Result<CompiledMarkdown>>>
            compilePageMarkdown,
        Func<DocumentTreeRevisionId, CancellationToken, Task<Result<IReadOnlyList<DocumentBox>>>>? listBoxes = null,
        Func<DocumentInstanceId, PageId, CancellationToken, Task<TranslatedPageMarkdown?>>? getPageTranslation = null,
        Func<string, MarkdownDocumentModel>? parseMarkdown = null)
    {
        _listPages = async (documentId, token) =>
        {
            Result<IReadOnlyList<Page>> listed = await listPages(documentId, token).ConfigureAwait(false);
            return listed.IsSuccess
                ? listed.Value.Select(page => new ReadingPage(page.PageId, page.PageIndex)).ToArray()
                : null;
        };
        _readPage = async (documentId, pageId, token) =>
        {
            Result<DocumentTreeRevision> revision = await getCurrentRevision(documentId, pageId, token)
                .ConfigureAwait(false);
            if (revision.IsFailure)
            {
                return null;
            }

            DocumentTreeRevisionId revisionId = revision.Value.TreeRevisionId;
            Result<CompiledMarkdown> compiled = await compilePageMarkdown(revisionId, false, token, true)
                .ConfigureAwait(false);
            if (compiled.IsFailure)
            {
                return null;
            }

            Result<IReadOnlyList<DocumentBox>>? boxes = listBoxes is null
                ? null
                : await listBoxes(revisionId, token).ConfigureAwait(false);
            return (compiled.Value, boxes is { IsSuccess: true } ? boxes.Value : []);
        };
        _parseMarkdown = parseMarkdown ?? ParsePlainMarkdown;
        _getPageTranslation = getPageTranslation ?? NoTranslationAsync;
    }

    public async Task<IReadOnlyList<int>> ListPageIndicesAsync(
        DocumentInstanceId documentInstanceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadingPage[]? pages = await GetPagesAsync(documentInstanceId, cancellationToken).ConfigureAwait(false);
        if (pages is null)
        {
            return [];
        }

        return pages.Select(page => page.Index).ToArray();
    }

    internal async Task<PageId?> GetPageIdAsync(DocumentInstanceId documentId, int pageIndex,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadingPage[]? pages = await GetPagesAsync(documentId, cancellationToken).ConfigureAwait(false);
        return pages?.FirstOrDefault(page => page.Index == pageIndex)?.PageId;
    }

    internal async Task<DocumentPageGeometry?> GetPageGeometryAsync(DocumentInstanceId documentId, int pageIndex,
        CancellationToken cancellationToken = default)
    {
        if (_media is null ||
            await GetPageIdAsync(documentId, pageIndex, cancellationToken).ConfigureAwait(false) is not { } pageId)
        {
            return null;
        }

        Result<DocumentPageGeometry> geometry = await _media.GetPageGeometryAsync(documentId, pageId, cancellationToken)
            .ConfigureAwait(false);
        return geometry.IsSuccess ? geometry.Value : null;
    }

    internal async Task<DocumentPageImage?> RenderPageAsync(DocumentInstanceId documentId, int pageIndex,
        CancellationToken cancellationToken)
    {
        if (_media is null ||
            await GetPageIdAsync(documentId, pageIndex, cancellationToken).ConfigureAwait(false) is not { } pageId)
        {
            return null;
        }

        Result<DocumentPageImage> rendered = await _media.RenderPageAsync(
            new DocumentPageImageRequest(documentId, pageId), cancellationToken).ConfigureAwait(false);
        return rendered.IsSuccess ? rendered.Value : null;
    }

    public async Task<BookReadingPage> LoadPageAsync(
        DocumentInstanceId documentInstanceId, int pageIndex, int pageCount,
        CancellationToken cancellationToken = default)
    {
        PageId? page = await GetPageIdAsync(documentInstanceId, pageIndex, cancellationToken).ConfigureAwait(false);
        if (page is not { } pageId ||
            await _readPage(documentInstanceId, pageId, cancellationToken).ConfigureAwait(false) is not { } content)
        {
            return Placeholder(pageIndex, pageCount);
        }

        (CompiledMarkdown compiled, IReadOnlyList<DocumentBox> pageBoxes) = content;
        MarkdownDocumentModel model = compiled.Document ?? _parseMarkdown(compiled.Markdown);
        string imageKey = $"page:{pageIndex}";
        ReadingScene source = model.Blocks.Count == 0
            ? PlaceholderScene(pageIndex)
            : ReadingSceneBuilder.Build(model, compiled.SourceMap, pageBoxes, imageKey, pageIndex, compiled.Markdown);
        Dictionary<DocumentBoxId, DocumentBoxId> predecessors = compiled.Continuations
            .ToDictionary(item => item.BoxId, item => item.FromBoxId);
        Dictionary<DocumentBoxId, DocumentBox> boxesById = pageBoxes.ToDictionary(box => box.BoxId);
        source = new ReadingScene(source.Blocks.Select(block =>
        {
            IReadOnlyList<DocumentBoxId> sourceIds = block.SourceBoxIds ??
                                                     (block.BoxId is { } sourceId ? [sourceId] : []);
            DocumentBoxId? predecessor = sourceIds
                .Select(id => predecessors.TryGetValue(id, out DocumentBoxId parent) ? parent : (DocumentBoxId?)null)
                .FirstOrDefault(parent => parent is not null);
            bool hasContinuation = sourceIds.Any(predecessors.ContainsKey) ||
                                   compiled.Continuations.Any(item => sourceIds.Contains(item.FromBoxId));
            return block with
            {
                ContinuesFromBoxId = predecessor,
                Segments = hasContinuation
                    ? BuildContinuationSegments(block, sourceIds, compiled.SourceMap, boxesById, pageIndex)
                    : null
            };
        }).ToArray());

        TranslatedPageMarkdown? translation =
            await _getPageTranslation(documentInstanceId, pageId, cancellationToken).ConfigureAwait(false);
        ReadingScene? translated = BuildTranslationScene(translation, pageBoxes, imageKey, pageIndex);

        return new BookReadingPage(pageIndex, pageCount, false, source, translated);
    }

    private IReadOnlyList<ReadingBlockSegment> BuildContinuationSegments(
        ReadingBlock block,
        IReadOnlyList<DocumentBoxId> sourceIds,
        IReadOnlyList<MarkdownSourceMapEntry> sourceMap,
        IReadOnlyDictionary<DocumentBoxId, DocumentBox> boxes,
        int pageIndex)
    {
        List<ReadingBlockSegment> segments = [];
        int start = 0;
        foreach (MarkdownSourceMapEntry map in sourceMap.Where(entry => sourceIds.Contains(entry.BoxId))
                     .OrderBy(entry => entry.Start))
        {
            if (!boxes.TryGetValue(map.BoxId, out DocumentBox? box) ||
                box.BoxType is not (DocumentBoxType.Text or DocumentBoxType.RefText) ||
                box.Payload is not TextBoxPayload payload || box.Payload.Annotations is { Count: > 0 })
            {
                return [];
            }

            IReadOnlyList<MarkdownBlock> fragmentBlocks = _parseMarkdown(payload.Markdown).Blocks;
            if (fragmentBlocks.Count != 1 || fragmentBlocks[0].Kind != "paragraph")
            {
                return [];
            }

            int length = Math.Min(fragmentBlocks[0].Text.Length, Math.Max(0, block.Text.Length - start));
            segments.Add(new ReadingBlockSegment(start, length, pageIndex, map.BoxId));
            start += length + 1;
        }

        return segments;
    }

    private static BookReadingPage Placeholder(int pageIndex, int pageCount)
    {
        return new BookReadingPage(pageIndex, pageCount, false, PlaceholderScene(pageIndex));
    }

    private static ReadingScene PlaceholderScene(int pageIndex)
    {
        return new ReadingScene(
        [
            new ReadingBlock(null, "paragraph", 0, UiText.Get("NoTextRecognizedOnThisPageYet"), PageIndex: pageIndex)
        ]);
    }

    private ReadingScene? BuildTranslationScene(
        TranslatedPageMarkdown? translation,
        IReadOnlyList<DocumentBox> boxes,
        string imageKey,
        int pageIndex)
    {
        if (translation is null || string.IsNullOrWhiteSpace(translation.Markdown))
        {
            return null;
        }

        HashSet<DocumentBoxId> stale = [.. translation.Status.StaleBoxIds];
        ReadingScene built = ReadingSceneBuilder.Build(
            _parseMarkdown(translation.Markdown), translation.SourceMap, boxes, imageKey, pageIndex,
            translation.Markdown);
        List<ReadingBlock> blocks = new(built.Blocks.Count);
        foreach (ReadingBlock block in built.Blocks)
        {
            blocks.Add(block.BoxId is { } boxId && stale.Contains(boxId)
                ? ReadingBlock.Untranslated(boxId, pageIndex)
                : block);
        }

        return blocks.Count == 0 ? null : new ReadingScene(blocks);
    }

    private static MarkdownDocumentModel ParsePlainMarkdown(string markdown)
    {
        string text = markdown.Trim();
        return new MarkdownDocumentModel(text.Length == 0
            ? []
            : [new MarkdownBlock("paragraph", text, 0, text.Length)]);
    }

    private static Task<TranslatedPageMarkdown?> NoTranslationAsync(DocumentInstanceId documentId, PageId pageId,
        CancellationToken cancellationToken)
    {
        return Task.FromResult<TranslatedPageMarkdown?>(null);
    }

    private async Task<ReadingPage[]?> GetPagesAsync(
        DocumentInstanceId documentInstanceId, CancellationToken cancellationToken)
    {
        if (_pages is { } cached && cached.DocumentId == documentInstanceId)
        {
            return cached.Pages;
        }

        ReadingPage[]? listed = await _listPages(documentInstanceId, cancellationToken).ConfigureAwait(false);
        if (listed is null)
        {
            return null;
        }

        ReadingPage[] pages = listed.OrderBy(page => page.Index).ToArray();
        _pages = new PageList(documentInstanceId, pages);
        return pages;
    }
}
