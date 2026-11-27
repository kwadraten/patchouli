using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Csl;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Import;
using Patchouli.Core.Library;
using Patchouli.Core.Operations;
using Patchouli.Core.Time;
using Patchouli.Host.Capture;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Csl;
using Patchouli.Infrastructure.Files;
using Patchouli.Infrastructure.Import;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Infrastructure.Migrations;
using Patchouli.Infrastructure.Settings;
using Patchouli.Infrastructure.Workflows;

namespace Patchouli.Tests.Capture;

/// <summary>
/// Real migrated SQLite Library with the production item/collection services, the production
/// import chain (workflow over the batch writer behind the shared file import service) and a
/// capture service, so attachment tests exercise the same single pipeline the Host composes.
/// </summary>
internal sealed class CaptureTestContext : IAsyncDisposable
{
    private CaptureTestContext(TemporarySqliteDatabase database, FixedClock clock, LibraryIdentityService library,
        ItemService items, CollectionService collections, SettableTargetProvider targets,
        FileResolutionService fileResolution, FileImportService imports, WebCaptureService capture,
        string searchRoot, string stagingDirectory)
    {
        Database = database;
        Clock = clock;
        Library = library;
        Items = items;
        Collections = collections;
        Targets = targets;
        FileResolution = fileResolution;
        Imports = imports;
        Capture = capture;
        SearchRoot = searchRoot;
        StagingDirectory = stagingDirectory;
    }

    public TemporarySqliteDatabase Database { get; }
    public FixedClock Clock { get; }
    public LibraryIdentityService Library { get; }
    public ItemService Items { get; }
    public CollectionService Collections { get; }
    public SettableTargetProvider Targets { get; }
    public FileResolutionService FileResolution { get; }
    public FileImportService Imports { get; }
    public WebCaptureService Capture { get; }

    /// <summary>The configured file search root — the managed placement target for uploads.</summary>
    public string SearchRoot { get; }

    /// <summary>The Connector upload staging directory used by the attachment tests.</summary>
    public string StagingDirectory { get; }

