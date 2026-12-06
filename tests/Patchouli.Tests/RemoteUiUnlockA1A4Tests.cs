using System.Reactive.Concurrency;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Reactive.Testing;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Capture;
using Patchouli.Core.Csl;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Ocr;
using Patchouli.UI;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Core;
using Patchouli.UseCases;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Ocr;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class RemoteUiUnlockA1A4Tests(AvaloniaSharedSessionFixture headless)
{
    [Fact]
    public async Task Remote_queue_reads_pauses_resumes_retries_and_clears_without_acquiring_device_services()
    {
        await headless.Session.Dispatch(async () =>
        {
            OcrQueuePageContractTests.MemoryQueue queue = new();
            ILibraryUseCases useCases = new RemoteQueueCases(queue);
            using OcrQueuePageContractTests.FakeOwner owner = new();
            using OcrQueueViewModel page = new(() => Task.FromResult(useCases), owner,
                new TestScheduler(), ImmediateScheduler.Instance);
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));

            page.StartObserving();
            await page.RefreshAsync().WaitAsync(timeout.Token);
            Assert.Equal("failed", Assert.Single(page.FinishedTaskRows).State);

            await page.PauseGlobalCommand.ExecuteAsync().WaitAsync(timeout.Token);
            Assert.True(page.IsGloballyPaused);
            await page.ResumeGlobalCommand.ExecuteAsync().WaitAsync(timeout.Token);
            Assert.False(page.IsGloballyPaused);
            await page.RetryFailedCommand.ExecuteAsync().WaitAsync(timeout.Token);
            Assert.Equal("queued", Assert.Single(page.ActiveTaskRows).State);
            await page.ClearFinishedCommand.ExecuteAsync().WaitAsync(timeout.Token);
            Assert.Empty(page.FinishedTaskRows);

            Assert.Equal(new[] { "pause:global", "resume:global", "retry", "clear" }, queue.Commands);
            Assert.Equal(0, owner.DeviceAcquires);
            Assert.Empty(owner.Errors);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Remote_main_menu_opens_queue_refreshes_presets_enqueues_OCR_searches_and_copies_CSL()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        const string title = "Remote UI bibliography";
        const string presetName = "Remote UI OCR preset";
        ItemMetadata item = (await peer.Session.Services.Items.CreateItemAsync("book", title)).Value;
        DocumentInstance document = (await peer.Session.Services.Documents.AttachDocumentInstanceAsync(item.ItemId,
            null, DocumentInstanceType.PrimaryScan)).Value;
        Assert.True((await peer.Session.Services.Pages.CreatePageAsync(document.DocumentInstanceId, 0,
            null, null, null, 0, CoordinateBasis.NormalizedPage, null, null, "test", null)).IsSuccess);
        OcrPresetId presetId = (await peer.Session.Services.OcrPresets.CreatePresetAsync(presetName, null,
            OcrEngineIds.MinerU, OcrModelIds.MinerUDefault, null, "{}", true)).Value.PresetId;
        Assert.True((await peer.Session.UseCases.OcrPresets.SaveSelectionAsync(OcrPresetScope.Document, presetId))
            .IsSuccess);
        Assert.True((await peer.Session.UseCases.OcrQueue.PauseAsync("global")).IsSuccess);
        await ConfigureCitationStyleAsync(peer.Session.Services.CslStore);

        RemoteLibraryConnectionProfile profile = new(peer.Server.Endpoint!, peer.Token);
        using TemporaryAppSettingsFile settings = new();
        string databasePath = settings.CreateDatabasePath("remote-ui-a1-a4");
        string settingsPath = settings.Path;
        await headless.Session.Dispatch(async () =>
        {
            RecordingClipboard clipboard = new();
            await using MainWindowViewModel main = new(clipboard, settingsPath: settingsPath)
            {
                RuntimeDatabasePath = databasePath
            };
            await main.OpenRemoteLibraryAsync(profile);
            Assert.True(main.IsRemoteSession);
            MainWindow window = new(main);
            window.Show();
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
                CancellationToken token = timeout.Token;
                await main.Shell.RefreshAsync().WaitAsync(token);
                main.Shell.SelectedItem = main.Shell.Items.Single(row => row.ItemId == item.ItemId.ToString());
                Dispatcher.UIThread.RunJobs();

                Menu menu = window.FindControl<Menu>("MainMenu")!;
                MenuItem queueEntry = MenuEntry(MenuEntry(menu, "书库"), "任务队列");
                MenuItem processing = MenuEntry(menu, "文献加工");
                MenuItem search = MenuEntry(menu, "搜索");
                Assert.True(queueEntry.IsEffectivelyEnabled);
                Assert.True(processing.IsEffectivelyEnabled);
                Assert.True(search.IsEffectivelyEnabled);

                processing.SetCurrentValue(MenuItem.IsSubMenuOpenProperty, true);
                IReadOnlyList<OcrPresetMenuEntryViewModel> presets = main.DocumentOcrPresetMenuEntries;
                await WaitUntilAsync(() => presets.Any(entry => entry.Header == presetName), token);
                Assert.True(Assert.Single(presets, entry => entry.Header == presetName).IsSelected);
                processing.SetCurrentValue(MenuItem.IsSubMenuOpenProperty, false);
                MenuItem enqueue = MenuEntry(processing, "运行 OCR");
                Assert.True(enqueue.IsEffectivelyEnabled);
                await Assert.IsType<AsyncCommand>(enqueue.Command).ExecuteAsync().WaitAsync(token);

                MenuItem copy = MenuEntry(MenuEntry(menu, "题录"), main.CopyCslBibliographyDescriptor.Label);
                Assert.True(copy.IsEffectivelyEnabled);
                Assert.Same(main.CopyCslBibliographyDescriptor, copy.Command);
                ILibraryUseCases useCases = await main.UseCasesAsync();
                Result<IReadOnlyList<QueueTaskData>> queued = await useCases.OcrQueue.ListTasksAsync(token);
                Assert.True(queued.IsSuccess, queued.ErrorMessage);
                QueueTaskData task = Assert.Single(queued.Value);
                Assert.Equal(document.DocumentInstanceId, task.DocumentInstanceId);
                Assert.Equal(presetId, task.PresetId);
                ICitationUseCases citations = useCases.Citations;
                Result<CslRenderResult> expected = await citations.RenderBibliographyAsync(
                    new CslRenderRequest([item.ItemId]), token);
                Assert.True(expected.IsSuccess, expected.ErrorMessage);
                await Assert.IsType<UiCommandDescriptor>(copy.Command).ExecuteAsync().WaitAsync(token);
                Assert.Contains(title, expected.Value.RenderedText);
                Assert.Equal(expected.Value.RenderedText, await clipboard.GetTextAsync());

                await Assert.IsType<AsyncCommand>(queueEntry.Command).ExecuteAsync().WaitAsync(token);
                Assert.Equal(WorkspaceTabKind.OcrQueue, main.ActiveTab?.Kind);
                OcrQueueViewModel page = main.OcrQueue;
                await WaitUntilAsync(() => page.ActiveTaskRows.Count > 0, token);
                Assert.Equal(title, Assert.Single(page.ActiveTaskRows).DocumentTitle);
                Assert.True(page.IsGloballyPaused);

                MenuItem bibliographic = MenuEntry(search, main.ToolbarSearchModeOptions[0].Label);
                MenuItem fullText = MenuEntry(search, main.ToolbarSearchModeOptions[1].Label);
                Assert.True(bibliographic.IsEffectivelyEnabled);
                Assert.True(fullText.IsEffectivelyEnabled);
                bibliographic.Command!.Execute(bibliographic.CommandParameter);
                Assert.True(main.IsToolbarBibliographicSearch);
                fullText.Command!.Execute(fullText.CommandParameter);
                Assert.True(main.IsToolbarFullTextSearch);
                main.ToolbarSearchQuery = title;
                await Assert.IsType<AsyncCommand>(MenuEntry(search, "执行搜索").Command).ExecuteAsync().WaitAsync(token);
                Assert.Equal(WorkspaceTabKind.SearchResults, main.ActiveTab?.Kind);
                Assert.False(File.Exists(databasePath));
            }
            finally
            {
                window.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    private static MenuItem MenuEntry(ItemsControl menu, string header)
    {
        return Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, header));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        while (!predicate())
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    private static async Task ConfigureCitationStyleAsync(ICslStyleStore styles)
    {
        const string styleId = "remote-ui-csl";
        const string styleUrl = "https://example.test/styles/remote-ui-csl";
        const string xml = """
                           <style xmlns="http://purl.org/net/xbiblio/csl" class="in-text" version="1.0">
                             <info><title>Remote UI CSL</title><id>https://example.test/styles/remote-ui-csl</id></info>
                             <citation><layout><text variable="title"/></layout></citation>
                             <bibliography><layout><text variable="title"/></layout></bibliography>
                           </style>
                           """;
        Result<CslStyle> installed = await styles.InstallStyleAsync(
            new CslCatalogStyle(styleId, "Remote UI CSL", styleUrl, "test"), xml);
        Assert.True(installed.IsSuccess, installed.ErrorMessage);
        Result<CslSettings> saved = await styles.SaveSettingsAsync(styleId, "en-US");
        Assert.True(saved.IsSuccess, saved.ErrorMessage);
    }

    private sealed class RemoteQueueCases(ILibraryOcrQueueUseCases queue) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => LibrarySessionKind.Remote;
        public LibrarySessionCapabilities Capabilities => new(false, false, OcrQueue: true);
        public ILibraryOcrQueueUseCases OcrQueue => queue;
        public ICitationUseCases Citations => throw new NotSupportedException();
        public IWebCaptureService Capture => throw new NotSupportedException();
        public UseCases.Catalog.ILibraryCatalogUseCases Catalog => throw new NotSupportedException();
    }

    private sealed class RecordingClipboard : IClipboardService
    {
        private string? _text;

        public Task SetTextAsync(string text)
        {
            _text = text;
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync()
        {
            return Task.FromResult(_text);
        }
    }
}
