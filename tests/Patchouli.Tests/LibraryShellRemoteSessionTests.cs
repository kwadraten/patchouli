using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Search;
using Patchouli.UI.ViewModels;
using Patchouli.UI.Views;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class LibraryShellRemoteSessionTests(AvaloniaSharedSessionFixture headless)
{
    [Fact]
    public async Task Library_page_loads_remote_rows_and_filters_and_reads_the_selected_item()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: settings.Path)
            {
                RuntimeDatabasePath = settings.CreateDatabasePath("remote-shell-browse")
            };
            await main.OpenRemoteLibraryAsync(new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token));
            await main.ShowLibraryCommand.ExecuteAsync();
            LibraryShellViewModel shell = main.Shell;
            shell.ShowFileColumn = true;
            LibraryPage page = new() { DataContext = shell };
            Window window = new() { Width = 1024, Height = 768, Content = page };
            window.Show();
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
                await WaitUntilAsync(() => shell.LoadedItemCount == 4 && !shell.IsRefreshingItems, timeout.Token);
                page.IsEnabled.Should().BeTrue();
                shell.LibraryName.Should().Be("Peer Catalog");
                shell.Items.Select(item => item.Title).Should().BeEquivalentTo("Alpha", "Beta", "Gamma", "Delta");
                shell.Items.Should().OnlyContain(item => string.IsNullOrEmpty(item.SourcePath));

                ListBox navigation = page.GetVisualDescendants().OfType<ListBox>()
                    .Single(list => ReferenceEquals(list.ItemsSource, shell.Sidebar.NavigationItems));
                navigation.IsEffectivelyVisible.Should().BeTrue();
                navigation.SelectedItem.Should().BeSameAs(shell.Sidebar.Sections[0]);
                TextBlock[] sidebarText = page.GetVisualDescendants().OfType<TextBlock>().ToArray();
                sidebarText.Should().Contain(block => block.Text == "标签" && block.IsEffectivelyVisible);
                sidebarText.Should().NotContain(block => block.IsEffectivelyVisible &&
                                                         (block.Text == "数据库路径" || block.Text == "同步根目录" ||
                                                          block.Text == "文件搜索根"));

                main.SelectToolbarSearchModeCommand.Execute(SearchPageAwareness.ModeOptions[0]);
                SearchFilterRowViewModel tagFilter = main.SearchFilters.FilterRows.Single();
                tagFilter.Key = SearchFilterKeyOption.For(BibliographicSearchFilterKeys.Tag);
                tagFilter.Value = "red";
                await main.RunToolbarSearchCommand.ExecuteAsync();
                shell.Items.Select(item => item.Title).Should().BeEquivalentTo("Beta", "Gamma");
                tagFilter.Value = "";

                main.ToolbarSearchQuery = "Gamma";
                await main.RunToolbarSearchCommand.ExecuteAsync();
                LibraryItemViewModel gamma = shell.Items.Should().ContainSingle().Which;
                gamma.Title.Should().Be("Gamma");
                shell.SelectedItem.Should().BeSameAs(gamma);
                LibraryItemReadResult expected =
                    (await peer.Session.UseCases.ItemRead.ReadAsync(
                        new LibraryItemReadRequest(ItemId.Parse(gamma.ItemId)), timeout.Token)).Value;
                string citationKey = expected.Metadata!.CitationKey;
                ItemInspectorViewModel inspector = shell.Inspector;
                await WaitUntilAsync(() => inspector.Sections.OfType<InspectorGroupViewModel>().Any(group =>
                    group.Fields.Any(field => field.Label == "引文键" && field.Value == citationKey)), timeout.Token);
                ItemInspectorView inspectorView = page.GetVisualDescendants().OfType<ItemInspectorView>()
                    .Should().ContainSingle().Which;
                inspectorView.IsEffectivelyVisible.Should().BeTrue();
                inspectorView.DataContext.Should().BeSameAs(inspector);
                shell.InspectorTitle.Should().Be("Gamma");
                inspector.Title.Should().Be(shell.InspectorTitle);
                inspector.Sections.OfType<InspectorGroupViewModel>().First().Title.Should().Be("基本信息");
                inspector.Sections.OfType<InspectorTagsSectionViewModel>().Should().ContainSingle();
                inspector.Sections.OfType<InspectorCollectionsSectionViewModel>().Should().ContainSingle();
                inspector.Tags.Select(tag => tag.Name).Should().Equal("blue", "red");
                inspector.Collections.Select(collection => collection.Name).Should().Equal(peer.Group.ToString());
                inspector.IsTagEditorOpen.Should().BeFalse();
                inspector.ToggleTagEditorCommand.CanExecute(null).Should().BeFalse();
                inspector.AddTagCommand.CanExecute(null).Should().BeFalse();
                inspector.Tags.Should().OnlyContain(tag => !tag.RemoveCommand.CanExecute(null));

                main.ToolbarSearchQuery = "";
                await main.RunToolbarSearchCommand.ExecuteAsync();
                shell.Items.Should().HaveCount(4);

                await shell.ApplyMetadataSearchAsync(new BibliographicItemSearch(null,
                [
                    new BibliographicSearchFilter(BibliographicSearchFilterKeys.CollectionId, peer.Group.ToString())
                ]));
                shell.Items.Should().ContainSingle().Which.Should().BeSameAs(gamma);
                File.Exists(main.RuntimeDatabasePath).Should().BeFalse();
            }
            finally
            {
                window.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Local_management_commands_do_not_mutate_the_peer_or_open_a_local_database()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: settings.Path)
            {
                RuntimeDatabasePath = settings.CreateDatabasePath("remote-shell-read-only")
            };
            await main.OpenRemoteLibraryAsync(new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token));
            LibraryShellViewModel shell = main.Shell;
            await shell.RefreshItemsAsync();
            LibraryItemViewModel item = shell.Items.Single(row => row.Title == "Gamma");
            shell.SelectedItem = item;
            shell.SetSelectedItems([item]);
            long revision = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;

            shell.CanUseLocalLibrary.Should().BeFalse();
            shell.CanModifyLibraryItems.Should().BeFalse();
            AsyncCommand[] localCommands =
            [
                shell.CreateCollectionCommand, shell.DeleteSelectedItemsCommand, shell.RestoreSelectedItemsCommand,
                shell.MergeSelectedItemsCommand, shell.PurgeSelectedItemsWithLocalFilesCommand,
                shell.LookupMetadataBatchCommand, shell.DetectDuplicatesCommand, shell.SwitchToReadingModeCommand,
                shell.CreateItemMenuCommand, shell.ShowReadingCommand
            ];
            foreach (AsyncCommand command in localCommands)
            {
                command.CanExecute(null).Should().BeFalse();
                await command.ExecuteAsync();
            }

            await shell.DropItemsOnTagAsync([item], "remote-write");
            await shell.DropItemsOnCollectionAsync([item], CollectionId.New());
            await shell.ViewPdfForItemAsync(item);
            main.Status.Should().Contain("仅在本机书库中可用");
            shell.IsReadingMode.Should().BeFalse();
            shell.SelectedItem.Should().BeSameAs(item);
            (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(revision);
            File.Exists(main.RuntimeDatabasePath).Should().BeFalse();
            return true;
        }, CancellationToken.None);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        while (!predicate())
        {
            await Task.Delay(10, cancellationToken);
        }
    }
}
