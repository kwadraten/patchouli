using System.Text.Json;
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
using Patchouli.Core.Time;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Files;
using Patchouli.Infrastructure.Hashing;
using Patchouli.Infrastructure.Layout;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Infrastructure.Rendering;
using Patchouli.Infrastructure.Search;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.Mcp;
using Patchouli.Ocr;

namespace Patchouli.Tests;

public sealed class PdfPageRenderingTests
{
    [Fact]
    public async Task RenderPage_uses_file_resolution()
    {
        await using Context c = await Context.CreateAsync();
        (await c.RenderAsync()).Value.Status.Should().Be(PageRenderStatus.Rendered);
    }

    [Fact]
    public async Task RenderPage_materializes_source_before_opening_it()
    {
        await using Context c = await Context.CreateAsync();

        Result<PageRenderResult> result = await c.RenderAsync();

        result.Value.Status.Should().Be(PageRenderStatus.Rendered);
        c.Materializer.Paths.Should().Contain(c.PdfPath);
        c.Renderer.CallCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rendering_accepts_a_verified_renamed_location(bool preview)
    {
        await using Context c = await Context.CreateAsync();
        string renamed = Path.Combine(c.RootDirectory, "renamed.pdf");
        File.Move(c.PdfPath, renamed);
        await using (SqliteConnection connection = c.Database.ConnectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                """
                insert into known_file_locations (location_id, file_asset_id, path, last_seen_at, status)
                values (@LocationId, @AssetId, @Path, @Now, 'available');
                """, new
                {
                    LocationId = Guid.NewGuid().ToString(), AssetId = c.AssetId.ToString(),
                    Path = renamed, Now = DateTimeOffset.UtcNow.ToString("O")
                });
        }

        if (preview)
        {
            Result<PdfPagePixelBufferLease> result = await c.RenderService.RenderPreviewAsync(
                new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                    Purpose: PageRenderPurpose.Preview));
            result.IsSuccess.Should().BeTrue(result.ErrorMessage);
            using PdfPagePixelBufferLease lease = result.Value;
            lease.BgraBytes.Length.Should().Be(16);
        }
        else
        {
            (await c.RenderAsync()).Value.Status.Should().Be(PageRenderStatus.Rendered);
        }

