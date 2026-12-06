using System.Net;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Core.Time;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Tests;

public sealed class HeadlessPeerHostTests
{
    [Fact]
    public async Task Remote_peer_settings_round_trip_in_plaintext_and_allow_legacy_and_partial_files()
    {
        using TemporaryAppSettingsFile file = new();
        PatchouliAppSettings legacy = PatchouliAppSettings.Load(file.Path);
        legacy.RemotePeer.Should().BeNull();
        (legacy.RemotePeer ?? new RemotePeerAppSettings()).Should().Be(new RemotePeerAppSettings(
            false, 4537, "", "full", 15, "http://127.0.0.1:4537", "", ""));

        RemotePeerAppSettings peer = new(true, 4590, "personal-catalog.credential", "read", 137,
            "http://127.0.0.1:4580", "user@library-server", "/opt/patchouli/Patchouli.UI");
        (legacy with { RemotePeer = peer }).Save(file.Path).IsSuccess.Should().BeTrue();
        using (JsonDocument json = JsonDocument.Parse(await File.ReadAllTextAsync(file.Path)))
        {
            json.RootElement.GetProperty("RemotePeer").GetProperty("PersistentToken").GetString()
                .Should().Be(peer.PersistentToken);
        }

        PatchouliAppSettings.Load(file.Path).RemotePeer.Should().Be(peer);
        RemotePeerAppSettings rotated = peer with { PersistentToken = "rotated-credential" };
        (await (legacy with { RemotePeer = rotated }).SaveFieldLevelAsync(file.Path,
            new HashSet<string> { "RemotePeer" })).IsSuccess.Should().BeTrue();
        (await (legacy with { RemotePeer = peer }).SaveFieldLevelAsync(file.Path)).IsSuccess.Should().BeTrue();
        PatchouliAppSettings.Load(file.Path).RemotePeer.Should().Be(rotated);

        await File.WriteAllTextAsync(file.Path, """{"RemotePeer":{"PersistentToken":"hand-edited"}}""");
        PatchouliAppSettings.Load(file.Path).RemotePeer.Should()
            .Be(new RemotePeerAppSettings(PersistentToken: "hand-edited"));
    }

    [Fact]
    public async Task Persistent_and_custom_lifetime_credentials_have_independent_scopes_and_revocation()
    {
        RemoteCatalogSessionTests.TestTime clock = new();
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync(clock);
        ICatalogPeerControl control = peer.Server;
        string endpoint = control.Status.Endpoint!;
        const string customBearer = "custom+peer/credential=";
        await control.SetPersistentCredentialAsync(customBearer);
        (await peer.SendAsync(HttpMethod.Get, CatalogPeerProtocol.SessionPath, credential: customBearer))
            .Status.Should().Be((int)HttpStatusCode.OK);

        const string persistentToken = "custom.peer-credential";
        await control.SetPersistentCredentialAsync(persistentToken);
        control.PersistentToken.Should().Be(persistentToken);
        control.PersistentReadOnly.Should().BeFalse();
        await using RemoteLibrarySession persistent = await ConnectAsync(endpoint, persistentToken);
        persistent.Capabilities.ItemWrite.Should().BeTrue();

        TimeSpan lifetime = TimeSpan.FromHours(37) + TimeSpan.FromMinutes(12);
        CatalogPeerCredentialGrant revoked = await control.IssueCredentialAsync(lifetime, true);
        revoked.ExpiresAt.Should().Be(clock.GetUtcNow().Add(lifetime));
        await using RemoteLibrarySession shortLived = await ConnectAsync(endpoint, revoked.TakeSecret()!);
        shortLived.Capabilities.ItemWrite.Should().BeFalse();
        (await shortLived.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(10))).Value.Items
            .Should().Contain(item => item.Title == "Alpha");

