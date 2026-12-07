using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Patchouli.Core.Documents;
using Patchouli.Core.Files;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Ocr;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Changes;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.Import;
using Patchouli.UseCases.ItemRead;
using Patchouli.UseCases.ItemWrite;
using Patchouli.UseCases.Media;
using Patchouli.UseCases.Ocr;
using Patchouli.UseCases.Search;

namespace Patchouli.Tests;

public sealed class RemotePeerLiveE2ETests
{
    [Fact]
    public async Task Loopback_full_remote_e2e_matrix_passes()
    {
        using TemporaryAppSettingsFile settingsFile = new();
        string root = Path.GetDirectoryName(settingsFile.Path)!;
        string managed = Directory.CreateDirectory(Path.Combine(root, "managed")).FullName;
        string sample = TestFixtures.CopyRealThreePagePdfTo(root);
        PatchouliAppSettings settings = PatchouliAppSettings.Load(settingsFile.Path);
        settings = settings with { Sync = settings.Sync with { DeviceId = Guid.NewGuid().ToString("D") } };
        Assert.True(settings.Save(settingsFile.Path).IsSuccess);

        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
        LibrarySessionOpenRequest open = new(database.Path, LibrarySessionOwnership.None, settings, settingsFile.Path);
        await using LibraryDeviceRuntime runtime = new(open);
        LibrarySession local = Assert.IsType<LibrarySession>(await runtime.OpenAsync(open));
        Require(await local.Services.Library.CreateLibraryAsync("Remote peer E2E"));
        Require(await local.Services.Items.CreateItemAsync("book", "Existing catalog row"));
        Require(await local.Services.FileResolution.AddSearchRootAsync(new SelectedFileSearchRoot(managed, "local",
            FileSearchRootAuthorizationKinds.None, null, null, DateTimeOffset.UtcNow)));
        Require(await local.Services.OcrPresets.CreatePresetAsync("Remote E2E preset", null,
            OcrEngineIds.MinerU, OcrModelIds.MinerUDefault, null, "{}", true));

        await using CatalogPeerHost host = new(runtime, (_, _, _) => { },
            uploadDirectory: Path.Combine(root, "uploads"));
        await host.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        string endpoint = Assert.IsType<string>(host.Endpoint);
        CatalogPeerCredentialGrant full = await host.IssueCredentialAsync(TimeSpan.FromHours(1));
        CatalogPeerCredentialGrant read = await host.IssueCredentialAsync(CatalogPeerScope.Read, TimeSpan.FromHours(1));
        await ExerciseFullRemoteContractAsync(new RemoteLibraryConnectionProfile(endpoint, full.TakeSecret()!),
            new RemoteLibraryConnectionProfile(endpoint, read.TakeSecret()!), sample);
    }

    [Fact]
    public async Task Live_peer_endpoint_full_e2e_matrix_passes()
    {
        string? endpoint = Environment.GetEnvironmentVariable("PATCHOULI_REMOTE_E2E_ENDPOINT");
        string? token = Environment.GetEnvironmentVariable("PATCHOULI_REMOTE_E2E_TOKEN");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        string? readOnlyToken = Environment.GetEnvironmentVariable("PATCHOULI_REMOTE_E2E_READONLY_TOKEN");
        RemoteLibraryConnectionProfile? readOnly = string.IsNullOrWhiteSpace(readOnlyToken)
            ? null
            : new RemoteLibraryConnectionProfile(endpoint, readOnlyToken);

        using TemporaryAppSettingsFile scratch = new();
        string runId = Guid.NewGuid().ToString("N");
        string sample =
            TestFixtures.CopyRealThreePagePdfTo(Path.GetDirectoryName(scratch.Path)!, $"peer-e2e-{runId}.pdf");
        // A trailing PDF comment preserves the document and gives each live run a new content hash.
        await File.AppendAllTextAsync(sample, $"\n% Patchouli remote E2E {runId}\n");
        await ExerciseFullRemoteContractAsync(new RemoteLibraryConnectionProfile(endpoint, token), readOnly, sample);
    }

