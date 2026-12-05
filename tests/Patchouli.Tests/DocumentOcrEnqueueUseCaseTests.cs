using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Credentials;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

public sealed class DocumentOcrEnqueueUseCaseTests
{
    [Fact]
    public async Task Archived_stored_or_explicit_preset_fails_without_materializing_a_default()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        (DocumentInstanceId documentId, _) = await fixture.CreateDocumentAsync(2);
        OcrPresetId archived = await fixture.CreatePresetAsync("Archived OCR");
        (await fixture.Services.OcrSelections.SaveSelectionAsync(OcrScope.Document, archived))
            .IsSuccess.Should().BeTrue();
        (await fixture.Services.OcrPresets.ArchivePresetAsync(archived)).IsSuccess.Should().BeTrue();

        (await fixture.Port.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(documentId)))
            .ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (await fixture.Port.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(documentId, archived)))
            .ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (await fixture.Services.OcrPresets.ListPresetsAsync()).Value.Should().BeEmpty();
        (await fixture.Port.ListTasksAsync()).Value.Should().BeEmpty();
    }

    [Fact]
    public async Task Invalid_ids_priorities_and_ranges_do_not_materialize_presets_or_enqueue()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        (DocumentInstanceId documentId, _) = await fixture.CreateDocumentAsync(2);
        (DocumentInstanceId emptyDocumentId, _) = await fixture.CreateDocumentAsync(0);
        int presetCount = (await fixture.Services.OcrPresets.ListPresetsAsync()).Value.Count;
        DocumentOcrEnqueueRequest[] invalidRequests =
        [
            new(default),
            new(documentId, default(OcrPresetId)),
            new(documentId, Priority: (DocumentOcrPriority)99),
            new(documentId, PageRange: new DocumentOcrPageRange(-1, 1)),
            new(documentId, PageRange: new DocumentOcrPageRange(1, 0))
        ];
        foreach (DocumentOcrEnqueueRequest request in invalidRequests)
        {
            (await fixture.Port.EnqueueDocumentOcrAsync(request)).ErrorCode.Should().Be(AppErrorCodes.InvalidArgument);
        }

        (await fixture.Port.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(documentId,
            PageRange: new DocumentOcrPageRange(0, 2)))).ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (await fixture.Port.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(emptyDocumentId)))
            .ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (await fixture.Port.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(DocumentInstanceId.New())))
            .ErrorCode.Should().Be(AppErrorCodes.NotFound);
        (await fixture.Port.EnqueueDocumentOcrAsync(new DocumentOcrEnqueueRequest(documentId, OcrPresetId.New())))
            .ErrorCode.Should().Be(AppErrorCodes.NotFound);
        (await fixture.Services.OcrPresets.ListPresetsAsync()).Value.Should().HaveCount(presetCount);
        (await fixture.Port.ListTasksAsync()).Value.Should().BeEmpty();
        OcrQueueStatus status = (await fixture.Queue.GetQueueStatusAsync()).Value;
        status.Queued.Should().Be(0);
        status.Running.Should().Be(0);
    }

    [Fact]
    public async Task Explicit_preset_overrides_stored_selection_and_host_enqueues_the_requested_physical_pages()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        (DocumentInstanceId documentId, PageId[] pageIds) = await fixture.CreateDocumentAsync(3);
        OcrPresetId stored = await fixture.CreatePresetAsync("Stored OCR");
        OcrPresetId explicitId = await fixture.CreatePresetAsync("Explicit OCR");
        (await fixture.Services.OcrSelections.SaveSelectionAsync(OcrScope.Document, stored))
            .IsSuccess.Should().BeTrue();
        OcrPresetVersion version = (await fixture.Services.OcrPresets.GetCurrentVersionAsync(explicitId)).Value;

        Result<DocumentOcrEnqueueResult> result = await fixture.Port.EnqueueDocumentOcrAsync(
            new DocumentOcrEnqueueRequest(documentId, explicitId, DocumentOcrPriority.BatchCollection,
                new DocumentOcrPageRange(1, 2)));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        DocumentOcrEnqueueResult accepted = result.Value;
        accepted.Should().Be(new DocumentOcrEnqueueResult(accepted.TaskId, documentId, explicitId, 2));
        OcrQueueTask task = (await fixture.Queue.GetTaskAsync(accepted.TaskId)).Value;
        task.DocumentInstanceId.Should().Be(documentId);
        task.PresetId.Should().Be(explicitId);
        task.PresetVersionId.Should().Be(version.PresetVersionId);
        task.PageIds.Should().Equal(pageIds[1], pageIds[2]);
        task.TaskKind.Should().Be(OcrQueueTaskKind.Document);
        task.EngineId.Should().Be(OcrEngineIds.MinerU);
        task.AdapterKind.Should().Be(OcrAdapterKind.CloudApi);
        task.ProviderId.Should().Be(ProviderIds.MinerU);
        task.Priority.Should().Be(OcrQueuePriority.BatchCollection);
        (await fixture.Queue.GetQueueStatusAsync()).Value.IsRunning.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_explicit_preset_resolves_stored_selection_or_materializes_host_default(bool hasSelection)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        (DocumentInstanceId documentId, PageId[] pageIds) = await fixture.CreateDocumentAsync(2);
        OcrPresetId? stored = null;
        if (hasSelection)
        {
            stored = await fixture.CreatePresetAsync("Stored OCR");
            (await fixture.Services.OcrSelections.SaveSelectionAsync(OcrScope.Document, stored))
                .IsSuccess.Should().BeTrue();
        }

        using CancellationTokenSource requestLifetime = new();
        Result<DocumentOcrEnqueueResult> result = await fixture.Port.EnqueueDocumentOcrAsync(
            new DocumentOcrEnqueueRequest(documentId), requestLifetime.Token);
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        await requestLifetime.CancelAsync();

        OcrQueueTask task = (await fixture.Queue.GetTaskAsync(result.Value.TaskId)).Value;
        OcrPreset preset = (await fixture.Services.OcrPresets.ListPresetsAsync()).Value.Should()
            .ContainSingle().Subject;
        preset.PresetId.Should().Be(stored ?? result.Value.PresetId);
        task.PresetId.Should().Be(preset.PresetId);
        task.PageIds.Should().Equal(pageIds);
        task.EngineId.Should().Be(OcrEngineIds.MinerU);
        task.Priority.Should().Be(OcrQueuePriority.UserStartedDocument);
        (await fixture.Queue.GetQueueStatusAsync()).Value.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task Closed_and_unavailable_queue_ports_report_distinct_errors()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.Port.StopAdmissionAsync();
        DocumentOcrEnqueueRequest request = new(DocumentInstanceId.New());
        (await fixture.Port.EnqueueDocumentOcrAsync(request)).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);

        Result<DocumentOcrEnqueueResult> unavailable =
            await UnavailableOcrQueue.Instance.EnqueueDocumentOcrAsync(request);
        unavailable.ErrorCode.Should().Be(SessionErrorCodes.CapabilityUnavailable);
        unavailable.ErrorMessage.Should().Be("OCR queue operations are not delivered by this session.");
    }

    private sealed class Fixture(string root, HostServices services) : IAsyncDisposable
    {
        public HostServices Services { get; } = services;
        public LocalLibraryOcrQueueUseCases Port { get; } = new(services);
        public IOcrQueueScheduler Queue { get; } = ((QueuedOcrRunCoordinator)services.Ocr).Queue;

        public static async Task<Fixture> CreateAsync()
        {
            string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
                $"patchouli-document-ocr-enqueue-{Guid.NewGuid():N}")).FullName;
            string database = Path.Combine(root, "runtime.sqlite");
            PatchouliAppSettings settings = PatchouliAppSettings.Default();
            HostServices services = await HostServices.CreateAsync(database, settings with
            {
                Runtime = settings.Runtime with
                {
                    RuntimeDatabasePath = database,
                    DefaultSyncRoot = Path.Combine(root, "sync"),
                    DefaultStagingRoot = Path.Combine(root, "staging"),
                    LogDirectory = Path.Combine(root, "logs")
                }
            }, Path.Combine(root, "settings.json"), appPaths: new TestAppPaths(root));
            Fixture fixture = new(root, services);
            try
            {
                (await services.Library.CreateLibraryAsync("Document OCR enqueue")).IsSuccess.Should().BeTrue();
                // Preserve the accepted task so we can inspect routing without invoking an OCR engine.
                (await fixture.Queue.PauseAsync(OcrPauseScope.Global)).IsSuccess.Should().BeTrue();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task<(DocumentInstanceId DocumentId, PageId[] PageIds)> CreateDocumentAsync(int pageCount)
        {
            Result<ItemMetadata> item =
                await Services.Items.CreateItemAsync("document", "OCR enqueue");
            DocumentInstance document = (await Services.Documents.AttachDocumentInstanceAsync(item.Value.ItemId, null,
                DocumentInstanceType.PrimaryScan)).Value;
            PageId[] pageIds = new PageId[pageCount];
            for (int index = 0; index < pageCount; index++)
            {
                pageIds[index] = (await Services.Pages.CreatePageAsync(document.DocumentInstanceId, index, null,
                    null, null, 0, CoordinateBasis.NormalizedPage, null, null, "test", null)).Value.PageId;
            }

            return (document.DocumentInstanceId, pageIds);
        }

        public async Task<OcrPresetId> CreatePresetAsync(string name)
        {
            return (await Services.OcrPresets.CreatePresetAsync(name, null, OcrEngineIds.MinerU,
                OcrModelIds.MinerUDefault, null, "{}", true)).Value.PresetId;
        }

        public async ValueTask DisposeAsync()
        {
            await Port.StopAdmissionAsync();
            await Services.ShutdownAsync();
            TestTempFileCleanup.DeleteDirectoryForcingExtensionUnload(root);
        }
    }
}
