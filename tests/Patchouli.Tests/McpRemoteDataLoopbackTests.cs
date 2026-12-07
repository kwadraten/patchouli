using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Documents;
using Patchouli.Core.Library;
using Patchouli.Core.Ids;
using Patchouli.Core.Layout;
using Patchouli.Core.Results;
using Patchouli.Core.Time;
using Patchouli.Host.Composition;
using Patchouli.Host.Remote;
using Patchouli.Host.Lifecycle;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Bibliography;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.Documents;
using Patchouli.Infrastructure.Rendering;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UI;
using Patchouli.UseCases.Documents;
using Patchouli.UseCases.ItemRead;
using Patchouli.UseCases.ItemWrite;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("active")]
    [InlineData("trash")]
    [InlineData("merged")]
    [InlineData("unknown")]
    public async Task Loopback_item_read_both_selectors_preserve_local_projection_and_lifecycle(string state)
    {
        ItemMetadata item = (await _library.Items.GetItemAsync(_library.BookA)).Value;
        await SetRemoteItemState(state);
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.ItemRead.Should().BeTrue();
        ItemId id = state == "unknown" ? ItemId.New() : item.ItemId;
        foreach (LibraryItemReadRequest request in new[]
                 {
                     new LibraryItemReadRequest(id),
                     new LibraryItemReadRequest(CitationKey: state == "unknown" ? "no-such-key" : item.CitationKey)
                 })
        {
            Result<LibraryItemReadResult> expected = await peer.Session.UseCases.ItemRead.ReadAsync(request);
            Result<LibraryItemReadResult> actual = await remote.ItemRead.ReadAsync(request);
            actual.IsSuccess.Should().BeTrue(actual.ErrorCode);
            JsonSerializer.Serialize(actual.Value).Should().Be(JsonSerializer.Serialize(expected.Value));
        }

        peer.AssertSafe();
    }

    [Theory]
    [InlineData("success")]
    [InlineData("same_content_rewrite")]
    [InlineData("stale")]
    [InlineData("unknown")]
    [InlineData("trash")]
    [InlineData("merged")]
    public async Task Loopback_item_write_reuses_local_CAS_and_revision_transaction_without_partial_state(string state)
    {
        ItemMetadata original = (await _library.Items.GetItemAsync(_library.BookA)).Value;
        JsonNode root = McpYamlCodec.Decode((await _library.Api.GetItemYamlAsync(_library.BookA, true)).Value);
        string token = root["extensions"]!["patchouli"]!["updated_at"]!.GetValue<string>();
        DateTimeOffset expected = ItemWritePreconditions.Parse(token).Value;
        if (state != "same_content_rewrite")
        {
            root["csl"]!["title"] = "Remote writer committed";
        }

        if (state == "stale")
        {
            expected = expected.AddSeconds(-1);
        }

        await SetRemoteItemState(state);
        await using TemporarySqliteDatabase baseline = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using (SqliteConnection source = _library.ConnectionFactory.CreateConnection())
        await using (SqliteConnection destination = baseline.ConnectionFactory.CreateConnection())
        {
            await source.OpenAsync();
            await destination.OpenAsync();
            source.BackupDatabase(destination);
        }

        FixedClock clock = new(expected.AddHours(2));
        (McpReadApi Read, McpWriteApi Writer, ItemService Items) localWriter =
            ItemWriter(baseline.ConnectionFactory, clock);
        LocalLibraryItemWriteUseCases port = new(localWriter.Writer);
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath, clock);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.ItemWrite.Should().BeTrue();
        long revision = await ItemRevision(_library.ConnectionFactory);
        string before = await ItemWriteState(_library.ConnectionFactory);
        LibraryItemWriteRequest request = new(state == "unknown" ? ItemId.New() : _library.BookA, expected,
            McpYamlCodec.Encode(root));
        Result<LibraryItemWriteResult> local = await port.WriteAsync(request);
        Result<LibraryItemWriteResult> actual = await remote.ItemWrite.WriteAsync(request);
        actual.IsSuccess.Should().Be(local.IsSuccess);
        actual.ErrorCode.Should().Be(local.ErrorCode);
        if (actual.IsSuccess)
        {
            JsonSerializer.Serialize(actual.Value).Should().Be(JsonSerializer.Serialize(local.Value));
            (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision + 1);
            ItemMetadata after = (await peer.Session.Services.Items.GetItemAsync(original.ItemId)).Value;
            after.ItemId.Should().Be(original.ItemId);
            after.LibraryId.Should().Be(original.LibraryId);
            after.CitationKey.Should().Be(original.CitationKey);
        }
        else
        {
            (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
        }

        JsonNode sent = peer.Bodies.Select(text => JsonNode.Parse(text)).Where(node =>
                node?["operation"]?.GetValue<string>() == "item" && node["payload"]?["expectedUpdatedAt"] is not null)
            .Last()!;
        sent["payload"]!["expectedUpdatedAt"]!.GetValue<string>().Should()
            .Be(expected.ToString("O", CultureInfo.InvariantCulture));
        await port.StopAsync();
        peer.AssertSafe();
    }

    [Theory]
    [InlineData("ordered")]
    [InlineData("empty")]
    [InlineData("mid_ocr")]
    [InlineData("unknown_document")]
    [InlineData("unknown_page")]
    public async Task Loopback_committed_page_navigation_and_XML_preserve_local_ordering_and_publication(string state)
    {
        DocumentTreeService tree = new(_library.ConnectionFactory, new SystemClock(), new MarkdigMarkdownEngine());
        if (state is "empty" or "mid_ocr")
        {
            DocumentBoxSeed[] seeds = state == "empty"
                ? Array.Empty<DocumentBoxSeed>()
                : new[]
                {
                    new DocumentBoxSeed(null, null, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .7, .1),
                        new TextBoxPayload("UNPUBLISHED REMOTE OCR"))
                };
            Result<DocumentTreeRevision> working = await tree.BeginWorkingRevisionAsync(_library.DocumentA,
                _library.PageA1, seeds, DocumentTreeRevisionSource.OcrAdopted);
            working.IsSuccess.Should().BeTrue(working.ErrorMessage);
            if (state == "empty")
            {
                (await tree.CommitWorkingRevisionAsync(working.Value.TreeRevisionId)).IsSuccess.Should().BeTrue();
            }
        }

        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.DocumentPageRead.Should().BeTrue();
        DocumentInstanceId document = state == "unknown_document" ? DocumentInstanceId.New() : _library.DocumentA;
        Result<DocumentPageNavigation> localNav = await peer.Session.UseCases.DocumentPageRead.GetPagesAsync(document);
        Result<DocumentPageNavigation> remoteNav = await remote.DocumentPageRead.GetPagesAsync(document);
        remoteNav.ErrorCode.Should().Be(localNav.ErrorCode);
        if (localNav.IsSuccess)
        {
            JsonSerializer.Serialize(remoteNav.Value).Should().Be(JsonSerializer.Serialize(localNav.Value));
            remoteNav.Value.Pages.Select(page => page.Index).Should().BeInAscendingOrder();
        }

        CommittedPageTextRequest request = new(document, state == "unknown_page" ? PageId.New() : _library.PageA1,
            state == "unknown_page" ? 999 : 1);
        Result<CommittedPageText> local = await peer.Session.UseCases.DocumentPageRead.ReadTextAsync(request);
        Result<CommittedPageText> actual = await remote.DocumentPageRead.ReadTextAsync(request);
        actual.ErrorCode.Should().Be(local.ErrorCode);
        if (local.IsSuccess)
        {
            actual.Value.Should().Be(local.Value);
            actual.Value.Xml.Should().NotContain("UNPUBLISHED REMOTE OCR");
            if (state == "empty")
            {
                XDocument.Parse(actual.Value.Xml).Descendants("box").Should().BeEmpty();
            }
        }

        peer.AssertSafe();
    }

    [Fact]
    public async Task Loopback_rev_box_and_ranges_keep_nested_partial_box_XML_and_full_MCP_envelopes_byte_identical()
    {
        DocumentTreeService tree = new(_library.ConnectionFactory, new SystemClock(), new MarkdigMarkdownEngine());
        DocumentTreeRevision historical =
            (await tree.GetCurrentRevisionAsync(_library.DocumentA, _library.PageA1)).Value;
        DocumentBoxId parent = DocumentBoxId.New();
        DocumentBoxId child = DocumentBoxId.New();
        DocumentBoxId sibling = DocumentBoxId.New();
        Result<DocumentTreeRevision> working = await tree.BeginWorkingRevisionAsync(_library.DocumentA, _library.PageA1,
        [
            new DocumentBoxSeed(parent, null, 0, DocumentBoxType.LogicalPage, null, new NormalizedBBox(0, 0, 1, 1),
                null),
            new DocumentBoxSeed(child, parent, 0, DocumentBoxType.Text, null, new NormalizedBBox(.1, .1, .8, .1),
                new TextBoxPayload("IN RANGE")),
            new DocumentBoxSeed(sibling, parent, 1, DocumentBoxType.Text, null, new NormalizedBBox(.1, .4, .8, .1),
                new TextBoxPayload("OUTSIDE RANGE"))
        ], DocumentTreeRevisionSource.ManualEdit);
        working.IsSuccess.Should().BeTrue(working.ErrorMessage);
        (await tree.CommitWorkingRevisionAsync(working.Value.TreeRevisionId)).IsSuccess.Should().BeTrue();
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        McpCommandService local = new(peer.Session.UseCases);
        McpCommandService transported = new(remote);
        foreach (McpFetchRequest request in new[]
                 {
                     new McpFetchRequest([McpResourceUris.PageUri(_library.DocumentA, 1)], "boxes:2-2", null),
                     new McpFetchRequest(
                         [McpResourceUris.EvidencePageUri(_library.DocumentA, 1, working.Value.TreeRevisionId, child)],
                         "boxes:3-3", null),
                     new McpFetchRequest(
                         [McpResourceUris.EvidencePageUri(_library.DocumentA, 1, historical.TreeRevisionId)], null,
                         null),
                     new McpFetchRequest([McpResourceUris.DocumentUri(_library.DocumentA)], "pages:2-2", null)
                 })
        {
            McpCommandResult<McpFetchMeta, McpFetchResult> expected = await local.FetchAsync(request);
            McpCommandResult<McpFetchMeta, McpFetchResult> actual = await transported.FetchAsync(request);
            actual.IsSuccess.Should().BeTrue(actual.Error?.Detail);
            JsonSerializer.Serialize(actual.Envelope).Should().Be(JsonSerializer.Serialize(expected.Envelope));
            if (request.Range == "boxes:2-2")
            {
                actual.Envelope!.Entries.Single().Content.Should().Contain("IN RANGE").And.NotContain("OUTSIDE RANGE");
            }
        }

        peer.AssertSafe();
    }

    private async Task SetRemoteItemState(string state)
    {
        if (state is not ("trash" or "merged"))
        {
            return;
        }

        await using SqliteConnection connection = _library.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        if (state == "trash")
        {
            await connection.ExecuteAsync("update items set deleted_at = @Now where item_id = @Id",
                new { Now = DateTimeOffset.UtcNow.ToString("O"), Id = _library.BookA.ToString() });
        }
        else
        {
            await connection.ExecuteAsync("update items set merged_into_item_id = @Target where item_id = @Id",
                new { Target = _library.BookB.ToString(), Id = _library.BookA.ToString() });
        }
    }

    private sealed class DataPeer : IAsyncDisposable
    {
        public LibraryDeviceRuntime Runtime = null!;
        public LibrarySession Session = null!;
        public TemporaryAppSettingsFile Settings = null!;
        public string Database = "";
        public string Token = "";
        public string Handle = "";
        public CatalogPeerHost? ServerOverride;
        public CatalogPeerHost Server => ServerOverride ?? Runtime.CatalogPeer;
        public ConcurrentQueue<string> Bodies = new();

        public static async Task<DataPeer> CreateAsync(string database, IClock? clock = null,
            TimeProvider? peerTime = null,
            Func<UseCases.ILibraryRequestSource, UseCases.ILibraryRequestSource>? source = null,
            Func<LibrarySession, Task>? initialize = null)
        {
            TemporaryAppSettingsFile settings = new();
            LibrarySessionOpenRequest request = new(database, LibrarySessionOwnership.None,
                PatchouliAppSettings.Load(settings.Path), settings.Path,
                Infrastructure: new HostInfrastructureOptions
                    { Clock = clock ?? new FixedClock(DateTimeOffset.UtcNow.AddHours(2)) });
            LibraryDeviceRuntime runtime = new(request);
            LibrarySession session = (LibrarySession)await runtime.OpenAsync(request);
            if (initialize is not null)
            {
                await initialize(session);
            }

            CatalogPeerHost? overridden = peerTime is not null || source is not null
                ? new CatalogPeerHost(source?.Invoke(runtime) ?? runtime, (_, _, _) => { }, peerTime)
                : null;
            CatalogPeerHost server = overridden ?? runtime.CatalogPeer;
            await server.StartAsync(RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
            CatalogPeerCredentialGrant grant = await server.IssueCredentialAsync(TimeSpan.FromHours(1));
            return new DataPeer
            {
                Runtime = runtime, Session = session, Settings = settings, Database = database,
                ServerOverride = overridden,
                Token = grant.TakeSecret()!, Handle = grant.Handle
            };
        }

        public async Task<RemoteLibrarySession> ConnectAsync(TimeProvider? clock = null,
            Func<HttpMessageHandler, HttpMessageHandler>? decorate = null)
        {
            ConcurrentQueue<string> bodies = Bodies;
            Result<RemoteLibrarySession> result = await RemoteLibrarySession.ConnectAsync(
                new RemoteLibraryConnectionProfile(Server.Endpoint!, Token),
                () => decorate?.Invoke(new DataWire(new HttpClientHandler(), bodies)) ??
                      new DataWire(new HttpClientHandler(), bodies), timeProvider: clock);
            result.IsSuccess.Should().BeTrue(result.ErrorCode);
            return result.Value;
        }

        public void AssertSafe()
        {
            foreach (string body in Bodies)
            {
                body.Should().NotContain(Token).And.NotContain("nativeHandle");
                using JsonDocument document = JsonDocument.Parse(body);
                foreach (string value in DataStrings(document.RootElement))
                {
                    value.Should().NotContain(Token).And.NotContain(Database).And.NotContain(Settings.Path);
                }
            }
        }

        private static IEnumerable<string> DataStrings(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                yield return element.GetString()!;
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                foreach (string value in DataStrings(property.Value))
                {
                    yield return value;
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement child in element.EnumerateArray())
                foreach (string value in DataStrings(child))
                {
                    yield return value;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (ServerOverride is not null)
            {
                await ServerOverride.DisposeAsync();
            }

            await Runtime.DisposeAsync();
            Settings.Dispose();
        }
    }

    private sealed class DataWire(HttpMessageHandler inner, ConcurrentQueue<string> bodies) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                bodies.Enqueue(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (response.Content.Headers.ContentType?.MediaType == "application/x-ndjson")
            {
                response.Content = PeerStreamRecordingContent.Wrap(response.Content, bodies);
            }
            else
            {
                bodies.Enqueue(await response.Content.ReadAsStringAsync(cancellationToken));
            }

            return response;
        }
    }
}
