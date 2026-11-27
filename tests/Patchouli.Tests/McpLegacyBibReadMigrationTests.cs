using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Patchouli.Core.Bibliography;
using Patchouli.Core.Bibliography.Biblatex;
using Patchouli.Core.Capture;
using Patchouli.Core.Ids;
using Patchouli.Core.Library;
using Patchouli.Core.Results;
using Patchouli.Host.Composition;
using Patchouli.Host.UseCases;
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
    [InlineData("full")]
    [InlineData("sparse")]
    [InlineData("failing")]
    [InlineData("unknown")]
    [InlineData("general")]
    public async Task Obsolete_Bib_fetch_is_identical_existing_export_not_YAML_and_has_NO_read_side_effects(
        string scenario)
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        HostServices s = peer.Session.Services;
        ItemId id = scenario == "unknown" ? ItemId.New() :
            scenario == "general" ? _library.GeneralItem : _library.BookB;
        if (scenario == "full")
        {
            Result<ItemMetadata> created = await s.Items.CreateItemAsync(new CreateItemRequest("book",
                "Full legacy export", "A Subtitle", "Legacy", Date: "2024", Publisher: "Example Press", Place: "London",
                Edition: "2", Volume: "3", Pages: "1-99", Language: "en", Note: "two lines\nsecond line",
                AbstractText: "Abstract", TagsJson: "[\"Alpha\",\"beta\"]",
                Creators: [new ItemCreatorInput("author", "Doe", "Jane")],
                Identifiers: [new ItemIdentifierInput("isbn", "9780306406157")]));
            created.IsSuccess.Should().BeTrue(created.ErrorMessage);
            id = created.Value.ItemId;
        }

        if (scenario == "failing")
        {
            await using SqliteConnection setup = _library.ConnectionFactory.CreateConnection();
            await setup.OpenAsync();
            await setup.ExecuteAsync("update items set citation_key='' where item_id=@Id",
                new { Id = id.ToString() }); // Existing corrupt legacy metadata; do not repair on GET.
        }

        IMcpReadApi projection = DispatchProxy.Create<IMcpReadApi, AuxiliaryReadSpy>();
        AuxiliaryReadSpy projectionSpy = (AuxiliaryReadSpy)(object)projection;
        projectionSpy.Target = s.Mcp;
        projectionSpy.Allowed = [nameof(IMcpReadApi.GetItemMetadataAsync)];
        IBiblatexImportService exporter = DispatchProxy.Create<IBiblatexImportService, ExistingBibExporterSpy>();
        ExistingBibExporterSpy exportSpy = (ExistingBibExporterSpy)(object)exporter;
        exportSpy.Target = s.BiblatexImport;
        LocalLegacyBibReadUseCases port = new(s.Items, projection, exporter);
        BibOnlyCases only = new(peer.Session.UseCases, port);
        string before = await ItemWriteState(_library.ConnectionFactory);
        string contentBefore = await AuxiliaryReadState();
        long revision = await ItemRevision(_library.ConnectionFactory);
        foreach (bool keywords in new[] { true, false })
        {
            McpCommandService legacy = new(s.Mcp, null, s.BiblatexImport, s.Items, null, keywords);
            McpCommandService migrated = new(only, keywords);
            string uri = $"patchouli://items/{id}.bib";
            foreach (string? range in new string?[] { null, "lines:1-2", "boxes:1-2" })
            {
                McpFetchRequest request = new([uri], range, null);
                McpCommandResult<McpFetchMeta, McpFetchResult> expected = await legacy.FetchAsync(request);
                McpCommandResult<McpFetchMeta, McpFetchResult> actual = await migrated.FetchAsync(request);
                JsonSerializer.Serialize(actual).Should().Be(JsonSerializer.Serialize(expected),
                    "identical bytes/envelope/line range/error/obsolete warning, not a YAML substitute");
                (actual.Error?.Detail).Should().Be(expected.Error?.Detail);
                if (scenario == "sparse" && keywords && range is null)
                {
                    McpProtocolHandler protocol = new(only,
                        McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
                    string wire = await protocol.HandleAsync(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0", id = 17, method = "tools/call",
                        @params = new
                            { name = "patchouli.fetch", arguments = new { uris = new[] { uri }, format = "json" } }
                    }));
                    using JsonDocument outer = JsonDocument.Parse(wire);
                    outer.RootElement.GetProperty("result").GetProperty("isError").GetBoolean().Should().BeFalse();
                    using JsonDocument body = JsonDocument.Parse(
                        outer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text")
                            .GetString()!);
                    body.RootElement.GetProperty("entries")[0].GetProperty("content").GetString().Should()
                        .Be(actual.Envelope!.Entries.Single().Content);
                }

                if (range is null)
                {
                    if (scenario == "failing")
                    {
                        actual.IsSuccess.Should().BeFalse();
                        actual.Error!.Code.Should().Be((int)McpErrorCode.Internal);
                        actual.Envelope!.Entries.Single().Error.Should()
                            .Be("INTERNAL [code 1]: The host could not complete the request.");
                    }
                    else if (scenario == "unknown")
                    {
                        actual.IsSuccess.Should().BeFalse();
                        actual.Error!.Code.Should().Be((int)McpErrorCode.NotFound);
                    }
                    else
                    {
                        actual.IsSuccess.Should().BeTrue(actual.Error?.Detail);
                        actual.Envelope!.Entries.Single().Content.Should()
                            .StartWith(scenario == "general" ? "@misc" : "@book");
                    }

                    actual.Envelope!.Message!.Warnings.Should().Contain(warning => warning.Contains("[obsoleted]"));
                }
            }

            Result<string> oldExport = await s.BiblatexImport.ExportItemForAgentAsync(id, keywords);
            Result<LegacyBibReadResult> direct = await port.ReadAsync(id, keywords);
            if (scenario != "unknown")
            {
                direct.IsSuccess.Should().Be(oldExport.IsSuccess);
                if (oldExport.IsSuccess)
                {
                    direct.Value.Biblatex.Should().Be(oldExport.Value);
                }
                else
                {
                    direct.ErrorCode.Should().Be(oldExport.ErrorCode);
                    direct.ErrorMessage.Should().Be(oldExport.ErrorMessage);
                }
            }

            if (scenario == "failing")
            {
                oldExport.ErrorCode.Should().Be(AppErrorCodes.BiblatexWriteFailed);
                oldExport.ErrorMessage.Should().Be("entry key is required");
            }

            McpFetchRequest malformed = new(["patchouli://items/not-a-guid.bib"], null, null);
            JsonSerializer.Serialize(await migrated.FetchAsync(malformed)).Should()
                .Be(JsonSerializer.Serialize(await legacy.FetchAsync(malformed)));
        }

        (await ItemWriteState(_library.ConnectionFactory)).Should().Be(before);
        (await AuxiliaryReadState()).Should().Be(contentBefore);
        (await ItemRevision(_library.ConnectionFactory)).Should().Be(revision);
        projectionSpy.Calls.Should().OnlyContain(method => method == nameof(IMcpReadApi.GetItemMetadataAsync));
        exportSpy.Calls.Should().OnlyContain(method => method == nameof(IBiblatexImportService.ExportItemForAgentAsync),
            "no import/writeback/match/export replacement or edit/render/media pipeline can run");
        int calls = exportSpy.Calls.Count;
        await port.StopAsync();
        (await port.ReadAsync(id, true)).ErrorCode.Should().Be(SessionErrorCodes.Unavailable);
        exportSpy.Calls.Should().HaveCount(calls);
    }

    [Fact]
    public async Task
        Obsolete_Bib_remote_command_protocol_and_port_are_FALSE_and_attempt_ZERO_catalog_descriptor_or_transport_calls()
    {
        await using DataPeer peer = await DataPeer.CreateAsync(_library.DatabasePath);
        StrongBox<int> attempts = new(0);
        Result<RemoteLibrarySession> connected = await RemoteLibrarySession.ConnectAsync(
            new RemoteLibraryConnectionProfile(peer.Server.Endpoint!, peer.Token),
            () => new AuxiliaryAttemptCounter(new HttpClientHandler(), attempts));
        await using RemoteLibrarySession remote = connected.Value;
        peer.Session.UseCases.Capabilities.LegacyBibRead.Should().BeTrue();
        remote.Capabilities.LegacyBibRead.Should().BeFalse();
        using (HttpClient http = new())
        {
            using HttpRequestMessage request = new(HttpMethod.Get,
                peer.Server.Endpoint + CatalogPeerProtocol.SessionPath);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", peer.Token);
            using HttpResponseMessage response = await http.SendAsync(request);
            CatalogPeerSession descriptor =
                JsonSerializer.Deserialize<CatalogPeerReply<CatalogPeerSession>>(
                    await response.Content.ReadAsStringAsync(), CatalogPeerProtocol.Json)!.Value!;
            descriptor.Capabilities.LegacyBibRead.Should().BeFalse();
        }

        int before = Volatile.Read(ref attempts.Value);
        McpCommandService commands = new(remote);
        McpProtocolHandler protocol = new(remote, McpServerSettingsService.DefaultSettings(DateTimeOffset.UtcNow));
        foreach (ItemId id in new[] { _library.BookA, ItemId.New() })
        {
            string uri = $"patchouli://items/{id}.bib";
            McpCommandResult<McpFetchMeta, McpFetchResult> denied =
                await commands.FetchAsync(new McpFetchRequest([uri], null, null));
            denied.IsSuccess.Should().BeFalse();
            denied.Error!.Code.Should().Be((int)McpErrorCode.Unavailable);
            denied.Envelope!.Entries.Should().BeEmpty();
            denied.Envelope.Meta.LibraryRevision.Should().Be("lib:0");
            denied.Envelope.Message!.Error.Should().Contain("capability_unavailable").And.Contain("[code 8]");
            string json = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 18, method = "tools/call",
                @params = new { name = "patchouli.fetch", arguments = new { uris = new[] { uri } } }
            });
            (await protocol.HandleAsync(json)).Should().Contain("capability_unavailable");
            (await remote.LegacyBibRead.ReadAsync(id, true)).ErrorCode.Should()
                .Be(SessionErrorCodes.CapabilityUnavailable);
            Volatile.Read(ref attempts.Value).Should().Be(before);
        }
    }

    public class ExistingBibExporterSpy : DispatchProxy
    {
        public IBiblatexImportService Target = null!;
        public List<string> Calls = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            if (method.Name != nameof(IBiblatexImportService.ExportItemForAgentAsync))
            {
                throw new InvalidOperationException("Forbidden Bib mutation/exporter substitution: " + method.Name);
            }

            return method.Invoke(Target, args);
        }
    }

    private sealed class BibOnlyCases(ILibraryUseCases inner, ILegacyBibReadUseCases bib) : ILibraryUseCases
    {
        public LibrarySessionKind Kind => LibrarySessionKind.Local;
        public LibrarySessionCapabilities Capabilities => new(true, true, Catalog: true, LegacyBibRead: true);
        public ICitationUseCases Citations => inner.Citations;
        public IWebCaptureService Capture => inner.Capture;
        public ILibraryCatalogUseCases Catalog => inner.Catalog;
        public ILegacyBibReadUseCases LegacyBibRead => bib;
    }
}
