using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Infrastructure.Search;
using Patchouli.Core.Search;
using Patchouli.Mcp;

namespace Patchouli.Tests;

public sealed class SearchUnitFtsBoxTreeTests
{
    [Fact]
    public async Task Pim_protects_the_library_and_indexes_body_and_readings_separately()
    {
        await using Context context = await Context.CreateAsync();
        await using SqliteConnection connection = context.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync("update library_metadata set min_host_version = '0.4.2';");
        DocumentInstanceId document = context.Document.DocumentInstanceId;
        PageId page = context.Page.PageId;
        DocumentBoxId id = DocumentBoxId.New();
        DocumentTreeRevision original = (await context.Trees.BeginWorkingRevisionAsync(document, page,
            [
                new DocumentBoxSeed(id, null, 0, DocumentBoxType.Text, null,
                    new NormalizedBBox(.1, .1, .8, .1), new TextBoxPayload("漢文"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        (await context.Trees.CommitWorkingRevisionAsync(original.TreeRevisionId)).IsSuccess.Should().BeTrue();
        const string minimum = "select min_host_version from library_metadata;";
        (await connection.ExecuteScalarAsync<string>(minimum)).Should().Be("0.4.2");
        PimTextPayload payload = new([
            new PimParagraph([
                new PimRuby([new PimText("漢")], "かん"), new PimKunten("レ"), new PimText("文")
            ])
        ]);
        PageEditSession draft = (await context.Trees.BeginPageEditAsync(document, page)).Value;
        (await ((IDocumentTreeEditor)context.Trees).UpdateLeafAsync(draft.SessionId,
                new UpdateLeafCommand(id, DocumentBoxType.Text, payload)))
            .IsSuccess.Should().BeTrue();
        (await connection.ExecuteScalarAsync<string>(minimum)).Should().Be("0.5.0");
        (await context.Trees.CommitPageEditAsync(draft.SessionId)).IsSuccess.Should().BeTrue();
        (await context.Trees.ListBoxesAsync(original.TreeRevisionId)).Value.Single().Payload.Should()
            .Be(new TextBoxPayload("漢文"));
        (await context.Units.RebuildForDocumentInstanceAsync(document)).IsSuccess.Should().BeTrue();
        (await context.Index.RebuildFtsForDocumentInstanceAsync(document)).IsSuccess.Should().BeTrue();
        (await context.Search.SearchLibraryAsync(new SearchRequest("漢文"))).Value.Results.Single()
            .MatchedUnits.Single().Text.Should().Be("漢文");
        (await context.Search.SearchLibraryAsync(new SearchRequest("かん"))).Value.Results.Should().BeEmpty();
        (await context.Search.SearchLibraryAsync(new SearchRequest("reading:かん"))).Value.Results.Single()
            .MatchedUnits.Single().BoxId.Should().Be(id);
        (await context.Search.SearchLibraryAsync(new SearchRequest("reading:漢文"))).Value.Results.Should().BeEmpty();
        (await connection.ExecuteScalarAsync<string>(
                "select reading_text from search_units where reading_text is not null;"))
            .Should().Be("かん レ");
        await connection.ExecuteAsync("delete from fts_cache_state;");
        (await context.Search.SearchLibraryAsync(new SearchRequest("漢文"))).Value.Results.Should().ContainSingle();
        (await context.Search.SearchLibraryAsync(new SearchRequest("reading:かん"))).Value.Results.Should()
            .ContainSingle();
        (await context.Index.RebuildFtsForLibraryAsync()).IsSuccess.Should().BeTrue();
        (await context.Search.SearchLibraryAsync(new SearchRequest("reading:かん", document))).Value.Results.Single()
            .MatchedUnits.Single().Text.Should().Be("かん レ");
    }

    [Fact]
    public async Task Reading_only_boxes_survive_document_and_library_rebuilds_without_polluting_body_search()
    {
        await using Context context = await Context.CreateAsync();
        DocumentInstanceId document = context.Document.DocumentInstanceId;
        PimTextPayload payload = new([new PimParagraph([new PimKunten("レ")])]);
        DocumentTreeRevision revision = (await context.Trees.BeginWorkingRevisionAsync(document, context.Page.PageId,
        [
            new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null,
                new NormalizedBBox(.1, .1, .8, .1), payload)
        ], DocumentTreeRevisionSource.Import)).Value;
        (await context.Trees.CommitWorkingRevisionAsync(revision.TreeRevisionId)).IsSuccess.Should().BeTrue();
        (await context.Units.RebuildForDocumentInstanceAsync(document)).IsSuccess.Should().BeTrue();
        (await context.Index.RebuildFtsForDocumentInstanceAsync(document)).IsSuccess.Should().BeTrue();
        (await context.Search.SearchLibraryAsync(new SearchRequest("reading:レ"))).Value.Results.Should()
            .ContainSingle();
        (await context.Index.RebuildFtsForLibraryAsync()).IsSuccess.Should().BeTrue();
        (await context.Search.SearchLibraryAsync(new SearchRequest("reading:レ"))).Value.Results.Single()
            .MatchedUnits.Single().Text.Should().Be("レ");
        (await context.Search.SearchLibraryAsync(new SearchRequest("レ"))).Value.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task Split_merge_and_local_ocr_preserve_read_only_pim_fragments()
    {
        await using Context context = await Context.CreateAsync();
        DocumentInstanceId document = context.Document.DocumentInstanceId;
        PageId page = context.Page.PageId;
        DocumentBoxId id = DocumentBoxId.New();
        PimTextPayload rich = new([
            new PimParagraph([new PimText("a"), new PimOpaqueInline("custom", 1, "protected")])
        ]);
        PimTextPayload plain = new([new PimParagraph([new PimText("b")])]);
        NormalizedBBox top = new(.1, .1, .8, .1);
        NormalizedBBox bottom = new(.1, .2, .8, .1);
        DocumentTreeRevision revision = (await context.Trees.BeginWorkingRevisionAsync(document, page,
            [new DocumentBoxSeed(id, null, 0, DocumentBoxType.Text, null, top, rich)],
            DocumentTreeRevisionSource.Import)).Value;
        (await context.Trees.CommitWorkingRevisionAsync(revision.TreeRevisionId)).IsSuccess.Should().BeTrue();
        PageEditSessionId session = (await context.Trees.BeginPageEditAsync(document, page)).Value.SessionId;
        IDocumentTreeEditor editor = (IDocumentTreeEditor)context.Trees;
        (await editor.AcceptLocalOcrCandidateAsync(session, id,
                new LocalOcrCandidate(DocumentBoxType.Text, new TextBoxPayload("legacy"), null))).IsFailure.Should()
            .BeTrue();
        (await editor.AcceptLocalOcrCandidateAsync(session, id,
            new LocalOcrCandidate(DocumentBoxType.Text, plain, null))).IsFailure.Should().BeTrue();
        (await editor.SplitLeafAsync(session, new SplitLeafCommand(id, top, plain, bottom, plain))).IsFailure.Should()
            .BeTrue();
        (await editor.SplitLeafAsync(session, new SplitLeafCommand(id, top, rich, bottom, rich))).IsFailure.Should()
            .BeTrue();
        IReadOnlyList<DocumentBox> split =
            (await editor.SplitLeafAsync(session, new SplitLeafCommand(id, top, rich, bottom, plain))).Value;
        DocumentBoxId[] ids = split.Select(box => box.BoxId).ToArray();
        (await editor.MergeLeavesAsync(session, new MergeLeavesCommand(ids, plain))).IsFailure.Should().BeTrue();
        (await editor.MergeLeavesAsync(session, new MergeLeavesCommand(ids, rich))).IsSuccess.Should().BeTrue();
        (await context.Trees.CommitPageEditAsync(session)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Whole_book_search_can_return_every_matching_box_on_a_page()
    {
        await using Context context = await Context.CreateAsync();
        string[] texts = Enumerable.Range(0, 12).Select(index => $"bookmatch paragraph {index}").ToArray();
        DocumentTreeRevision revision = (await context.Trees.BeginWorkingRevisionAsync(
            context.Document.DocumentInstanceId,
            context.Page.PageId,
            texts.Select((text, ordinal) => new DocumentBoxSeed(null, null, ordinal, DocumentBoxType.Text, null,
                new NormalizedBBox(.1, .05 + ordinal * .05, .8, .04), new TextBoxPayload(text))).ToArray(),
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(revision.TreeRevisionId);
        await context.Units.RebuildForDocumentInstanceAsync(context.Document.DocumentInstanceId);
        await context.Index.RebuildFtsForDocumentInstanceAsync(context.Document.DocumentInstanceId);

        SearchResultPage preview = (await context.Search.SearchLibraryAsync(
            new SearchRequest("bookmatch", context.Document.DocumentInstanceId))).Value;
        SearchResultPage complete = (await context.Search.SearchLibraryAsync(
            new SearchRequest("bookmatch", context.Document.DocumentInstanceId, IncludeAllMatchedUnits: true))).Value;

        preview.Results.Single().MatchedUnits.Should().HaveCount(5);
        preview.Results.Single().MatchedUnitsHasMore.Should().BeTrue();
        complete.Results.Single().MatchedUnits.Select(unit => unit.Text).Should().Equal(texts);
        complete.Results.Single().MatchedUnitsHasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Fts_indexes_current_non_suppressed_box_leaves_in_sibling_order()
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision working = (await context.Trees.BeginWorkingRevisionAsync(
            context.Document.DocumentInstanceId,
            context.Page.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("firstunique indexed phrase")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Header, null, new NormalizedBBox(.1, .02, .8, .05),
                    new TextBoxPayload("hiddenunique running head"),
                    Suppressed: true),
                new DocumentBoxSeed(null, null, 2, DocumentBoxType.Text, null, new NormalizedBBox(.1, .3, .8, .1),
                    new TextBoxPayload("secondunique indexed phrase"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(working.TreeRevisionId);
        await context.Units.RebuildForDocumentInstanceAsync(context.Document.DocumentInstanceId);
        await context.Index.RebuildFtsForDocumentInstanceAsync(context.Document.DocumentInstanceId);

        SearchResultPage first = (await context.Search.SearchLibraryAsync(new SearchRequest("firstunique"))).Value;
        SearchResultPage hidden = (await context.Search.SearchLibraryAsync(new SearchRequest("hiddenunique"))).Value;
        SearchResultPage second = (await context.Search.SearchLibraryAsync(new SearchRequest("secondunique"))).Value;
        SearchUnitId secondUnit = second.Results.Single().MatchedUnits.Single().UnitId;
        IReadOnlyList<SearchMatchedUnit> nearby =
            (await context.Search.GetSearchResultContextAsync(secondUnit, 2, 0)).Value;

        first.Results.Single().MatchedUnits.Single().Text.Should().Be("firstunique indexed phrase");
        hidden.Results.Should().BeEmpty();
        nearby.Select(unit => unit.Text).Should().Equal("firstunique indexed phrase", "secondunique indexed phrase");
        nearby.Last().IsMatch.Should().BeTrue();
    }

    [Fact]
    public async Task Item_filters_narrow_full_text_search_to_matching_items()
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision first = (await context.Trees.BeginWorkingRevisionAsync(
            context.Document.DocumentInstanceId,
            context.Page.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("sharedtoken alpha phrase"), null)
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(first.TreeRevisionId);
        DocumentTreeRevision second = (await context.Trees.BeginWorkingRevisionAsync(
            context.SecondDocument.DocumentInstanceId,
            context.SecondPage.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("sharedtoken beta phrase"), null)
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(second.TreeRevisionId);
        await context.Units.RebuildForDocumentInstanceAsync(context.Document.DocumentInstanceId);
        await context.Units.RebuildForDocumentInstanceAsync(context.SecondDocument.DocumentInstanceId);
        await context.Index.RebuildFtsForLibraryAsync();

        SearchResultPage unfiltered = (await context.Search.SearchLibraryAsync(new SearchRequest("sharedtoken"))).Value;
        unfiltered.Results.Should().HaveCount(2);

        SearchResultPage scoped = (await context.Search.SearchLibraryAsync(
            new SearchRequest("sharedtoken", context.SecondDocument.DocumentInstanceId))).Value;
        scoped.Results.Should().ContainSingle().Which.DocumentInstanceId
            .Should().Be(context.SecondDocument.DocumentInstanceId);

        await using (SqliteConnection connection = context.ConnectionFactory.CreateReadConnection())
        {
            await connection.OpenAsync();
            string[] plan = (await connection.QueryAsync<PlanRow>(
                    """
                    explain query plan
                    select su.unit_id
                    from search_units_fts
                    join fts_row_map fm on fm.fts_row_id = search_units_fts.rowid
                    join search_units su on su.unit_id = fm.unit_id
                    where search_units_fts match @Match
                      and fm.document_instance_id = @DocumentInstanceId
                      and su.document_instance_id = @DocumentInstanceId
                      and su.status = @Status;
                    """,
                    new
                    {
                        Match = "\"sharedtoken\"",
                        DocumentInstanceId = context.SecondDocument.DocumentInstanceId.ToString(),
                        Status = SearchUnitStatus.Current
                    }))
                .Select(row => row.Detail)
                .ToArray();
            plan.Should().Contain(detail => detail.Contains("VIRTUAL TABLE INDEX", StringComparison.Ordinal));
            plan.Should().NotContain(detail => detail.Contains("=M", StringComparison.Ordinal));
        }

        SearchResultPage byTitle = (await context.Search.SearchLibraryAsync(new SearchRequest("sharedtoken")
        {
            ItemFilters = [new BibliographicSearchFilter(BibliographicSearchFilterKeys.Title, "second")]
        })).Value;
        byTitle.Results.Should().ContainSingle().Which.ItemTitle.Should().Be("Second work");

        SearchResultPage byType = (await context.Search.SearchLibraryAsync(new SearchRequest("sharedtoken")
        {
            ItemFilters = [new BibliographicSearchFilter(BibliographicSearchFilterKeys.ItemType, "document")]
        })).Value;
        byType.Results.Should().HaveCount(2);

        SearchResultPage noMatch = (await context.Search.SearchLibraryAsync(new SearchRequest("sharedtoken")
        {
            ItemFilters = [new BibliographicSearchFilter(BibliographicSearchFilterKeys.Title, "absent")]
        })).Value;
        noMatch.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task Ui_and_mcp_full_text_search_return_only_complete_ordered_query_matches()
    {
        await using Context context = await Context.CreateAsync();
        string supplementaryCjk = "\U00020000";
        string[] texts =
        [
            "机器保养手册",
            "器材目录",
            "学术笔记",
            "习题集",
            "机器视觉",
            "学习方法",
            "机器学习综述",
            "an English archive only",
            "中文 archive",
            "a C language primer",
            "a C++ handbook",
            "separator --- marker",
            $"rare {supplementaryCjk} glyph"
        ];
        DocumentTreeRevision revision = (await context.Trees.BeginWorkingRevisionAsync(
            context.Document.DocumentInstanceId,
            context.Page.PageId,
            texts.Select((text, ordinal) => new DocumentBoxSeed(null, null, ordinal, DocumentBoxType.Text, null,
                new NormalizedBBox(.1, .05 + ordinal * .05, .8, .04), new TextBoxPayload(text))).ToArray(),
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(revision.TreeRevisionId);
        await context.Units.RebuildForDocumentInstanceAsync(context.Document.DocumentInstanceId);
        await context.Index.RebuildFtsForDocumentInstanceAsync(context.Document.DocumentInstanceId);

        SearchResultPage cjk = (await context.Search.SearchLibraryAsync(new SearchRequest("机器学习"))).Value;
        SearchResultPage mixed = (await context.Search.SearchLibraryAsync(new SearchRequest("中文 archive"))).Value;
        SearchResultPage punctuation = (await context.Search.SearchLibraryAsync(new SearchRequest("C++"))).Value;
        SearchResultPage punctuationOnly = (await context.Search.SearchLibraryAsync(new SearchRequest("---"))).Value;
        SearchResultPage supplementary =
            (await context.Search.SearchLibraryAsync(new SearchRequest(supplementaryCjk))).Value;
        McpReadApi mcp = new(context.ConnectionFactory, context.Search);
        McpSearchLibraryResponse mcpResult =
            (await mcp.SearchLibraryAsync(new McpSearchLibraryRequest("机器学习"))).Value;

        cjk.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().Equal("机器学习综述");
        mixed.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().Equal("中文 archive");
        punctuation.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().Equal("a C++ handbook");
        punctuationOnly.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().Equal("separator --- marker");
        supplementary.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().Equal($"rare {supplementaryCjk} glyph");
        mcpResult.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().Equal("机器学习综述");
    }

    [Fact]
    public async Task Punctuation_fallback_keeps_exact_substring_matches_inside_document_scope()
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision first = (await context.Trees.BeginWorkingRevisionAsync(
            context.Document.DocumentInstanceId,
            context.Page.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("first --- marker")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(.1, .2, .8, .1),
                    new TextBoxPayload("first -- near miss"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(first.TreeRevisionId);
        DocumentTreeRevision second = (await context.Trees.BeginWorkingRevisionAsync(
            context.SecondDocument.DocumentInstanceId,
            context.SecondPage.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("second --- marker"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(second.TreeRevisionId);
        await context.Units.RebuildForDocumentInstanceAsync(context.Document.DocumentInstanceId);
        await context.Units.RebuildForDocumentInstanceAsync(context.SecondDocument.DocumentInstanceId);
        await context.Index.RebuildFtsForLibraryAsync();

        SearchResultPage all = (await context.Search.SearchLibraryAsync(new SearchRequest("---"))).Value;
        SearchResultPage scoped = (await context.Search.SearchLibraryAsync(
            new SearchRequest("---", context.Document.DocumentInstanceId))).Value;

        all.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().BeEquivalentTo("first --- marker", "second --- marker");
        scoped.Results.SelectMany(page => page.MatchedUnits).Select(unit => unit.Text)
            .Should().Equal("first --- marker");
    }

    [Fact]
    public async Task Search_context_returns_only_requested_neighbors_from_a_large_page()
    {
        await using Context context = await Context.CreateAsync();
        const int targetOrdinal = 256;
        const int unitCount = 513;
        DocumentTreeRevision revision = (await context.Trees.BeginWorkingRevisionAsync(
            context.Document.DocumentInstanceId,
            context.Page.PageId,
            Enumerable.Range(0, unitCount).Select(ordinal => new DocumentBoxSeed(
                null, null, ordinal, DocumentBoxType.Text, null,
                new NormalizedBBox(.1, .01 + ordinal * .0009, .8, .0008),
                new TextBoxPayload(ordinal == targetOrdinal
                    ? "left targetcontextmarker right"
                    : $"page neighbor {ordinal:D3}"))).ToArray(),
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(revision.TreeRevisionId);
        await context.Units.RebuildForDocumentInstanceAsync(context.Document.DocumentInstanceId);
        await context.Index.RebuildFtsForDocumentInstanceAsync(context.Document.DocumentInstanceId);

        SearchResultPage target = (await context.Search.SearchLibraryAsync(
            new SearchRequest("targetcontextmarker"))).Value;
        SearchUnitId targetId = target.Results.Single().MatchedUnits.Single().UnitId;
        IReadOnlyList<SearchMatchedUnit> contextUnits =
            (await context.Search.GetSearchResultContextAsync(targetId, 2, 3)).Value;

        contextUnits.Select(unit => unit.Text).Should().Equal(
            "page neighbor 254", "page neighbor 255", "left targetcontextmarker right",
            "page neighbor 257", "page neighbor 258", "page neighbor 259");
        contextUnits.Select(unit => unit.IsMatch).Should().Equal(false, false, true, false, false, false);

        await using SqliteConnection connection = context.ConnectionFactory.CreateReadConnection();
        await connection.OpenAsync();
        string[] plan = (await connection.QueryAsync<PlanRow>(
                """
                explain query plan
                select unit_id as UnitId
                from search_units
                where page_id = @PageId
                  and tree_revision_id = @RevisionId
                  and status = @Status
                  and (ordinal, unit_id) < (@Ordinal, @UnitId)
                order by ordinal desc, unit_id desc
                limit @Limit;
                """,
                new
                {
                    PageId = context.Page.PageId.ToString(),
                    RevisionId = revision.TreeRevisionId.ToString(),
                    Status = SearchUnitStatus.Current,
                    Ordinal = targetOrdinal,
                    UnitId = targetId.ToString(),
                    Limit = 2
                }))
            .Select(row => row.Detail)
            .ToArray();
        plan.Should().Contain(detail =>
            detail.Contains("idx_search_units_page_revision_status_order", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Library_rebuild_reports_every_phase_and_unit_counts()
    {
        await using Context context = await Context.CreateAsync();
        DocumentTreeRevision revision = (await context.Trees.BeginWorkingRevisionAsync(
            context.Document.DocumentInstanceId,
            context.Page.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("progress first")),
                new DocumentBoxSeed(null, null, 1, DocumentBoxType.Text, null, new NormalizedBBox(.1, .3, .8, .1),
                    new TextBoxPayload("progress second"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await context.Trees.CommitWorkingRevisionAsync(revision.TreeRevisionId);
        await context.Units.RebuildForDocumentInstanceAsync(context.Document.DocumentInstanceId);
        List<SearchIndexRebuildProgress> updates = [];

        (await context.Index.RebuildFtsForLibraryAsync(progress: updates.Add)).IsSuccess.Should().BeTrue();

        updates.Select(update => update.Phase).Should().Equal(
            SearchIndexRebuildPhase.Preparing,
            SearchIndexRebuildPhase.ClearingCache,
            SearchIndexRebuildPhase.CountingUnits,
            SearchIndexRebuildPhase.WritingEntries,
            SearchIndexRebuildPhase.WritingEntries,
            SearchIndexRebuildPhase.Committing,
            SearchIndexRebuildPhase.UpdatingStatus,
            SearchIndexRebuildPhase.Completed);
        updates.Where(update => update.Phase == SearchIndexRebuildPhase.WritingEntries)
            .Select(update => update.ProcessedUnits).Should().Equal(0, 2);
        updates.Where(update => update.Phase == SearchIndexRebuildPhase.WritingEntries)
            .Select(update => update.TotalUnits).Should().Equal(2, 2);
    }

    private sealed class Context : IAsyncDisposable
    {
        private readonly TemporarySqliteDatabase _database;

        private Context(
            TemporarySqliteDatabase database,
            DocumentInstance document,
            Page page,
            DocumentInstance secondDocument,
            Page secondPage,
            IDocumentTreeService trees,
            ISearchUnitBuilder units,
            ISearchIndexRebuilder index,
            ISearchService search)
        {
            _database = database;
            Document = document;
            Page = page;
            SecondDocument = secondDocument;
            SecondPage = secondPage;
            Trees = trees;
            Units = units;
            Index = index;
            Search = search;
        }

        public DocumentInstance Document { get; }
        public Page Page { get; }
        public DocumentInstance SecondDocument { get; }
        public Page SecondPage { get; }
        public IDocumentTreeService Trees { get; }
        public ISearchUnitBuilder Units { get; }
        public ISearchIndexRebuilder Index { get; }
        public ISearchService Search { get; }
        public SqliteConnectionFactory ConnectionFactory => _database.ConnectionFactory;

        public static async Task<Context> CreateAsync()
        {
            TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
            FixedClock clock = new(DateTimeOffset.Parse("2026-07-13T00:00:00Z"));
            await new MigrationRunner(database.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
            LibraryIdentityService libraries = new(database.ConnectionFactory, clock);
            await libraries.CreateLibraryAsync("Search units");
            ItemService items = new(database.ConnectionFactory, libraries, clock);
            ItemMetadata item = (await items.CreateItemAsync("document", "Search units")).Value;
            ItemMetadata secondItem = (await items.CreateItemAsync("document", "Second work")).Value;
            DocumentInstance document = (await new DocumentInstanceService(database.ConnectionFactory, clock)
                .AttachDocumentInstanceAsync(item.ItemId, null, DocumentInstanceType.PrimaryScan)).Value;
            DocumentInstance secondDocument = (await new DocumentInstanceService(database.ConnectionFactory, clock)
                .AttachDocumentInstanceAsync(secondItem.ItemId, null, DocumentInstanceType.PrimaryScan)).Value;
            Infrastructure.Layout.PageService pages = new(database.ConnectionFactory, clock);
            Page page = (await pages.CreatePageAsync(document.DocumentInstanceId, 0, "1", null, null, 0,
                CoordinateBasis.NormalizedPage, null, null, "test", null)).Value;
            Page secondPage = (await pages.CreatePageAsync(secondDocument.DocumentInstanceId, 0, "1", null, null, 0,
                CoordinateBasis.NormalizedPage, null, null, "test", null)).Value;
            IDocumentTreeService trees = BoxTreeTestData.CreateService(database.ConnectionFactory, clock);
            ISearchUnitBuilder units = new SearchUnitBuilder(database.ConnectionFactory, clock,
                new MarkdigMarkdownEngine());
            return new Context(
                database,
                document,
                page,
                secondDocument,
                secondPage,
                trees,
                units,
                new SearchIndexRebuilder(database.ConnectionFactory, clock),
                new SqliteSearchService(database.ConnectionFactory));
        }

        public ValueTask DisposeAsync()
        {
            return _database.DisposeAsync();
        }
    }

    public sealed class PlanRow
    {
        public string Detail { get; set; } = "";
    }
}
