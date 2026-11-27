using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Core.Time;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Files;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Migrations;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Tests;

/// <summary>
/// Issue #84 catalog slice: the bounded, path-free Library first-screen browse use case —
/// paging, pushed-down filters, the hard page cap, the snapshot watermark, and the local
/// session's worker boundary (admission, drain, explicit unavailability). Runs against a real
/// migrated SQLite library; no HostServices graph and no second query surface are involved.
/// </summary>
public sealed class LibraryCatalogUseCaseTests
{
    [Fact]
    public async Task Browse_pages_keyset_ordered_with_pushed_down_filters_and_watermark()
    {
        await using CatalogTestContext context = await CatalogTestContext.CreateAsync();
        // Created in ascending time order (one minute apart): Alpha is the oldest row.
        ItemMetadata oldest = await context.CreateItemAsync("Untagged Alpha");
        ItemMetadata red = await context.CreateItemAsync("Tagged Beta", """["red"]""");
        ItemMetadata redBlue = await context.CreateItemAsync("Tagged Gamma", """["red", "blue"]""");
        ItemMetadata inGroup = await context.CreateItemAsync("Collection Delta", """["blue"]""",
            [context.Group.CollectionId]);
        ItemMetadata untagged = await context.CreateItemAsync("Untagged Epsilon");
        ItemMetadata searchable = await context.CreateItemAsync("Searchable Zeta");
        ItemMetadata newest = await context.CreateItemAsync("Untagged Eta");

        // Keyset paging: three pages of three, newest first, no duplicates.
        List<string> seen = new();
        LibraryItemCursor? cursor = null;
        int pages = 0;
        while (true)
        {
            Result<LibraryCatalogPage> result = await context.Catalog.BrowseItemsAsync(
                new LibraryCatalogBrowseRequest(3, cursor));
            result.IsSuccess.Should().BeTrue(result.ErrorMessage);
            LibraryCatalogPage page = result.Value;
            pages++;
            seen.AddRange(page.Items.Select(static item => item.Title));
            if (!page.HasMore)
            {
                // The read model keeps the last row's cursor on the final page; HasMore is the
                // single paging stop signal, exactly like the legacy first-screen query.
                break;
            }

            page.NextCursor.Should().NotBeNull();
            cursor = page.NextCursor;
        }

        pages.Should().Be(3);
        seen.Should().Equal(
            newest.Title, searchable.Title, untagged.Title,
            inGroup.Title, redBlue.Title, red.Title,
            oldest.Title);

        // Required tags use AND semantics and push into the keyset query.
        Result<LibraryCatalogPage> redPage = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(10, RequiredTags: ["red"]));
        redPage.Value.Items.Select(static item => item.Title).Should().Equal(redBlue.Title, red.Title);

