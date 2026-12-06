using System.Net;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Remote;
using Patchouli.Ocr;
using Patchouli.Remote;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

public sealed class RemoteOcrLoopbackTests
{
    private const string DocumentTitle = "Remote OCR document";
    private const string PresetName = "Loopback OCR preset";

    [Fact]
    public async Task Remote_selection_drives_whole_document_enqueue_and_queue_queries()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        (DocumentInstanceId documentId, PageId[] pageIds) = await CreateDocumentAsync(peer);
        OcrPresetId presetId = await CreatePresetAsync(peer);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();

        (await remote.Catalog.GetIdentityAsync()).IsSuccess.Should().BeTrue();
        remote.Capabilities.OcrPresets.Should().BeTrue();
        remote.Capabilities.OcrQueue.Should().BeTrue();

        Result<IReadOnlyList<OcrPresetOptionData>> presets = await remote.OcrPresets.ListActivePresetsAsync();
        presets.IsSuccess.Should().BeTrue(presets.ErrorCode);
        presets.Value.Should().Contain(new OcrPresetOptionData(presetId.ToString(), PresetName));
        (await remote.OcrPresets.SaveSelectionAsync(OcrPresetScope.Document, presetId)).IsSuccess.Should().BeTrue();
        (await remote.OcrPresets.ReadSelectionsAsync()).Value.DocumentPresetId.Should().Be(presetId.ToString());
        (await peer.Session.UseCases.OcrPresets.ReadSelectionsAsync()).Value.DocumentPresetId.Should()
            .Be(presetId.ToString());
        (await remote.OcrPresets.ResolvePresetForScopeAsync(OcrPresetScope.Document)).Value.Should().Be(presetId);

