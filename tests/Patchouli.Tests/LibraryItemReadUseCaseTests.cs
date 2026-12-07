using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Mcp;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.Mcp;
using Patchouli.McpServer;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Infrastructure.Settings;
using Patchouli.Mcp;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.ItemRead;

namespace Patchouli.Tests;

public sealed class LibraryItemReadUseCaseTests
{
    [Theory]
    [InlineData("plain")]
    [InlineData("structured")]
    [InlineData("legacy")]
    [InlineData("collections")]
    [InlineData("documents")]
    [InlineData("permissions")]
    public async Task Canonical_item_YAML_updated_at_supersession_keeps_all_other_legacy_bytes_and_envelope(
        string variant)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId item = await Create(peer, variant);
        McpServerSettings? permission = variant == "permissions"
            ? Settings() with
            {
                DomainPermissions =
                [
                    new McpDomainPermission("texts", "fetch", false),
                    new McpDomainPermission("translations", "fetch", false)
                ]
            }
            : null;
        McpCommandResult<McpFetchMeta, McpFetchResult> expected = await Commands(peer, false, permission)
            .FetchAsync(new McpFetchRequest([McpResourceUris.ItemUri(item)], null, null));
        McpCommandResult<McpFetchMeta, McpFetchResult> actual = await Commands(peer, true, permission)
            .FetchAsync(new McpFetchRequest([McpResourceUris.ItemUri(item)], null, null));
        actual.IsSuccess.Should().BeTrue(actual.Error?.Detail);
        actual.Envelope!.Entries.Single().Content.Should().Be(expected.Envelope!.Entries.Single().Content);
        JsonSerializer.Serialize(actual.Envelope).Should().Be(JsonSerializer.Serialize(expected.Envelope));
        LibraryItemReadResult read = (await peer.Session.UseCases.ItemRead.ReadAsync(new LibraryItemReadRequest(item)))
            .Value;
        read.Metadata!.ItemId.Should().Be(item);
        read.UpdatedAt.Should().Be(read.Metadata.UpdatedAt);
        // CP12 explicitly supersedes the old item-fetch bytes by ONE extension field, not a CSL/profile change.
        JsonObject actualRoot = McpYamlCodec.Decode(actual.Envelope.Entries.Single().Content!).AsObject();
        JsonObject legacyRoot = McpYamlCodec.Decode(expected.Envelope.Entries.Single().Content!).AsObject();
        string timestamp = actualRoot["extensions"]!["patchouli"]!["updated_at"]!.GetValue<string>();
        timestamp.Should().Be(read.Metadata.UpdatedAt.ToUniversalTime()
            .ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        Result<DateTimeOffset> parsedTimestamp = UseCases.ItemWrite.ItemWritePreconditions.Parse(timestamp);
        parsedTimestamp.IsSuccess.Should().BeTrue();
        parsedTimestamp.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture).Should().Be(timestamp);
        actualRoot["csl"]!.AsObject().ContainsKey("updated_at").Should().BeFalse();
        actualRoot["extensions"]!["patchouli"]!.AsObject().Remove("updated_at").Should().BeTrue();
        legacyRoot["extensions"]!["patchouli"]!.AsObject().Remove("updated_at").Should().BeTrue();
        McpYamlCodec.Encode(actualRoot).Should().Be(McpYamlCodec.Encode(legacyRoot),
            "everything except the explicitly additive token stays byte-identical");
        read.Fields.Select(field => field.Name).Should().Equal("profile", "csl", "extensions");
        if (variant is "plain")
        {
            read.Metadata.Creators.Should().BeEmpty();
            read.Metadata.Dates.Should().BeEmpty();
            read.Metadata.Identifiers.Should().BeEmpty();
        }

        if (variant is "legacy")
        {
            read.Metadata.Creators.Single().Family.Should().Be("Legacy");
            read.Metadata.Dates.Single().Literal.Should().Be("1888");
        }

        if (variant is "collections")
        {
            read.Collections.Should().HaveCount(2);
        }