    public static async Task<CaptureTestContext> CreateAsync(TimeSpan? sessionTtl = null, int maxSessions = 256,
        IItemIdentifierLookup? identifiers = null)
    {
        TemporarySqliteDatabase database = TemporarySqliteDatabase.Create();
        FixedClock clock = new(DateTimeOffset.Parse("2026-11-20T00:00:00Z"));
        await new MigrationRunner(database.ConnectionFactory, TestPaths.MigrationsDirectory).RunAsync();
        LibraryIdentityService library = new(database.ConnectionFactory, clock);
        await library.CreateLibraryAsync("Capture Tests");
        LibraryRevisionService revisions = new(database.ConnectionFactory);
        ItemService items = new(database.ConnectionFactory, library, clock, revisions);
        CollectionService collections = new(database.ConnectionFactory, library, clock, revisions);
        SettableTargetProvider targets = new();

        // The one import chain the Host composes: the atomic workflow over the batch writer,
        // behind the shared file import service. Attachment mode rides the same pipeline.
        string root = Path.Combine(Path.GetTempPath(), $"capture-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        FileResolutionService fileResolution =
            new(database.ConnectionFactory, library, clock, revisions: revisions);
        (await fileResolution.AddSearchRootAsync(SelectedRoot(root))).IsSuccess.Should().BeTrue();
        CslStyleStore styleStore = new(database.ConnectionFactory, clock);
        PdfImportWorkflow pdfImport = new(
            new ImportBatchWriter(database.ConnectionFactory, revisions),
            new ThreePagePdfMetadataReader(),
            clock,
            library);
        string settingsPath = Path.Combine(Path.GetDirectoryName(database.Path)!, "capture-import-settings.json");
        FileImportService imports = new(
            pdfImport,
            new CslLocalFileInstallService(styleStore),
            new FileHandlingBehaviorSettingsService(settingsPath, clock),
            fileResolution,
            new FileFingerprintService(),
            new FileImportRecoveryStore(database.ConnectionFactory),
            clock);

        string stagingDirectory = Path.Combine(Path.GetTempPath(), $"capture-staging-{Guid.NewGuid():N}");
        WebCaptureService capture = new(items, collections, library,
            identifiers ?? new ItemIdentifierLookup(database.ConnectionFactory, library), imports, targets, clock,
            sessionTtl, maxSessions);
        return new CaptureTestContext(database, clock, library, items, collections, targets, fileResolution, imports,
            capture, root, stagingDirectory);
    }

    public async Task<long> CountAsync(string table)
    {
        await using SqliteConnection connection = Database.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<long>($"select count(*) from {table};");
    }

    public async Task<string?> ProvenanceAsync(ItemId itemId)
    {
        await using SqliteConnection connection = Database.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<string?>(
            "select payload_json from item_capture_provenance where item_id = @Id;", new { Id = itemId.ToString() });
    }

    /// <summary>The row count and primary flag of an item's document instances.</summary>
    public async Task<IReadOnlyList<(string DocumentInstanceId, bool IsPrimary)>> DocumentsAsync(ItemId itemId)
    {
        await using SqliteConnection connection = Database.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        IEnumerable<DocumentFlagRow> rows = await connection.QueryAsync<DocumentFlagRow>(
            """
            select document_instance_id as DocumentInstanceId, is_primary as IsPrimary
            from document_instances
            where item_id = @ItemId
            order by created_at, document_instance_id;
            """,
            new { ItemId = itemId.ToString() });
        return rows.Select(static row => (row.DocumentInstanceId, row.IsPrimary == 1)).ToArray();
    }

    /// <summary>The known location paths of the file asset attached to a document instance.</summary>
    public async Task<IReadOnlyList<string>> KnownLocationsAsync(string documentInstanceId)
    {
        await using SqliteConnection connection = Database.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        IEnumerable<string> paths = await connection.QueryAsync<string>(
            """
            select k.path
            from known_file_locations k
            join document_instances d on d.file_asset_id = k.file_asset_id
            where d.document_instance_id = @DocumentInstanceId
            order by k.path;
            """,
            new { DocumentInstanceId = documentInstanceId });
        return paths.ToArray();
    }

    public static WebCaptureBatch Batch(string sessionId, params string[] items)
    {
        return new WebCaptureBatch("zotero-connector", WebCaptureItemFormat.ZoteroConnectorItem, sessionId,
            "https://example.org/page",
            items.Select(static json =>
            {
                using JsonDocument document = JsonDocument.Parse(json);
                return document.RootElement.Clone();
            }).ToArray());
    }

    public ValueTask DisposeAsync()
    {
        Database.DisposeAsync();
        // Best-effort cleanup of the fixture's own placement and staging roots; the database
        // pools are released above, so nothing holds the moved attachment files any more.
        try
        {
            if (Directory.Exists(SearchRoot))
            {
                Directory.Delete(SearchRoot, true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        try
        {
            if (Directory.Exists(StagingDirectory))
            {
                Directory.Delete(StagingDirectory, true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }

    private static SelectedFileSearchRoot SelectedRoot(string path)
    {
        return new SelectedFileSearchRoot(
            path,
            "test",
            FileSearchRootAuthorizationKinds.None,
            null,
            null,
            DateTimeOffset.UtcNow);
    }

    private sealed class DocumentFlagRow
    {
        public string DocumentInstanceId { get; init; } = "";
        public int IsPrimary { get; init; }
    }

    /// <summary>Deterministic three-page reader: the real PDFium path has its own coverage.</summary>
    private sealed class ThreePagePdfMetadataReader : IPdfMetadataReader
    {
        public Task<int?> GetPageCountAsync(string pdfPath, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<int?>(3);
        }
    }
}

internal sealed class SettableTargetProvider : IWebCaptureTargetProvider
{
    public CollectionId? Selected { get; set; }

    public Task<CollectionId?> GetSelectedCollectionAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Selected);
    }
}
