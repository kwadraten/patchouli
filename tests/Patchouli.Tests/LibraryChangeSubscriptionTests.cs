using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.CitationInterop;
using Patchouli.Host.Composition;
using Patchouli.Host.Mcp;
using Patchouli.Host.UseCases;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Changes;

namespace Patchouli.Tests;

public sealed class LibraryChangeSubscriptionTests
{
    [Fact]
    public async Task Local_registers_before_one_snapshot_suppresses_covered_revisions_and_orders_pending_notices()
    {
        Revisions revisions = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LibraryCatalogPage snapshot = Page(2);
        Catalog catalog = new(async request =>
        {
            revisions.Subscribers.Should().Be(1);
            request.Limit.Should().Be(2);
            entered.TrySetResult();
            await release.Task;
            return Result<LibraryCatalogPage>.Success(snapshot);
        });
        LocalLibraryChanges changes = new(revisions, catalog);
        Task<Result<ILibraryChangeSubscription>> opening = changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2));
        await entered.Task;
        revisions.PublishCommitted(Change(3));
        revisions.PublishCommitted(Change(1));
        revisions.PublishCommitted(Change(2));
        release.TrySetResult();
        Result<ILibraryChangeSubscription> result = await opening;
        result.IsSuccess.Should().BeTrue();
        await using ILibraryChangeSubscription subscription = result.Value;
        subscription.InitialSnapshot.Should().BeSameAs(snapshot, "the in-process snapshot is not serialized or cloned");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<LibraryChangeNotice> reader =
            subscription.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        (await Next(reader)).Watermark.LibraryRevision.Should().Be(3);
        revisions.PublishCommitted(Change(4));
        (await Next(reader)).Watermark.LibraryRevision.Should().Be(4);
        subscription.State.Should().Be(LibraryChangeSubscriptionState.Subscribed);
        await subscription.DisposeAsync();
        revisions.Subscribers.Should().Be(0);
    }

    [Fact]
    public async Task Local_subscription_keeps_transport_unconstructed_and_never_mints_a_revision()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        int constructed = 0;
        await using LibraryDeviceRuntime runtime = new(peer.Request, () =>
        {
            constructed++;
            throw new InvalidOperationException();
        });
        LibrarySession local = (LibrarySession)await runtime.OpenAsync(peer.Request);
        long before = (await local.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        Result<ILibraryChangeSubscription> result =
            await local.UseCases.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(1));
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        await using ILibraryChangeSubscription subscription = result.Value;
        subscription.InitialSnapshot.Items.Should().HaveCount(1);
        subscription.InitialSnapshot.HasMore.Should().BeTrue();
        (await local.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(before);
        constructed.Should().Be(0);
        (await local.Services.LibraryRevisions.CommitAsync(Change(0))).IsSuccess.Should().BeTrue();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<LibraryChangeNotice> reader =
            subscription.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        (await Next(reader)).Watermark.LibraryRevision.Should().Be(before + 1);
        constructed.Should().Be(0);
    }

    [Fact]
    public async Task Slow_local_reader_gets_one_terminal_resync_not_silent_drops()
    {
        await using LibraryChangeBuffer buffer = new();
        buffer.Initialize(Page(0));
        for (int revision = 1; revision <= LibraryChangeLimits.BufferCapacity + 1; revision++)
        {
            buffer.Publish(Change(revision));
        }

        buffer.State.Should().Be(LibraryChangeSubscriptionState.ResyncRequired);
        List<LibraryChangeNotice> notices = [];
        await foreach (LibraryChangeNotice notice in buffer.ReadAllAsync())
        {
            notices.Add(notice);
        }

        notices.Should().ContainSingle();
        notices[0].Kind.Should().Be(LibraryChangeKind.ResyncRequired);
        notices[0].ItemIds.Should().BeNull();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public async Task Gap_or_regression_after_baseline_requires_resync(long next)
    {
        await using LibraryChangeBuffer buffer = new();
        buffer.Initialize(Page(0));
        buffer.Publish(Change(1));
        buffer.Publish(Change(2));
        buffer.Publish(new LibraryChangeNotice(new LibraryWatermark(Id, next == 0 ? 1 : 4),
            LibraryChangeKind.FullRefresh));
        buffer.State.Should().Be(LibraryChangeSubscriptionState.ResyncRequired);
        await using IAsyncEnumerator<LibraryChangeNotice> reader = buffer.ReadAllAsync().GetAsyncEnumerator();
        (await Next(reader)).Kind.Should().Be(LibraryChangeKind.ResyncRequired);
    }

    [Fact]
    public async Task Oversized_and_unknown_scopes_are_full_refresh_without_truncated_ids()
    {
        await using LibraryChangeBuffer buffer = new();
        buffer.Initialize(Page(0));
        buffer.Publish(Change(1) with
        {
            ItemIds = Enumerable.Range(0, LibraryChangeLimits.MaxItemIds + 1).Select(_ => ItemId.New()).ToArray()
        });
        buffer.Publish(Change(2) with
        {
            StyleIds = ["/private/diagnostic-secret.csl"], DocumentInstanceIds = [DocumentInstanceId.New()]
        });
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<LibraryChangeNotice> reader =
            buffer.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        foreach (int revision in new[] { 1, 2 })
        {
            LibraryChangeNotice notice = await Next(reader);
            notice.Kind.Should().Be(LibraryChangeKind.FullRefresh);
            notice.ItemIds.Should().BeNull();
            notice.Watermark.LibraryRevision.Should().Be(revision);
        }
    }

    [Fact]
    public async Task Two_real_streams_on_one_credential_have_independent_monotonic_watermarks_and_bounded_first_pages()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        long before = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        Result<ILibraryChangeSubscription> first =
            await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2));
        Result<ILibraryChangeSubscription> second =
            await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(1));
        first.IsSuccess.Should().BeTrue(first.ErrorCode);
        second.IsSuccess.Should().BeTrue(second.ErrorCode);
        await using ILibraryChangeSubscription a = first.Value;
        await using ILibraryChangeSubscription b = second.Value;
        a.Generation.Should().NotBe(b.Generation);
        a.InitialSnapshot.Items.Should().HaveCount(2);
        a.InitialSnapshot.HasMore.Should().BeTrue();
        b.InitialSnapshot.Items.Should().HaveCount(1);
        (await remote.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(2, a.InitialSnapshot.NextCursor))).Value
            .Items.Should().HaveCount(2);
        (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(before);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await using IAsyncEnumerator<LibraryChangeNotice> ra = a.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        await using IAsyncEnumerator<LibraryChangeNotice> rb = b.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        for (int index = 1; index <= 2; index++)
        {
            (await peer.Session.Services.LibraryRevisions.CommitAsync(Change(0))).IsSuccess.Should().BeTrue();
        }

        foreach (IAsyncEnumerator<LibraryChangeNotice> reader in new[] { ra, rb })
        {
            (await Next(reader)).Watermark.LibraryRevision.Should().Be(before + 1);
            (await Next(reader)).Watermark.LibraryRevision.Should().Be(before + 2);
        }

        a.State.Should().Be(LibraryChangeSubscriptionState.Subscribed);
        b.State.Should().Be(LibraryChangeSubscriptionState.Subscribed);
        peer.ScanBodies();
        peer.RecordedBodies.Count(body => body.Contains("\"notice\":{", StringComparison.Ordinal)).Should()
            .BeGreaterThanOrEqualTo(4);
    }

    [Fact]
    public async Task Revoking_a_live_stream_yields_disconnected_auth_failure()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        Result<ILibraryChangeSubscription> opened =
            await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2));
        opened.IsSuccess.Should().BeTrue(opened.ErrorCode);
        await using ILibraryChangeSubscription subscription = opened.Value;
        peer.Server.RevokeCredential(peer.Handle);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<LibraryChangeNotice> reader =
            subscription.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        LibraryChangeNotice notice = await Next(reader);
        notice.Kind.Should().Be(LibraryChangeKind.Disconnected);
        notice.ErrorCode.Should().Be(SessionErrorCodes.AuthenticationFailed);
        subscription.State.Should().Be(LibraryChangeSubscriptionState.Disconnected);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Peer_restart_requires_resync_and_old_credential_cannot_reconnect()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        Result<ILibraryChangeSubscription> opened =
            await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2));
        opened.IsSuccess.Should().BeTrue(opened.ErrorCode);
        await using ILibraryChangeSubscription subscription = opened.Value;
        int port = new Uri(peer.Server.Endpoint!).Port;
        await peer.Server.StopAsync();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<LibraryChangeNotice> reader =
            subscription.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        (await Next(reader)).Kind.Should().Be(LibraryChangeKind.ResyncRequired);
        subscription.State.Should().Be(LibraryChangeSubscriptionState.ResyncRequired);
        await peer.Server.StartAsync(port);
        (await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2))).ErrorCode.Should()
            .Be(SessionErrorCodes.AuthenticationFailed);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Library_switch_does_not_wait_for_stream_unsubscribe_or_restart_listeners()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        Result<ILibraryChangeSubscription> opened =
            await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2));
        opened.IsSuccess.Should().BeTrue(opened.ErrorCode);
        await using ILibraryChangeSubscription subscription = opened.Value;
        string endpoint = peer.Server.Endpoint!;
        McpServerHost mcp = peer.Runtime.Mcp;
        CitationInteropHost cayw = peer.Runtime.CitationInterop;
        await using TemporarySqliteDatabase other = await TemporarySqliteDatabase.CreateMigratedAsync();
        await peer.Runtime.OpenAsync(peer.Request with { DatabasePath = other.Path })
            .WaitAsync(TimeSpan.FromSeconds(10));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<LibraryChangeNotice> reader =
            subscription.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        (await Next(reader)).Kind.Should().Be(LibraryChangeKind.ResyncRequired);
        peer.Server.Endpoint.Should().Be(endpoint);
        peer.Runtime.Mcp.Should().BeSameAs(mcp);
        peer.Runtime.CitationInterop.Should().BeSameAs(cayw);
        peer.ScanBodies();
    }

    [Fact]
    public async Task Notice_wire_frames_never_carry_unknown_scope_paths_file_names_or_document_ids()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        Result<ILibraryChangeSubscription> opened =
            await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2));
        opened.IsSuccess.Should().BeTrue(opened.ErrorCode);
        await using ILibraryChangeSubscription subscription = opened.Value;
        LibraryChangeSet change = Change(0) with
        {
            StyleIds = ["C:\\private\\diagnostic-secret.csl"],
            DocumentInstanceIds = [DocumentInstanceId.New()], CollectionIds = [CollectionId.New()]
        };
        (await peer.Session.Services.LibraryRevisions.CommitAsync(change)).IsSuccess.Should().BeTrue();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await using IAsyncEnumerator<LibraryChangeNotice> reader =
            subscription.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        LibraryChangeNotice notice = await Next(reader);
        notice.Kind.Should().Be(LibraryChangeKind.FullRefresh);
        notice.ItemIds.Should().BeNull();
        peer.ScanBodies();
        peer.AssertNoResponseContains("diagnostic-secret");
        string frame = peer.RecordedBodies.Last(body => body.Contains("\"notice\":{", StringComparison.Ordinal));
        using JsonDocument document = JsonDocument.Parse(frame);
        document.RootElement.GetProperty("notice").EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo("watermark", "kind", "itemIds", "errorCode");
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("overflow")]
    [InlineData("eof")]
    [InlineData("second-snapshot")]
    public async Task Remote_parser_terminates_explicitly_instead_of_continuing_after_lost_continuity(string mode)
    {
        string frames = JsonSerializer.Serialize(new CatalogPeerChangeFrame(CatalogPeerPage.FromDomain(Page(0))),
            CatalogPeerProtocol.Json) + "\n";
        if (mode == "gap")
        {
            frames += Frame(new LibraryChangeNotice(new LibraryWatermark(Id, 2), LibraryChangeKind.FullRefresh));
        }

        if (mode == "overflow")
        {
            for (int index = 1; index <= LibraryChangeLimits.BufferCapacity + 1; index++)
            {
                frames += Frame(new LibraryChangeNotice(new LibraryWatermark(Id, index),
                    LibraryChangeKind.FullRefresh));
            }
        }

        if (mode == "second-snapshot")
        {
            frames += JsonSerializer.Serialize(new CatalogPeerChangeFrame(CatalogPeerPage.FromDomain(Page(0))),
                CatalogPeerProtocol.Json) + "\n";
        }

        using StubHandler handler = new(request => request.RequestUri!.AbsolutePath == CatalogPeerProtocol.SessionPath
            ? JsonSerializer.Serialize(new CatalogPeerReply<CatalogPeerSession>(new CatalogPeerSession(
                    CatalogPeerProtocol.Version,
                    new LibraryCatalogIdentity(Id, "Fake", 0),
                    new LibrarySessionCapabilities(true, true, true, true, true, true, false)), null),
                CatalogPeerProtocol.Json)
            : frames);
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile("http://127.0.0.1:12345", "token"), () => handler);
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connected.Value;
        Result<ILibraryChangeSubscription> opened =
            await remote.Changes.SubscribeAsync(new LibraryCatalogBrowseRequest(2));
        opened.IsSuccess.Should().BeTrue(opened.ErrorCode);
        await using ILibraryChangeSubscription subscription = opened.Value;
        subscription.State.Should().Be(LibraryChangeSubscriptionState.ResyncRequired);
        await using IAsyncEnumerator<LibraryChangeNotice> reader = subscription.ReadAllAsync().GetAsyncEnumerator();
        (await Next(reader)).Kind.Should().Be(LibraryChangeKind.ResyncRequired);
    }

    [Fact]
    public async Task Subscription_refuses_out_of_range_or_non_first_page_requests_without_replay()
    {
        Revisions revisions = new();
        LocalLibraryChanges local = new(revisions,
            new Catalog(_ => Task.FromResult(Result<LibraryCatalogPage>.Success(Page(0)))));
        (await local.SubscribeAsync(new LibraryCatalogBrowseRequest(501))).IsFailure.Should().BeTrue();
        (await local.SubscribeAsync(new LibraryCatalogBrowseRequest(1,
            new LibraryItemCursor(ItemId.New(), "2026-01-01T00:00:00Z")))).IsFailure.Should().BeTrue();
        revisions.Subscribers.Should().Be(0);
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryId id = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId;
        (await peer.SendAsync(HttpMethod.Post, CatalogPeerProtocol.ChangesPath,
            new CatalogPeerBrowse(id, new LibraryCatalogBrowseRequest(501)))).Status.Should().Be(400);
        peer.ScanBodies();
    }

    private static readonly LibraryId Id = LibraryId.New();

    private static LibraryCatalogPage Page(long revision)
    {
        return new LibraryCatalogPage([], null, false, new LibraryWatermark(Id, revision));
    }

    private static LibraryChangeSet Change(long revision)
    {
        return new LibraryChangeSet(revision, [ItemId.New()], [], [], [], [], []);
    }

    private static string Frame(LibraryChangeNotice notice)
    {
        return JsonSerializer.Serialize(new CatalogPeerChangeFrame(Notice: notice), CatalogPeerProtocol.Json) + "\n";
    }

    private static async Task<LibraryChangeNotice> Next(IAsyncEnumerator<LibraryChangeNotice> reader)
    {
        (await reader.MoveNextAsync()).Should().BeTrue();
        return reader.Current;
    }

    private sealed class Catalog(Func<LibraryCatalogBrowseRequest, Task<Result<LibraryCatalogPage>>> browse)
        : ILibraryCatalogUseCases
    {
        public Task<Result<LibraryCatalogPage>> BrowseItemsAsync(LibraryCatalogBrowseRequest request,
            CancellationToken cancellationToken = default)
        {
            return browse(request);
        }
    }

    private sealed class Revisions : ILibraryRevisionService
    {
        private EventHandler<LibraryRevisionCommittedEventArgs>? _changed;
        public int Subscribers { get; private set; }

        public event EventHandler<LibraryRevisionCommittedEventArgs>? ChangeCommitted
        {
            add
            {
                _changed += value;
                Subscribers++;
            }
            remove
            {
                _changed -= value;
                Subscribers--;
            }
        }

        public Task<Result<long>> GetCurrentRevisionAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Result<long>.Success(0));
        }

        public Task<Result<long>> CommitAsync(LibraryChangeSet changeSet, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<Result<LibraryChangeSet>> IncrementInTransactionAsync(DbConnection connection,
            DbTransaction transaction, LibraryChangeSet changeSet, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public void PublishCommitted(LibraryChangeSet changeSet)
        {
            _changed?.Invoke(this, new LibraryRevisionCommittedEventArgs(changeSet));
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body(request), Encoding.UTF8,
                    request.RequestUri!.AbsolutePath == CatalogPeerProtocol.ChangesPath
                        ? "application/x-ndjson"
                        : "application/json")
            });
        }
    }
}