        if (variant is "documents" or "permissions")
        {
            read.Documents.Should().HaveCount(2);
            read.Documents[0].IsPrimary.Should().BeTrue();
            JsonArray documents =
                McpYamlCodec.Decode(actual.Envelope.Entries.Single().Content!)["extensions"]!["patchouli"]!["documents"]
                    !.AsArray();
            documents.Should().HaveCount(2);
            documents[0]!["primary"]!.GetValue<bool>().Should().BeTrue();
            if (variant == "permissions")
            {
                documents[0]!["uri"].Should().BeNull();
                documents[0]!["translations_uri"].Should().BeNull();
                documents[0]!["images_uri"].Should().NotBeNull();
            }
        }
    }

    [Theory]
    [InlineData("trash", LibraryItemReadState.Trash)]
    [InlineData("merged", LibraryItemReadState.Merged)]
    [InlineData("unknown", LibraryItemReadState.NotFound)]
    [InlineData("purged", LibraryItemReadState.Purged)]
    public async Task Lifecycle_outcomes_and_MCP_errors_preserve_exact_legacy_envelopes(string kind,
        LibraryItemReadState state)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "plain");
        await using SqliteConnection db = peer.Session.Services.ConnectionFactory.CreateWriteConnection();
        await db.OpenAsync();
        if (kind == "trash")
        {
            await db.ExecuteAsync("update items set deleted_at = @Time where item_id = @Id",
                new { Time = "2026-01-02T03:04:05.0000000+00:00", Id = id.ToString() });
        }

        if (kind == "merged")
        {
            await db.ExecuteAsync(
                "update items set merged_into_item_id = (select item_id from items where title = 'Alpha') where item_id = @Id",
                new { Id = id.ToString() });
        }

        if (kind is "unknown" or "purged")
        {
            id = new ItemId(Guid.NewGuid());
        }

        if (kind == "purged")
        {
            await db.ExecuteAsync("insert into item_purge_records(item_id,purged_at) values(@Id,@Time)",
                new { Id = id.ToString(), Time = "2026-01-02T03:04:05.0000000+00:00" });
        }

        (await peer.Session.UseCases.ItemRead.ReadAsync(new LibraryItemReadRequest(id))).Value.State.Should().Be(state);
        McpCommandResult<McpFetchMeta, McpFetchResult> expected = await Commands(peer, false)
            .FetchAsync(new McpFetchRequest([McpResourceUris.ItemUri(id)], null, null));
        McpCommandResult<McpFetchMeta, McpFetchResult> actual = await Commands(peer, true)
            .FetchAsync(new McpFetchRequest([McpResourceUris.ItemUri(id)], null, null));
        JsonSerializer.Serialize(actual.Envelope).Should().Be(JsonSerializer.Serialize(expected.Envelope));
        actual.Error!.Code.Should().Be(expected.Error!.Code);
    }

    [Fact]
    public async Task Internal_citation_key_selector_works_but_MCP_GUID_only_grammar_is_unchanged()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "plain");
        LibraryItemReadResult first = (await peer.Session.UseCases.ItemRead.ReadAsync(new LibraryItemReadRequest(id)))
            .Value;
        Result<LibraryItemReadResult> byKey =
            await peer.Session.UseCases.ItemRead.ReadAsync(
                new LibraryItemReadRequest(CitationKey: first.Metadata!.CitationKey));
        byKey.Value.ItemId.Should().Be(id);
        (await peer.Session.UseCases.ItemRead.ReadAsync(new LibraryItemReadRequest(CitationKey: "unknown-key"))).Value
            .State.Should().Be(LibraryItemReadState.NotFound);
        string keyUri = "patchouli://items/unknown-key.yml";
        McpCommandResult<McpFetchMeta, McpFetchResult> legacy =
            await Commands(peer, false).FetchAsync(new McpFetchRequest([keyUri], null, null));
        McpCommandResult<McpFetchMeta, McpFetchResult> actual =
            await Commands(peer, true).FetchAsync(new McpFetchRequest([keyUri], null, null));
        actual.Error!.Code.Should().Be((int)McpErrorCode.InvalidArgument);
        JsonSerializer.Serialize(actual.Envelope).Should().Be(JsonSerializer.Serialize(legacy.Envelope));
    }

    [Fact]
    public async Task Supplied_item_read_contract_is_authoritative_and_uses_no_legacy_read_graph()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "plain");
        IMcpReadApi spy = DispatchProxy.Create<IMcpReadApi, LegacyReadSpy>();
        McpCommandService commands = new(spy, null, null, null, null, catalog: peer.Session.UseCases.Catalog,
            itemRead: peer.Session.UseCases.ItemRead);
        (await commands.FetchAsync(new McpFetchRequest([McpResourceUris.ItemUri(id)], null, null))).IsSuccess.Should()
            .BeTrue();
        ((LegacyReadSpy)(object)spy).Calls.Should().Be(0);
        peer.RecordedBodies.Should().BeEmpty("local item reads never use the peer transport");
    }

    [Fact]
    public async Task Ordered_projection_remote_delivery_is_equal_scoped_and_path_free()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "documents");
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        remote.Capabilities.ItemRead.Should().BeTrue();
        LibraryItemReadResult local = (await peer.Session.UseCases.ItemRead.ReadAsync(new LibraryItemReadRequest(id)))
            .Value;
        Result<LibraryItemReadResult> read = await remote.ItemRead.ReadAsync(new LibraryItemReadRequest(id));
        read.IsSuccess.Should().BeTrue(read.ErrorCode);
        JsonSerializer.Serialize(read.Value).Should().Be(JsonSerializer.Serialize(local));
        RemoteCatalogSessionTests.Wire wrongLibrary = await peer.SendAsync(HttpMethod.Post,
            PeerInteractionProtocol.ItemReadPath,
            new PeerInteractionRequest(new LibraryId(Guid.NewGuid()), "item",
                JsonSerializer.SerializeToElement(new LibraryItemReadRequest(id))));
        wrongLibrary.Status.Should().Be(401);
        LibraryItemReadResult unknown =
            (await remote.ItemRead.ReadAsync(new LibraryItemReadRequest(new ItemId(Guid.NewGuid())))).Value;
        unknown.State.Should().Be(LibraryItemReadState.NotFound);
        peer.ScanBodies();
    }

    [Theory]
    [InlineData("patchouli://library.yml")]
    [InlineData("patchouli://texts/")]
    [InlineData("patchouli://csl-styles/apa.csl")]
    [InlineData("patchouli://runs/ocr/control")]
    [InlineData("patchouli://plugin/example.demo/plugin.yml")]
    public async Task Every_undelivered_remote_scope_has_a_capability_error_not_an_empty_or_missing_result(string uri)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        McpCommandResult<McpFetchMeta, McpFetchResult> result =
            await new McpCommandService(remote).FetchAsync(new McpFetchRequest([uri], null, null));
        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
        result.Error.Detail.Should().Contain("capability_unavailable");
        if (uri is "patchouli://library.yml" or "patchouli://csl-styles/apa.csl")
        {
            // CP16 rejects BEFORE catalog/transport, using the existing capability-only lib:0 envelope.
            result.Envelope!.Entries.Should().BeEmpty();
            result.Envelope.Meta.LibraryRevision.Should().Be("lib:0");
            result.Envelope.Message!.Error.Should().Contain("[code 8]").And.Contain("capability_unavailable");
        }
        else
        {
            result.Envelope!.Entries.Should().ContainSingle(entry => entry.Error != null);
        }
    }

    [Fact]
    public async Task Local_obsolete_Bib_alias_keeps_export_and_warning_while_remote_delivers_only_YAML()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "structured");
        string bib = $"patchouli://items/{id}.bib";
        McpCommandResult<McpFetchMeta, McpFetchResult> expected =
            await Commands(peer, false).FetchAsync(new McpFetchRequest([bib], null, null));
        McpCommandResult<McpFetchMeta, McpFetchResult> local =
            await Commands(peer, true).FetchAsync(new McpFetchRequest([bib], null, null));
        JsonSerializer.Serialize(local.Envelope).Should().Be(JsonSerializer.Serialize(expected.Envelope));
        local.Envelope!.Entries.Single().ResourceType.Should().Be("item_bib");
        local.Envelope.Message!.Warnings.Should().Contain(warning => warning.Contains("[obsoleted]"));
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        McpCommandService commands = new(remote);
        (await commands.FetchAsync(new McpFetchRequest([McpResourceUris.ItemUri(id)], null, null))).IsSuccess.Should()
            .BeTrue();
        McpCommandResult<McpFetchMeta, McpFetchResult> refused =
            await commands.FetchAsync(new McpFetchRequest([bib], null, null));
        refused.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
        refused.Error.Detail.Should().Contain("capability_unavailable");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_selector_lookup_plan_is_an_index_SEARCH_not_a_full_item_scan(bool citationKey)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "plain");
        LibraryItemReadResult read = (await peer.Session.UseCases.ItemRead.ReadAsync(new LibraryItemReadRequest(id)))
            .Value;
        string sql =
            (string)typeof(McpReadApi).GetMethod("ItemReadLookupSql", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [citationKey])!;
        await using SqliteConnection db = peer.Session.Services.ConnectionFactory.CreateReadConnection();
        await db.OpenAsync();
        string[] plan =
            (await db.QueryAsync<Plan>("explain query plan " + sql,
                new
                {
                    Id = id.ToString(), Key = read.Metadata!.CitationKey, Library = read.Watermark.LibraryId.ToString()
                })).Select(row => row.Detail).ToArray();
        plan.Should().Contain(line => line.Contains("SEARCH items", StringComparison.Ordinal));
        plan.Should().NotContain(line => line.StartsWith("SCAN items", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invalid_selectors_and_disabled_fetch_are_rejected_before_the_item_reader()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ILibraryItemReadUseCases reader = peer.Session.UseCases.ItemRead;
        (await reader.ReadAsync(new LibraryItemReadRequest())).ErrorCode.Should().Be(AppErrorCodes.ValidationFailed);
        (await reader.ReadAsync(new LibraryItemReadRequest(new ItemId(Guid.NewGuid()), "both"))).ErrorCode.Should()
            .Be(AppErrorCodes.ValidationFailed);
        (await reader.ReadAsync(new LibraryItemReadRequest(CitationKey: new string('x', 513)))).ErrorCode.Should()
            .Be(AppErrorCodes.ValidationFailed);
        CountingRead counted = new(reader);
        McpServerSettings denied = Settings() with
        {
            DomainPermissions = [new McpDomainPermission("items", "fetch", false)]
        };
        HostServices s = peer.Session.Services;
        McpCommandService commands = new(s.Mcp, s.McpWrites, s.BiblatexImport, s.Items, s.VersionedEvidenceReader,
            permissionSettings: _ => Task.FromResult(denied), catalog: peer.Session.UseCases.Catalog,
            itemRead: counted);
        (await commands.FetchAsync(new McpFetchRequest([McpResourceUris.ItemUri(new ItemId(Guid.NewGuid()))], null,
            null))).Error!.Code.Should().Be((int)McpErrorCode.PermissionDenied);
        counted.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task Remote_tool_advertisement_is_truthful_for_all_find_fetch_add_switch_combinations(bool find,
        bool fetch, bool add)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        McpServerSettings settings = Settings() with
        {
            ToolOverrides =
            [
                new McpToolOverride("patchouli.find", find), new McpToolOverride("patchouli.fetch", fetch),
                new McpToolOverride("patchouli.add", add)
            ]
        };
        DeniedCases supplied = new(remote);
        McpProtocolHandler handler = new(supplied, settings);
        using JsonDocument listed =
            JsonDocument.Parse(
                await handler.HandleAsync(JsonSerializer.Serialize(new
                    { jsonrpc = "2.0", id = 1, method = "tools/list" })));
        JsonElement[] tools = listed.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        tools.Select(tool => tool.GetProperty("name").GetString()).Should().Equal(
            new[] { ("patchouli.find", find), ("patchouli.fetch", fetch), ("patchouli.add", add) }
                .Where(pair => pair.Item2).Select(pair => pair.Item1));
        if (fetch)
        {
            tools.Single(tool => tool.GetProperty("name").GetString() == "patchouli.fetch").GetProperty("description")
                .GetString().Should().Contain("items/{guid}.yml").And.Contain("capability_unavailable");
        }

        foreach (string name in new[] { ("patchouli.find", find), ("patchouli.fetch", fetch), ("patchouli.add", add) }
                     .Where(pair => !pair.Item2).Select(pair => pair.Item1))
        {
            int before = peer.RecordedBodies.Length;
            string denied = await handler.HandleAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new
                {
                    name,
                    arguments = new
                    {
                        uris = new[] { McpResourceUris.ItemUri(new ItemId(Guid.NewGuid())) },
                        path = "must-not-open.pdf", @in = "items/", format = "json"
                    }
                }
            }));
            denied.Should().Contain("disabled");
            string text = JsonNode.Parse(denied)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            JsonNode.Parse(text)!["meta"]!.AsObject().ContainsKey("library_revision").Should()
                .BeFalse("a refusal before reading identity must not fabricate a plausible revision");
            peer.RecordedBodies.Should().HaveCount(before);
        }

        supplied.Calls.Should().Be(0);
        typeof(McpProtocolHandler).GetField("_readApi", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(handler).Should().BeNull("remote discovery must never construct a legacy read graph");
    }

    [Fact]
    public async Task Old_peer_without_item_read_capability_is_unavailable_without_an_extra_RPC()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        OldPeerHandler transport = new(peer.Session.UseCases.Capabilities with { ItemRead = false });
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token), () => transport);
        connected.IsSuccess.Should().BeTrue(connected.ErrorCode);
        await using RemoteLibrarySession remote = connected.Value;
        remote.Capabilities.ItemRead.Should().BeFalse();
        int before = transport.Requests;
        (await remote.ItemRead.ReadAsync(new LibraryItemReadRequest(new ItemId(Guid.NewGuid())))).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        McpCommandResult<McpFetchMeta, McpFetchResult> result =
            await new McpCommandService(remote).FetchAsync(
                new McpFetchRequest([McpResourceUris.ItemUri(new ItemId(Guid.NewGuid()))], null, null));
        result.Error!.Detail.Should().Contain("capability_unavailable");
        transport.Requests.Should().Be(before);
    }

    [Theory]
    [InlineData("library")]
    [InlineData("profile-id")]
    [InlineData("order")]
    public async Task Remote_rejects_wrong_library_identity_profile_and_order(string corruption)
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "plain");
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new TamperedItemHandler(corruption));
        connected.IsSuccess.Should().BeTrue(connected.ErrorCode);
        await using RemoteLibrarySession remote = connected.Value;
        (await remote.ItemRead.ReadAsync(new LibraryItemReadRequest(id))).ErrorCode.Should()
            .Be(SessionErrorCodes.InvalidResponse);
    }

    [Fact]
    public async Task Oversized_projection_and_direct_peer_invalid_selectors_fail_explicitly()
    {
        await using RemoteCatalogSessionTests.Peer peer = await RemoteCatalogSessionTests.Peer.CreateAsync();
        ItemId id = await Create(peer, "plain");
        RemoteCatalogSessionTests.Wire invalid = await peer.SendAsync(HttpMethod.Post,
            PeerInteractionProtocol.ItemReadPath,
            new PeerInteractionRequest((await peer.Session.UseCases.Catalog.GetIdentityAsync()).Value.LibraryId, "item",
                JsonSerializer.SerializeToElement(new LibraryItemReadRequest(CitationKey: new string('x', 513)))));
        invalid.Status.Should().Be(400);
        await using SqliteConnection db = peer.Session.Services.ConnectionFactory.CreateWriteConnection();
        await db.OpenAsync();
        await db.ExecuteAsync("update items set abstract=@Text where item_id=@Id",
            new { Text = new string('x', 800_000), Id = id.ToString() });
        (await peer.Session.UseCases.ItemRead.ReadAsync(new LibraryItemReadRequest(id))).ErrorCode.Should()
            .Be("item_read_too_large");
        await using RemoteLibrarySession remote = await peer.ConnectAsync();
        (await remote.ItemRead.ReadAsync(new LibraryItemReadRequest(id))).ErrorCode.Should().Be("item_read_too_large");
        peer.ScanBodies();
    }

    private sealed class TamperedItemHandler(string corruption)
        : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken token)
        {
            HttpResponseMessage response = await base.SendAsync(request, token);
            if (request.RequestUri!.AbsolutePath == PeerInteractionProtocol.ItemReadPath)
            {
                JsonObject root = JsonNode.Parse(await response.Content.ReadAsStringAsync(token))!.AsObject();
                JsonNode value = root["value"]!;
                if (corruption == "library")
                {
                    value["watermark"]!["libraryId"] =
                        JsonSerializer.SerializeToNode(new LibraryId(Guid.NewGuid()), CatalogPeerProtocol.Json);
                }

                if (corruption == "profile-id")
                {
                    value["fields"]![2]!["value"]!["patchouli"]!["item_id"] = Guid.NewGuid().ToString();
                }

                if (corruption == "order")
                {
                    value["fields"]![0]!["name"] = "extensions";
                }

                response.Content =
                    new StringContent(root.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            }

            return response;
        }
    }

    private sealed class DeniedCases(ILibraryUseCases inner) : ILibraryUseCases, ILibraryItemReadUseCases,
        UseCases.Browse.ILibraryBrowseUseCases, UseCases.Import.ILibraryImportUseCases
    {
        public int Calls { get; private set; }
        public LibrarySessionKind Kind => LibrarySessionKind.Remote;
        public LibrarySessionCapabilities Capabilities => inner.Capabilities;
        public UseCases.Citations.ICitationUseCases Citations => inner.Citations;
        public Core.Capture.IWebCaptureService Capture => inner.Capture;
        public UseCases.Catalog.ILibraryCatalogUseCases Catalog => inner.Catalog;
        public UseCases.Browse.ILibraryBrowseUseCases Browse => this;
        public ILibraryItemReadUseCases ItemRead => this;
        public UseCases.Import.ILibraryImportUseCases Import => this;

        public Task<Result<LibraryItemReadResult>> ReadAsync(LibraryItemReadRequest request,
            CancellationToken token = default)
        {
            Calls++;
            throw new InvalidOperationException("Disabled item read invoked");
        }

        public Task<Result<UseCases.Browse.LibraryBrowsePage>> BrowseAsync(UseCases.Browse.LibraryBrowseRequest request,
            CancellationToken token = default)
        {
            Calls++;
            throw new InvalidOperationException("Disabled browse invoked");
        }

        public Task<Result<Core.Import.FileImportResult>> AddFileAsync(UseCases.Import.LibraryAddRequest request,
            CancellationToken token = default)
        {
            Calls++;
            throw new InvalidOperationException("Disabled add invoked");
        }

        public Task<Result<UseCases.Import.LibraryFileImportOutcome>> ImportFileAsync(
            UseCases.Import.LibraryFileImportRequest request, CancellationToken token = default)
        {
            Calls++;
            throw new InvalidOperationException("Disabled import invoked");
        }
    }

    private sealed class OldPeerHandler(LibrarySessionCapabilities capabilities)
        : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken token)
        {
            Requests++;
            if (request.RequestUri!.AbsolutePath == PeerInteractionProtocol.ItemReadPath)
            {
                throw new InvalidOperationException("Old peer received an unknown item-read RPC");
            }

            HttpResponseMessage response = await base.SendAsync(request, token);
            if (request.RequestUri.AbsolutePath == CatalogPeerProtocol.SessionPath)
            {
                CatalogPeerReply<CatalogPeerSession>? descriptor =
                    JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                        await response.Content.ReadAsStringAsync(token), CatalogPeerProtocol.Json)!;
                response.Content =
                    new StringContent(
                        JsonSerializer.Serialize(
                            descriptor with { Value = descriptor.Value! with { Capabilities = capabilities } },
                            CatalogPeerProtocol.Json), System.Text.Encoding.UTF8, "application/json");
            }

            return response;
        }
    }

    private static async Task<ItemId> Create(RemoteCatalogSessionTests.Peer peer, string variant)
    {
        HostServices s = peer.Session.Services;
        Result<ItemMetadata> result = await s.Items.CreateItemAsync(new CreateItemRequest("book", "Read projection",
            "Subtitle", TagsJson: "[\"red\",\"blue\"]", CustomFieldsJson: "{\"roundtrip\":true}",
            Creators: variant == "structured"
                ?
                [
                    new ItemCreatorInput("author", "Author", "Ada"),
                    new ItemCreatorInput("editor", Literal: "Editorial group")
                ]
                : null,
            Dates: variant == "structured"
                ?
                [
                    new ItemDateInput("issued", "[[2020,2,29]]", true),
                    new ItemDateInput("accessed", "[]", Literal: "legacy literal")
                ]
                : null,
            Identifiers: variant == "structured"
                ?
                [
                    new ItemIdentifierInput("DOI", "10.1234/example"),
                    new ItemIdentifierInput("url", "https://example.test/item")
                ]
                : null));
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        ItemId id = result.Value.ItemId;
        await using SqliteConnection db = s.ConnectionFactory.CreateWriteConnection();
        await db.OpenAsync();
        if (variant == "legacy")
        {
            await db.ExecuteAsync(
                "delete from item_creators where item_id=@Id; delete from item_dates where item_id=@Id; update items set creators_json=@Creators,date='1888' where item_id=@Id;",
                new { Id = id.ToString(), Creators = "[{\"family\":\"Legacy\",\"given\":\"L\"}]" });
        }

        if (variant == "collections")
        {
            CollectionId z = (await s.Collections.CreateCollectionAsync("Zeta")).Value.CollectionId;
            CollectionId a = (await s.Collections.CreateCollectionAsync("Alpha")).Value.CollectionId;
            await s.Collections.AddItemsAsync(z, [id]);
            await s.Collections.AddItemsAsync(a, [id]);
        }

        if (variant is "documents" or "permissions")
        {
            for (int index = 0; index < 2; index++)
            {
                await db.ExecuteAsync("""
                                      insert into document_instances(document_instance_id,item_id,title,instance_type,is_primary,status,created_at,updated_at)
                                      values(@Doc,@Id,@Title,@Kind,@Primary,'active',@Time,@Time);
                                      """,
                    new
                    {
                        Doc = Guid.NewGuid().ToString(), Id = id.ToString(), Title = "Document " + index,
                        Kind = index == 0 ? "primary_scan" : "supplement", Primary = index == 0 ? 1 : 0,
                        Time = "2026-01-01T00:00:00.0000000+00:00"
                    });
            }
        }

        return id;
    }

    private static McpServerSettings Settings()
    {
        return McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow);
    }

    private static McpCommandService Commands(RemoteCatalogSessionTests.Peer peer, bool delivered,
        McpServerSettings? settings = null)
    {
        HostServices s = peer.Session.Services;
        return new McpCommandService(s.Mcp, s.McpWrites, s.BiblatexImport, s.Items, s.VersionedEvidenceReader,
            permissionSettings: settings is null ? null : _ => Task.FromResult(settings),
            catalog: delivered ? peer.Session.UseCases.Catalog : null,
            itemRead: delivered ? peer.Session.UseCases.ItemRead : null);
    }

    public class LegacyReadSpy : DispatchProxy
    {
        public int Calls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls++;
            throw new InvalidOperationException("Legacy read invoked.");
        }
    }

    private sealed class CountingRead(ILibraryItemReadUseCases inner) : ILibraryItemReadUseCases
    {
        public int Calls { get; private set; }

        public Task<Result<LibraryItemReadResult>> ReadAsync(LibraryItemReadRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return inner.ReadAsync(request, cancellationToken);
        }
    }

    private sealed class Plan
    {
        public string Detail { get; set; } = "";
    }
}