    private static async Task ExerciseFullRemoteContractAsync(RemoteLibraryConnectionProfile fullProfile,
        RemoteLibraryConnectionProfile? readOnlyProfile, string samplePdfPath)
    {
        PeerTransport transport = new();
        await using RemoteLibrarySession remote = Require(
            await RemoteLibrarySession.ConnectAsync(fullProfile, transport.CreateHandler));
        CatalogPeerSession descriptor = AssertHandshake(remote, transport);
        Assert.True(remote.Capabilities is
            {
                Catalog: true, Changes: true, FileImport: true, ItemRead: true, ItemWrite: true, PageContent: true,
                DocumentPageRead: true, DocumentMedia: true, Search: true, OcrPresets: true, OcrQueue: true
            }, $"Unexpected peer capabilities: {remote.Capabilities}");

        LibraryFileImportOutcome imported;
        await using (ILibraryChangeSubscription changes = Require(
                         await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(1))))
        {
            Assert.InRange(changes.InitialSnapshot.Items.Count, 0, 1);
            Assert.Equal(remote.Identity.LibraryId, changes.InitialSnapshot.Watermark.LibraryId);
            imported = await ExerciseImportAsync(remote, fullProfile, samplePdfPath);
            Assert.True(imported.Watermark.LibraryRevision > changes.InitialSnapshot.Watermark.LibraryRevision);
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
            await AssertImportNoticeAsync(changes, imported, deadline.Token);
        }

        LibraryCatalogItem row = await ExerciseCatalogAsync(remote, imported);
        string query = "peerneedle" + Guid.NewGuid().ToString("N");
        string title = "Remote peer E2E " + query;
        LibraryItemWriteRequest write = await ExerciseItemCasAsync(remote, imported, row.Title, title);
        DocumentInstanceId document = imported.DocumentInstanceId;
        DocumentPageNavigation navigation = Require(await remote.DocumentPageRead.GetPagesAsync(document));
        Assert.Equal(imported.PageCount, navigation.Pages.Count);
        PageId[] pageIds = navigation.Pages.OrderBy(page => page.Index).Select(page => page.PageId).ToArray();
        PageId page = pageIds[0];
        Assert.Equal(0, navigation.Pages.Single(entry => entry.PageId == page).Index);
        await AssertMediaAsync(remote, document, page, imported.PageCount);

        (DocumentTreeRevision head, PageEditSession draft, DocumentBoxId box) =
            await CommitAndLosePageDraftAsync(remote, transport, document, page, query);
        PeerTransport reconnectTransport = new();
        await using RemoteLibrarySession reconnected = Require(
            await RemoteLibrarySession.ConnectAsync(fullProfile, reconnectTransport.CreateHandler));
        CatalogPeerSession reconnectedDescriptor = AssertHandshake(reconnected, reconnectTransport);
        Assert.Equal(descriptor.Identity.LibraryId, reconnectedDescriptor.Identity.LibraryId);
        Assert.Equal(descriptor.HostInstanceId, reconnectedDescriptor.HostInstanceId);
        Assert.Equal(descriptor.HostEpoch, reconnectedDescriptor.HostEpoch);
        DocumentTreeRevision committed = await RecoverAndCommitPageDraftAsync(reconnected, head, draft, box, query);
        OcrPresetId preset = await ExerciseOcrAsync(reconnected, document, pageIds, title);
        await AssertSearchAsync(reconnected, imported, page, committed.TreeRevisionId, query);

