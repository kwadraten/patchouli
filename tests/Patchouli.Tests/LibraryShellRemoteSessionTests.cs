using Avalonia.Controls;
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

                shell.RemoteTagFilter = "red";
                await shell.SearchRemoteCatalogCommand.ExecuteAsync();
                shell.Items.Select(item => item.Title).Should().BeEquivalentTo("Beta", "Gamma");

                shell.RemoteSearchText = "Gamma";
                await shell.SearchRemoteCatalogCommand.ExecuteAsync();
                LibraryItemViewModel gamma = shell.Items.Should().ContainSingle().Which;
                gamma.Title.Should().Be("Gamma");
                shell.SelectedItem.Should().BeSameAs(gamma);
                LibraryItemReadResult expected =
                    (await peer.Session.UseCases.ItemRead.ReadAsync(
                        new LibraryItemReadRequest(ItemId.Parse(gamma.ItemId)), timeout.Token)).Value;
                string citationKey = expected.Metadata!.CitationKey;
                await WaitUntilAsync(() => shell.RemoteItemFields.Any(field =>
                    field.Label == "引用键" && field.Value == citationKey), timeout.Token);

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
