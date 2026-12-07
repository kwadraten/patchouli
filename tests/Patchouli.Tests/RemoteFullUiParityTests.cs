using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Dialogs;
using Patchouli.UI.ViewModels.Editor;
using Patchouli.UseCases.Import;
using Patchouli.UseCases.Search;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class RemoteFullUiParityTests(AvaloniaSharedSessionFixture headless)
{
    [Fact]
    public async Task Remote_sidebar_filters_and_inspector_edit_peer_taxonomy()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        Assert.True((await peer.Session.UseCases.Taxonomy.SetTagPinnedAsync("red", true)).IsSuccess);
        RemoteLibraryConnectionProfile profile = new(peer.Server.Endpoint!, peer.Token);
        CollectionId groupId = peer.Group;
        await headless.Session.Dispatch(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            await using MainWindowViewModel main = new(settingsPath: settings.Path, autoStartMcpServer: false,
                dialogs: new NamePrompt("新建集合", "UI collection"))
            {
                RuntimeDatabasePath = settings.CreateDatabasePath("remote-taxonomy-ui")
            };
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            CancellationToken token = timeout.Token;
            await main.OpenRemoteLibraryAsync(profile).WaitAsync(token);
            await main.ShowLibraryCommand.ExecuteAsync().WaitAsync(token);
            LibraryShellViewModel shell = main.Shell;
            await shell.RefreshItemsAsync().WaitAsync(token);
            await WaitUntilAsync(() => shell.Sidebar.Collections.Count == 1 && !shell.IsRefreshingItems, token);
            Assert.True(main.IsRemoteSession);

            LibrarySidebarViewModel sidebar = shell.Sidebar;
            TagListItemViewModel red = Assert.Single(sidebar.Tags, tag => tag.Name == "red");
            Assert.True(red.IsPinned);
            Assert.Equal(2, red.Count);
            Assert.Equal(2, Assert.Single(sidebar.Tags, tag => tag.IsNoTagEntry).Count);
            CollectionListItemViewModel group = Assert.Single(sidebar.Collections);
            Assert.Equal(groupId, group.CollectionId);
            Assert.Equal("Group", group.Name);
            Assert.Equal(1, group.ItemCount);

            sidebar.ToggleTagSelection(red);
            await WaitUntilAsync(() => shell.Items.Count == 2 && !shell.IsRefreshingItems, token);
            Assert.Equal(new[] { "Beta", "Gamma" }, shell.Items.Select(item => item.Title).Order().ToArray());
            sidebar.ClearTagSelection();
            sidebar.SelectedNavigationItem = group;
            await WaitUntilAsync(() => shell.Items.Count == 1 && !shell.IsRefreshingItems, token);
            LibraryItemViewModel gamma = Assert.Single(shell.Items);
            Assert.Equal("Gamma", gamma.Title);
            shell.SelectedItem = gamma;
            shell.SetSelectedItems([gamma]);
            ItemInspectorViewModel inspector = shell.Inspector;
            await WaitUntilAsync(() => inspector.Title == "Gamma" && inspector.Collections.Count == 1, token);
            Assert.Equal("Group", Assert.Single(inspector.Collections).Name);
            Assert.Equal(new[] { "blue", "red" }, inspector.Tags.Select(tag => tag.Name).ToArray());

            await sidebar.CreateCollectionCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => sidebar.Collections.Any(collection => collection.Name == "UI collection"),
                token);
            CollectionListItemViewModel created = Assert.Single(sidebar.Collections,
                collection => collection.Name == "UI collection");
            await created.AddToSelectionCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => inspector.Collections.Any(collection => collection.Name == "UI collection"),
                token);

            Assert.True(inspector.ToggleTagEditorCommand.CanExecute(null));
            inspector.ToggleTagEditorCommand.Execute(null);
            inspector.NewTagName = "ui-edit";
            Assert.True(inspector.AddTagCommand.CanExecute(null));
            await inspector.AddTagCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => inspector.Tags.Any(tag => tag.Name == "ui-edit") &&
                                       sidebar.Tags.Any(tag => tag.Name == "ui-edit" && tag.Count == 1), token);
            InspectorTagViewModel added = Assert.Single(inspector.Tags, tag => tag.Name == "ui-edit");
            Assert.True(added.RemoveCommand.CanExecute(null));
            await added.RemoveCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => inspector.Title == "Gamma" && inspector.Tags.Count == 2 &&
                                       sidebar.Tags.All(tag => tag.Name != "ui-edit"), token);

            sidebar.SelectedNavigationItem = Assert.Single(sidebar.Collections,
                collection => collection.CollectionId == created.CollectionId);
            await WaitUntilAsync(() => !shell.IsRefreshingItems && shell.Items.Count == 1, token);
            Assert.Equal("Gamma", Assert.Single(shell.Items).Title);
            Select(shell, Assert.Single(shell.Items).ItemId);
            await shell.RemoveSelectedItemsFromCurrentCollectionCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => shell.Items.Count == 0 && !shell.IsRefreshingItems, token);
            Assert.Equal(0, Assert.Single(sidebar.Collections,
                collection => collection.CollectionId == created.CollectionId).ItemCount);
            Assert.False(File.Exists(main.RuntimeDatabasePath));
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Remote_item_commands_create_trash_restore_export_copy_and_import_text()
    {
        BiblatexHelperTestSupport.RequireStagedHelperPath();
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        RemoteLibraryConnectionProfile profile = new(peer.Server.Endpoint!, peer.Token);
        const string title = "Created by the remote desktop";
        const string importedTitle = "Imported from client BibLaTeX";
        await headless.Session.Dispatch(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            string root = Path.GetDirectoryName(settings.Path)!;
            BiblatexFiles files = new(Path.Combine(root, "input.bib"), Path.Combine(root, "output.bib"));
            await File.WriteAllTextAsync(files.Input, """
                                                      @book{remote-ui-import,
                                                        title = {Imported from client BibLaTeX},
                                                        author = {Lovelace, Ada},
                                                        date = {1843}
                                                      }
                                                      """);
            RecordingClipboard clipboard = new();
            await using MainWindowViewModel main = new(clipboard, dialogs: new NamePrompt("新建题录", title),
                filePicker: files, settingsPath: settings.Path, autoStartMcpServer: false)
            {
                RuntimeDatabasePath = settings.CreateDatabasePath("remote-lifecycle-ui")
            };
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(25));
            CancellationToken token = timeout.Token;
            await main.OpenRemoteLibraryAsync(profile).WaitAsync(token);
            await main.ShowLibraryCommand.ExecuteAsync().WaitAsync(token);
            LibraryShellViewModel shell = main.Shell;
            await shell.RefreshItemsAsync().WaitAsync(token);

            Assert.True(shell.CreateItemMenuCommand.CanExecute(null));
            await shell.CreateItemMenuCommand.ExecuteAsync().WaitAsync(token);
            ItemEditorViewModel editor = Assert.IsType<ItemEditorViewModel>(main.ActiveTab?.Content);
            Assert.Equal(title, editor.Title);
            string createdId = editor.ItemIdText;

            await main.ShowLibraryCommand.ExecuteAsync().WaitAsync(token);
            Select(shell, createdId);
            await shell.DeleteSelectedItemsCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => shell.Items.All(item => item.ItemId != createdId), token);
            await shell.Sidebar.SelectTrashCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => shell.Items.Any(item => item.ItemId == createdId) && !shell.IsRefreshingItems,
                token);
            Assert.True(shell.Sidebar.IsTrashSelected);
            Select(shell, createdId);
            await shell.RestoreSelectedItemsCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => shell.Items.All(item => item.ItemId != createdId), token);
            await shell.Sidebar.SelectActiveCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => shell.Items.Any(item => item.ItemId == createdId) && !shell.IsRefreshingItems,
                token);

            string bookId = Assert.Single(shell.Items, item => item.Title == "Alpha").ItemId;
            Select(shell, bookId);
            await main.ExportBiblatexCommand.ExecuteAsync().WaitAsync(token);
            Assert.True(File.Exists(files.Output), $"ExportBiblatex did not write file; main.Status='{main.Status}'");
            string exported = await File.ReadAllTextAsync(files.Output, token);
            Assert.Contains("Alpha", exported);
            await main.CopyBiblatexCommand.ExecuteAsync().WaitAsync(token);
            Assert.Equal(exported, await clipboard.GetTextAsync());
            await main.ImportBiblatexBatchCommand.ExecuteAsync().WaitAsync(token);
            await WaitUntilAsync(() => shell.Items.Any(item => item.Title == importedTitle), token);
            Assert.False(File.Exists(main.RuntimeDatabasePath));
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Remote_toolbar_document_search_stays_scoped_to_the_active_pdf()
    {
        const string query = "parityscopedneedle";
        await using RemotePdfImportTests.Fixture fixture = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession importer = await fixture.ConnectAsync();
        LibraryFileImportOutcome imported = Require(await importer.Import.ImportFileAsync(
            new LibraryFileImportRequest(fixture.Source, Guid.CreateVersion7())));
        HostServices services = fixture.Peer.Session.Services;
        Page page = Require(await services.Pages.ListPagesAsync(imported.DocumentInstanceId))
            .Single(entry => entry.PageIndex == 1);
        await IndexTextAsync(services, page, query + " in the open PDF");

        ItemMetadata other = Require(await services.Items.CreateItemAsync("book", "Other indexed document"));
        DocumentInstance decoy = Require(await services.Documents.AttachDocumentInstanceAsync(other.ItemId, null,
            DocumentInstanceType.PrimaryScan, makePrimary: true));
        Page otherPage = Require(await services.Pages.CreatePageAsync(decoy.DocumentInstanceId, 0, null, null, null, 0,
            CoordinateBasis.NormalizedPage, null, null, "test", null));
        await IndexTextAsync(services, otherPage, query + " in another document");
        LibrarySearchPage global = Require(await importer.Search.SearchAsync(new LibraryFullTextSearchRequest(query)));
        Assert.Contains(global.Results, hit => hit.DocumentInstanceId == decoy.DocumentInstanceId);
        Assert.Contains(global.Results, hit => hit.DocumentInstanceId == imported.DocumentInstanceId);

        RemoteLibraryConnectionProfile profile = new(fixture.Server.Endpoint!, fixture.Token);
        await headless.Session.Dispatch(async () =>
        {
            using TemporaryAppSettingsFile settings = new();
            await using MainWindowViewModel main = new(settingsPath: settings.Path, autoStartMcpServer: false)
            {
                RuntimeDatabasePath = settings.CreateDatabasePath("remote-document-search-ui")
            };
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            CancellationToken token = timeout.Token;
            await main.OpenRemoteLibraryAsync(profile).WaitAsync(token);
            await main.ShowLibraryCommand.ExecuteAsync().WaitAsync(token);
            LibraryShellViewModel shell = main.Shell;
            await shell.RefreshItemsAsync().WaitAsync(token);
            Select(shell, imported.ItemId.ToString());
            await shell.ShowReadingCommand.ExecuteAsync().WaitAsync(token);
            PdfWorkspaceViewModel pdf = Assert.IsType<PdfWorkspaceViewModel>(main.ActiveTab?.Content);
            Assert.True(pdf.HasImage, pdf.Status);
            SearchModeOption documentMode =
                Assert.Single(main.ToolbarSearchModeOptions, option => option.Mode == SearchMode.DocumentFullText);
            Assert.True(main.SelectToolbarSearchModeCommand.CanExecute(documentMode));
            main.SelectToolbarSearchModeCommand.Execute(documentMode);
            Assert.True(main.IsToolbarDocumentFullTextSearch);
            main.ToolbarSearchQuery = query;
            Assert.True(main.RunToolbarSearchCommand.CanExecute(null));
            await main.RunToolbarSearchCommand.ExecuteAsync().WaitAsync(token);

            Assert.Same(pdf, main.ActiveTab?.Content);
            Assert.True(pdf.IsSearchTabActive);
            BookSearchResultViewModel match = Assert.Single(pdf.BookSearchResults);
            Assert.Equal(imported.DocumentInstanceId, match.Unit.DocumentInstanceId);
            Assert.Equal(1, match.PageIndex);
            Assert.Equal(query + " in the open PDF", match.Unit.Text);
            Assert.False(File.Exists(main.RuntimeDatabasePath));
            return true;
        }, CancellationToken.None);
    }

    private static void Select(LibraryShellViewModel shell, string id)
    {
        LibraryItemViewModel item = Assert.Single(shell.Items, row => row.ItemId == id);
        shell.SelectedItem = item;
        shell.SetSelectedItems([item]);
    }

    private static async Task IndexTextAsync(HostServices services, Page page, string text)
    {
        DocumentInstanceId id = page.DocumentInstanceId;
        DocumentTreeRevision revision = Require(await services.DocumentTrees.BeginWorkingRevisionAsync(id, page.PageId,
        [
            new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                new TextBoxPayload(text))
        ], DocumentTreeRevisionSource.Import));
        Assert.True((await services.DocumentTrees.CommitWorkingRevisionAsync(revision.TreeRevisionId)).IsSuccess);
        Assert.True((await services.SearchUnits.RebuildForDocumentInstanceAsync(id)).IsSuccess);
        Assert.True((await services.SearchIndex.RebuildFtsForDocumentInstanceAsync(id)).IsSuccess);
    }

    private static T Require<T>(Result<T> result)
    {
        Assert.True(result.IsSuccess, result.ErrorMessage);
        return result.Value;
    }

    private static async Task WaitUntilAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready())
        {
            await Task.Delay(20, token);
        }
    }

    private sealed class NamePrompt(string title, string name) : IDialogService
    {
        public Task ShowDialogAsync(object viewModel)
        {
            throw new InvalidOperationException($"Unexpected dialog: {viewModel.GetType().Name}");
        }

        public Task<TResult?> ShowDialogAsync<TResult>(object viewModel)
        {
            TagNamePromptDialogViewModel prompt = Assert.IsType<TagNamePromptDialogViewModel>(viewModel);
            Assert.Equal(title, prompt.Title);
            return Task.FromResult<TResult?>(Assert.IsType<TResult>(name));
        }
    }

    private sealed record BiblatexFiles(string Input, string Output) : IFilePickerService
    {
        public Task<string?> OpenFileAsync(string title, string filterName, IReadOnlyList<string> patterns)
        {
            return Task.FromResult<string?>(Input);
        }

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, string filterName,
            IReadOnlyList<string> patterns)
        {
            return Task.FromResult<string?>(Output);
        }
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