        control.RevokeCredential(revoked.Handle).Should().Be(CatalogPeerRevokeResult.Completed);
        (await shortLived.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        (await persistent.Catalog.GetIdentityAsync()).IsSuccess.Should().BeTrue();

        CatalogPeerCredentialGrant expiring = await control.IssueCredentialAsync(lifetime, true);
        await using RemoteLibrarySession expires = await ConnectAsync(endpoint, expiring.TakeSecret()!);
        clock.Advance(lifetime);
        (await expires.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        clock.Advance(TimeSpan.FromDays(366));
        (await persistent.Catalog.GetIdentityAsync()).IsSuccess.Should().BeTrue();

        const string replacement = "rotated.peer-credential";
        await control.SetPersistentCredentialAsync(replacement, true);
        control.PersistentReadOnly.Should().BeTrue();
        (await persistent.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        await using RemoteLibrarySession rotated = await ConnectAsync(endpoint, replacement);
        rotated.Capabilities.ItemWrite.Should().BeFalse();
        await control.SetPersistentCredentialAsync(" ");
        control.PersistentToken.Should().BeNull();
        (await rotated.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
    }

    [Fact]
    public async Task Device_runtime_reloads_the_persistent_credential_when_sharing_restarts()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ICatalogPeerControl control = peer.Runtime;
        const string token = "device.peer-credential";
        await control.SetPersistentCredentialAsync(token, true);
        PatchouliAppSettings.Load(peer.Request.SettingsPath).RemotePeer!.PersistentToken.Should().Be(token);

        string shortLived = (await control.IssueCredentialAsync(TimeSpan.FromMinutes(74), true))
            .TakeSecret()!;
        await control.StopAsync();
        control.PersistentToken.Should().BeNull();
        await control.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        string endpoint = control.Status.Endpoint!;
        await using RemoteLibrarySession restored = await ConnectAsync(endpoint, token);
        restored.Capabilities.ItemWrite.Should().BeFalse();
        (await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(endpoint, shortLived)))
            .ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);

        await control.SetPersistentCredentialAsync(null);
        PatchouliAppSettings.Load(peer.Request.SettingsPath).RemotePeer!.PersistentToken.Should().BeEmpty();
        (await restored.Catalog.GetIdentityAsync()).ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Headless_peer_ready_endpoint_serves_the_catalog_over_loopback(bool useSettings)
    {
        const string persistentToken = "headless.peer-credential";
        using TemporaryAppSettingsFile file = new();
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateMigratedAsync();
        TestAppPaths paths = new(Path.Combine(Path.GetDirectoryName(file.Path)!, "headless"));
        PatchouliAppSettings defaults = PatchouliAppSettings.Default(paths);
        RemotePeerAppSettings? peerSettings = useSettings
            ? new RemotePeerAppSettings(true, RuntimeHostCoordinator.ReserveEphemeralLoopbackPort(),
                persistentToken, "read")
            : null;
        PatchouliAppSettings settings = defaults with
        {
            Runtime = defaults.Runtime with { RuntimeDatabasePath = database.Path },
            CitationInterop = new CitationInteropAppSettings(false, 23119) { ZoteroConnectorEnabled = false },
            RemotePeer = peerSettings
        };
        settings.Save(paths.Resolve().UserSettingsPath).IsSuccess.Should().BeTrue();

        SystemClock clock = new();
        LibraryIdentityService library = new(database.ConnectionFactory, clock);
        (await library.CreateLibraryAsync("Headless catalog")).IsSuccess.Should().BeTrue();
        ItemService items = new(database.ConnectionFactory, library, clock);
        (await items.CreateItemAsync(new CreateItemRequest("book", "Loopback item"))).IsSuccess.Should().BeTrue();

        HeadlessPeerOptions options = useSettings
            ? new HeadlessPeerOptions(PrintReadyJson: true)
            : new HeadlessPeerOptions(true, 0, ReadOnly: true, PrintReadyJson: true);
        using ReadyOutput output = new();
        using CancellationTokenSource shutdown = new(TimeSpan.FromSeconds(60));
        Task<int> running = HeadlessRuntimeHost.RunAsync(null, RuntimeHostCoordinator.ReserveEphemeralLoopbackPort(),
            options, paths, output, shutdown.Token);
        int exitCode;
        try
        {
            Task completed = await Task.WhenAny(output.FlushedLine, running).WaitAsync(shutdown.Token);
            completed.Should().BeSameAs(output.FlushedLine);
            string line = await output.FlushedLine;
            const string prefix = "PATCHOULI_PEER_READY ";
            line.Should().StartWith(prefix);
            using JsonDocument ready = JsonDocument.Parse(line[prefix.Length..]);
            int port = ready.RootElement.GetProperty("port").GetInt32();
            port.Should().BeInRange(1, 65535);
            string endpoint = ready.RootElement.GetProperty("endpoint").GetString()!;
            endpoint.Should().Be($"http://127.0.0.1:{port}");
            string credential = ready.RootElement.GetProperty("token").GetString()!;
            if (peerSettings is not null)
            {
                port.Should().Be(peerSettings.Port);
                credential.Should().Be(persistentToken);
            }
            else
            {
                credential.Should().StartWith("pc1.");
            }

            await using RemoteLibrarySession remote = await ConnectAsync(endpoint, credential, shutdown.Token);
            remote.Identity.DisplayName.Should().Be("Headless catalog");
            remote.Capabilities.ItemWrite.Should().BeFalse();
            (await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(10), shutdown.Token))
                .Value.Items.Should().ContainSingle(item => item.Title == "Loopback item");
        }
        finally
        {
            await shutdown.CancelAsync();
            exitCode = await running.WaitAsync(TimeSpan.FromSeconds(30));
        }

        exitCode.Should().Be(0);
    }

    private static async Task<RemoteLibrarySession> ConnectAsync(string endpoint, string token,
        CancellationToken cancellationToken = default)
    {
        Result<RemoteLibrarySession> result = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(endpoint, token), cancellationToken: cancellationToken);
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        return result.Value;
    }

    private sealed class ReadyOutput : StringWriter
    {
        private readonly TaskCompletionSource<string>
            _flushed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> FlushedLine => _flushed.Task;

        public override void Flush()
        {
            _flushed.TrySetResult(ToString());
        }
    }
}