        if (readOnlyProfile is not null)
        {
            await ExerciseReadOnlyAsync(readOnlyProfile, samplePdfPath, imported, page, committed.TreeRevisionId,
                query, write, preset);
        }
    }

    private static CatalogPeerSession AssertHandshake(RemoteLibrarySession remote, PeerTransport transport)
    {
        CatalogPeerSession descriptor = Assert.IsType<CatalogPeerSession>(transport.Descriptor);
        Assert.Equal(CatalogPeerProtocol.Version, descriptor.Version);
        Assert.Equal(remote.Identity, descriptor.Identity);
        Assert.True(Guid.TryParse(descriptor.HostInstanceId, out Guid host) && host != Guid.Empty);
        Assert.True(descriptor.HostEpoch > 0);
        return descriptor;
    }

    private static async Task<LibraryFileImportOutcome> ExerciseImportAsync(RemoteLibrarySession remote,
        RemoteLibraryConnectionProfile profile, string samplePdfPath)
    {
        byte[] pdf = await File.ReadAllBytesAsync(samplePdfPath);
        using HttpClient http = CreatePeerHttpClient(profile);
        // Keep the length and a well-formed digest, but change the bytes after computing that digest.
        byte[] corrupted = (byte[])pdf.Clone();
        corrupted[^1] ^= 1;
        using HttpRequestMessage badUpload = CreateUpload(remote.Identity.LibraryId, samplePdfPath, corrupted,
            Convert.ToHexStringLower(SHA256.HashData(pdf)));
        await AssertWireErrorAsync(http, badUpload, HttpStatusCode.BadRequest, LibraryImportErrors.HashMismatch);

        LibraryFileImportRequest request = new(samplePdfPath, Guid.CreateVersion7());
        LibraryFileImportOutcome imported = Require(await remote.Import.ImportFileAsync(request));
        Assert.False(imported.Reused);
        Assert.True(imported.PlacedInManagedRoot);
        Assert.Equal(LocalSourceDisposition.Unchanged, imported.SourceDisposition);
        Assert.Equal(3, imported.PageCount);
        Assert.Equal(imported, Require(await remote.Import.ImportFileAsync(request)));

        LibraryFileImportOutcome duplicate = Require(await remote.Import.ImportFileAsync(
            request with { OperationId = Guid.CreateVersion7() }));
        Assert.True(duplicate.Reused);
        Assert.Equal((imported.ItemId, imported.DocumentInstanceId), (duplicate.ItemId, duplicate.DocumentInstanceId));
        Assert.Equal(pdf, await File.ReadAllBytesAsync(samplePdfPath));
        AssertPathFree(imported);
        return imported;
    }

    private static async Task AssertImportNoticeAsync(ILibraryChangeSubscription changes,
        LibraryFileImportOutcome imported, CancellationToken cancellationToken)
    {
        await foreach (LibraryChangeNotice notice in changes.ReadAllAsync(cancellationToken))
        {
            Assert.Equal(imported.Watermark.LibraryId, notice.Watermark.LibraryId);
            Assert.True(notice.Kind is LibraryChangeKind.ItemsChanged or LibraryChangeKind.FullRefresh,
                notice.ErrorCode);
            if (notice.Watermark.LibraryRevision >= imported.Watermark.LibraryRevision &&
                (notice.Kind == LibraryChangeKind.FullRefresh || notice.ItemIds?.Contains(imported.ItemId) == true))
            {
                return;
            }
        }

        Assert.Fail("The change stream ended before reporting the upload.");
    }

    private static async Task<LibraryCatalogItem> ExerciseCatalogAsync(RemoteLibrarySession remote,
        LibraryFileImportOutcome imported)
    {
        LibraryCatalogPage page = Require(await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1)));
        HashSet<ItemId> seen = [];
        LibraryCatalogItem? match = null;
        // The fresh upload is near the front, even if other clients write while this run is in progress.
        for (int index = 0; index < 10; index++)
        {
            LibraryCatalogItem row = Assert.Single(page.Items);
            Assert.True(seen.Add(row.ItemId), "The catalog cursor repeated a row.");
            if (row.ItemId == imported.ItemId)
            {
                match = row;
            }

            if (!page.HasMore || (match is not null && index > 0))
            {
                break;
            }

            Assert.NotNull(page.NextCursor);
            page = Require(await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1, page.NextCursor)));
        }

        LibraryCatalogItem importedRow = Assert.IsType<LibraryCatalogItem>(match);
        LibraryCatalogItem found = await FindCatalogItemAsync(remote, imported.ItemId, importedRow.Title);
        Assert.Equal(imported.DocumentInstanceId, found.DocumentInstanceId);
        Assert.Equal(imported.PageCount, found.PageCount);
        AssertPathFree(importedRow);
        return importedRow;
    }

    private static async Task<LibraryCatalogItem> FindCatalogItemAsync(RemoteLibrarySession remote, ItemId item,
        string title)
    {
        BibliographicItemSearch search = new(null,
            [new BibliographicSearchFilter(BibliographicSearchFilterKeys.Title, title)]);
        LibraryCatalogPage matches = Require(await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(10,
            Search: search)));
        AssertPathFree(matches);
        LibraryCatalogItem row = Assert.Single(matches.Items, entry => entry.ItemId == item);
        Assert.Equal(title, row.Title);
        return row;
    }

    private static async Task<LibraryItemWriteRequest> ExerciseItemCasAsync(RemoteLibrarySession remote,
        LibraryFileImportOutcome imported, string originalTitle, string title)
    {
        LibraryItemReadRequest read = new(imported.ItemId);
        LibraryItemReadResult original = Require(await remote.ItemRead.ReadAsync(read));
        Assert.Equal(LibraryItemReadState.Active, original.State);
        LibraryItemMetadata metadata = Assert.IsType<LibraryItemMetadata>(original.Metadata);
        Assert.Equal(originalTitle, metadata.Title);
        LibraryItemDocumentLink primary = Assert.Single(original.Documents, link => link.IsPrimary);
        Assert.Equal(imported.DocumentInstanceId, primary.DocumentInstanceId);
        AssertPathFree(original);

        string yaml = ItemYaml(title);
        LibraryItemWriteRequest write = new(imported.ItemId, metadata.UpdatedAt, yaml,
            true, true);
        Assert.True(Require(await remote.ItemWrite.WriteAsync(write)).Committed);
        LibraryItemReadResult updated = Require(await remote.ItemRead.ReadAsync(read));
        LibraryItemMetadata updatedMetadata = Assert.IsType<LibraryItemMetadata>(updated.Metadata);
        Assert.Equal(title, updatedMetadata.Title);
        Assert.NotEqual(write.ExpectedUpdatedAt, updatedMetadata.UpdatedAt);

        Result<LibraryItemWriteResult> stale =
            await remote.ItemWrite.WriteAsync(write with { Yaml = ItemYaml("Stale write") });
        Assert.Equal(AppErrorCodes.Conflict, stale.ErrorCode);
        LibraryItemReadResult afterConflict = Require(await remote.ItemRead.ReadAsync(read));
        Assert.Equal(updatedMetadata.UpdatedAt, afterConflict.Metadata?.UpdatedAt);
        Assert.Equal(title, afterConflict.Metadata?.Title);
        return write with { ExpectedUpdatedAt = updatedMetadata.UpdatedAt };
    }

    private static string ItemYaml(string title)
    {
        return $"profile: patchouli-item-1\ncsl:\n  title: {JsonSerializer.Serialize(title)}\n";
    }

    private static async Task AssertMediaAsync(RemoteLibrarySession remote, DocumentInstanceId document, PageId page,
        int expectedPageCount)
    {
        Assert.Equal(expectedPageCount, Require(await remote.DocumentMedia.GetPageCountAsync(document)));
        DocumentPageGeometry geometry = Require(await remote.DocumentMedia.GetPageGeometryAsync(document, page));
        Assert.Equal((document, page, 0), (geometry.DocumentId, geometry.PageId, geometry.PageIndex));
        Assert.True(geometry.Width is > 0 && geometry.Height is > 0);

        DocumentPageImage image = Require(await remote.DocumentMedia.RenderPageAsync(
            new DocumentPageImageRequest(document, page, 72)));
        Assert.Equal((document, page, 72), (image.DocumentId, image.PageId, image.Dpi));
        Assert.True(image.WidthPixels > 0 && image.HeightPixels > 0 && image.Stride >= image.WidthPixels * 4);
        Assert.Equal(image.Stride * image.HeightPixels, image.BgraBytes.Length);
        Assert.True(HasRenderedContent(image), "The BGRA32 raster must contain opaque page content and background.");
    }

    private static bool HasRenderedContent(DocumentPageImage image)
    {
        ReadOnlySpan<byte> bytes = image.BgraBytes.Span;
        bool white = false;
        bool ink = false;
        for (int y = 0; y < image.HeightPixels; y++)
        {
            ReadOnlySpan<byte> row = bytes.Slice(y * image.Stride, image.WidthPixels * 4);
            for (int x = 0; x < row.Length; x += 4)
            {
                if (row[x + 3] == 255)
                {
                    white |= row[x] == 255 && row[x + 1] == 255 && row[x + 2] == 255;
                    ink |= row[x] < 200 || row[x + 1] < 200 || row[x + 2] < 200;
                }
            }

            if (white && ink)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(DocumentTreeRevision Head, PageEditSession Draft, DocumentBoxId Box)>
        CommitAndLosePageDraftAsync(RemoteLibrarySession remote, PeerTransport transport, DocumentInstanceId document,
            PageId page, string query)
    {
        IPageContentUseCases pages = remote.PageContent;
        PageContentRead read = new(document, page);
        PageEditStart edit = Require(await pages.BeginPageEditAsync(document, page));
        Assert.Equal(edit.Session.DraftRevisionId, edit.Baseline.RevisionId);
        Assert.Equal(read with { RevisionId = edit.Session.DraftRevisionId, EditSessionId = edit.Session.SessionId },
            edit.Baseline.Request);
        DocumentBox? logicalPage =
            edit.Baseline.Boxes.FirstOrDefault(box => box.BoxType == DocumentBoxType.LogicalPage);
        logicalPage ??= Require(await pages.InsertLogicalPageAsync(edit.Session.SessionId, null,
            new NormalizedBBox(0, 0, 1, 1)));
        TextBoxPayload originalText = new("First committed page edit");
        DocumentBox inserted = Require(await pages.DrawAndInsertLeafAsync(edit.Session.SessionId,
            new InsertLeafCommand(logicalPage.BoxId, null, DocumentBoxType.Text, null,
                new NormalizedBBox(.1, .1, .8, .1), originalText)));
        DocumentTreeRevision head = Require(await pages.CommitPageEditAsync(edit.Session.SessionId));
        Assert.Equal(edit.Session.DraftRevisionId, head.TreeRevisionId);
        PageContentSnapshot committed = Require(await pages.ReadAsync(read));
        Assert.Equal(head.TreeRevisionId, committed.RevisionId);
        Assert.Equal(originalText, Assert.Single(committed.Boxes, box => box.BoxId == inserted.BoxId).Payload);

        PageEditStart draft = Require(await pages.BeginPageEditAtRevisionAsync(document, page, head.TreeRevisionId));
        Assert.True(pages.IsSessionActive(draft.Session.SessionId));
        Require(await pages.UpdateLeafAsync(draft.Session.SessionId,
            new UpdateLeafCommand(inserted.BoxId, DocumentBoxType.Text, new TextBoxPayload(query))));
        PageContentSnapshot draftSnapshot = Require(await pages.ReadAsync(
            read with { RevisionId = draft.Session.DraftRevisionId, EditSessionId = draft.Session.SessionId }));
        Assert.Contains(draftSnapshot.Boxes, box => box.BoxId == inserted.BoxId &&
                                                    box.Payload is TextBoxPayload text && text.Markdown == query);
        Assert.True(pages.IsSessionActive(draft.Session.SessionId));

        // A transport failure on this client cancels its live page-owner stream across the wire.
        Task ownersEnded = Assert.IsType<RemotePageContentUseCases>(pages).OwnersEnded;
        transport.Cut();
        Assert.Equal(SessionErrorCodes.Disconnected, (await remote.Catalog.GetIdentityAsync()).ErrorCode);
        await ownersEnded.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(pages.IsSessionActive(draft.Session.SessionId));
        return (head, draft.Session, inserted.BoxId);
    }

    private static async Task<DocumentTreeRevision> RecoverAndCommitPageDraftAsync(RemoteLibrarySession remote,
        DocumentTreeRevision head, PageEditSession draft, DocumentBoxId box, string query)
    {
        IPageContentUseCases pages = remote.PageContent;
        PageContentRead read = new(draft.DocumentInstanceId, draft.PageId);
        PageContentSnapshot before = Require(await pages.ReadAsync(read));
        Assert.Equal(head.TreeRevisionId, before.RevisionId);
        Assert.DoesNotContain(before.Boxes, entry => entry.Payload is TextBoxPayload text && text.Markdown == query);

        IPeerPageDraftRecovery recovery = Assert.IsAssignableFrom<IPeerPageDraftRecovery>(pages);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        Result<PageEditStart> result = await recovery.RecoverPageEditAsync(draft.DocumentInstanceId, draft.PageId,
            draft.SessionId, head.TreeRevisionId, deadline.Token);
        // The old socket can finish closing after the replacement connection has completed its handshake.
        while (result.ErrorCode == PageEditConcurrencyErrors.StaleDraft)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
            result = await recovery.RecoverPageEditAsync(draft.DocumentInstanceId, draft.PageId,
                draft.SessionId, head.TreeRevisionId, deadline.Token);
        }

        PageEditStart recovered = Require(result);
        Assert.Equal(draft, recovered.Session);
        DocumentBox recoveredBox = Assert.Single(recovered.Baseline.Boxes, entry => entry.BoxId == box);
        Assert.Equal(new TextBoxPayload(query), recoveredBox.Payload);
        DocumentTreeRevision committed = Require(await pages.CommitPageEditAsync(draft.SessionId));
        Assert.Equal(draft.DraftRevisionId, committed.TreeRevisionId);
        Assert.Equal(head.TreeRevisionId, committed.ParentTreeRevisionId);
        PageContentSnapshot after = Require(await pages.ReadAsync(read));
        Assert.Equal(committed.TreeRevisionId, after.RevisionId);
        Assert.Equal(new TextBoxPayload(query), Assert.Single(after.Boxes, entry => entry.BoxId == box).Payload);
        return committed;
    }

    private static async Task<OcrPresetId> ExerciseOcrAsync(RemoteLibrarySession remote, DocumentInstanceId document,
        PageId[] pageIds, string title)
    {
        ILibraryOcrPresetUseCases presets = remote.OcrPresets;
        OcrPresetSelectionData previous = Require(await presets.ReadSelectionsAsync());
        IReadOnlyList<OcrPresetOptionData> options = Require(await presets.ListActivePresetsAsync());
        if (options.Count == 0)
        {
            Require(await presets.EnsureDefaultsAsync());
            options = Require(await presets.ListActivePresetsAsync());
        }

        OcrPresetId preset = OcrPresetId.Parse(options.First().PresetId);
        OcrPresetId? previousPreset = previous.DocumentPresetId is { } id ? OcrPresetId.Parse(id) : null;
        ILibraryOcrQueueUseCases queue = remote.OcrQueue;
        QueueReadData initial = Require(await queue.ReadAsync());
        QueueStatusData initialStatus = Assert.IsType<QueueStatusData>(initial.Status);
        bool wasPaused = initialStatus.PausedScopes.Contains("global:");
        OcrQueueTaskId? acceptedTask = null;
        Require(await presets.SaveSelectionAsync(OcrPresetScope.Document, preset));
        try
        {
            Assert.Equal(preset.ToString(), Require(await presets.ReadSelectionsAsync()).DocumentPresetId);
            Assert.Equal(preset, Require(await presets.ResolvePresetForScopeAsync(OcrPresetScope.Document)));
            Require(await queue.PauseAsync(OcrPauseScope.Global));
            try
            {
                DocumentOcrEnqueueResult accepted = Require(await queue.EnqueueDocumentOcrAsync(
                    new DocumentOcrEnqueueRequest(document)));
                acceptedTask = accepted.TaskId;
                Assert.Equal((document, preset, pageIds.Length),
                    (accepted.DocumentId, accepted.PresetId, accepted.PageCount));

                QueueReadData snapshot = Require(await queue.ReadAsync());
                Assert.Null(snapshot.StatusError);
                Assert.Null(snapshot.RowsError);
                QueueStatusData status = Assert.IsType<QueueStatusData>(snapshot.Status);
                Assert.Contains("global:", status.PausedScopes);
                Assert.True(status.Queued > 0);
                Assert.NotNull(snapshot.Rows);
                QueueRowData row = Assert.Single(snapshot.Rows, entry => entry.TaskId == accepted.TaskId);
                Assert.Equal(title, row.ItemTitle);
                IReadOnlyList<QueueTaskData> tasks = Require(await queue.ListTasksAsync());
                QueueTaskData task = Assert.Single(tasks, entry => entry.TaskId == accepted.TaskId);
                Assert.Equal((remote.Identity.LibraryId, document, preset),
                    (task.LibraryId, task.DocumentInstanceId, task.PresetId));
                Assert.Equal(OcrQueueTaskKind.Document, task.TaskKind);
                Assert.Equal(OcrQueueTaskState.Queued, task.State);
                Assert.Equal(pageIds, task.PageIds.ToArray());
            }
            finally
            {
                try
                {
                    if (acceptedTask is { } task)
                    {
                        Require(await queue.CancelTaskAsync(task));
                    }
                }
                finally
                {
                    if (!wasPaused)
                    {
                        Require(await queue.ResumeAsync(OcrPauseScope.Global));
                    }
                }
            }
        }
        finally
        {
            Require(await presets.SaveSelectionAsync(OcrPresetScope.Document, previousPreset));
        }

        return preset;
    }

    private static async Task AssertSearchAsync(RemoteLibrarySession remote, LibraryFileImportOutcome imported,
        PageId page, DocumentTreeRevisionId revision, string query)
    {
        LibraryFullTextSearchRequest request = new(query, imported.DocumentInstanceId, 1);
        LibrarySearchPage results = Require(await remote.Search.SearchAsync(request));
        Assert.InRange(results.Results.Count, 0, request.PageSize);
        Assert.True(results.NextCursor is null or { Length: <= LibrarySearchValidation.MaxCursorLength });
        AssertPathFree(results);
        foreach (SearchPageResult hit in results.Results)
        {
            Assert.Equal((imported.ItemId, imported.DocumentInstanceId, page),
                (hit.ItemId, hit.DocumentInstanceId, hit.PageId));
            Assert.InRange(hit.MatchedUnits.Count, 1, LibrarySearchValidation.MaxMatchesPerPage);
            Assert.Contains(hit.MatchedUnits,
                match => match.IsMatch && match.Text.Contains(query, StringComparison.Ordinal));
        }

        // The page edit marks the index stale. Committed evidence can be resolved before any index rebuild.
        EvidencePageText evidence = Require(await remote.Search.ResolveEvidenceAsync(
            new LibraryEvidenceRequest(imported.DocumentInstanceId, 1, revision)));
        Assert.Equal((imported.DocumentInstanceId, page, revision),
            (evidence.DocumentInstanceId, evidence.PageId, evidence.TreeRevisionId));
        Assert.Contains(query, evidence.Markdown);
        AssertPathFree(evidence);
    }

    private static async Task ExerciseReadOnlyAsync(RemoteLibraryConnectionProfile profile, string samplePdfPath,
        LibraryFileImportOutcome imported, PageId page, DocumentTreeRevisionId revision, string query,
        LibraryItemWriteRequest write, OcrPresetId preset)
    {
        await using RemoteLibrarySession remote = Require(await RemoteLibrarySession.ConnectAsync(profile));
        LibraryId library = remote.Identity.LibraryId;
        Assert.Equal(imported.Watermark.LibraryId, library);
        Assert.True(remote.Capabilities is
            {
                Catalog: true, DocumentMedia: true, Search: true, OcrPresets: true,
                ItemWrite: false, FileImport: false, PageContent: false
            }, $"Unexpected read-only capabilities: {remote.Capabilities}");
        await FindCatalogItemAsync(remote, imported.ItemId, "Remote peer E2E " + query);
        await AssertMediaAsync(remote, imported.DocumentInstanceId, page, imported.PageCount);
        await AssertSearchAsync(remote, imported, page, revision, query);
        IReadOnlyList<OcrPresetOptionData> presets = Require(await remote.OcrPresets.ListActivePresetsAsync());
        Assert.Contains(presets, option => option.PresetId == preset.ToString());
        Require(await remote.OcrPresets.ReadSelectionsAsync());

        Assert.Equal(SessionErrorCodes.CapabilityUnavailable, (await remote.ItemWrite.WriteAsync(write)).ErrorCode);
        Assert.Equal(SessionErrorCodes.CapabilityUnavailable,
            (await remote.PageContent.BeginPageEditAsync(imported.DocumentInstanceId, page)).ErrorCode);

        // Inspect the wire errors directly because the session maps HTTP 403 to authentication_failed.
        using HttpClient http = CreatePeerHttpClient(profile);
        using HttpRequestMessage upload =
            CreateUpload(library, samplePdfPath, await File.ReadAllBytesAsync(samplePdfPath));
        await AssertWireErrorAsync(http, upload, HttpStatusCode.Forbidden, "insufficient_scope");
        using HttpRequestMessage owner = new(HttpMethod.Get,
            $"{PeerPageContentProtocol.OwnerPath}?owner={Guid.NewGuid()}&library={library}");
        await AssertWireErrorAsync(http, owner, HttpStatusCode.Forbidden, "insufficient_scope");

        PeerItemMetadataWrite wireWrite = new(write.ItemId,
            write.ExpectedUpdatedAt.ToString("O", CultureInfo.InvariantCulture), write.Yaml,
            write.PreserveTags, write.PreserveCollections);
        (string Path, string Operation, object Payload)[] writes =
        [
            (PeerInteractionProtocol.ItemWritePath, "item", wireWrite),
            (PeerPageContentProtocol.Path, "begin", new PeerPageCall(Guid.NewGuid(), null,
                JsonSerializer.SerializeToElement(new PeerPageLocation(imported.DocumentInstanceId, page, revision),
                    CatalogPeerProtocol.Json))),
            (PeerOcrProtocol.QueuePath, "enqueue-document",
                new DocumentOcrEnqueueRequest(imported.DocumentInstanceId, preset)),
            (PeerOcrProtocol.PresetsPath, "save-selection", new PeerOcrPresetSelection(OcrPresetScope.Document, preset))
        ];
        foreach ((string path, string operation, object payload) in writes)
        {
            PeerInteractionRequest envelope = new(library, operation,
                JsonSerializer.SerializeToElement(payload, payload.GetType(), CatalogPeerProtocol.Json));
            using HttpRequestMessage request = new(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(envelope, options: CatalogPeerProtocol.Json)
            };
            await AssertWireErrorAsync(http, request, HttpStatusCode.Forbidden, "insufficient_scope");
        }
    }

    private static HttpClient CreatePeerHttpClient(RemoteLibraryConnectionProfile profile)
    {
        HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = new UriBuilder(profile.Endpoint) { Host = "127.0.0.1" }.Uri,
            Timeout = TimeSpan.FromSeconds(15)
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", profile.Credential);
        return http;
    }

    private static HttpRequestMessage CreateUpload(LibraryId library, string samplePdfPath, byte[] pdf,
        string? digest = null)
    {
        PeerPdfUploadMetadata metadata = new(library, Guid.CreateVersion7(), Path.GetFileName(samplePdfPath),
            pdf.Length,
            digest ?? Convert.ToHexStringLower(SHA256.HashData(pdf)));
        HttpRequestMessage upload = new(HttpMethod.Post, PeerPdfUploadProtocol.Path)
        {
            Content = new ByteArrayContent(pdf)
        };
        upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        upload.Headers.ExpectContinue = true;
        upload.Headers.Add(PeerPdfUploadProtocol.Header,
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(metadata, CatalogPeerProtocol.Json)));
        return upload;
    }

    private static async Task AssertWireErrorAsync(HttpClient http, HttpRequestMessage request,
        HttpStatusCode status, string errorCode)
    {
        using HttpResponseMessage response = await http.SendAsync(request);
        Assert.Equal(status, response.StatusCode);
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(errorCode, body.RootElement.GetProperty("errorCode").GetString());
    }

    private static void AssertPathFree<T>(T value)
    {
        AssertPathFree(JsonSerializer.SerializeToElement(value, CatalogPeerProtocol.Json));
    }

    private static void AssertPathFree(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    Assert.False(Regex.IsMatch(property.Name,
                            "(?:path|directory|file_?name|file_?asset_?id|storage_?root)$",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                        $"Storage field in peer DTO: {property.Name}");
                    AssertPathFree(property.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement element in value.EnumerateArray())
                {
                    AssertPathFree(element);
                }

                break;
            case JsonValueKind.String:
                Assert.DoesNotMatch(@"^(?:[a-zA-Z]:[\\/]|[/\\]|[Ff][Ii][Ll][Ee]:)", value.GetString()!);
                break;
        }
    }

    private static T Require<T>(Result<T> result)
    {
        Assert.True(result.IsSuccess, $"{result.ErrorCode}: {result.ErrorMessage}");
        return result.Value;
    }

    private static void Require(Result result)
    {
        Assert.True(result.IsSuccess, $"{result.ErrorCode}: {result.ErrorMessage}");
    }

    private sealed class PeerTransport
    {
        private int _cut;
        internal CatalogPeerSession? Descriptor { get; private set; }

        internal void Cut()
        {
            Interlocked.Exchange(ref _cut, 1);
        }

        internal HttpMessageHandler CreateHandler()
        {
            return new Handler(this);
        }

        private sealed class Handler(PeerTransport transport) : DelegatingHandler(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                if (Volatile.Read(ref transport._cut) != 0)
                {
                    throw new HttpRequestException("Test transport disconnected.");
                }

                HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
                if (request.RequestUri!.AbsolutePath == CatalogPeerProtocol.SessionPath && response.IsSuccessStatusCode)
                {
                    try
                    {
                        string body = await response.Content.ReadAsStringAsync(cancellationToken);
                        transport.Descriptor = JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                            body, CatalogPeerProtocol.Json)?.Value;
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }
                }

                return response;
            }
        }
    }
}
