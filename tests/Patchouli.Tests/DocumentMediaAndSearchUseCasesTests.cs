using System.Reflection;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.UseCases;
using Patchouli.Ocr;
using Patchouli.UseCases;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Search;

namespace Patchouli.Tests;

public sealed class DocumentMediaAndSearchUseCasesTests
{
    [Fact]
    public async Task Unavailable_capabilities_fail_explicitly()
    {
        IDocumentMediaUseCases media = UnavailableDocumentMediaUseCases.Instance;
        ILibrarySearchUseCases search = UnavailableLibrarySearchUseCases.Instance;
        DocumentInstanceId document = DocumentInstanceId.New();
        PageId page = PageId.New();

        Assert.Equal(SessionErrorCodes.CapabilityUnavailable, (await media.GetPageCountAsync(document)).ErrorCode);
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable,
            (await media.GetPageGeometryAsync(document, page)).ErrorCode);
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable,
            (await media.RenderPageAsync(new DocumentPageImageRequest(document, page))).ErrorCode);
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable,
            (await search.SearchAsync(new LibraryFullTextSearchRequest("query"))).ErrorCode);
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable,
            (await search.GetContextAsync(new LibrarySearchContextRequest(SearchUnitId.New()))).ErrorCode);
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable,
            (await search.ResolveEvidenceAsync(new LibraryEvidenceRequest(document, 1))).ErrorCode);
    }

    [Fact]
    public async Task Invalid_requests_fail_before_accessing_the_library()
    {
        LocalDocumentMediaUseCases media = new(Stub<IPageService>.Create(), Stub<IPageRenderService>.Create());
        LocalLibrarySearchUseCases search = new(Stub<ISearchService>.Create(), Stub<IVersionedEvidenceReader>.Create());
        DocumentInstanceId document = DocumentInstanceId.New();
        PageId page = PageId.New();
        SearchUnitId unit = SearchUnitId.New();

        Assert.Equal(AppErrorCodes.ValidationFailed, (await media.GetPageCountAsync(default)).ErrorCode);
        Assert.Equal(AppErrorCodes.ValidationFailed, (await media.GetPageGeometryAsync(document, default)).ErrorCode);
        foreach (DocumentPageImageRequest request in new DocumentPageImageRequest[]
                 {
                     new(document, page, DocumentMediaValidation.MinDpi - 1),
                     new(document, page, DocumentMediaValidation.MaxDpi + 1),
                     new(document, page, Region: new NormalizedBBox(double.NaN, 0, .5, .5)),
                     new(document, page, Region: new NormalizedBBox(.75, 0, .5, .5))
                 })
        {
            Assert.Equal(AppErrorCodes.ValidationFailed, (await media.RenderPageAsync(request)).ErrorCode);
        }

        foreach (LibraryFullTextSearchRequest request in new LibraryFullTextSearchRequest[]
                 {
                     new(" "), new("query", PageSize: 0),
                     new("query", PageSize: LibrarySearchValidation.MaxPageSize + 1),
                     new("query", Cursor: new string('x', LibrarySearchValidation.MaxCursorLength + 1)),
                     new(new string('x', LibrarySearchValidation.MaxQueryLength + 1)),
                     new("query", ItemFilters: Enumerable.Repeat(new BibliographicSearchFilter("title", "query"),
                         LibrarySearchValidation.MaxFilterCount + 1).ToArray())
                 })
        {
            Assert.Equal(AppErrorCodes.ValidationFailed, (await search.SearchAsync(request)).ErrorCode);
        }

        Assert.Equal(AppErrorCodes.ValidationFailed,
            (await search.GetContextAsync(new LibrarySearchContextRequest(unit, -1))).ErrorCode);
        Assert.Equal(AppErrorCodes.ValidationFailed,
            (await search.GetContextAsync(new LibrarySearchContextRequest(unit,
                After: LibrarySearchValidation.MaxContextUnitsPerSide + 1))).ErrorCode);
        Assert.Equal(AppErrorCodes.ValidationFailed,
            (await search.ResolveEvidenceAsync(new LibraryEvidenceRequest(document, 0))).ErrorCode);
        Assert.Equal(AppErrorCodes.ValidationFailed,
            (await search.ResolveEvidenceAsync(new LibraryEvidenceRequest(document, 1,
                new DocumentTreeRevisionId(Guid.Empty))))
            .ErrorCode);
    }

    [Fact]
    public async Task Media_checks_page_ownership_and_reuses_the_preview_pixels()
    {
        Page page = MakePage();
        byte[] pixels = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        PdfPagePixelBufferLease[] leases =
        [
            new(pixels, 4, 2, 16, 0, CoordinateBasis.NormalizedPage, 4, 2, "preview"),
            new(pixels, 4, 2, 16, 0, CoordinateBasis.NormalizedPage, 4, 2, "preview")
        ];
        using CancellationTokenSource source = new();
        CancellationToken expectedToken = source.Token;
        try
        {
            int renderCalls = 0;
            IPageRenderService renders = Stub<IPageRenderService>.Create((method, args) =>
            {
                Assert.Equal(nameof(IPageRenderService.RenderPreviewAsync), method.Name);
                Assert.Equal(new PageRenderRequest(page.DocumentInstanceId, page.PageId, Dpi: 144,
                    Purpose: PageRenderPurpose.Preview), Assert.IsType<PageRenderRequest>(args[0]));
                Assert.Equal(expectedToken, Assert.IsType<CancellationToken>(args[1]));
                return Task.FromResult(
                    Result<PdfPagePixelBufferLease>.Success(leases[renderCalls++]));
            });
            LocalDocumentMediaUseCases media = new(PageService(page), renders);

            Assert.Equal(1, (await media.GetPageCountAsync(page.DocumentInstanceId)).Value);
            Assert.Equal(new DocumentPageGeometry(page.DocumentInstanceId, page.PageId, 0, 612, 792, 90, 270,
                    CoordinateBasis.CropBox, 612, 792),
                (await media.GetPageGeometryAsync(page.DocumentInstanceId, page.PageId)).Value);
            DocumentPageImageRequest request = new(page.DocumentInstanceId, page.PageId, 144);
            DocumentInstanceId otherDocument = DocumentInstanceId.New();
            Assert.Equal(AppErrorCodes.NotFound,
                (await media.GetPageGeometryAsync(otherDocument, page.PageId)).ErrorCode);
            Assert.Equal(AppErrorCodes.NotFound, (await media.RenderPageAsync(
                request with { DocumentId = otherDocument },
                expectedToken)).ErrorCode);
            Assert.Equal(0, renderCalls);

            DocumentPageImage whole = (await media.RenderPageAsync(request, expectedToken)).Value;
            Assert.Equal((4, 2, 16, 0, 0),
                (whole.WidthPixels, whole.HeightPixels, whole.Stride, whole.LeftPixels, whole.TopPixels));
            Assert.Equal((144, 0, 270, CoordinateBasis.NormalizedPage),
                (whole.Dpi, whole.RotationDegrees, whole.UserRotationDegrees, whole.CoordinateBasis));
            Assert.Equal(new ReadOnlyMemory<byte>(pixels), whole.BgraBytes);
            Assert.Throws<ObjectDisposedException>(() => { _ = leases[0].BgraBytes; });

            DocumentPageImage crop = (await media.RenderPageAsync(
                request with { Region = new NormalizedBBox(.25, .5, .5, .5) },
                expectedToken)).Value;
            Assert.Equal((2, 1, 8, 1, 1, 4, 2), (crop.WidthPixels, crop.HeightPixels, crop.Stride,
                crop.LeftPixels, crop.TopPixels, crop.PageWidthPixels, crop.PageHeightPixels));
            Assert.Equal(pixels[20..28], crop.BgraBytes.ToArray());
            Assert.Throws<ObjectDisposedException>(() => { _ = leases[1].BgraBytes; });
        }
        finally
        {
            foreach (PdfPagePixelBufferLease lease in leases)
            {
                lease.Dispose();
            }
        }
    }

    [Fact]
    public async Task Media_rejects_a_raster_over_the_byte_limit_and_releases_the_lease()
    {
        Page page = MakePage();
        const int stride = 4096 * 4;
        int height = DocumentMediaValidation.MaxImageBytes / stride + 1;
        PdfPagePixelBufferLease[] rasters =
        [
            new(new byte[stride * height], 4096, height, stride, 0,
                CoordinateBasis.NormalizedPage, 4096, height, "preview")
        ];
        try
        {
            LocalDocumentMediaUseCases media = new(PageService(page), Stub<IPageRenderService>.Create((_, _) =>
                Task.FromResult(Result<PdfPagePixelBufferLease>.Success(rasters[0]))));

            Result<DocumentPageImage> result =
                await media.RenderPageAsync(new DocumentPageImageRequest(page.DocumentInstanceId, page.PageId));

            Assert.Equal(DocumentMediaErrorCodes.ImageTooLarge, result.ErrorCode);
            Assert.Throws<ObjectDisposedException>(() => { _ = rasters[0].BgraBytes; });
        }
        finally
        {
            rasters[0].Dispose();
        }
    }

    [Fact]
    public async Task Search_maps_bounded_queries_and_versioned_evidence_to_the_existing_services()
    {
        Page page = MakePage();
        DocumentTreeRevisionId revision = DocumentTreeRevisionId.New();
        SearchMatchedUnit unit = new(SearchUnitId.New(), page.PageId, DocumentBoxId.New(), "term", "text", 0,
            revision, true);
        SearchProfileId profile = SearchProfileId.New();
        BibliographicSearchFilter[] filters = [new("title", "example")];
        SearchPageResult[] hits =
        [
            new(ItemId.New(), "example", page.DocumentInstanceId, page.PageId, null, 0,
                [unit], false, SearchIndexStatusValue.Partial)
        ];
        SearchMatchedUnit[] context = [unit];
        EvidencePageText evidence = new(page.DocumentInstanceId, page.PageId, 1, null, "example", revision,
            unit.BoxId, "term");
        using CancellationTokenSource source = new();
        CancellationToken expectedToken = source.Token;
        ISearchService search = Stub<ISearchService>.Create((method, args) =>
        {
            if (method.Name == nameof(ISearchService.SearchLibraryAsync))
            {
                Assert.Equal(new SearchRequest("term", page.DocumentInstanceId, LibrarySearchValidation.MaxPageSize,
                        "MjA=", ProfileId: profile, IncludeRewritePlan: false, ItemFilters: filters),
                    Assert.IsType<SearchRequest>(args[0]));
                Assert.Equal(expectedToken, Assert.IsType<CancellationToken>(args[1]));
                return Task.FromResult(Result<SearchResultPage>.Success(new SearchResultPage(hits, "MTIw=", 200,
                    SearchIndexStatusValue.Partial, @"D:\private\library.sqlite")));
            }

            Assert.Equal(nameof(ISearchService.GetSearchResultContextAsync), method.Name);
            Assert.Equal(new object?[] { unit.UnitId, 0, LibrarySearchValidation.MaxContextUnitsPerSide, expectedToken },
                args);
            return Task.FromResult(Result<IReadOnlyList<SearchMatchedUnit>>.Success(context));
        });
        IVersionedEvidenceReader reader = Stub<IVersionedEvidenceReader>.Create((method, args) =>
        {
            Assert.Equal(nameof(IVersionedEvidenceReader.GetBoxTextAsync), method.Name);
            Assert.Equal(new object?[] { page.DocumentInstanceId, 1, revision, unit.BoxId, expectedToken }, args);
            return Task.FromResult(Result<EvidencePageText>.Success(evidence));
        });
        LocalLibrarySearchUseCases useCases = new(search, reader);

        LibrarySearchPage result = (await useCases.SearchAsync(new LibraryFullTextSearchRequest(" term ",
            page.DocumentInstanceId,
            LibrarySearchValidation.MaxPageSize, "MjA=", filters, profile), source.Token)).Value;
        Assert.Same(hits, result.Results);
        Assert.Equal("MTIw=", result.NextCursor);
        Assert.Equal(200, result.EstimatedTotal);
        Assert.Equal(SearchIndexStatusValue.Partial, result.IndexStatus);
        Assert.Same(context, (await useCases.GetContextAsync(
            new LibrarySearchContextRequest(unit.UnitId, 0, LibrarySearchValidation.MaxContextUnitsPerSide),
            source.Token)).Value);
        Assert.Same(evidence, (await useCases.ResolveEvidenceAsync(
            new LibraryEvidenceRequest(page.DocumentInstanceId, 1, revision, unit.BoxId),
            source.Token)).Value);
    }

    [Fact]
    public async Task Search_rejects_excess_results_and_drops_provider_diagnostics()
    {
        SearchPageResult hit = new(ItemId.New(), "example", DocumentInstanceId.New(), PageId.New(), null, 0,
            [], false, SearchIndexStatusValue.Current);
        SearchMatchedUnit unit = new(SearchUnitId.New(), hit.PageId, DocumentBoxId.New(), "term", "text", 0,
            DocumentTreeRevisionId.New(), true);
        Result<SearchResultPage>[] provider =
        [
            Result<SearchResultPage>.Success(new SearchResultPage([hit, hit], null,
                null, SearchIndexStatusValue.Current, null))
        ];
        ISearchService service = Stub<ISearchService>.Create((method, _) =>
            method.Name == nameof(ISearchService.SearchLibraryAsync)
                ? Task.FromResult(provider[0])
                : Task.FromResult(Result<IReadOnlyList<SearchMatchedUnit>>.Success([unit, unit])));
        LocalLibrarySearchUseCases search = new(service, Stub<IVersionedEvidenceReader>.Create());

        Assert.Equal(AppErrorCodes.InvalidState,
            (await search.SearchAsync(new LibraryFullTextSearchRequest("term", PageSize: 1))).ErrorCode);
        Assert.Equal(AppErrorCodes.InvalidState,
            (await search.GetContextAsync(new LibrarySearchContextRequest(unit.UnitId, 0, 0))).ErrorCode);
        SearchPageResult overfull = hit with
        {
            MatchedUnits = Enumerable.Repeat(unit, LibrarySearchValidation.MaxMatchesPerPage + 1).ToArray()
        };
        provider[0] = Result<SearchResultPage>.Success(new SearchResultPage([overfull], null, null,
            SearchIndexStatusValue.Current, null));
        Assert.Equal(AppErrorCodes.InvalidState,
            (await search.SearchAsync(new LibraryFullTextSearchRequest("term"))).ErrorCode);

        provider[0] = Result<SearchResultPage>.Success(new SearchResultPage([], null, 0,
            SearchIndexStatusValue.Unavailable,
            @"Could not open D:\private\library.sqlite"));
        Result<LibrarySearchPage> unavailable = await search.SearchAsync(new LibraryFullTextSearchRequest("term"));
        Assert.Equal(LibrarySearchErrorCodes.IndexUnavailable, unavailable.ErrorCode);
        Assert.DoesNotContain("library.sqlite", unavailable.ErrorMessage!);

        provider[0] = Result<SearchResultPage>.Failure(AppErrorCodes.DatabaseError, @"D:\private\library.sqlite");
        Result<LibrarySearchPage> failure = await search.SearchAsync(new LibraryFullTextSearchRequest("term"));
        Assert.Equal(AppErrorCodes.DatabaseError, failure.ErrorCode);
        Assert.DoesNotContain("library.sqlite", failure.ErrorMessage!);
    }

    [Fact]
    public async Task Cancellation_prevents_admission_to_services_and_is_observed_during_preview()
    {
        Page page = MakePage();
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        LocalDocumentMediaUseCases media = new(Stub<IPageService>.Create(), Stub<IPageRenderService>.Create());
        LocalLibrarySearchUseCases search = new(Stub<ISearchService>.Create(), Stub<IVersionedEvidenceReader>.Create());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => media.GetPageCountAsync(page.DocumentInstanceId,
            cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            search.SearchAsync(new LibraryFullTextSearchRequest("term"), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.ResolveEvidenceAsync(
            new LibraryEvidenceRequest(page.DocumentInstanceId, 1), cancelled.Token));

        using CancellationTokenSource inFlight = new();
        Action cancelInFlight = inFlight.Cancel;
        PdfPagePixelBufferLease[] rasters =
        [
            new(new byte[4], 1, 1, 4, 0, CoordinateBasis.NormalizedPage, 1, 1, "preview")
        ];
        try
        {
            media = new LocalDocumentMediaUseCases(PageService(page), Stub<IPageRenderService>.Create((_, _) =>
            {
                cancelInFlight();
                return Task.FromResult(Result<PdfPagePixelBufferLease>.Success(rasters[0]));
            }));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => media.RenderPageAsync(
                new DocumentPageImageRequest(page.DocumentInstanceId, page.PageId), inFlight.Token));
            Assert.Throws<ObjectDisposedException>(() => { _ = rasters[0].BgraBytes; });
        }
        finally
        {
            rasters[0].Dispose();
        }
        await media.StopAsync();
        Assert.Equal(SessionErrorCodes.Unavailable, (await media.GetPageCountAsync(page.DocumentInstanceId)).ErrorCode);
    }

    private static Page MakePage()
    {
        return new Page(PageId.New(), DocumentInstanceId.New(), 0, "1", 612, 792, 90, 270, CoordinateBasis.CropBox,
            612, 792, "import", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
    }

    private static IPageService PageService(Page page)
    {
        return Stub<IPageService>.Create((method, args) =>
        {
            if (method.Name == nameof(IPageService.ListPagesAsync))
            {
                Assert.Equal(page.DocumentInstanceId, Assert.IsType<DocumentInstanceId>(args[0]));
                return Task.FromResult(Result<IReadOnlyList<Page>>.Success([page]));
            }

            Assert.Equal(nameof(IPageService.GetPageAsync), method.Name);
            Assert.Equal(page.PageId, Assert.IsType<PageId>(args[0]));
            return Task.FromResult(Result<Page>.Success(page));
        });
    }

    private class Stub<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[], object>? _handler;

        public static T Create(Func<MethodInfo, object?[], object>? handler = null)
        {
            T proxy = Create<T, Stub<T>>();
            ((Stub<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return _handler?.Invoke(targetMethod!, args ?? []) ??
                   throw new InvalidOperationException($"Unexpected service call: {targetMethod?.Name}.");
        }
    }
}
