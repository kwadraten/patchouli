using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Files;
using Patchouli.Core.Import;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.Remote;
using Patchouli.Infrastructure.Import;
using Patchouli.Infrastructure.Snapshots;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Import;

namespace Patchouli.Tests;

public sealed class RemotePdfImportTests
{
    [Fact]
    public async Task
        Successful_upload_commits_peer_document_and_receipt_keeps_source_and_replays_identical_lost_response()
    {
        await using Fixture f = await Fixture.CreateAsync();
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        byte[] before = await File.ReadAllBytesAsync(f.Source);
        Guid operation = Guid.CreateVersion7();
        Result<LibraryFileImportOutcome> first =
            await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, operation));
        first.IsSuccess.Should().BeTrue(first.ErrorCode);
        first.Value.SourceDisposition.Should().Be(LocalSourceDisposition.Unchanged);
        first.Value.PlacedInManagedRoot.Should().BeTrue();
        first.Value.PageCount.Should().Be(3);
        (await File.ReadAllBytesAsync(f.Source)).Should().Equal(before);
        Result<LibraryFileImportOutcome> replay =
            await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, operation));
        replay.IsSuccess.Should().BeTrue(replay.ErrorCode);
        replay.Value.Should().Be(first.Value, "a lost response must not create a second import or revision");
        await f.AssertCounts(5, 1, 1);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        Directory.GetFiles(f.Managed).Should().ContainSingle();
        f.Peer.ScanBodies(f.Token);
        f.Peer.AssertNoResponseContains(f.Root);
        (await remote.Capture.GetCurrentTargetAsync()).Value.LibraryId.Should().Be(remote.Identity.LibraryId);
        remote.Capabilities.TranslationInvocation.Should().BeFalse();
        remote.Capabilities.Should()
            .Be(new LibrarySessionCapabilities(true, true, true, true, true, true, false, true, true, false, true,
                    true, true) with
                {
                    OcrQueue = true, OcrPresets = true, DocumentMedia = true, Search = true
                });
    }

    [Fact]
    public async Task Lost_response_after_commit_can_be_explicitly_replayed_without_double_import()
    {
        await using Fixture f = await Fixture.CreateAsync();
        LostResponseHandler handler = new(f.Peer.Transport());
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(f.Server.Endpoint!, f.Token),
                () => handler);
        connected.IsSuccess.Should().BeTrue();
        await using RemoteLibrarySession remote = connected.Value;
        Guid operation = Guid.CreateVersion7();
        Result<LibraryFileImportOutcome> lost =
            await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, operation));
        lost.ErrorCode.Should().Be(SessionErrorCodes.Disconnected);
        handler.Uploads.Should().Be(1, "the client must not retry an ambiguous write automatically");
        handler.Committed.Should().NotBeNull();
        Result<LibraryFileImportOutcome> replay =
            await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, operation));
        replay.IsSuccess.Should().BeTrue(replay.ErrorCode);
        replay.Value.Should().Be(handler.Committed);
        await f.AssertCounts(5, 1, 1);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        f.Peer.ScanBodies(f.Token);
    }

    [Theory]
    [InlineData("hash", LibraryImportErrors.HashMismatch)]
    [InlineData("length", LibraryImportErrors.LengthMismatch)]
    [InlineData("type", LibraryImportErrors.Unsupported)]
    [InlineData("oversize", LibraryImportErrors.TooLarge)]
    public async Task Invalid_upload_is_rejected_without_domain_writes_or_leftover_staging(string mode, string code)
    {
        await using Fixture f = await Fixture.CreateAsync();
        byte[] pdf = await File.ReadAllBytesAsync(f.Source);
        PeerPdfUploadMetadata metadata = await f.Metadata(Guid.CreateVersion7());
        if (mode == "hash")
        {
            metadata = metadata with { Sha256 = new string('0', 64) };
        }

        if (mode == "length")
        {
            metadata = metadata with { Length = pdf.Length + 1 };
        }

        if (mode == "type")
        {
            pdf = Encoding.UTF8.GetBytes("not a PDF despite its name");
            metadata = metadata with { Length = pdf.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(pdf)) };
        }

        if (mode == "oversize")
        {
            metadata = metadata with { Length = PeerPdfUploadProtocol.MaxBytes + 1 };
        }

        (int Status, string Body) reply = await f.Send(metadata, new ByteArrayContent(pdf));
        reply.Body.Should().Contain(code);
        await f.AssertCounts(4, 0, 0);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        Directory.GetFiles(f.Managed).Should().BeEmpty();
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Fingerprint_conflict_revocation_and_expired_operation_are_distinct_failures()
    {
        await using Fixture f = await Fixture.CreateAsync();
        PeerPdfUploadMetadata metadata = await f.Metadata(Guid.CreateVersion7());
        byte[] bytes = await File.ReadAllBytesAsync(f.Source);
        (await f.Send(metadata, new ByteArrayContent(bytes))).Status.Should().Be(200);
        (await f.Send(metadata with { FileName = "different.pdf" }, new ByteArrayContent(bytes))).Body.Should()
            .Contain(PeerImportErrors.Conflict);
        (await f.Send(metadata with { OperationId = Guid.CreateVersion7(DateTimeOffset.UtcNow.AddDays(-8)) },
            new ByteArrayContent(bytes))).Body.Should().Contain(PeerImportErrors.Expired);
        f.Server.RevokeCredential(f.Handle);
        (await f.Send(metadata, new ByteArrayContent(bytes))).Status.Should().Be(401);
        await f.AssertCounts(5, 1, 1);
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Client_surfaces_revocation_and_disconnect_without_touching_source()
    {
        await using Fixture f = await Fixture.CreateAsync();
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        f.Server.RevokeCredential(f.Handle);
        (await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, Guid.CreateVersion7()))).ErrorCode
            .Should().Be(SessionErrorCodes.AuthenticationFailed);
        await f.Server.StopAsync();
        (await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, Guid.CreateVersion7()))).ErrorCode
            .Should().Be(SessionErrorCodes.Disconnected);
        File.Exists(f.Source).Should().BeTrue();
        await f.AssertCounts(4, 0, 0);
    }

    [Fact]
    public async Task Per_credential_byte_quota_is_distinct_from_receipt_capacity()
    {
        await using Fixture f = await Fixture.CreateAsync();
        PeerPdfUploadMetadata metadata = await f.Metadata(Guid.CreateVersion7());
        for (int index = 0; index < 4; index++)
        {
            (int Status, string Body) reply =
                await f.Send(
                    metadata with { OperationId = Guid.CreateVersion7(), Length = PeerPdfUploadProtocol.MaxBytes },
                    new ByteArrayContent([1]));
            reply.Body.Should().Contain(LibraryImportErrors.LengthMismatch);
        }

        (await f.Send(metadata, new ByteArrayContent([1]))).Body.Should().Contain(LibraryImportErrors.Quota);
        await f.AssertCounts(4, 0, 0);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Malformed_and_future_operation_ids_are_rejected_by_the_real_peer()
    {
        await using Fixture f = await Fixture.CreateAsync();
        PeerPdfUploadMetadata metadata = await f.Metadata(Guid.CreateVersion7());
        foreach (Guid id in new[] { Guid.NewGuid(), Guid.CreateVersion7(DateTimeOffset.UtcNow.AddMinutes(6)) })
        {
            (await f.Send(metadata with { OperationId = id }, new ByteArrayContent([1]))).Body.Should()
                .Contain(PeerImportErrors.InvalidOperation);
        }

        await f.AssertCounts(4, 0, 0);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
    }

    [Fact]
    public async Task Dedupe_under_a_new_operation_records_the_existing_owner_in_the_same_transaction()
    {
        await using Fixture f = await Fixture.CreateAsync();
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        Result<LibraryFileImportOutcome> first =
            await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, Guid.CreateVersion7()));
        Result<LibraryFileImportOutcome> second =
            await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, Guid.CreateVersion7()));
        second.IsSuccess.Should().BeTrue(second.ErrorCode);
        second.Value.Reused.Should().BeTrue();
        second.Value.ItemId.Should().Be(first.Value.ItemId);
        second.Value.DocumentInstanceId.Should().Be(first.Value.DocumentInstanceId);
        await f.AssertCounts(5, 1, 2);
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Receipt_insert_failure_rolls_back_item_document_and_revision_and_releases_staging()
    {
        await using Fixture f = await Fixture.CreateAsync();
        long revision = (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision;
        await using (SqliteConnection connection = f.Peer.Session.Services.ConnectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "create trigger fail_peer_receipt before insert on peer_import_receipts begin select raise(abort, 'receipt fault'); end;");
        }

        await using RemoteLibrarySession remote = await f.ConnectAsync();
        (await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, Guid.CreateVersion7()))).IsFailure
            .Should().BeTrue();
        await f.AssertCounts(4, 0, 0);
        (await f.Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryRevision.Should().Be(revision);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        Directory.GetFiles(f.Managed).Should().BeEmpty();
    }

    [Fact]
    public async Task Capacity_rejection_is_retry_later_and_leaves_no_new_item_document_or_staging()
    {
        await using Fixture f = await Fixture.CreateAsync();
        await using (SqliteConnection connection = f.Peer.Session.Services.ConnectionFactory.CreateConnection())
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync("""
                                          with recursive n(x) as (select 1 union all select x+1 from n where x < @Cap)
                                          insert into peer_import_receipts select 'capacity-' || x, 'library', 'fingerprint', @Now, '{}' from n;
                                          """,
                new { Cap = PeerImportReplayPolicy.MaxReceipts, Now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        }

        await using RemoteLibrarySession remote = await f.ConnectAsync();
        Result<LibraryFileImportOutcome> result =
            await remote.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source, Guid.CreateVersion7()));
        result.ErrorCode.Should().Be(PeerImportErrors.Capacity);
        result.ErrorMessage.Should().Contain("retry later");
        await f.AssertCounts(4, 0, PeerImportReplayPolicy.MaxReceipts);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        Directory.GetFiles(f.Managed).Should().BeEmpty();
    }

    [Fact]
    public async Task Aborted_body_cleans_staging_and_writes_nothing()
    {
        await using Fixture f = await Fixture.CreateAsync();
        using CancellationTokenSource stop = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using AbortedContent content = new(started);
        Task<(int Status, string Body)> request = f.Send(await f.Metadata(Guid.CreateVersion7()), content, stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await request);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        while (f.Server.Status.ActiveRequests != 0 || Directory.GetFiles(f.Staging).Length != 0)
        {
            await Task.Delay(10, deadline.Token);
        }

        await f.AssertCounts(4, 0, 0);
    }

    [Fact]
    public async Task Restore_cutoff_rejects_old_operation_after_restart_and_accepts_post_restore_operation()
    {
        await using Fixture f = await Fixture.CreateAsync();
        PeerPdfUploadMetadata metadata = await f.Metadata(Guid.CreateVersion7(DateTimeOffset.UtcNow.AddSeconds(-1)));
        SnapshotPublisher publisher = new(new Core.Time.SystemClock());
        Result<SnapshotPublishResult> published = await publisher.PublishSnapshotAsync(
            new SnapshotPublishRequest(f.Peer.Database.Path, Path.Combine(f.Root, "sync"), "peer-test"));
        published.IsSuccess.Should().BeTrue(published.ErrorMessage);
        Result<SnapshotImportResult> restored =
            await new SnapshotImporter().ImportSnapshotToStagingAsync(
                new SnapshotImportRequest(published.Value.ManifestPath, Path.Combine(f.Root, "restore"),
                    metadata.LibraryId, f.Peer.Database.Path));
        restored.IsSuccess.Should().BeTrue(restored.ErrorMessage);
        // Opening the staged restore models the production activation boundary; the cutoff already exists on disk.
        LibrarySession session = (LibrarySession)await f.Peer.Runtime.OpenAsync(f.Peer.Request with
        {
            DatabasePath = restored.Value.StagingDatabasePath!
        });
        long cutoff;
        await using (SqliteConnection connection = session.Services.ConnectionFactory.CreateReadConnection())
        {
            await connection.OpenAsync();
            cutoff = await connection.ExecuteScalarAsync<long>(
                "select restore_cutoff_utc_ms from peer_import_state where singleton=1;");
        }

        await f.Server.StopAsync();
        await f.Server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        await f.RenewAsync();
        byte[] bytes = await File.ReadAllBytesAsync(f.Source);
        (await f.Send(metadata, new ByteArrayContent(bytes))).Body.Should()
            .Contain(PeerImportErrors.InvalidatedByRestore);
        Directory.GetFiles(f.Staging).Should().BeEmpty();
        await using RemoteLibrarySession remote = await f.ConnectAsync();
        Result<LibraryFileImportOutcome> result = await remote.Import.ImportFileAsync(
            new LibraryFileImportRequest(f.Source,
                Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(cutoff).AddMilliseconds(1))));
        result.IsSuccess.Should().BeTrue(result.ErrorCode);
        await using SqliteConnection checkedDb = session.Services.ConnectionFactory.CreateReadConnection();
        await checkedDb.OpenAsync();
        (await checkedDb.ExecuteScalarAsync<int>("select count(*) from items;")).Should().Be(5);
        (await checkedDb.ExecuteScalarAsync<int>("select count(*) from peer_import_receipts;")).Should().Be(1);
        f.Peer.ScanBodies(f.Token);
    }

    [Fact]
    public async Task Failed_restore_cutoff_write_rolls_back_receipt_clear_and_schema_reset_atomically()
    {
        await using Fixture f = await Fixture.CreateAsync();
        await using SqliteConnection connection = f.Peer.Session.Services.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            "insert into peer_import_receipts values('kept','library','fingerprint',0,'{}');");
        PeerImportReceiptStore brokenClock = new(f.Peer.Session.Services.ConnectionFactory, new ThrowingTime());
        await Assert.ThrowsAsync<InvalidOperationException>(() => brokenClock.ResetAfterRestoreAsync());
        (await connection.ExecuteScalarAsync<int>(
            "select count(*) from peer_import_receipts where operation_id='kept';")).Should().Be(1);
        (await connection.ExecuteScalarAsync<long>(
            "select restore_cutoff_utc_ms from peer_import_state where singleton=1;")).Should().Be(0);
    }

    [Fact]
    public async Task Local_import_uses_the_existing_pipeline_and_constructs_zero_transport()
    {
        await using Fixture f = await Fixture.CreateAsync();
        int transports = 0;
        await using LibraryDeviceRuntime local = new(f.Peer.Request, () =>
        {
            transports++;
            throw new InvalidOperationException();
        });
        LibrarySession session = (LibrarySession)await local.OpenAsync(f.Peer.Request);
        Result<LibraryFileImportOutcome> imported =
            await session.UseCases.Import.ImportFileAsync(new LibraryFileImportRequest(f.Source,
                Guid.CreateVersion7()));
        imported.IsSuccess.Should().BeTrue(imported.ErrorCode);
        transports.Should().Be(0);
        await f.AssertCounts(5, 1, 0);
    }

    [Fact]
    public async Task Prune_keeps_live_receipts_uses_age_index_and_never_turns_expired_replay_into_a_new_import()
    {
        await using Fixture f = await Fixture.CreateAsync();
        DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        FixedTime clock = new(now);
        PeerImportReceiptStore store = new(f.Peer.Session.Services.ConnectionFactory, clock);
        await using SqliteConnection connection = f.Peer.Session.Services.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            "insert into peer_import_receipts values('old','lib','fp',@Old,'{}'),('live','lib','fp',@Live,'{}');",
            new
            {
                Old = (now - PeerImportReplayPolicy.Retention).AddMilliseconds(-1).ToUnixTimeMilliseconds(),
                Live = (now - PeerImportReplayPolicy.Retention).ToUnixTimeMilliseconds()
            });
        (await store.PruneAsync()).Should().Be(1);
        (await connection.QuerySingleAsync<string>("select operation_id from peer_import_receipts;")).Should()
            .Be("live");
        IEnumerable<dynamic> plan =
            await connection.QueryAsync(
                "explain query plan delete from peer_import_receipts where created_utc_ms < 0;");
        string.Join(" ", plan.Select(row => (string)row.detail)).Should().Contain("idx_peer_import_receipts_created");
        PeerImportReplayPolicy
            .Validate(
                new PeerImportOperation(Guid.CreateVersion7(now - PeerImportReplayPolicy.Retention),
                    new string('a', 64)), now).Should().BeNull();
        PeerImportReplayPolicy
            .Validate(
                new PeerImportOperation(
                    Guid.CreateVersion7((now - PeerImportReplayPolicy.Retention).AddMilliseconds(-1)),
                    new string('a', 64)), now).Should().Be(PeerImportErrors.Expired);
        PeerImportReplayPolicy.Validate(new PeerImportOperation(Guid.NewGuid(), new string('a', 64)), now).Should()
            .Be(PeerImportErrors.InvalidOperation);
        PeerImportReplayPolicy
            .Validate(new PeerImportOperation(Guid.CreateVersion7(now.AddMinutes(6)), new string('a', 64)), now)
            .Should().Be(PeerImportErrors.InvalidOperation);
    }

    private sealed class LostResponseHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal int Uploads { get; private set; }
        internal LibraryFileImportOutcome? Committed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath == PeerPdfUploadProtocol.Path && ++Uploads == 1)
            {
                string body = await response.Content.ReadAsStringAsync(cancellationToken);
                Committed = JsonSerializer.Deserialize<CatalogPeerReply<LibraryFileImportOutcome>>(body,
                    CatalogPeerProtocol.Json)!.Value;
                response.Dispose();
                throw new HttpRequestException("Simulated lost response after the peer committed.");
            }

            return response;
        }
    }

    private sealed class ThrowingTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            throw new InvalidOperationException("Clock fault before cutoff commit.");
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }

    private sealed class AbortedContent(TaskCompletionSource started) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return SerializeToStreamAsync(stream, context, CancellationToken.None);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken token)
        {
            await stream.WriteAsync("%PDF-1.7\n"u8.ToArray(), token);
            await stream.FlushAsync(token);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        internal RemoteCatalogSessionTests.Peer Peer { get; private init; } = null!;
        internal CatalogPeerHost Server { get; private init; } = null!;
        internal string Root { get; private init; } = "";
        internal string Source { get; private init; } = "";
        internal string Managed => Path.Combine(Root, "managed");
        internal string Staging => Path.Combine(Root, "staging");
        internal string Token { get; private set; } = "";
        internal string Handle { get; private set; } = "";

        internal static async Task<Fixture> CreateAsync(long max = PeerPdfUploadProtocol.MaxBytes)
        {
            RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
            string root = Path.Combine(Path.GetDirectoryName(peer.Database.Path)!,
                "peer-upload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, "managed"));
            Directory.CreateDirectory(Path.Combine(root, "staging"));
            string source = TestFixtures.CopyRealThreePagePdfTo(root, "caller-private.pdf");
            PatchouliAppSettings settings = PatchouliAppSettings.Load(peer.Request.SettingsPath!);
            (settings with { Sync = settings.Sync with { DeviceId = Guid.NewGuid().ToString("D") } })
                .Save(peer.Request.SettingsPath!).IsSuccess.Should().BeTrue();
            (await peer.Session.Services.FileResolution.AddSearchRootAsync(new SelectedFileSearchRoot(
                    Path.Combine(root, "managed"),
                    "local", FileSearchRootAuthorizationKinds.None, null, null, DateTimeOffset.UtcNow))).IsSuccess
                .Should()
                .BeTrue();
            CatalogPeerHost server = new(peer.Runtime, (_, _, _) => { }, uploadDirectory: Path.Combine(root, "staging"),
                maxUploadBytes: max);
            await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
            CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
            return new Fixture
            {
                Peer = peer, Server = server, Root = root, Source = source, Token = grant.TakeSecret()!,
                Handle = grant.Handle
            };
        }

        internal async Task RenewAsync()
        {
            CatalogPeerCredentialGrant grant = await Server.IssueCredentialAsync(TimeSpan.FromHours(1));
            Token = grant.TakeSecret()!;
            Handle = grant.Handle;
        }

        internal async Task<RemoteLibrarySession> ConnectAsync()
        {
            Result<RemoteLibrarySession> result =
                await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(Server.Endpoint!, Token),
                    Peer.Transport);
            result.IsSuccess.Should().BeTrue(result.ErrorCode);
            return result.Value;
        }

        internal async Task<PeerPdfUploadMetadata> Metadata(Guid operation)
        {
            LibraryCatalogIdentity identity = (await Peer.Session.UseCases.Catalog.GetIdentityAsync()).Value;
            return new PeerPdfUploadMetadata(identity.LibraryId, operation, "C:\\caller-private\\book.pdf",
                new FileInfo(Source).Length,
                Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Source))));
        }

        internal async Task<(int Status, string Body)> Send(PeerPdfUploadMetadata metadata, HttpContent content,
            CancellationToken token = default)
        {
            using HttpClient http = new(Peer.Transport());
            using HttpRequestMessage request = new(HttpMethod.Post, Server.Endpoint + PeerPdfUploadProtocol.Path)
                { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            request.Headers.Add(PeerPdfUploadProtocol.Header,
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(metadata, CatalogPeerProtocol.Json)));
            using HttpResponseMessage response = await http.SendAsync(request, token);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }

        internal async Task AssertCounts(int items, int documents, int receipts)
        {
            await using SqliteConnection connection = Peer.Session.Services.ConnectionFactory.CreateReadConnection();
            await connection.OpenAsync();
            (await connection.ExecuteScalarAsync<int>("select count(*) from items;")).Should().Be(items);
            (await connection.ExecuteScalarAsync<int>("select count(*) from document_instances;")).Should()
                .Be(documents);
            (await connection.ExecuteScalarAsync<int>("select count(*) from peer_import_receipts;")).Should()
                .Be(receipts);
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            await Peer.DisposeAsync();
        }
    }
}