        // Pause dispatch before submitting so the test can inspect the accepted task without running an OCR engine.
        (await remote.OcrQueue.PauseAsync(OcrPauseScope.Global)).IsSuccess.Should().BeTrue();
        Result<DocumentOcrEnqueueResult> accepted =
            await remote.OcrQueue.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(documentId));
        accepted.IsSuccess.Should().BeTrue(accepted.ErrorCode);
        DocumentOcrEnqueueResult queued = accepted.Value;
        queued.DocumentId.Should().Be(documentId);
        queued.PresetId.Should().Be(presetId);
        queued.PageCount.Should().Be(pageIds.Length);

        Result<QueueReadData> snapshot = await remote.OcrQueue.ReadAsync();
        snapshot.IsSuccess.Should().BeTrue(snapshot.ErrorCode);
        snapshot.Value.StatusError.Should().BeNull();
        snapshot.Value.RowsError.Should().BeNull();
        QueueStatusData status = snapshot.Value.Status!;
        status.IsRunning.Should().BeTrue();
        status.Queued.Should().Be(1);
        status.PausedScopes.Should().Contain("global:");
        QueueRowData row = snapshot.Value.Rows!.Should().ContainSingle().Subject;
        row.TaskId.Should().Be(queued.TaskId);
        row.ItemTitle.Should().Be(DocumentTitle);
        row.PageCount.Should().Be(pageIds.Length);

        Result<IReadOnlyList<QueueTaskData>> tasks = await remote.OcrQueue.ListTasksAsync();
        tasks.IsSuccess.Should().BeTrue(tasks.ErrorCode);
        QueueTaskData task = tasks.Value.Should().ContainSingle().Subject;
        task.TaskId.Should().Be(queued.TaskId);
        task.LibraryId.Should().Be(remote.Identity.LibraryId);
        task.DocumentInstanceId.Should().Be(documentId);
        task.PresetId.Should().Be(presetId);
        task.TaskKind.Should().Be(OcrQueueTaskKind.Document);
        task.State.Should().Be(OcrQueueTaskState.Queued);
        task.PageIds.Should().Equal(pageIds);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Read_grant_can_query_but_cannot_enqueue_or_materialize_presets()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        (DocumentInstanceId documentId, _) = await CreateDocumentAsync(peer);
        OcrPresetId presetId = await CreatePresetAsync(peer);
        CatalogPeerCredentialGrant grant =
            await peer.Server.IssueCredentialAsync(CatalogPeerScope.Read, TimeSpan.FromHours(1));
        string readToken = grant.TakeSecret()!;
        Result<RemoteLibrarySession> connection = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, readToken), peer.Transport);
        connection.IsSuccess.Should().BeTrue(connection.ErrorCode);
        await using RemoteLibrarySession read = connection.Value;

        read.Capabilities.OcrQueue.Should().BeTrue();
        read.Capabilities.OcrPresets.Should().BeTrue();
        IReadOnlyList<OcrPresetOptionData> presets = (await read.OcrPresets.ListActivePresetsAsync()).Value;
        presets.Should().Contain(new OcrPresetOptionData(presetId.ToString(), PresetName));
        OcrPresetSelectionData selections = (await read.OcrPresets.ReadSelectionsAsync()).Value;
        (await read.OcrQueue.ReadAsync()).IsSuccess.Should().BeTrue();
        (await read.OcrQueue.ListTasksAsync()).Value.Should().BeEmpty();

        DocumentOcrEnqueueRequest enqueue = new(documentId, presetId);
        foreach ((string path, string operation, object payload) in new (string, string, object)[]
                 {
                     (PeerOcrProtocol.QueuePath, "enqueue-document", enqueue),
                     (PeerOcrProtocol.PresetsPath, "ensure-defaults", new { }),
                     (PeerOcrProtocol.PresetsPath, "resolve", new PeerOcrPresetScope(OcrPresetScope.Document)),
                     (PeerOcrProtocol.PresetsPath, "save-selection",
                         new PeerOcrPresetSelection(OcrPresetScope.Document, presetId))
                 })
        {
            PeerInteractionRequest request = new(read.Identity.LibraryId, operation,
                JsonSerializer.SerializeToElement(payload, payload.GetType(), CatalogPeerProtocol.Json));
            RemoteCatalogSessionTests.Wire response = await peer.SendAsync(HttpMethod.Post, path, request, readToken);
            response.Status.Should().Be((int)HttpStatusCode.Forbidden);
            JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(response.Body, CatalogPeerProtocol.Json)!
                .ErrorCode.Should().Be("insufficient_scope");
        }

        (await read.OcrPresets.ListActivePresetsAsync()).Value.Should().BeEquivalentTo(presets);
        (await read.OcrPresets.ReadSelectionsAsync()).Value.Should().Be(selections);
        (await read.OcrQueue.ListTasksAsync()).Value.Should().BeEmpty();

        await using RemoteLibrarySession all = await peer.ConnectAsync();
        (await all.OcrQueue.PauseAsync(OcrPauseScope.Global)).IsSuccess.Should().BeTrue();
        Result<DocumentOcrEnqueueResult> accepted = await all.OcrQueue.EnqueueDocumentOcrAsync(enqueue);
        accepted.IsSuccess.Should().BeTrue(accepted.ErrorCode);
        QueueTaskData task = (await read.OcrQueue.ListTasksAsync()).Value.Should().ContainSingle().Subject;
        task.TaskId.Should().Be(accepted.Value.TaskId);
        peer.ScanBodies(readToken);
    }

    private static async Task<(DocumentInstanceId DocumentId, PageId[] PageIds)> CreateDocumentAsync(
        RemoteCatalogSessionTests.Peer peer)
    {
        ItemMetadata item = (await peer.Session.Services.Items.CreateItemAsync("document", DocumentTitle)).Value;
        DocumentInstance document = (await peer.Session.Services.Documents.AttachDocumentInstanceAsync(item.ItemId,
            null, DocumentInstanceType.PrimaryScan)).Value;
        PageId[] pageIds = new PageId[2];
        for (int index = 0; index < pageIds.Length; index++)
        {
            pageIds[index] = (await peer.Session.Services.Pages.CreatePageAsync(document.DocumentInstanceId, index,
                null, null, null, 0, CoordinateBasis.NormalizedPage, null, null, "test", null)).Value.PageId;
        }

        return (document.DocumentInstanceId, pageIds);
    }

    private static async Task<OcrPresetId> CreatePresetAsync(RemoteCatalogSessionTests.Peer peer)
    {
        Result<OcrPreset> preset = await peer.Session.Services.OcrPresets.CreatePresetAsync(PresetName, null,
            OcrEngineIds.MinerU, OcrModelIds.MinerUDefault, null, "{}", true);
        preset.IsSuccess.Should().BeTrue(preset.ErrorCode);
        return preset.Value.PresetId;
    }
}
