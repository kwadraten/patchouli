using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Capture;
using Patchouli.Core.Csl;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
using Patchouli.Infrastructure.Database;
using Patchouli.Infrastructure.Mcp;
using Patchouli.Mcp;
using Patchouli.McpServer;
using Patchouli.Remote;
using Patchouli.UseCases;
using Patchouli.UseCases.Catalog;
using Patchouli.UseCases.Citations;
using Patchouli.UseCases.Resources;

namespace Patchouli.Tests;

public sealed partial class McpCommandContractTests
{
    [Theory]
    [InlineData("builtin")]
    [InlineData("custom")]
    [InlineData("disabled")]
    [InlineData("unknown")]
    [InlineData("empty")]
    [InlineData("populated")]
    public async Task
        Resource_fetch_migration_preserves_style_metadata_content_and_aggregate_envelopes_without_side_effects(
            string scenario)
    {
        await using TemporarySqliteDatabase empty = await TemporarySqliteDatabase.CreateMigratedAsync();
        await using DataPeer peer =
            await DataPeer.CreateAsync(scenario == "empty" ? empty.Path : _library.DatabasePath,
                initialize: scenario == "empty"
                    ? session => session.Services.Library.CreateLibraryAsync("Empty resource library")
                    : null);
        HostServices s = peer.Session.Services;

        string id = "unknown-cp16-style";
        if (scenario == "builtin")
        {
            (await ((Infrastructure.Csl.CslStyleStore)s.CslStore).EnsureBuiltInStylesAsync()).IsSuccess.Should()
                .BeTrue();
            id = (await s.CslStore.ListInstalledStylesAsync()).Value.First(style => style.SourceKind == "built-in")
                .StyleId;
        }

        if (scenario is "custom" or "disabled")
        {
            id = "cp16-" + Guid.NewGuid().ToString("N");
            string xml =
                $"<style xmlns=\"http://purl.org/net/xbiblio/csl\" class=\"in-text\" version=\"1.0\" default-locale=\"en-US\"><info><title>CP16 Custom</title><id>https://example.test/{id}</id></info><citation><layout><text variable=\"title\"/></layout></citation><bibliography><layout><text variable=\"title\"/></layout></bibliography></style>";
            (await s.CslStore.InstallStyleAsync(
                    new CslCatalogStyle(id, "CP16 Custom", "https://example.test/" + id, "test"), xml)).IsSuccess
                .Should()
                .BeTrue();
            if (scenario == "disabled")
            {
                (await s.CslStore.DisableStyleAsync(id)).IsSuccess.Should().BeTrue();
            }
        }

        IMcpReadApi projection = DispatchProxy.Create<IMcpReadApi, AuxiliaryReadSpy>();
        AuxiliaryReadSpy projectionSpy = (AuxiliaryReadSpy)(object)projection;
        projectionSpy.Target = s.Mcp;
        projectionSpy.Allowed = [nameof(IMcpReadApi.GetCslStyleAsync), nameof(IMcpReadApi.GetLibraryProjectionAsync)];
        IMcpReadApi legacyState = DispatchProxy.Create<IMcpReadApi, AuxiliaryReadSpy>();
        AuxiliaryReadSpy stateSpy = (AuxiliaryReadSpy)(object)legacyState;
        stateSpy.Target = s.Mcp;
        stateSpy.Allowed = [nameof(IMcpReadApi.GetCurrentLibraryStateAsync)];
        LocalStyleReadUseCases styles = new(projection);
        LocalLibraryAggregateReadUseCases aggregates = new(projection);
        ResourceOnlyCases only = new(peer.Session.UseCases, styles, aggregates);
        string before = await ResourceReadState(s.ConnectionFactory);
        long revision = await ItemRevision(s.ConnectionFactory);
        foreach ((bool, bool) exposed in new[] { (true, true), (false, true), (true, false), (false, false) })
        {
            McpCommandService legacy = new(s.Mcp, null, null, null, null, exposed.Item1, exposed.Item2);
            McpCommandService injected = new(legacyState, null, null, null, null, exposed.Item1, exposed.Item2,
                styleRead: styles, libraryAggregateRead: aggregates);
            McpCommandService owned = new(only, exposed.Item1, exposed.Item2);
            string uri = scenario is "empty" or "populated"
                ? McpResourceUris.LibraryUri()
                : McpResourceUris.StyleUri(id);
            foreach (string resourceUri in scenario is "empty" or "populated"
                         ? new[] { uri, "patchouli://library.toon" }
                         : new[] { uri })
            foreach (string? range in new string?[] { null, "lines:1-2" })
            {
                McpFetchRequest request = new([resourceUri], range, null);
                McpCommandResult<McpFetchMeta, McpFetchResult> expected = await legacy.FetchAsync(request);
                JsonSerializer.Serialize(await injected.FetchAsync(request)).Should().Be(
                    JsonSerializer.Serialize(expected),
                    "exact legacy envelope including omission/error/range behavior");
                JsonSerializer.Serialize(await owned.FetchAsync(request)).Should().Be(
                    JsonSerializer.Serialize(expected), "resource-only contract has no legacy/item/PageContent graph");
            }

            if (scenario is "empty" or "populated")
            {
                Result<McpLibraryProjection> old = await s.Mcp.GetLibraryProjectionAsync(exposed.Item1, exposed.Item2);
                Result<LibraryAggregateReadResult> actual = await aggregates.ReadAsync(exposed.Item1, exposed.Item2);
                old.IsSuccess.Should().BeTrue(old.ErrorMessage);
                actual.IsSuccess.Should().Be(old.IsSuccess);
                actual.ErrorCode.Should().Be(old.ErrorCode);
                actual.ErrorMessage.Should().Be(old.ErrorMessage);
                if (old.IsSuccess)
                {
                    actual.Value.LibraryId.Should().Be(old.Value.LibraryId);
                    actual.Value.DisplayName.Should().Be(old.Value.DisplayName);
                    if (!exposed.Item1)
                    {
                        old.Value.Tags.Should().BeNull("hidden tags are omitted, not emitted as an empty replacement");
                    }

                    if (!exposed.Item2)
                    {
                        old.Value.Collections.Should().BeNull("hidden collections are omitted");
                    }

                    if (scenario == "empty")
                    {
                        old.Value.Tags?.Count.Should().Be(0);
                        old.Value.Collections?.Count.Should().Be(0);
                    }

                    if (scenario == "populated" && exposed.Item1)
                    {
                        old.Value.Tags!.Select(tag => tag.Tag).Should().Equal("Alpha", "beta");
                    }

                    if (scenario == "populated" && exposed.Item2)
                    {
                        IReadOnlyList<McpLibraryCollection> shownCollections = old.Value.Collections ??
                                                                               throw new InvalidOperationException(
                                                                                   "Visible collections were unexpectedly omitted.");
                        shownCollections.Select(row => row.Name).Should().Equal("Empty List", "Reading List");
                        shownCollections.Select(row => row.ItemCount).Should().Equal(0, 1);
                    }

                    if (old.Value.Tags is null)
                    {
                        actual.Value.Tags.Should().BeNull();
                    }
                    else
                    {
                        actual.Value.Tags!.Select(tag => (tag.Tag, tag.ItemCount)).Should()
                            .Equal(old.Value.Tags.Select(tag => (tag.Tag, tag.ItemCount)));
                    }

                    if (old.Value.Collections is null)
                    {
                        actual.Value.Collections.Should().BeNull();
                    }
                    else
                    {
                        actual.Value.Collections!.Select(row => (row.CollectionId, row.Name, row.ItemCount)).Should()
                            .Equal(old.Value.Collections.Select(row => (row.CollectionId, row.Name, row.ItemCount)));
                    }
                }
            }
        }

        if (scenario is not ("empty" or "populated"))
        {
            Result<McpCslStyleResponse> old = await s.Mcp.GetCslStyleAsync(id);
            Result<StyleResourceReadResult> actual = await styles.ReadAsync(id);
            actual.IsSuccess.Should().Be(old.IsSuccess);
            actual.ErrorCode.Should().Be(old.ErrorCode);
            actual.ErrorMessage.Should().Be(old.ErrorMessage);
            if (old.IsSuccess)
            {
                JsonSerializer.Serialize(actual.Value).Should().Be(JsonSerializer.Serialize(old.Value),
                    "metadata AND verbatim serialized CSL content are preserved");
                actual.Value.Enabled.Should().Be(scenario != "disabled");
                actual.Value.ContentXml.Should().NotBeEmpty();
            }
            else
            {
                actual.ErrorCode.Should().Be(AppErrorCodes.NotFound);
            }
        }

        await using (SqliteConnection db = s.ConnectionFactory.CreateConnection())
        {
            await db.OpenAsync();
            if (scenario == "empty")
            {
                (await db.ExecuteScalarAsync<int>("select count(*) from items")).Should().Be(0);
            }

            if (scenario == "populated")
            {
                (await db.ExecuteScalarAsync<int>("select count(*) from items")).Should().BeGreaterThan(0);
            }
        }

        (await ResourceReadState(s.ConnectionFactory)).Should().Be(before);
        (await ItemRevision(s.ConnectionFactory)).Should().Be(revision);
        projectionSpy.Calls.Should().OnlyContain(method => projectionSpy.Allowed.Contains(method),
            "no Ensure/install/write/edit/render/media calls are admitted by the read boundary");
        stateSpy.Calls.Should().OnlyContain(method => method == nameof(IMcpReadApi.GetCurrentLibraryStateAsync),
            "supplied contracts cannot fall back to legacy projection");
        int calls = projectionSpy.Calls.Count;
        await styles.StopAsync();
        await aggregates.StopAsync();
        (await styles.ReadAsync(id)).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        (await aggregates.ReadAsync(true, true)).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        projectionSpy.Calls.Should().HaveCount(calls);
    }

