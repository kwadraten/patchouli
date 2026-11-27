using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Documents;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Documents;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("switch", false)]
    [InlineData("drop", true)]
    [InlineData("revoke", true)]
    public async Task Remote_page_owner_cleanup_policy_is_exact_and_releases_the_single_lexical_lease(string intent,
        bool preserved)
    {
        PageLeaseCounts leases = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath,
            source: inner => new PageLeaseSource(inner, leases));
        using CancellationTokenSource cut = new();
        CancellationToken cutToken = cut.Token;
        await using RemoteLibrarySession remote =
            await peer.ConnectAsync(decorate: inner => new CutPageOwnerHandler(inner, cutToken));
        RemotePageContentUseCases group = (RemotePageContentUseCases)remote.PageContent;
        PageEditStart start = (await group.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        DocumentBox box = start.Baseline.Boxes.Single();
        (await group.UpdateLeafAsync(start.Session.SessionId,
                new UpdateLeafCommand(box.BoxId, DocumentBoxType.Text, new TextBoxPayload("durable remote edit"))))
            .IsSuccess.Should().BeTrue();
        await leases.WhenActive(1).WaitAsync(TimeSpan.FromSeconds(5));
        leases.Active.Should().Be(1, "only the owner stream holds a Library lease between RPCs");
        Task drained = leases.Drained;
        if (intent == "switch")
        {
            await remote.DisposeAsync();
        }
        else if (intent == "drop")
        {
            cut.Cancel();
        }
        else
        {
            peer.Server.RevokeCredential(peer.Handle);
        }

        await group.OwnersEnded.WaitAsync(TimeSpan.FromSeconds(10));
        await drained.WaitAsync(TimeSpan.FromSeconds(10));
        group.IsSessionActive(start.Session.SessionId).Should().BeFalse();
        group.IsCurrent(start.Baseline).Should().BeFalse();
        await using SqliteConnection db = _library.ConnectionFactory.CreateConnection();
        await db.OpenAsync();
        string? payload = await db.QuerySingleOrDefaultAsync<string>(
            "select payload_json from document_boxes where tree_revision_id = @Revision and box_id = @Box",
            new { Revision = start.Session.DraftRevisionId.ToString(), Box = box.BoxId.ToString() });
        if (preserved)
        {
            payload.Should().Contain("durable remote edit");
            CatalogPeerCredentialGrant grant = await peer.Server.IssueCredentialAsync(TimeSpan.FromHours(1));
            Result<RemoteLibrarySession> fresh =
                await RemoteLibrarySession.ConnectAsync(
                    new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, grant.TakeSecret()!));
            await using RemoteLibrarySession reconnect = fresh.Value;
            Result<PageEditStart> blocked =
                await reconnect.PageContent.BeginPageEditAsync(_library.DocumentA, _library.PageA1);
            blocked.ErrorCode.Should().Be(PageEditConcurrencyErrors.StaleDraft);
            blocked.ErrorMessage.Should().Contain("preserved").And.Contain("NOT started");
            (await db.ExecuteScalarAsync<int>(
                "select count(*) from document_tree_revisions where edit_session_id = @Id",
                new { Id = start.Session.SessionId.ToString() })).Should().Be(1);
        }
        else
        {
            payload.Should().BeNull();
        }

        leases.Active.Should().Be(0);
        leases.Duplicates.Should().Be(0);
        leases.Acquired.Should().Be(leases.Released);
    }

    [Theory]
    [InlineData("switch")]
    [InlineData("drop")]
    [InlineData("revoke")]
    public async Task Unadopted_remote_begin_orphan_is_removed_exactly_once_for_every_cleanup_intent(string intent)
    {
        PageLeaseCounts leases = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath,
            source: inner => new PageLeaseSource(inner, leases));
        await using (SqliteConnection db = _library.ConnectionFactory.CreateConnection())
        {
            await db.OpenAsync();
            await db.ExecuteAsync(
                "create table remote_cleanup_audit(revision text); create trigger remote_cleanup_deleted after delete on document_tree_revisions when old.edit_session_id is not null begin insert into remote_cleanup_audit values(old.tree_revision_id); end;");
        }

        using HttpClient http = new();
        Guid owner = Guid.NewGuid();
        using HttpRequestMessage streamRequest = new(HttpMethod.Get,
            peer.Server.Endpoint + PeerPageContentProtocol.OwnerPath + "?owner=" + owner + "&library=" +
            (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId);
        streamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.Token);
        using HttpResponseMessage
            stream = await http.SendAsync(streamRequest, HttpCompletionOption.ResponseHeadersRead);
        stream.StatusCode.Should().Be(HttpStatusCode.OK);
        CatalogPeerReply<PageEditStart> begin = await PageOwnerRpc<PageEditStart>(http, peer, owner, null, "begin",
            new PeerPageLocation(_library.DocumentA, _library.PageA1));
        begin.ErrorCode.Should().BeNull();
        PageEditSession session = begin.Value!.Session;
        Task drained = leases.Drained;
        if (intent == "switch")
        {
            (await PageOwnerRpc<PeerPageAck>(http, peer, owner, session.SessionId, "end-owner", new { })).ErrorCode
                .Should().BeNull();
        }
        else if (intent == "drop")
        {
            stream.Dispose();
        }
        else
        {
            peer.Server.RevokeCredential(peer.Handle);
        }

        await drained.WaitAsync(TimeSpan.FromSeconds(10));
        await using SqliteConnection after = _library.ConnectionFactory.CreateConnection();
        await after.OpenAsync();
        (await after.ExecuteScalarAsync<int>("select count(*) from remote_cleanup_audit where revision = @Revision",
            new { Revision = session.DraftRevisionId.ToString() })).Should().Be(1);
        (await after.ExecuteScalarAsync<int>("select count(*) from document_tree_revisions where edit_session_id = @Id",
            new { Id = session.SessionId.ToString() })).Should().Be(0);
        leases.Duplicates.Should().Be(0);
        leases.Acquired.Should().Be(leases.Released);
    }

    [Fact]
    public async Task
        Owner_heartbeat_virtual_time_transient_stall_only_invalidates_cache_then_real_loss_seals_and_preserves()
    {
        FakeTimeProvider serverTime = new(DateTimeOffset.UtcNow);
        FakeTimeProvider clientTime = new(serverTime.GetUtcNow());
        PageLeaseCounts leases = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath, peerTime: serverTime,
            source: inner => new PageLeaseSource(inner, leases));
        await using RemoteLibrarySession remote = await peer.ConnectAsync(clientTime);
        RemotePageContentUseCases group = (RemotePageContentUseCases)remote.PageContent;
        PageEditStart start = (await group.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        Task invalidated = group.CacheInvalidated;
        Task drained = leases.Drained;
        clientTime.Advance(TimeSpan.FromSeconds(3));
        await invalidated.WaitAsync(TimeSpan.FromSeconds(5));
        group.IsCurrent(start.Baseline).Should().BeFalse();
        group.IsSessionActive(start.Session.SessionId).Should().BeFalse();
        peer.Session.UseCases.PageContent.IsSessionActive(start.Session.SessionId).Should()
            .BeTrue("a transient missed2s heartbeat is cache-only, not cleanup");
        leases.Active.Should().Be(1);
        clientTime.Advance(TimeSpan.FromSeconds(8));
        await group.OwnersEnded.WaitAsync(TimeSpan.FromSeconds(5));
        await drained.WaitAsync(TimeSpan.FromSeconds(10));
        (await peer.Session.Services.DocumentTrees.GetPageEditAsync(start.Session.SessionId)).IsSuccess.Should()
            .BeTrue("adopted durable rows survive real10s loss");
        peer.Session.UseCases.PageContent.IsSessionActive(start.Session.SessionId).Should().BeFalse();
        leases.Active.Should().Be(0);
        leases.Duplicates.Should().Be(0);
    }

    [Fact]
    public async Task Foreign_and_expired_owner_ids_cannot_resume_or_reopen_and_silent_owner_cannot_block_shutdown()
    {
        FakeTimeProvider time = new(DateTimeOffset.UtcNow);
        PageLeaseCounts leases = new();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath, peerTime: time,
            source: inner => new PageLeaseSource(inner, leases));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        PageEditStart start = (await remote.PageContent.BeginPageEditAsync(_library.DocumentA, _library.PageA1)).Value;
        Guid owner =
            peer.Bodies.Select(body => JsonNode.Parse(body)).First(node => node?["ownerId"] is not null)!["ownerId"]!
                .GetValue<Guid>();
        using HttpClient http = new();
        CatalogPeerCredentialGrant foreign = await peer.Server.IssueCredentialAsync(TimeSpan.FromHours(1));
        string secret = foreign.TakeSecret()!;
        CatalogPeerReply<PeerPageAck> denied =
            await PageOwnerRpc<PeerPageAck>(http, peer, owner, start.Session.SessionId, "resume", new { }, secret);
        denied.ErrorCode.Should().Be(CatalogPeerProtocol.Unauthorized);
        Task drained = leases.Drained;
        time.Advance(TimeSpan.FromSeconds(121));
        await ((RemotePageContentUseCases)remote.PageContent).OwnersEnded.WaitAsync(TimeSpan.FromSeconds(5));
        await drained.WaitAsync(TimeSpan.FromSeconds(10));
        (await PageOwnerRpc<PeerPageAck>(http, peer, owner, start.Session.SessionId, "resume", new { })).ErrorCode
            .Should().Be(PageEditConcurrencyErrors.EndedSession);
        using (HttpResponseMessage replay = await OpenRawOwner(http, peer,
                   (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId, owner, peer.Token))
        {
            replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            JsonNode.Parse(await replay.Content.ReadAsStringAsync())!["errorCode"]!.GetValue<string>().Should()
                .Be(PageEditConcurrencyErrors.EndedSession);
        }

        // A newly registered owner is deliberately never consumed by the client; shutdown must not await its heartbeat/lifetime.
        Guid silent = Guid.NewGuid();
        using HttpRequestMessage request = new(HttpMethod.Get,
            peer.Server.Endpoint + PeerPageContentProtocol.OwnerPath + "?owner=" + silent + "&library=" +
            (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.Token);
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await peer.Server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await leases.Drained.WaitAsync(TimeSpan.FromSeconds(5));
        leases.Duplicates.Should().Be(0);
        leases.Acquired.Should().Be(leases.Released);
    }

    private static async Task<CatalogPeerReply<T>> PageOwnerRpc<T>(HttpClient http, DataPeer peer, Guid owner,
        PageEditSessionId? session, string op, object input, string? credential = null) where T : class
    {
        LibraryId library = (await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId;
        using HttpRequestMessage request = new(HttpMethod.Post, peer.Server.Endpoint + PeerPageContentProtocol.Path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential ?? peer.Token);
        request.Headers.ExpectContinue = true;
        request.Content = JsonContent.Create(
            new PeerInteractionRequest(library, op,
                JsonSerializer.SerializeToElement(
                    new PeerPageCall(owner, session,
                        JsonSerializer.SerializeToElement(input, input.GetType(), CatalogPeerProtocol.Json)),
                    CatalogPeerProtocol.Json)), options: CatalogPeerProtocol.Json);
        using HttpResponseMessage response = await http.SendAsync(request);
        return JsonSerializer.Deserialize<CatalogPeerReply<T>>(await response.Content.ReadAsStringAsync(),
            CatalogPeerProtocol.Json)!;
    }

    private sealed class PageLeaseCounts
    {
        private readonly object _gate = new();
        public int Active;
        public int Acquired;
        public int Released;
        public int Duplicates;
        private TaskCompletionSource _drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<int, TaskCompletionSource> _waiters = [];

        public Task WhenActive(int count)
        {
            lock (_gate)
            {
                if (Active == count)
                {
                    return Task.CompletedTask;
                }

                if (!_waiters.TryGetValue(count, out TaskCompletionSource? waiter))
                {
                    _waiters[count] =
                        waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                return waiter.Task;
            }
        }

        private void Notify()
        {
            if (_waiters.Remove(Active, out TaskCompletionSource? waiter))
            {
                waiter.TrySetResult();
            }
        }

        public Task Drained
        {
            get
            {
                lock (_gate)
                {
                    return Active == 0 ? Task.CompletedTask : _drain.Task;
                }
            }
        }

        public void Acquire()
        {
            lock (_gate)
            {
                if (Active++ == 0)
                {
                    _drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                Acquired++;
                Notify();
            }
        }

        public void Release()
        {
            lock (_gate)
            {
                Released++;
                if (--Active == 0)
                {
                    _drain.TrySetResult();
                }

                Notify();
            }
        }
    }

    private sealed class PageLeaseSource(ILibraryRequestSource inner, PageLeaseCounts counts) : ILibraryRequestSource
    {
        public long Generation => inner.Generation;
        public bool IsAvailable => inner.IsAvailable;

        public ILibraryRequestLease? TryAcquire()
        {
            ILibraryRequestLease? lease = inner.TryAcquire();
            if (lease is null)
            {
                return null;
            }

            counts.Acquire();
            return new CountedPageLease(lease, counts);
        }
    }

    private sealed class CountedPageLease(ILibraryRequestLease inner, PageLeaseCounts counts) : ILibraryRequestLease
    {
        private int _disposed;
        public ILibraryUseCases UseCases => inner.UseCases;
        public long Generation => inner.Generation;
        public bool IsCurrent => inner.IsCurrent;
        public CancellationToken Invalidation => inner.Invalidation;

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposed) != 1)
            {
                Interlocked.Increment(ref counts.Duplicates);
                return;
            }

            inner.Dispose();
            counts.Release();
        }
    }

    private sealed class CutPageOwnerHandler(HttpMessageHandler inner, CancellationToken cut) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken token)
        {
            HttpResponseMessage response = await base.SendAsync(request, token);
            if (request.RequestUri!.AbsolutePath == PeerPageContentProtocol.OwnerPath)
            {
                HttpContent old = response.Content;
                response.Content = new CutOwnerContent(old, cut);
            }

            return response;
        }
    }

    private sealed class CutOwnerContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly CancellationToken _cut;

        public CutOwnerContent(HttpContent inner, CancellationToken cut)
        {
            _inner = inner;
            _cut = cut;
            foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return _inner.CopyToAsync(stream);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken token)
        {
            return new CutOwnerStream(await _inner.ReadAsStreamAsync(token), _cut);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class CutOwnerStream(Stream inner, CancellationToken cut) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cut, token);
            try
            {
                return await inner.ReadAsync(buffer, linked.Token);
            }
            catch (OperationCanceledException) when (cut.IsCancellationRequested)
            {
                throw new IOException("Injected physical owner stream loss.");
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override void Flush()
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
