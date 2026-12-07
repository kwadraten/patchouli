using System.Reflection;
using System.Text;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Infrastructure.LibraryIdentity;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UseCases.Browse;
using Patchouli.UseCases.Catalog;

namespace Patchouli.Tests;

public sealed class LibraryBrowseUseCaseTests
{
    [Fact]
    public async Task Empty_filter_set_pages_by_updated_at_and_ASC_id_ties_with_exact_totals_and_fields()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using SqliteConnection db = peer.Session.Services.ConnectionFactory.CreateWriteConnection();
        await db.OpenAsync();
        await db.ExecuteAsync("update items set updated_at = @Time, citation_key = title || '2026', status = 'read';",
            new { Time = "2026-01-02T00:00:00.0000000+00:00" });
        Result<McpBrowseItemPage> legacy = await peer.Session.Services.Mcp.BrowseItemsAsync(0, 50);
        Result<LibraryBrowsePage> first =
            await peer.Session.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(2, Filters: []));
        first.IsSuccess.Should().BeTrue(first.ErrorCode);
        first.Value.DomainTotal.Should().Be(4);
        first.Value.FilteredTotal.Should().Be(4);
        first.Value.Next.Should().NotBeNull();
        Result<LibraryBrowsePage> second =
            await peer.Session.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(2, After: first.Value.Next));
        second.IsSuccess.Should().BeTrue(second.ErrorCode);
        second.Value.Next.Should().BeNull();
        LibraryBrowseItem[] actual = first.Value.Items.Concat(second.Value.Items).ToArray();
        actual.Select(row => row.ItemId).Should().Equal(legacy.Value.Rows.Select(row => row.ItemId));
        actual.Should()
            .BeEquivalentTo(
                legacy.Value.Rows.Select(row => new LibraryBrowseItem(row.ItemId, row.Title, row.ItemType, row.Status,
                    row.CitationKey, row.UpdatedAt, row.PrimaryDocumentOcrIndexStatus)),
                options => options.WithStrictOrdering());
        second.Value.FilteredTotal.Should().Be(4, "totals exclude the continuation predicate");
    }

    [Fact]
    public async Task Six_filter_combination_and_query_match_legacy_predicates_and_empty_results_keep_totals()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryBrowseFilter[] filters =
        [
            new("item_type", "book"), new("item_status", "unset"), new("tag", "red"),
            new("collection_id", peer.Group.ToString()), new("citable", "true"),
            new("primary_document_ocr_index_status", "no_primary_document")
        ];
        Result<McpBrowseItemPage> legacy = await peer.Session.Services.Mcp.SearchItemsAsync("gamm", false, 0, 50,
            filters.Select(filter => new McpWhereClause(filter.Key, filter.Value)).ToArray());
        Result<LibraryBrowsePage> actual =
            await peer.Session.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(50, "gamm", filters));
        actual.IsSuccess.Should().BeTrue(actual.ErrorCode);
        actual.Value.Items.Should().ContainSingle(item => item.Title == "Gamma");
        actual.Value.DomainTotal.Should().Be(legacy.Value.DomainTotal);
        actual.Value.FilteredTotal.Should().Be(legacy.Value.FilteredTotal);
        (await peer.Session.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(50,
            Filters: [new LibraryBrowseFilter("tag", "absent")]))).Value.Should().Match<LibraryBrowsePage>(page =>
            page.Items.Count == 0 && page.FilteredTotal == 0 && page.DomainTotal == 4 && page.Next == null);
    }

    [Fact]
    public async Task Production_MCP_contract_never_reads_legacy_and_preserves_fields_totals_order_and_embedding_shape()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        McpCommandService legacy = Commands(peer.Session, false);
        McpCommandResult<McpFindMeta, object> expected =
            await legacy.FindAsync(new McpFindRequest(null, "items/", null, Long: true));
        IMcpReadApi proxy = DispatchProxy.Create<IMcpReadApi, ReadSpy>();
        McpCommandService migrated = new(proxy, null, null, null, null, browse: peer.Session.UseCases.Browse,
            catalog: peer.Session.UseCases.Catalog);
        McpCommandResult<McpFindMeta, object> actual =
            await migrated.FindAsync(new McpFindRequest(null, "items/", null, Long: true));
        actual.IsSuccess.Should().BeTrue(actual.Error?.Detail);
        JsonSerializer.Serialize(actual.Envelope).Should().Be(JsonSerializer.Serialize(expected.Envelope));
        ((ReadSpy)(object)proxy).Calls.Should().Be(0);
        // The embedding compatibility API is deliberately NOT broken, including its old offset argument/shape.
        Result<McpBrowseItemPage> embedded = await peer.Session.Services.Mcp.BrowseItemsAsync(2, 1);
        embedded.IsSuccess.Should().BeTrue();
        embedded.Value.Rows.Should().ContainSingle();
        embedded.Value.DomainTotal.Should().Be(4);
        embedded.Value.Rows.Single().ItemId.Should()
            .Be((await peer.Session.Services.Mcp.BrowseItemsAsync(0, 50)).Value.Rows[2].ItemId);
    }

    [Fact]
    public async Task MCP_keyset_token_restores_context_next_page_and_explicitly_rejects_old_offset_token()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        McpCommandService commands = Commands(peer.Session, true);
        McpCommandResult<McpFindMeta, object> first =
            await commands.FindAsync(new McpFindRequest(null, "items/", null, Limit: 2));
        first.IsSuccess.Should().BeTrue(first.Error?.Detail);
        first.Envelope!.Continuation.Should().StartWith("ib2.");
        McpCommandResult<McpFindMeta, object> next =
            await commands.FindAsync(
                new McpFindRequest(null, null, null, Limit: 2, Cursor: first.Envelope.Continuation));
        next.IsSuccess.Should().BeTrue(next.Error?.Detail);
        next.Envelope!.Continuation.Should().BeNull();
        first.Envelope.Entries.Concat(next.Envelope.Entries).Cast<McpFindEntry>().Select(item => item.Uri).Distinct()
            .Should().HaveCount(4);
        string old = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Version = 1, Scope = "patchouli://items/", Query = (string?)null, Literal = false, Where = (object?)null,
            Offset = 2, SearchCursor = (string?)null
        })));
        McpCommandResult<McpFindMeta, object> rejected =
            await commands.FindAsync(new McpFindRequest(null, "items/", null, Cursor: old));
        rejected.Error!.Code.Should().Be((int)McpErrorCode.InvalidArgument);
        rejected.Error.Detail.Should().Contain("v1 offset");
        (await commands.FindAsync(new McpFindRequest(null, "items/", null, Cursor: "ib2.bad!"))).Error!.Code.Should()
            .Be((int)McpErrorCode.InvalidArgument);
    }

    [Fact]
    public async Task Existing_index_is_a_SEARCH_for_actual_keyset_range_and_tie_predicate_not_a_scan()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        LibraryBrowsePage first = (await peer.Session.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(1))).Value;
        MethodInfo method =
            typeof(LibraryItemBrowser).GetMethod("PageSql", BindingFlags.NonPublic | BindingFlags.Static)!;
        (string Sql, Dictionary<string, object> Parameters) query =
            ((string Sql, Dictionary<string, object> Parameters))method.Invoke(null,
                [new LibraryBrowseRequest(2, After: first.Next), first.Watermark.LibraryId.ToString()])!;
        query.Sql.Should().NotContainEquivalentOf("offset").And.Contain("item_id > @AfterItem")
            .And.Contain("updated_at <= @AfterUpdated");
        await using SqliteConnection db = peer.Session.Services.ConnectionFactory.CreateReadConnection();
        await db.OpenAsync();
        string[] plan = (await db.QueryAsync<Plan>("explain query plan " + query.Sql, query.Parameters))
            .Select(row => row.Detail).ToArray();
        plan.Should().Contain(line =>
            line.Contains("SEARCH items USING INDEX idx_items_active_browse", StringComparison.Ordinal) &&
            line.Contains("updated_at<?", StringComparison.Ordinal));
        plan.Should().NotContain(line => line.StartsWith("SCAN items", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(51)]
    public async Task Peer_rejects_out_of_range_page_cap_without_clamping(int limit)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        (await remote.Browse.BrowseAsync(new LibraryBrowseRequest(limit))).ErrorCode.Should()
            .Be(AppErrorCodes.ValidationFailed);
    }

    [Theory]
    [InlineData("unknown", "x")]
    [InlineData("collection_id", "bad-guid")]
    [InlineData("citable", "perhaps")]
    [InlineData("primary_document_ocr_index_status", "unknown")]
    [InlineData("item_type", "unknown")]
    [InlineData("tag", "")]
    public async Task Peer_rejects_every_invalid_filter_explicitly(string key, string value)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        RemoteCatalogSessionTests.Wire wire = await peer.SendAsync(HttpMethod.Post, PeerInteractionProtocol.BrowsePath,
            new PeerInteractionRequest((await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId,
                "items",
                JsonSerializer.SerializeToElement(
                    new LibraryBrowseRequest(10, Filters: [new LibraryBrowseFilter(key, value)]),
                    CatalogPeerProtocol.Json)));
        wire.Status.Should().Be(400);
        wire.Body.Should().Contain(AppErrorCodes.ValidationFailed);
        peer.ScanBodies(peer.Token);
    }

    [Fact]
    public async Task Remote_root_discovers_only_items_and_undelivered_scope_fails_while_local_scope_still_works()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.ItemBrowse.Should().BeTrue();
        McpCommandService commands = new(remote.UseCases);
        McpCommandResult<McpFindMeta, object> root = await commands.FindAsync(new McpFindRequest(null, null, null));
        root.IsSuccess.Should().BeTrue(root.Error?.Detail);
        root.Envelope!.Entries.Cast<McpFindEntry>().Select(item => item.Uri).Should().Equal("patchouli://items/");
        McpCommandResult<McpFindMeta, object> rows =
            await commands.FindAsync(new McpFindRequest(null, "items/", [new McpWhereClause("tag", "red")], Limit: 1,
                Long: true));
        rows.IsSuccess.Should().BeTrue(rows.Error?.Detail);
        rows.Envelope!.Meta.FilteredTotal.Should().Be(2);
        foreach (string scope in new[]
                     { "texts/", "images/", "translations/", "csl-styles/", "runs/ocr/", "plugin/", "library.yml" })
        {
            McpCommandResult<McpFindMeta, object> unsupported =
                await commands.FindAsync(new McpFindRequest(null, scope, null));
            unsupported.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
            unsupported.Error.Detail.Should().Contain("capability_unavailable");
        }

        (await Commands(peer.Session, true).FindAsync(new McpFindRequest(null, "texts/", null))).IsSuccess.Should()
            .BeTrue();
        (await Commands(peer.Session, true).FindAsync(new McpFindRequest(null, null, null))).Envelope!.Entries.Should()
            .HaveCountGreaterThan(1);
        peer.ScanBodies(peer.Token, peer.Database.Path, peer.Request.SettingsPath!);
    }

    [Fact]
    public async Task Local_browse_stays_in_process_without_constructing_any_peer_transport_and_cap_is_50()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        int transports = 0;
        await using LibraryDeviceRuntime device = new(peer.Request, () =>
        {
            transports++;
            throw new InvalidOperationException();
        });
        LibrarySession local = (LibrarySession)await device.OpenAsync(peer.Request);
        for (int index = 0; index < 60; index++)
        {
            await local.Services.Items.CreateItemAsync("book", "Extra " + index);
        }

        Result<LibraryBrowsePage> page = await local.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(50));
        page.IsSuccess.Should().BeTrue(page.ErrorCode);
        page.Value.Items.Should().HaveCount(50);
        page.Value.Next.Should().NotBeNull();
        page.Value.DomainTotal.Should().Be(64);
        transports.Should().Be(0);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Remote_tool_switch_matrix_advertises_exactly_enabled_contracts_and_disabled_calls_invoke_neither(
        bool find, bool add)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        SpyCases cases = new(peer.Session.UseCases);
        McpServerSettings settings =
            Infrastructure.Mcp.McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
            {
                ToolOverrides =
                [new McpToolOverride("patchouli.find", find), new McpToolOverride("patchouli.add", add)]
            };
        McpServer.McpProtocolHandler handler = new(cases, settings);
        using JsonDocument listed =
            JsonDocument.Parse(
                await handler.HandleAsync(JsonSerializer.Serialize(new
                    { jsonrpc = "2.0", id = 1, method = "tools/list" })));
        IEnumerable<string> expected =
            new[]
                {
                    (Name: "patchouli.find", Enabled: find), (Name: "patchouli.fetch", Enabled: true),
                    (Name: "patchouli.add", Enabled: add)
                }
                .Where(value => value.Enabled).Select(value => value.Name);
        listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).Should().Equal(expected);
        foreach (string name in new[] { (Name: "patchouli.find", Enabled: find), (Name: "patchouli.add", Enabled: add) }
                     .Where(value => !value.Enabled).Select(value => value.Name))
        {
            using JsonDocument denied = JsonDocument.Parse(await handler.HandleAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name, arguments = new { path = "private.pdf", @in = "items/", format = "json" } }
            })));
            string text = denied.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text")
                .GetString()!;
            text.Should().Contain("disabled");
        }

        cases.BrowseCalls.Should().Be(0);
        cases.ImportCalls.Should().Be(0);
    }

    [Fact]
    public async Task Updated_order_is_not_Catalog_created_order_and_query_covers_title_key_creator_and_identifier()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using SqliteConnection db = peer.Session.Services.ConnectionFactory.CreateWriteConnection();
        await db.OpenAsync();
        await db.ExecuteAsync(
            "update items set updated_at = @Time, citation_key = 'NeedleKey', creators_json = @Creators where title = 'Alpha';",
            new { Time = "2026-01-03T00:00:00.0000000+00:00", Creators = "[{\"family\":\"NeedleWriter\"}]" });
        string id = await db.QuerySingleAsync<string>("select item_id from items where title = 'Alpha';");
        await db.ExecuteAsync(
            "insert into item_identifiers(identifier_id, item_id, scheme, value, created_at) values(@Id, @Item, 'isbn', '9781234567890', @Time);",
            new { Id = Guid.NewGuid().ToString(), Item = id, Time = "2026-01-03T00:00:00.0000000+00:00" });
        (await peer.Session.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(1))).Value.Items.Single().Title
            .Should().Be("Alpha");
        (await peer.Session.UseCases.Catalog.BrowseItemsAsync(new LibraryCatalogBrowseRequest(1))).Value.Items.Single()
            .Title.Should().Be("Delta");
        foreach (string query in new[] { "alpha", "needlekey", "needlewriter", "9781234567890" })
        {
            Result<LibraryBrowsePage> actual =
                await peer.Session.UseCases.Browse.BrowseAsync(new LibraryBrowseRequest(10, query));
            Result<McpBrowseItemPage> legacy = await peer.Session.Services.Mcp.SearchItemsAsync(query, false, 0, 10);
            actual.IsSuccess.Should().BeTrue(actual.ErrorCode);
            actual.Value.Items.Should().ContainSingle(item => item.Title == "Alpha");
            actual.Value.FilteredTotal.Should().Be(legacy.Value.FilteredTotal);
            actual.Value.Items.Single().ItemId.Should().Be(legacy.Value.Rows.Single().ItemId);
        }
    }

    [Fact]
    public async Task MCP_domain_and_exposure_denial_precede_contract_and_legacy_reads()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        SpyCases cases = new(peer.Session.UseCases);
        IMcpReadApi proxy = DispatchProxy.Create<IMcpReadApi, ReadSpy>();
        McpServerSettings permissions =
            Infrastructure.Mcp.McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow) with
            {
                DomainPermissions = [new McpDomainPermission("items", "find", false)]
            };
        McpCommandService denied = new(proxy, null, null, null, null, browse: cases,
            catalog: peer.Session.UseCases.Catalog, permissionSettings: _ => Task.FromResult(permissions));
        (await denied.FindAsync(new McpFindRequest(null, "items/", null))).Error!.Code.Should()
            .Be((int)McpErrorCode.PermissionDenied);
        McpCommandService hidden = new(proxy, null, null, null, null, false, browse: cases,
            catalog: peer.Session.UseCases.Catalog);
        (await hidden.FindAsync(new McpFindRequest(null, "items/", [new McpWhereClause("tag", "red")]))).Error!.Code
            .Should().Be((int)McpErrorCode.PermissionDenied);
        cases.BrowseCalls.Should().Be(0);
        ((ReadSpy)(object)proxy).Calls.Should().Be(0);
    }

    [Fact]
    public async Task Peer_without_advertised_browse_fails_capability_without_sending_unknown_RPC()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        RemoteCatalogSessionTests.CapabilitySource source = new(peer.Runtime,
            peer.Session.UseCases.Capabilities with { ItemBrowse = false });
        await using Patchouli.Host.Remote.CatalogPeerHost host = new(source, (_, _, _) => { });
        await host.StartAsync(Host.Lifecycle.RuntimeHostCoordinator.ReserveEphemeralLoopbackPort());
        string credential = (await host.IssueCredentialAsync(TimeSpan.FromHours(1))).TakeSecret()!;
        Result<RemoteLibrarySession> connected =
            await RemoteLibrarySession.ConnectAsync(new RemoteLibraryConnectionProfile(host.Endpoint!, credential),
                peer.Transport);
        await using RemoteLibrarySession remote = connected.Value;
        remote.Capabilities.ItemBrowse.Should().BeFalse();
        int before = peer.RecordedBodies.Length;
        (await remote.Browse.BrowseAsync(new LibraryBrowseRequest(10))).ErrorCode.Should()
            .Be(UseCases.SessionErrorCodes.CapabilityUnavailable);
        peer.RecordedBodies.Should().HaveCount(before);
    }

    private sealed class SpyCases(UseCases.ILibraryUseCases inner) : UseCases.ILibraryUseCases, ILibraryBrowseUseCases,
        UseCases.Import.ILibraryImportUseCases
    {
        internal int BrowseCalls { get; private set; }
        internal int ImportCalls { get; private set; }
        public UseCases.LibrarySessionKind Kind => UseCases.LibrarySessionKind.Remote;
        public UseCases.LibrarySessionCapabilities Capabilities => inner.Capabilities;
        public UseCases.Citations.ICitationUseCases Citations => inner.Citations;
        public Patchouli.Core.Capture.IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => inner.Catalog;
        public ILibraryBrowseUseCases Browse => this;
        public UseCases.ItemRead.ILibraryItemReadUseCases ItemRead => inner.ItemRead;
        public UseCases.Import.ILibraryImportUseCases Import => this;

        public Task<Result<LibraryBrowsePage>> BrowseAsync(LibraryBrowseRequest request,
            CancellationToken cancellationToken = default)
        {
            BrowseCalls++;
            throw new InvalidOperationException("Disabled browse invoked");
        }

        public Task<Result<Core.Import.FileImportResult>> AddFileAsync(UseCases.Import.LibraryAddRequest request,
            CancellationToken cancellationToken = default)
        {
            ImportCalls++;
            throw new InvalidOperationException("Disabled add invoked");
        }

        public Task<Result<UseCases.Import.LibraryFileImportOutcome>> ImportFileAsync(
            UseCases.Import.LibraryFileImportRequest request, CancellationToken cancellationToken = default)
        {
            ImportCalls++;
            throw new InvalidOperationException("Disabled import invoked");
        }
    }

    private static McpCommandService Commands(LibrarySession session, bool migrated)
    {
        HostServices s = session.Services;
        return new McpCommandService(s.Mcp, s.McpWrites, s.BiblatexImport, s.Items, s.VersionedEvidenceReader,
            browse: migrated ? session.UseCases.Browse : null, catalog: migrated ? session.UseCases.Catalog : null);
    }

    public class ReadSpy : DispatchProxy
    {
        internal int Calls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls++;
            throw new InvalidOperationException("Forbidden production legacy reader access");
        }
    }

    private sealed class Plan
    {
        public string Detail { get; init; } = "";
    }
}