    [Fact]
    public async Task
        Remote_style_and_library_command_protocol_and_port_reads_attempt_ZERO_requests_or_catalog_descriptor_fallback()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        StrongBox<int> attempts = new(0);
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new AuxiliaryAttemptCounter(new HttpClientHandler(), attempts));
        await using RemoteLibrarySession remote = connected.Value;
        peer.Session.UseCases.Capabilities.StyleRead.Should().BeTrue();
        peer.Session.UseCases.Capabilities.LibraryAggregateRead.Should().BeTrue();
        using (HttpClient http = new())
        {
            using HttpRequestMessage request = new(HttpMethod.Get,
                peer.Server.Endpoint + CatalogPeerProtocol.SessionPath);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", peer.Token);
            using HttpResponseMessage response = await http.SendAsync(request);
            CatalogPeerSession descriptor =
                JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                    await response.Content.ReadAsStringAsync(), CatalogPeerProtocol.Json)!.Value!;
            descriptor.Capabilities.StyleRead.Should().BeFalse();
            descriptor.Capabilities.LibraryAggregateRead.Should().BeFalse();
        }

        remote.Capabilities.StyleRead.Should().BeFalse();
        remote.Capabilities.LibraryAggregateRead.Should().BeFalse();
        int before = Volatile.Read(ref attempts.Value);
        McpCommandService commands = new(remote);
        McpProtocolHandler handler = new(remote, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        foreach (string uri in new[]
                 {
                     McpResourceUris.StyleUri("historical-research"), McpResourceUris.StyleUri("unknown-cp16"),
                     McpResourceUris.LibraryUri(), "patchouli://library.toon"
                 })
        {
            McpCommandResult<McpFetchMeta, McpFetchResult> denied =
                await commands.FetchAsync(new McpFetchRequest([uri], null, null));
            denied.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
            denied.Envelope!.Entries.Should().BeEmpty();
            denied.Envelope.Message!.Error.Should().Contain("[code 8]").And
                .Contain(SessionErrorCodes.CapabilityUnavailable);
            string json = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 16, method = "tools/call",
                @params = new { name = "patchouli.fetch", arguments = new { uris = new[] { uri } } }
            });
            (await handler.HandleAsync(json)).Should().Contain(SessionErrorCodes.CapabilityUnavailable);
            Volatile.Read(ref attempts.Value).Should().Be(before);
        }

        (await remote.StyleRead.ReadAsync("unknown-cp16")).ErrorCode.Should()
            .Be(SessionErrorCodes.CapabilityUnavailable);
        foreach ((bool, bool) exposed in new[] { (true, true), (false, false) })
        {
            (await remote.LibraryAggregateRead.ReadAsync(exposed.Item1, exposed.Item2)).ErrorCode.Should()
                .Be(SessionErrorCodes.CapabilityUnavailable);
        }

        Volatile.Read(ref attempts.Value).Should().Be(before);
    }

    private static async Task<string> ResourceReadState(SqliteConnectionFactory factory)
    {
        await using SqliteConnection db = factory.CreateConnection();
        await db.OpenAsync();
        IEnumerable<string> tables = await db.QueryAsync<string>(
            "select name from sqlite_master where type='table' and name in ('csl_styles','csl_settings','csl_style_install_operations','library_metadata','library_tag_definitions','item_tag_memberships','collections','items','document_tree_revisions','document_boxes') order by name");
        List<string> rows = new();
        foreach (string table in tables)
        {
            rows.Add(
                table + JsonSerializer.Serialize(await db.QueryAsync("select * from " + table + " order by rowid")));
        }

        (await db.ExecuteScalarAsync<int>(
            "select count(*) from document_tree_revisions where edit_session_id is not null")).Should().Be(0);
        return string.Join("\n", rows);
    }

    private sealed class ResourceOnlyCases(
        ILibraryUseCases inner,
        IStyleReadUseCases styles,
        ILibraryAggregateReadUseCases aggregates) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => LibrarySessionKind.Local;

        public LibrarySessionCapabilities Capabilities =>
            new(true, true, Catalog: true, StyleRead: true, LibraryAggregateRead: true);

        public ICitationUseCases Citations => inner.Citations;
        public IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => inner.Catalog;
        public IStyleReadUseCases StyleRead => styles;
        public ILibraryAggregateReadUseCases LibraryAggregateRead => aggregates;
    }
}