        c.Materializer.Paths.Should().Contain(renamed);
    }

    [Fact]
    public async Task RenderPage_missing_source_returns_source_missing()
    {
        await using Context c = await Context.CreateAsync();
        File.Delete(c.PdfPath);
        (await c.RenderAsync()).Value.Status.Should().Be(PageRenderStatus.SourceMissing);
    }

    [Fact]
    public async Task RenderPage_changed_source_returns_source_changed_warning()
    {
        await using Context c = await Context.CreateAsync();
        await File.AppendAllTextAsync(c.PdfPath, "changed");
        Result<PageRenderResult> r = await c.RenderAsync();
        r.Value.Status.Should().Be(PageRenderStatus.SourceChanged);
        r.Value.Warning.Should().Contain("bbox_basis_stale");
    }

    [Fact]
    public async Task RenderPage_conflict_does_not_render()
    {
        await using Context c = await Context.CreateAsync();
        await c.SetAssetStatusAsync(FileAssetStatus.Conflict);
        (await c.RenderAsync()).Value.Status.Should().Be(PageRenderStatus.Conflict);
        c.Renderer.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task RenderPage_non_pdf_returns_unsupported_file()
    {
        await using Context c = await Context.CreateAsync(".txt");
        (await c.RenderAsync()).Value.Status.Should().Be(PageRenderStatus.UnsupportedFile);
    }

    [Fact]
    public async Task RenderPage_available_pdf_creates_cache_png_with_fake_renderer()
    {
        await using Context c = await Context.CreateAsync();
        Result<PageRenderResult> r = await c.RenderAsync();
        File.Exists(r.Value.CacheImagePath!).Should().BeTrue();
        Path.GetExtension(r.Value.CacheImagePath!).Should().Be(".png");
    }

    [Fact]
    public async Task RenderPage_second_call_uses_cache()
    {
        await using Context c = await Context.CreateAsync();
        await c.RenderAsync();
        Result<PageRenderResult> r = await c.RenderAsync();
        r.Value.Status.Should().Be(PageRenderStatus.FromCache);
        c.Renderer.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task RenderPreview_returns_disposable_pixels_and_reuses_memory_cache()
    {
        await using Context c = await Context.CreateAsync();

        Result<PdfPagePixelBufferLease> first = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease firstLease = first.Value;
        firstLease.BgraBytes.Length.Should().Be(16);

        Result<PdfPagePixelBufferLease> second = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease secondLease = second.Value;

        c.Renderer.PixelCallCount.Should().Be(1);
        firstLease.Dispose();
        ObjectDisposedException? disposed = null;
        try
        {
            _ = firstLease.PixelAddress;
        }
        catch (ObjectDisposedException exception)
        {
            disposed = exception;
        }

        disposed.Should().NotBeNull();
    }

    [Fact]
    public async Task RenderPreview_materializes_source_once_without_a_second_render()
    {
        await using Context c = await Context.CreateAsync();

        Result<PdfPagePixelBufferLease> preview = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease lease = preview.Value;

        c.Materializer.Paths.Count.Should().Be(1);
        string pdfPath = c.PdfPath;
        c.Materializer.Paths.Should().OnlyContain(path => path == pdfPath);
        c.Renderer.CallCount.Should().Be(0, "the preview must not perform a disk PNG render first");
    }

    [Fact]
    public async Task RenderPreview_does_not_write_a_disk_png()
    {
        await using Context c = await Context.CreateAsync();

        Result<PdfPagePixelBufferLease> preview = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease lease = preview.Value;

        if (Directory.Exists(c.CacheRoot))
        {
            Directory.EnumerateFiles(c.CacheRoot, "*.png", SearchOption.AllDirectories).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task RenderPreview_reuses_one_document_session_across_pages()
    {
        await using Context c = await Context.CreateAsync();
        await c.AddSecondPageAsync();

        Result<PdfPagePixelBufferLease> first = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease firstLease = first.Value;
        Result<PdfPagePixelBufferLease> second = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.SecondPageId!.Value, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease secondLease = second.Value;

        c.Renderer.OpenCount.Should().Be(1, "the PDFium document must be opened once and reused");
        c.Renderer.PixelCallCount.Should().Be(2);
    }

    [Fact]
    public async Task RenderPreview_raster_cache_is_bounded_and_evicts()
    {
        await using Context c = await Context.CreateAsync(previewByteLimit: 1500);
        await c.AddSecondPageAsync();
        await c.AddThirdPageAsync();

        foreach (PageId pageId in new[] { c.PageId, c.SecondPageId!.Value, c.ThirdPageId!.Value })
        {
            Result<PdfPagePixelBufferLease> preview = await c.RenderService.RenderPreviewAsync(
                new PageRenderRequest(c.DocumentInstanceId, pageId, c.AssetId, 120,
                    Purpose: PageRenderPurpose.Preview));
            using PdfPagePixelBufferLease lease = preview.Value;
        }

        c.RenderService.PreviewCacheEvictions.Should().BeGreaterThanOrEqualTo(1);
        c.RenderService.PreviewCacheBytes.Should().BeLessThanOrEqualTo(1500);
    }

    [Fact]
    public async Task RenderPreview_cached_page_skips_resolution_and_document_open()
    {
        await using Context c = await Context.CreateAsync();

        Result<PdfPagePixelBufferLease> first = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease firstLease = first.Value;
        int pixelCallsAfterFirst = c.Renderer.PixelCallCount;
        int opensAfterFirst = c.Renderer.OpenCount;

        Result<PdfPagePixelBufferLease> second = await c.RenderService.RenderPreviewAsync(
            new PageRenderRequest(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
                Purpose: PageRenderPurpose.Preview));
        using PdfPagePixelBufferLease secondLease = second.Value;

        secondLease.PixelAddress.Should().NotBe(IntPtr.Zero);
        c.Renderer.PixelCallCount.Should().Be(pixelCallsAfterFirst);
        c.Renderer.OpenCount.Should().Be(opensAfterFirst);
    }

    [Fact]
    public async Task RenderPreview_concurrent_requests_share_one_in_flight_raster()
    {
        await using Context c = await Context.CreateAsync();
        c.Renderer.PixelRenderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Renderer.PixelRenderGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PageRenderRequest request = new(c.DocumentInstanceId, c.PageId, c.AssetId, 120,
            Purpose: PageRenderPurpose.Preview);

        Task<Result<PdfPagePixelBufferLease>> first = c.RenderService.RenderPreviewAsync(request);
        await c.Renderer.PixelRenderEntered.Task;
        Task<Result<PdfPagePixelBufferLease>> second = c.RenderService.RenderPreviewAsync(request);
        c.Renderer.PixelRenderGate.SetResult();

        Result<PdfPagePixelBufferLease>[] previews = await Task.WhenAll(first, second);
        using PdfPagePixelBufferLease firstLease = previews[0].Value;
        using PdfPagePixelBufferLease secondLease = previews[1].Value;
        c.Renderer.PixelCallCount.Should().Be(1);
    }

    [Fact]
    public async Task RenderPage_force_rerender_recreates_cache()
    {
        await using Context c = await Context.CreateAsync();
        await c.RenderAsync();
        Result<PageRenderResult> r = await c.RenderAsync(true);
        r.Value.Status.Should().Be(PageRenderStatus.Rendered);
        c.Renderer.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task RenderPage_updates_page_coordinate_basis_metadata()
    {
        await using Context c = await Context.CreateAsync();
        await c.RenderAsync();
        Result<Page> p = await c.Pages.GetPageAsync(c.PageId);
        p.Value.CoordinateBasis.Should().Be(CoordinateBasis.NormalizedPage);
        p.Value.RendererBasisVersion.Should().Be("fake-test-renderer-v1");
        p.Value.SourceFileHash.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Cache_root_is_not_under_sync_root()
    {
        await using Context c = await Context.CreateAsync();
        Path.GetFullPath(c.CacheRoot).Should().NotStartWith(Path.GetFullPath(c.SyncRoot));
    }

    [Fact]
    public async Task BuildOcrInputFromRenderedPage_returns_page_image_descriptor()
    {
        await using Context c = await Context.CreateAsync();
        Result<OcrInputDescriptor> r =
            await c.RenderService.BuildOcrInputFromRenderedPageAsync(c.DocumentInstanceId, c.PageId);
        r.Value.InputKind.Should().Be(OcrInputKinds.PageImage);
        File.Exists(r.Value.ImagePath!).Should().BeTrue();
    }

    [Fact]
    public async Task BuildOcrInput_missing_source_returns_failure()
    {
        await using Context c = await Context.CreateAsync();
        File.Delete(c.PdfPath);
        (await c.RenderService.BuildOcrInputFromRenderedPageAsync(c.DocumentInstanceId, c.PageId)).IsFailure.Should()
            .BeTrue();
    }

    [Fact]
    public async Task Snapshot_publish_does_not_include_render_cache()
    {
        await using Context c = await Context.CreateAsync();
        await c.RenderAsync();
        Result<SnapshotPublishResult> published =
            await new SnapshotPublisher(c.Clock).PublishSnapshotAsync(
                new SnapshotPublishRequest(c.Database.Path, c.SyncRoot, "renderer-test"));
        string syncRoot = c.SyncRoot;
        string cacheRoot = Path.GetFullPath(c.CacheRoot);
        Directory.EnumerateFiles(syncRoot, "*", SearchOption.AllDirectories).Should().NotContain(p =>
            Path.GetFullPath(p) == cacheRoot || p.EndsWith(".png"));
        published.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task MCP_does_not_expose_render_cache_path()
    {
        await using Context c = await Context.CreateAsync();
        Result<PageRenderResult> r = await c.RenderAsync();
        JsonSerializer.Serialize((await c.Mcp.GetDocumentStatusAsync(c.DocumentInstanceId)).Value).Should()
            .NotContain(r.Value.CacheImagePath!);
    }

    [Fact]
    public async Task Versioned_evidence_uri_does_not_include_render_cache_path()
    {
        await using Context c = await Context.CreateAsync();
        Result<PageRenderResult> r = await c.RenderAsync();
        DocumentTreeService trees = new(c.Database.ConnectionFactory, c.Clock, new MarkdigMarkdownEngine());
        DocumentTreeRevision working = (await trees.BeginWorkingRevisionAsync(
            c.DocumentInstanceId, c.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("rendered evidence"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        DocumentTreeRevision committed = (await trees.CommitWorkingRevisionAsync(working.TreeRevisionId)).Value;
        DocumentBoxId boxId = (await trees.ListBoxesAsync(committed.TreeRevisionId)).Value.Single().BoxId;
        string uri = McpResourceUris.EvidencePageUri(
            c.DocumentInstanceId, 1, committed.TreeRevisionId, boxId);
        uri.Should().NotContain(r.Value.CacheImagePath!);
    }

    [Fact]
    public async Task FakePdfPageRenderer_creates_png()
    {
        string path = Path.Combine(Path.GetTempPath(), $"fake-render-{Guid.NewGuid():N}.png");
        try
        {
            PdfPageRenderOutput output =
                await new FakePdfPageRenderer().RenderPageToPngAsync("ignored.pdf", 0, path, 200);
            File.Exists(path).Should().BeTrue();
            output.RendererBasisVersion.Should().Be("fake-pdf-renderer-v1");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task RealPdfPageRenderer_if_present_handles_failure_as_result_not_exception()
    {
        await using Context c = await Context.CreateAsync();
        c.Renderer.ThrowOnRender = true;
        (await c.RenderAsync()).Value.Status.Should().Be(PageRenderStatus.RenderFailed);
    }

    [Fact]
    public async Task PdfRenderTimeout_is_not_reported_as_success()
    {
        await using Context c = await Context.CreateAsync();
        c.Renderer.ThrowTimeout = true;
        Result<PageRenderResult> r = await c.RenderAsync(true);
        r.Value.Status.Should().Be(PageRenderStatus.RendererTimeout);
        r.Value.CacheImagePath.Should().BeNull();
        r.Value.Warning.Should().Be("PDF renderer timed out.");
    }

    [Fact]
    public async Task RenderPage_reuses_session_validation_without_a_full_hash_per_render()
    {
        int fullHashes = 0;
        RecordingSourceValidation recording = new(new SourceValidationService(
            fullHashFactory: (path, ct) =>
            {
                Interlocked.Increment(ref fullHashes);
                return Blake3Hash.ComputeFileAsync(path, ct);
            }));
        await using Context c = await Context.CreateAsync(sourceValidation: recording);

        Result<PageRenderResult> first = await c.RenderAsync();
        first.Value.Status.Should().Be(PageRenderStatus.Rendered);
        int tryGetAfterFirst = recording.TryGetCurrentCalls;
        int hashesAfterFirst = fullHashes;

        Result<PageRenderResult> second = await c.RenderAsync();

        second.Value.Status.Should().Be(PageRenderStatus.FromCache);
        recording.TryGetCurrentCalls.Should().BeGreaterThan(tryGetAfterFirst,
            "a second render of the same unchanged source must consult the session's lazy validation reuse");
        fullHashes.Should().Be(hashesAfterFirst,
            "an unchanged source within a session must not be fully re-hashed per render");
    }

    [Fact]
    public async Task Box_edit_does_not_trigger_source_hash_and_render_still_reuses_validation()
    {
        int fullHashes = 0;
        SourceValidationService validation = new(fullHashFactory: (path, ct) =>
        {
            Interlocked.Increment(ref fullHashes);
            return Blake3Hash.ComputeFileAsync(path, ct);
        });
        await using Context c = await Context.CreateAsync(sourceValidation: validation);

        Result<PageRenderResult> first = await c.RenderAsync();
        first.Value.Status.Should().Be(PageRenderStatus.Rendered);
        int hashesBeforeEdit = fullHashes;

        DocumentTreeService trees = new(c.Database.ConnectionFactory, c.Clock, new MarkdigMarkdownEngine());
        DocumentTreeRevision working = (await trees.BeginWorkingRevisionAsync(
            c.DocumentInstanceId, c.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload("edited box"))
            ],
            DocumentTreeRevisionSource.Import)).Value;
        await trees.CommitWorkingRevisionAsync(working.TreeRevisionId);

        fullHashes.Should().Be(hashesBeforeEdit,
            "a box edit only touches the document tree and must not hash the source file");

        Result<PageRenderResult> again = await c.RenderAsync();
        again.Value.Status.Should().Be(PageRenderStatus.FromCache);
        fullHashes.Should().Be(hashesBeforeEdit,
            "re-rendering an affected page after a box edit reuses the validated session entry without a new full hash");
    }

    [Fact]
    public void Agent_context_keeps_render_cache_out_of_mcp_and_snapshots()
    {
        File.ReadAllText(TestPaths.FromRepositoryRoot(".agents", "CONTEXT.md")).Should()
            .Contain("MCP never returns cached images or image paths").And.Contain("page_renders");
    }

    [Fact]
    public void Product_ui_uses_pdf_preview_placeholder_not_legacy_batch_ocr_copy()
    {
        File.ReadAllText(TestPaths.FromRepositoryRoot("src", "Patchouli.UI", "Views", "PdfWorkspacePage.axaml"))
            .Should().Contain("{loc:Text WorkspacePreview}").And.NotContain("batch PDF OCR");
    }

    [Fact]
    public void No_new_business_schema_unless_reported()
    {
        Directory.EnumerateFiles(TestPaths.MigrationsDirectory, "*.sql").Select(Path.GetFileName).OrderBy(n => n)
            .Should().Equal(
                "0001_create_schema_migrations.sql",
                "002_create_library_metadata.sql",
                "003_create_bibliographic_core.sql",
                "004_create_file_resolution.sql",
                "005_create_pages_and_document_trees.sql",
                "006_create_ocr_lifecycle.sql",
                "007_create_search_units_and_fts.sql",
                "008_create_evidence_refs.sql",
                "010_expand_item_metadata.sql",
                "011_create_search_profiles.sql",
                "012_hide_ocr_runs.sql",
                "013_create_structured_item_names_and_dates.sql",
                "016_create_csl_styles.sql",
                "017_create_item_type_inferences.sql",
                "019_create_blocking_operations.sql",
                "021_create_library_preferences.sql",
                "022_normalize_identifier_schemes.sql",
                "023_add_file_search_root_authorization.sql",
                "025_create_library_setting_records.sql",
                "026_add_document_box_continuation.sql",
                "027_split_file_search_root_bindings.sql",
                "028_expand_item_creator_and_date_roles.sql",
                "029_index_current_visible_document_box_payload.sql",
                "030_add_library_revision.sql",
                "031_add_first_screen_indexes.sql",
                "032_item_lifecycle.sql",
                "033_unified_working_revisions.sql",
                "033b_document_tree_revisions_trigger.sql",
                "034_drop_evidence_refs.sql",
                "035_document_commits.sql",
                "036_rename_ocr_page_results_staging.sql",
                "037_restore_ocr_page_results_run_created_index.sql",
                "038_retire_unused_tables.sql",
                "039_search_settings_rewrite_enabled.sql",
                "040_create_collections.sql",
                "041_create_page_translations.sql",
                "042_index_scoped_reads_and_foreign_keys.sql",
                "043_create_fts_row_map.sql",
                "044_project_document_box_file_asset_refs.sql",
                "045_project_item_tags.sql",
                "046_track_local_maintenance.sql",
                "047_index_file_import_content_hash.sql",
                "048_normalize_document_box_types.sql",
                "049_add_csl_language_locale_mappings.sql",
                "050_file_search_root_sort_order.sql",
                "051_file_import_recovery.sql",
                "052_create_document_page_maps.sql",
                "053_add_page_translation_target_language.sql",
                "054_document_box_continuation_state.sql",
                "055_normalize_page_coordinate_basis.sql",
                "056_index_file_location_paths.sql",
                "057_sql_browse_indexes.sql",
                "058_create_library_tag_definitions.sql",
                "059_pages_user_rotation.sql",
                "060_remove_legacy_document_tree_revisions.sql",
                "061_library_min_host_version.sql",
                "062_item_capture_provenance.sql",
                "063_peer_import_receipts.sql",
                "064_peer_import_restore_cutoff.sql",
                "065_search_unit_readings.sql");
    }

    private sealed class Context : IAsyncDisposable
    {
        private Context(TemporarySqliteDatabase db, FixedClock clock, LibraryId libraryId, DocumentInstanceId doc,
            PageId page, FileAssetId asset, string pdf, string cache, string sync, PageRenderService rendererService,
            CountingRenderer renderer, TrackingMaterializer materializer, PageService pages, McpReadApi mcp)
        {
            Database = db;
            Clock = clock;
            LibraryId = libraryId;
            DocumentInstanceId = doc;
            PageId = page;
            AssetId = asset;
            PdfPath = pdf;
            CacheRoot = cache;
            SyncRoot = sync;
            RenderService = rendererService;
            Renderer = renderer;
            Materializer = materializer;
            Pages = pages;
            Mcp = mcp;
        }

        public TemporarySqliteDatabase Database { get; }
        public FixedClock Clock { get; }
        public LibraryId LibraryId { get; }
        public DocumentInstanceId DocumentInstanceId { get; }
        public PageId PageId { get; }
        public PageId? SecondPageId { get; private set; }
        public PageId? ThirdPageId { get; private set; }
        public FileAssetId AssetId { get; }
        public string PdfPath { get; }
        public string CacheRoot { get; }
        public string SyncRoot { get; }
        public PageRenderService RenderService { get; }
        public CountingRenderer Renderer { get; }
        public TrackingMaterializer Materializer { get; }
        public PageService Pages { get; }
        public McpReadApi Mcp { get; }

        public static async Task<Context> CreateAsync(string extension = ".pdf",
            long previewByteLimit = PageRenderService.DefaultPreviewRasterByteLimit,
            ISourceValidationService? sourceValidation = null)
        {
            TemporarySqliteDatabase db = TemporarySqliteDatabase.Create();
            FixedClock clock = new(DateTimeOffset.Parse("2026-06-20T00:00:00Z"));
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"render-{Guid.NewGuid():N}"))
                .FullName;
            string pdf = Path.Combine(dir, "source" + extension);
            File.Copy(TestFixtures.RealThreePagePdf, pdf);
            string cache = Path.Combine(dir, "cache");
            string sync = Path.Combine(dir, "sync");
            await new MigrationRunner(db.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
            LibraryIdentityService library = new(db.ConnectionFactory, clock);
            Result<LibraryMetadata> lib = await library.CreateLibraryAsync("Render");
            FileAssetService files = new(db.ConnectionFactory, library, clock);
            Result<FileAsset> asset = await files.RegisterFileAsync(pdf);
            Result<ItemMetadata> item =
                await new ItemService(db.ConnectionFactory, library, clock).CreateItemAsync("book", "Render item");
            Result<DocumentInstance> doc =
                await new DocumentInstanceService(db.ConnectionFactory, clock).AttachDocumentInstanceAsync(
                    item.Value.ItemId, asset.Value.FileAssetId, DocumentInstanceType.PrimaryScan);
            PageService pages = new(db.ConnectionFactory, clock);
            Result<Page> page = await pages.CreatePageAsync(doc.Value.DocumentInstanceId, 0, "1", null, null, 0,
                CoordinateBasis.NormalizedPage, null, null, "initial", null);
            FileResolutionService resolution = new(db.ConnectionFactory, library, clock);
            CountingRenderer renderer = new();
            TrackingMaterializer materializer = new();
            PageRenderService renderService = new(db.ConnectionFactory, library, resolution, renderer, clock, cache,
                materializer, sourceValidation, previewRasterByteLimit: previewByteLimit);
            return new Context(db, clock, lib.Value.LibraryId, doc.Value.DocumentInstanceId, page.Value.PageId,
                    asset.Value.FileAssetId, pdf, cache, sync, renderService, renderer, materializer, pages,
                    new McpReadApi(db.ConnectionFactory, new SqliteSearchService(db.ConnectionFactory)))
                { RootDirectory = dir };
        }

        public string RootDirectory { get; private set; } = "";

        public Task<Result<PageRenderResult>> RenderAsync(bool force = false)
        {
            return RenderService.RenderPageAsync(new PageRenderRequest(DocumentInstanceId, PageId, Dpi: 200,
                Purpose: PageRenderPurpose.Ocr, ForceRerender: force));
        }

        public async Task AddSecondPageAsync()
        {
            SecondPageId ??= (await Pages.CreatePageAsync(DocumentInstanceId, 1, "2", null, null, 0,
                CoordinateBasis.NormalizedPage, null, null, "initial", null)).Value.PageId;
        }

        public async Task AddThirdPageAsync()
        {
            ThirdPageId ??= (await Pages.CreatePageAsync(DocumentInstanceId, 2, "3", null, null, 0,
                CoordinateBasis.NormalizedPage, null, null, "initial", null)).Value.PageId;
        }

        public async Task SetAssetStatusAsync(string status)
        {
            await using SqliteConnection c = Database.ConnectionFactory.CreateConnection();
            await c.OpenAsync();
            await c.ExecuteAsync("update file_assets set status=@Status where file_asset_id=@Id",
                new { Status = status, Id = AssetId.ToString() });
        }

        public async ValueTask DisposeAsync()
        {
            await Database.DisposeAsync();
            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, true);
            }
        }
    }

    private sealed class CountingRenderer : IPdfPageRenderer, IPdfPagePixelBufferRenderer, IPdfPageSessionRenderer
    {
        public int CallCount { get; private set; }
        public int PixelCallCount { get; private set; }
        public int OpenCount { get; private set; }
        public bool ThrowOnRender { get; set; }
        public bool ThrowTimeout { get; set; }
        public TaskCompletionSource? PixelRenderEntered { get; set; }
        public TaskCompletionSource? PixelRenderGate { get; set; }

        public int LastPngQuality { get; private set; } = 100;

        public async Task<PdfPageRenderOutput> RenderPageToPngAsync(string pdfPath, int pageIndex, string outputPath,
            int dpi, CancellationToken cancellationToken = default, int pngQuality = 100)
        {
            LastPngQuality = pngQuality;
            CallCount++;
            if (ThrowTimeout)
            {
                throw new PdfRendererTimeoutException("PDF renderer timed out.");
            }

            if (ThrowOnRender)
            {
                throw new InvalidOperationException("render failed");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            await File.WriteAllBytesAsync(outputPath, [137, 80, 78, 71]);
            return new PdfPageRenderOutput(1000, 1400, 0, CoordinateBasis.NormalizedPage, 1000, 1400,
                "fake-test-renderer-v1");
        }

        public async Task<PdfPagePixelBufferOutput> RenderPageToBgraBytesAsync(string pdfPath, int pageIndex, int dpi,
            CancellationToken cancellationToken = default)
        {
            PixelCallCount++;
            PixelRenderEntered?.TrySetResult();
            if (PixelRenderGate is not null)
            {
                await PixelRenderGate.Task.WaitAsync(cancellationToken);
            }

            return new PdfPagePixelBufferOutput(new byte[16], 2, 2, 8, 0,
                CoordinateBasis.NormalizedPage, 2, 2, "fake-test-renderer-v1");
        }

        public Task<IPdfPageSession> OpenSessionAsync(string pdfPath,
            CancellationToken cancellationToken = default)
        {
            OpenCount++;
            return Task.FromResult<IPdfPageSession>(new FakeSession(this, Path.GetFullPath(pdfPath)));
        }

        private sealed class FakeSession : IPdfPageSession
        {
            private readonly CountingRenderer _owner;

            public FakeSession(CountingRenderer owner, string path)
            {
                _owner = owner;
                Path = path;
            }

            public string Path { get; }

            public int PageCount => 3;

            public Task<PdfPagePixelBufferOutput> RenderPageAsync(int pageIndex, int dpi,
                CancellationToken cancellationToken = default)
            {
                return _owner.RenderPageToBgraBytesAsync(Path, pageIndex, dpi, cancellationToken);
            }

            public ValueTask DisposeAsync()
            {
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class TrackingMaterializer : IFileMaterializationService
    {
        public List<string> Paths { get; } = [];

        public Task<Result> EnsureAvailableAsync(string path, CancellationToken cancellationToken = default)
        {
            Paths.Add(path);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class RecordingSourceValidation : ISourceValidationService
    {
        private readonly ISourceValidationService _inner;

        public RecordingSourceValidation(ISourceValidationService inner)
        {
            _inner = inner;
        }

        private int _tryGetCurrentCalls;
        private int _ensureValidatedCalls;

        public int TryGetCurrentCalls => _tryGetCurrentCalls;
        public int EnsureValidatedCalls => _ensureValidatedCalls;

        public Task<SourceValidationResult> GetLastKnownAsync(SourceValidationRequest request,
            CancellationToken cancellationToken = default)
        {
            return _inner.GetLastKnownAsync(request, cancellationToken);
        }

        public Task<SourceValidationResult?> TryGetCurrentAsync(SourceValidationRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _tryGetCurrentCalls);
            return _inner.TryGetCurrentAsync(request, cancellationToken);
        }

        public Task<SourceValidationResult> EnsureValidatedAsync(SourceValidationRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _ensureValidatedCalls);
            return _inner.EnsureValidatedAsync(request, cancellationToken);
        }

        public Task InvalidateAsync(FileAssetId fileAssetId, CancellationToken cancellationToken = default)
        {
            return _inner.InvalidateAsync(fileAssetId, cancellationToken);
        }
    }
}
