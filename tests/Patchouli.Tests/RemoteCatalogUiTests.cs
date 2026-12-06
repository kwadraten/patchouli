using FluentAssertions;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Patchouli.Core.Library;
using Patchouli.UI.ViewModels;
using Patchouli.UI.Views;
using Patchouli.UseCases;

namespace Patchouli.Tests;

[Collection("RetainedTabUI")]
[Trait("Category", "ui")]
public sealed class RemoteCatalogUiTests(AvaloniaSharedSessionFixture headless)
{
    [Fact]
    public async Task Local_sharing_card_binds_and_forgets_the_one_time_secret_on_refresh_and_close()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ICatalogPeerControl peerControl = peer.Runtime;
        await headless.Session.Dispatch<bool>(async () =>
        {
            string? copied = null;
            using CatalogSharingViewModel sharing = new(() => peerControl, () => true,
                text =>
                {
                    copied = text;
                    return Task.CompletedTask;
                });
            using RemoteLibraryViewModel model = new(_ => Task.CompletedTask, () => null, sharing);
            RemoteLibraryPage page = new() { DataContext = model };
            Window window = new() { Content = page, Width = 1100, Height = 800 };
            try
            {
                window.Show();
                window.UpdateLayout();
                await sharing.IssueCommand.ExecuteAsync();
                string secret = sharing.IssuedSecret;
                secret.Length.Should().BeGreaterThan(32);
                TextBox box = page.GetVisualDescendants().OfType<TextBox>()
                    .Single(control => control.Name == "IssuedCredentialTextBox");
                (box.Text == secret).Should().BeTrue();
                sharing.ExpiresLabel.Should().NotBeEmpty();
                sharing.StatusText.Should().Contain("不跟踪空闲连接");
                await sharing.CopyCommand.ExecuteAsync();
                (copied == secret).Should().BeTrue();
                await sharing.RefreshCommand.ExecuteAsync();
                sharing.IssuedSecret.Length.Should().Be(0);
                (box.Text?.Length ?? 0).Should().Be(0);
                sharing.IssueCommand.CanExecute(null).Should()
                    .BeFalse("refresh cannot re-display an existing credential");
                await sharing.RevokeCommand.ExecuteAsync();
                await sharing.IssueCommand.ExecuteAsync();
                sharing.IssuedSecret.Length.Should().BeGreaterThan(32);
                window.Close();
                sharing.IssuedSecret.Length.Should().Be(0);
                await sharing.RefreshCommand.ExecuteAsync();
                sharing.IssuedSecret.Length.Should().Be(0);
                page.OnTabClosed();
            }
            finally
            {
                window.Close();
            }

            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Explicit_remote_profile_browses_catalog_and_never_lazily_opens_local_services()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        using TemporaryAppSettingsFile settings = new();
        string localPath = settings.CreateDatabasePath("remote-must-not-open-local");
        await headless.Session.Dispatch<bool>(async () =>
        {
            await using MainWindowViewModel main = new(settingsPath: settings.Path, autoStartMcpServer: false);
            main.RuntimeDatabasePath = localPath;
            await main.OpenRemoteLibraryCommand.ExecuteAsync();
            main.OpenTabs.Should().NotContain(tab => tab.Kind == WorkspaceTabKind.RemoteLibrary);
            main.RemoteLibrary.Endpoint = peer.Server.Endpoint!;
            main.RemoteLibrary.Credential = peer.Token;
            await main.RemoteLibrary.ConnectCommand.ExecuteAsync();
            main.IsRemoteSession.Should().BeTrue();
            main.RemoteLibrary.Items.Should().HaveCount(4);
            main.RemoteLibrary.Credential.Should().BeEmpty();
            main.RemoteLibrary.Status.Should().Contain("Peer Catalog");
            main.Shell.Items.Should().BeEmpty();
            main.Shell.CanUseLocalLibrary.Should().BeFalse();
            (await main.UseCasesAsync()).Kind.Should().Be(LibrarySessionKind.Remote);
            MainWindowViewModel requestMain = main;
            Func<Task> localServices = () => requestMain.ServicesAsync();
            await localServices.Should().ThrowAsync<OperationCanceledException>()
                .WithMessage("*capability_unavailable*");
            File.Exists(localPath).Should().BeFalse();
            RemoteLibraryPage page = new() { DataContext = main.RemoteLibrary };
            page.DataContext.Should().BeSameAs(main.RemoteLibrary);
            await main.RemoteLibrary.RefreshCommand.ExecuteAsync();
            main.RemoteLibrary.Items.Should().HaveCount(4);
            return true;
        }, CancellationToken.None);
        File.Exists(localPath).Should().BeFalse();
        (await File.ReadAllTextAsync(settings.Path)).Should().NotContain(peer.Token);
        peer.ScanBodies();
    }
}