        Result<LibraryCatalogPage> redBluePage = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(10, RequiredTags: ["red", "blue"]));
        redBluePage.Value.Items.Select(static item => item.Title).Should().Equal(redBlue.Title);

        // The untagged-only flag and the exact collection filter keep the same read-model semantics.
        Result<LibraryCatalogPage> untaggedPage = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(10, UntaggedOnly: true));
        untaggedPage.Value.Items.Select(static item => item.Title)
            .Should().Equal(newest.Title, searchable.Title, untagged.Title, oldest.Title);

        Result<LibraryCatalogPage> groupPage = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(10, RequiredCollection: context.Group.CollectionId));
        groupPage.Value.Items.Select(static item => item.Title).Should().Equal(inGroup.Title);

        Result<LibraryCatalogPage> searchPage = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(10, Search: new BibliographicItemSearch("Searchable", [])));
        searchPage.Value.Items.Select(static item => item.Title).Should().Equal(searchable.Title);

        // The watermark is the Library's identity and the revision of the read snapshot: at
        // quiescence it matches the revision counter, and after a protocol-visible write the
        // next page reports a strictly greater revision together with the new row.
        long revisionBefore = (await context.Revisions.GetCurrentRevisionAsync()).Value;
        LibraryWatermark before = (await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(3))).Value.Watermark;
        before.LibraryId.Should().Be(context.LibraryId);
        before.LibraryRevision.Should().Be(revisionBefore);

        ItemMetadata added = await context.CreateItemAsync("Watermark Bump");
        Result<LibraryCatalogPage> after = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(3));
        after.Value.Watermark.LibraryId.Should().Be(context.LibraryId);
        after.Value.Watermark.LibraryRevision.Should().BeGreaterThan(before.LibraryRevision);
        after.Value.Items.First().Title.Should().Be(added.Title,
            "the page and its watermark move together: the new row is visible at the bumped revision");
        after.Value.Items.Should().NotContain(item => item.Title == oldest.Title,
            "the bumped page is still a bounded page, not a full refresh");
    }

    [Fact]
    public async Task Browse_enforces_the_hard_page_size_cap_and_a_positive_limit()
    {
        await using CatalogTestContext context = await CatalogTestContext.CreateAsync();
        await context.CreateItemAsync("Cap item");

        Result<LibraryCatalogPage> zero = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(0));
        zero.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        zero.ErrorMessage.Should().Contain("between 1 and");

        Result<LibraryCatalogPage> oversize = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(CatalogLimits.MaxPageSize + 1));
        oversize.IsFailure.Should().BeTrue("a page above the hard cap is an explicit failure, not a truncation");
        oversize.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        oversize.ErrorMessage.Should().Contain(CatalogLimits.MaxPageSize.ToString());

        Result<LibraryCatalogPage> atCap = await context.Catalog.BrowseItemsAsync(
            new LibraryCatalogBrowseRequest(CatalogLimits.MaxPageSize));
        atCap.IsSuccess.Should().BeTrue(atCap.ErrorMessage);
        atCap.Value.Items.Should().ContainSingle();
        atCap.Value.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task Stopped_catalog_session_fails_explicitly_and_drains_real_work()
    {
        BlockingQueryService query = new();
        LocalCatalogUseCases catalog = new(query);
        Task<Result<LibraryCatalogPage>> inFlight = catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1));
        await query.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The entered browse is admitted work: stopping admission cannot complete until it
        // settles, and every new request fails explicitly instead of answering empty.
        Task drain = catalog.StopAdmissionAndDrainAsync();
        drain.IsCompleted.Should().BeFalse("an admitted browse is real work and must drain before disposal");

        Result<LibraryCatalogPage> denied = await catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1));
        denied.ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        denied.ErrorMessage.Should().NotBeNullOrWhiteSpace();

        query.Release.TrySetResult();
        Result<LibraryCatalogPage> completed = await inFlight;
        completed.IsSuccess.Should().BeTrue(completed.ErrorMessage);
        // The local result is the in-process projection of the row the read model produced —
        // no serialization, no result copy, and the path members exist only on the read model.
        completed.Value.Items.Should().ContainSingle().Which.Title.Should().Be("Drain Probe");
        await drain.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Local_file_location_lookup_is_bounded_and_resolves_only_usable_local_files()
    {
        await using CatalogTestContext context = await CatalogTestContext.CreateAsync();
        ItemMetadata documented = await context.CreateItemAsync("Documented");
        ItemMetadata bare = await context.CreateItemAsync("No local file");
        Result<Core.Files.FileAsset> asset = await context.Files.RegisterFileAsync(context.SourceFile);
        asset.IsSuccess.Should().BeTrue(asset.ErrorMessage);
        (await context.Documents.AttachDocumentInstanceAsync(documented.ItemId, asset.Value.FileAssetId,
            DocumentInstanceType.PrimaryScan, makePrimary: true)).IsSuccess.Should().BeTrue();

        LocalFileLocationLookup lookup = new(context.Query);

        Result<IReadOnlyDictionary<ItemId, LocalFileLocation>> located =
            await lookup.LocateAsync([documented.ItemId, bare.ItemId]);
        located.IsSuccess.Should().BeTrue(located.ErrorMessage);
        located.Value.Should().ContainSingle().Which.Key.Should().Be(documented.ItemId);
        LocalFileLocation location = located.Value[documented.ItemId];
        location.FileName.Should().Be("catalog-source.pdf");
        location.SourcePath.Should().Be(context.SourceFile);

        (await lookup.LocateAsync([])).Value.Should().BeEmpty();

        ItemId[] oversize = Enumerable.Range(0, LocalFileLocationLimits.MaxItemIds + 1)
            .Select(static _ => ItemId.New())
            .ToArray();
        Result<IReadOnlyDictionary<ItemId, LocalFileLocation>> rejected = await lookup.LocateAsync(oversize);
        rejected.ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        rejected.ErrorMessage.Should().Contain(LocalFileLocationLimits.MaxItemIds.ToString());
    }

    private sealed class BlockingQueryService : ILibraryItemQueryService
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Result<LibraryItemWatermarkedPage>> ListRowsWithWatermarkAsync(
            int limit, LibraryItemCursor? after, IReadOnlyList<string>? requiredTags = null,
            CollectionId? requiredCollection = null, bool untaggedOnly = false,
            BibliographicItemSearch? search = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return Release.Task.ContinueWith(_ => Result<LibraryItemWatermarkedPage>.Success(
                    new LibraryItemWatermarkedPage(
                        new LibraryItemPage(
                        [
                            new LibraryItemRow(
                                ItemId.New(), "Drain Probe", "book", "", "2026", null, null, null,
                                "drain-probe.pdf", "fa-drain-probe", "C:/documents/drain-probe.pdf",
                                "2026-07-08T00:00:00.0000000Z", 0, 0, false,
                                PrimaryDocumentOcrIndexState.Resolve(true, null, null, false, false),
                                "not_indexed")
                        ], null, false),
                        new LibraryWatermark(LibraryId.New(), 7))),
                TaskScheduler.Default);
        }

        public Task<Result<IReadOnlyList<LibraryItemRow>>> ListRowsAsync(
            IReadOnlyList<string>? requiredTags = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<LibraryItemPage>> ListRowsAsync(
            int limit, LibraryItemCursor? after, IReadOnlyList<string>? requiredTags = null,
            CollectionId? requiredCollection = null, bool untaggedOnly = false,
            BibliographicItemSearch? search = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<IReadOnlyList<LibraryItemRow>>> GetRowsByIdsAsync(
            IReadOnlyCollection<ItemId> itemIds, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<IReadOnlyList<LibraryItemRow>>> ListTrashedRowsAsync(
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<int>> CountUntaggedItemsAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<LibraryItemPage>> ListTrashedRowsAsync(
            int limit, LibraryItemCursor? after, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<IReadOnlyList<ItemId>>> GetItemIdsByDocumentInstanceIdsAsync(
            IReadOnlyCollection<DocumentInstanceId> documentInstanceIds,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<DocumentNavigationRow?>> GetDocumentNavigationAsync(
            DocumentInstanceId documentInstanceId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<IReadOnlyList<LibraryItemRow>>> SearchRowsAsync(
            BibliographicItemSearch search, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<IReadOnlyList<LibraryItemRow>>> ResolveRowsByCitationKeysAsync(
            IReadOnlyCollection<string> citationKeys, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<BibliographicSearchFilterOptions>> GetSearchFilterOptionsAsync(
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class CatalogTestContext : IAsyncDisposable
    {
        private CatalogTestContext(
            TemporarySqliteDatabase database,
            string root,
            string sourceFile,
            LibraryId libraryId,
            LibraryRevisionService revisions,
            ItemService items,
            CollectionService collections,
            FileAssetService files,
            DocumentInstanceService documents,
            LibraryItemQueryService query,
            LocalCatalogUseCases catalog)
        {
            Database = database;
            Root = root;
            SourceFile = sourceFile;
            LibraryId = libraryId;
            Revisions = revisions;
            Items = items;
            Collections = collections;
            Files = files;
            Documents = documents;
            Query = query;
            Catalog = catalog;
        }

        public TemporarySqliteDatabase Database { get; }
        public string Root { get; }
        public string SourceFile { get; }
        public LibraryId LibraryId { get; }
        public LibraryRevisionService Revisions { get; }
        public ItemService Items { get; }
        public CollectionService Collections { get; }
        public FileAssetService Files { get; }
        public DocumentInstanceService Documents { get; }
        public LibraryItemQueryService Query { get; }
        public LocalCatalogUseCases Catalog { get; }
        public Collection Group { get; private set; } = null!;
        private FixedClock Clock { get; set; } = null!;

        public static async Task<CatalogTestContext> CreateAsync()
        {
            TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
            FixedClock clock = new(DateTimeOffset.Parse("2026-07-08T00:00:00Z"));
            await new MigrationRunner(database.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
            LibraryIdentityService library = new(database.ConnectionFactory, clock);
            Result<LibraryMetadata> created = await library.CreateLibraryAsync("Catalog Tests");
            created.IsSuccess.Should().BeTrue(created.ErrorMessage);
            LibraryRevisionService revisions = new(database.ConnectionFactory);
            ItemService items = new(database.ConnectionFactory, library, clock, revisions);
            CollectionService collections = new(database.ConnectionFactory, library, clock, revisions);
            FileAssetService files = new(database.ConnectionFactory, library, clock);
            DocumentInstanceService documents = new(database.ConnectionFactory, clock);
            LibraryItemQueryService query = new(database.ConnectionFactory);

            string root = Path.Combine(Path.GetTempPath(), $"patchouli-catalog-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            string sourceFile = Path.Combine(root, "catalog-source.pdf");
            await File.WriteAllTextAsync(sourceFile, "catalog source PDF content");

            Collection group = (await collections.CreateCollectionAsync("Group")).Value;
            LocalCatalogUseCases catalog = new(query);
            return new CatalogTestContext(database, root, sourceFile, created.Value.LibraryId, revisions, items,
                collections, files, documents, query, catalog)
            {
                Group = group,
                Clock = clock
            };
        }

        public async Task<ItemMetadata> CreateItemAsync(string title, string? tagsJson = null,
            IReadOnlyList<CollectionId>? collections = null)
        {
            Clock.UtcNow = Clock.UtcNow.AddMinutes(1);
            Result<ItemMetadata> created = await Items.CreateItemAsync(new CreateItemRequest(
                "book", title, TagsJson: tagsJson, Collections: collections));
            created.IsSuccess.Should().BeTrue(created.ErrorMessage);
            return created.Value;
        }

        public ValueTask DisposeAsync()
        {
            return Database.DisposeAsync();
        }
    }
}
