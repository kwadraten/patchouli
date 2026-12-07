using FluentAssertions;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Remote;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UI.Services;
using Patchouli.UI.ViewModels;
using Patchouli.UI.ViewModels.Editor;
using Patchouli.UseCases.Import;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class RemoteDesktopEndToEndWorkflowTests(AvaloniaSharedSessionFixture headless)
{
    private const string Query = "desktoppeerneedle";
    private const string IndexedText = Query + " on the second page";
    private const string UpdatedTitle = "Edited from the remote desktop";

    [Fact]
    public async Task Desktop_loads_edits_searches_and_opens_a_document_from_a_real_peer()
    {
        await using RemotePdfImportTests.Fixture fixture = await RemotePdfImportTests.Fixture.CreateAsync();
        await using RemoteLibrarySession importer = await fixture.ConnectAsync();
        LibraryFileImportOutcome imported = Require(await importer.Import.ImportFileAsync(
            new LibraryFileImportRequest(fixture.Source, Guid.CreateVersion7())));
        HostServices services = fixture.Peer.Session.Services;
        DocumentInstanceId documentId = imported.DocumentInstanceId;
        Page page = Require(await services.Pages.ListPagesAsync(documentId)).Single(entry => entry.PageIndex == 1);
        DocumentTreeRevision working = Require(await services.DocumentTrees.BeginWorkingRevisionAsync(
            documentId, page.PageId,
            [
                new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                    new TextBoxPayload(IndexedText))
            ], DocumentTreeRevisionSource.Import));
        (await services.DocumentTrees.CommitWorkingRevisionAsync(working.TreeRevisionId)).IsSuccess.Should().BeTrue();
        (await services.SearchUnits.RebuildForDocumentInstanceAsync(documentId)).IsSuccess.Should().BeTrue();
        (await services.SearchIndex.RebuildFtsForDocumentInstanceAsync(documentId)).IsSuccess.Should().BeTrue();

        LibraryItemReadRequest itemRequest = new(imported.ItemId);
        LibraryItemReadResult before = Require(await fixture.Peer.Session.UseCases.ItemRead.ReadAsync(itemRequest));
        RemoteLibraryConnectionProfile profile = new(fixture.Server.Endpoint!, fixture.Token);
        await headless.Session.Dispatch<bool>(
            () => ExerciseDesktopAsync(profile, imported, before.Metadata!.Title), CancellationToken.None);

        LibraryItemReadResult after = Require(await fixture.Peer.Session.UseCases.ItemRead.ReadAsync(itemRequest));
        after.Watermark.LibraryRevision.Should().BeGreaterThan(before.Watermark.LibraryRevision);
        after.Metadata!.Title.Should().Be(UpdatedTitle);
    }

    [Fact]
    public async Task Desktop_disables_remote_entries_when_the_peer_grant_has_no_read_scope()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        CatalogPeerCredentialGrant grant = await peer.Server.IssueCredentialAsync(CatalogPeerScope.ItemWrite,
            TimeSpan.FromHours(1));
        RemoteLibraryConnectionProfile profile = new(peer.Server.Endpoint!, grant.TakeSecret()!);
        await headless.Session.Dispatch<bool>(() => CheckUnavailableEntriesAsync(profile), CancellationToken.None);
    }

    private static async Task<bool> ExerciseDesktopAsync(RemoteLibraryConnectionProfile profile,
        LibraryFileImportOutcome imported, string originalTitle)
    {
        using TemporaryAppSettingsFile settings = new();
        await using MainWindowViewModel main = new(dialogs: new ConnectRemoteLibraryDialog(profile),
            settingsPath: settings.Path, autoStartMcpServer: false)
        {
            RuntimeDatabasePath = settings.CreateDatabasePath("remote-desktop"),
            IsFirstRunVisible = true
        };
        await main.OpenRemoteLibraryCommand.ExecuteAsync();
        main.IsRemoteSession.Should().BeTrue();
        main.IsSearchEnabled.Should().BeTrue();
        main.ActiveTab?.Kind.Should().Be(WorkspaceTabKind.Library);

        LibraryShellViewModel shell = main.Shell;
        string itemId = imported.ItemId.ToString();
        LibraryItemViewModel item = shell.Items.Should().ContainSingle(row => row.ItemId == itemId).Which;
        item.Title.Should().Be(originalTitle);
        item.SourcePath.Should().BeEmpty();
        shell.SelectedItem = item;
        shell.SetSelectedItems([item]);

        shell.EditSelectedItemCommand.CanExecute(null).Should().BeTrue();
        await shell.EditSelectedItemCommand.ExecuteAsync();
        ItemEditorViewModel editor = Assert.IsType<ItemEditorViewModel>(main.ActiveTab?.Content);
        editor.ItemIdText.Should().Be(itemId, $"editor.Status='{editor.Status}', main.Status='{main.Status}'");
        editor.Title.Should().Be(originalTitle);
        editor.Title = UpdatedTitle;
        await editor.SaveCommand.ExecuteAsync();
        editor.Status.Should().StartWith("题录已保存");
        shell.Items.Should().ContainSingle(row => row.ItemId == itemId && row.Title == UpdatedTitle);

        main.ToolbarSearchQuery = McpResourceUris.ItemUri(imported.ItemId);
        main.RunToolbarSearchCommand.CanExecute(null).Should().BeTrue();
        await main.RunToolbarSearchCommand.ExecuteAsync();
        main.ActiveTab?.Content.Should().BeSameAs(editor);
        editor.Title.Should().Be(UpdatedTitle);

        main.SelectToolbarSearchModeCommand.Execute(SearchPageAwareness.ModeOptions[1]);
        main.ToolbarSearchQuery = Query;
        main.RunToolbarSearchCommand.CanExecute(null).Should().BeTrue();
        await main.RunToolbarSearchCommand.ExecuteAsync();
        SearchEvidenceViewModel search = Assert.IsType<SearchEvidenceViewModel>(main.ActiveTab?.Content);
        await WaitForSearchResultsAsync(search);
        SearchHitItemViewModel hit = search.FullTextResults.Should().ContainSingle().Which;
        SearchHitSnippetViewModel snippet = hit.Snippets.Should().ContainSingle().Which;
        snippet.Unit.Text.Should().Be(IndexedText);
        snippet.Unit.DocumentInstanceId.Should().Be(imported.DocumentInstanceId);

        shell.SelectedItem = shell.Items.Single(row => row.ItemId == itemId);
        shell.ShowReadingCommand.CanExecute(null).Should().BeTrue();
        await shell.ShowReadingCommand.ExecuteAsync();
        PdfWorkspaceViewModel pdf = Assert.IsType<PdfWorkspaceViewModel>(main.ActiveTab?.Content);
        pdf.PageCount.Should().Be(3);
        pdf.HasImage.Should().BeTrue(pdf.Status);
        pdf.Item.DocumentInstanceId.Should().Be(imported.DocumentInstanceId.ToString());
        main.Status.Should().NotContain("仅在本机书库中可用");
        await shell.ViewPdfForItemAsync(shell.SelectedItem!);
        main.ActiveTab?.Content.Should().BeSameAs(pdf);

        main.SelectToolbarSearchModeCommand.Execute(SearchPageAwareness.ModeOptions[0]);
        main.ToolbarSearchQuery = "nomatchingdesktopitem";
        await main.RunToolbarSearchCommand.ExecuteAsync();
        main.ActiveTab?.Kind.Should().Be(WorkspaceTabKind.Library);
        shell.Items.Should().BeEmpty();
        await snippet.JumpCommand.ExecuteAsync();
        main.ActiveTab?.Content.Should().BeSameAs(pdf);
        pdf.PageIndex.Should().Be(1);
        pdf.HasImage.Should().BeTrue(pdf.Status);

        main.ToolbarSearchQuery = "";
        await main.RunToolbarSearchCommand.ExecuteAsync();
        shell.Items.Should().ContainSingle(row => row.ItemId == itemId && row.Title == UpdatedTitle);
        File.Exists(main.RuntimeDatabasePath).Should().BeFalse();
        return true;
    }

    private static async Task<bool> CheckUnavailableEntriesAsync(RemoteLibraryConnectionProfile profile)
    {
        using TemporaryAppSettingsFile settings = new();
        await using MainWindowViewModel main = new(settingsPath: settings.Path, autoStartMcpServer: false)
        {
            RuntimeDatabasePath = settings.CreateDatabasePath("remote-desktop-without-read")
        };
        await main.OpenRemoteLibraryAsync(profile);
        main.SelectToolbarSearchModeCommand.Execute(SearchPageAwareness.ModeOptions[1]);
        main.ToolbarSearchQuery = Query;
        main.OpenItemEditorCommand.CanExecute(null).Should().BeFalse();
        main.Shell.EditSelectedItemCommand.CanExecute(null).Should().BeFalse();
        main.Shell.ShowReadingCommand.CanExecute(null).Should().BeFalse();
        main.RunToolbarSearchCommand.CanExecute(null).Should().BeFalse();
        await main.EditItemByIdAsync(ItemId.New().ToString());
        main.Status.Should().Contain("未提供题录详情");
        await main.NavigateToSearchHitAsync(PatchouliUriNavigationParser.BuildTextPageUri(DocumentInstanceId.New(), 0));
        main.Status.Should().Contain("未提供 PDF 预览");
        await main.RunToolbarSearchCommand.ExecuteAsync();
        main.Status.Should().Contain("未提供全文检索");
        main.OpenTabs.Should().NotContain(tab =>
            tab.Kind == WorkspaceTabKind.SearchResults || tab.Kind == WorkspaceTabKind.ItemEditor ||
            tab.Kind == WorkspaceTabKind.PdfWorkspace);
        File.Exists(main.RuntimeDatabasePath).Should().BeFalse();
        return true;
    }

    private static async Task WaitForSearchResultsAsync(SearchEvidenceViewModel search)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        while (search.FullTextResults.Count == 0 && string.IsNullOrEmpty(search.Output))
        {
            await Task.Delay(10, timeout.Token);
        }

        search.FullTextResults.Should().NotBeEmpty(search.Output);
    }

    private static T Require<T>(Result<T> result)
    {
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        return result.Value;
    }

    private sealed class ConnectRemoteLibraryDialog(RemoteLibraryConnectionProfile profile) : IDialogService
    {
        public Task ShowDialogAsync(object viewModel)
        {
            throw new NotSupportedException();
        }

        public async Task<TResult?> ShowDialogAsync<TResult>(object viewModel)
        {
            RemoteLibraryViewModel remote = Assert.IsType<RemoteLibraryViewModel>(viewModel);
            remote.Endpoint = profile.Endpoint;
            remote.Credential = profile.Credential;
            await remote.ConnectCommand.ExecuteAsync();
            return (TResult)(object)remote.IsConnectedRemote;
        }
    }
}
