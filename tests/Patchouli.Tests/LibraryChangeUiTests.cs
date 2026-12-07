using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Search;
using Patchouli.Host.Composition;
using Patchouli.UI.ViewModels;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class LibraryChangeUiTests(AvaloniaSharedSessionFixture headless)
{
    [Fact]
    public async Task Same_library_resubscription_is_a_barrier_only_and_preserves_rows_selection_cursor_and_filter()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: settings.Path);
            main.RuntimeDatabasePath = peer.Database.Path;
            await main.ServicesAsync();
            await main.Shell.RefreshAsync();
            await main.Shell.ApplyMetadataSearchAsync(new BibliographicItemSearch("Gamma", []));
            ObservableCollection<LibraryItemViewModel> rows = main.Shell.Items;
            LibraryItemViewModel selected = rows.Single();
            main.Shell.SelectedItem = selected;
            LibraryPagingStatus before = main.Shell.GetPagingStatus();
            await main.RestartSessionChangesAsync();
            main.Shell.Items.Should().BeSameAs(rows);
            main.Shell.SelectedItem.Should().BeSameAs(selected);
            main.Shell.GetPagingStatus().CursorVersion.Should().Be(before.CursorVersion);
            await main.Shell.RefreshItemsAsync();
            main.Shell.Items.Should().ContainSingle(item => item.Title == "Gamma");
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Live_remote_change_drives_the_same_session_based_UI_refresh()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: settings.Path);
            main.RuntimeDatabasePath = settings.CreateDatabasePath("remote-changes-never-local");
            main.RemoteLibrary.Endpoint = peer.Server.Endpoint!;
            main.RemoteLibrary.Credential = peer.Token;
            await main.RemoteLibrary.ConnectCommand.ExecuteAsync();
            await Subscribed(main);
            long before = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
            Task refreshed = Contains(main.RemoteLibrary, "Live change");
            Result<ItemMetadata> created = await Task.Run(() =>
                peer.Session.Services.Items.CreateItemAsync(new CreateItemRequest("book", "Live change")));
            created.IsSuccess.Should().BeTrue();
            await refreshed.WaitAsync(TimeSpan.FromSeconds(10));
            main.RemoteLibrary.Items.Should().HaveCount(5);
            main.LibraryChangeStatus.Should().Contain("已订阅");
            (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(before + 1);
            File.Exists(main.RuntimeDatabasePath).Should().BeFalse();
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Resync_requires_full_refresh_and_explicit_new_subscription_not_a_partial_patch()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: settings.Path);
            main.RuntimeDatabasePath = settings.CreateDatabasePath("resync-never-local");
            main.RemoteLibrary.Endpoint = peer.Server.Endpoint!;
            main.RemoteLibrary.Credential = peer.Token;
            await main.RemoteLibrary.ConnectCommand.ExecuteAsync();
            await Subscribed(main);
            // Simulate an abnormal external writer: it has its own notification source.
            await using LibrarySession external = await LibrarySession.OpenAsync(peer.Request);
            (await Task.Run(() =>
                    external.Services.Items.CreateItemAsync(new CreateItemRequest("book",
                        "Recovered by full refresh"))))
                .IsSuccess.Should().BeTrue();
            long revision = (await external.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
            Task recovered = Contains(main.RemoteLibrary, "Recovered by full refresh");
            peer.Session.Services.LibraryRevisions.PublishCommitted(LibraryChangeSet.Empty with
            {
                NewRevision = revision + 1
            });
            await recovered.WaitAsync(TimeSpan.FromSeconds(10));
            main.LibraryChangeStatus.Should().Contain("完整刷新");
            string endpoint = peer.Server.Endpoint!;
            await main.RemoteLibrary.RefreshCommand.ExecuteAsync();
            await Subscribed(main);
            main.RemoteLibrary.Items.Should().Contain(item => item.Title == "Recovered by full refresh");
            peer.Server.Endpoint.Should().Be(endpoint);
            return true;
        }, CancellationToken.None);
    }

    private static Task Subscribed(MainWindowViewModel main)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler? changed = null;
        changed = (_, _) =>
        {
            if (main.LibraryChangeStatus.Contains("已订阅", StringComparison.Ordinal))
            {
                main.PropertyChanged -= changed;
                done.TrySetResult();
            }
        };
        main.PropertyChanged += changed;
        changed(main, new PropertyChangedEventArgs(nameof(main.LibraryChangeStatus)));
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static Task Contains(RemoteLibraryViewModel model, string title)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NotifyCollectionChangedEventHandler? changed = null;
        changed = (_, _) =>
        {
            if (model.Items.Any(item => item.Title == title))
            {
                model.Items.CollectionChanged -= changed;
                done.TrySetResult();
            }
        };
        model.Items.CollectionChanged += changed;
        changed(model, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        return done.Task;
    }
}
